using System.Reflection;
using System.Reflection.Emit;
using Lab.AgentTools;
using Lab.AgentTools.Api;
using Lab.Ledger.Application;

namespace Lab.ArchitectureTests;

/// <summary>
/// Proves from the compiled code that the divergence explanation path cannot reach a write. It reads the IL of a type, of its nested types
/// (async state machines, lambdas) and of every method of ours they call, transitively, and lists each call to a method that writes.
/// </summary>
public class ReadOnlyRules
{
    private static readonly OpCode[] OneByte = new OpCode[0x100];
    private static readonly OpCode[] TwoByte = new OpCode[0x100];

    static ReadOnlyRules()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var op = (OpCode)field.GetValue(null)!;
            var value = (ushort)op.Value;
            if (value < 0x100)
            {
                OneByte[value] = op;
            }
            else if ((value & 0xFF00) == 0xFE00)
            {
                TwoByte[value & 0xFF] = op;
            }
        }
    }

    private static readonly (Type Owner, string Method)[] LedgerWrites =
    [
        (typeof(IJournalStore), nameof(IJournalStore.PostAsync)),
        (typeof(Lab.EventSourcing.IEventStore), nameof(Lab.EventSourcing.IEventStore.AppendAsync)),
        (typeof(IOpsStore), nameof(IOpsStore.TryInsertAsync)),
        (typeof(IOpsStore), nameof(IOpsStore.TryReplaceAsync)),
        (typeof(Lab.Banking.IBankingProvider), nameof(Lab.Banking.IBankingProvider.CreateTransferAsync)),
        (typeof(OpsService), nameof(OpsService.DetectAsync)),
        (typeof(OpsService), nameof(OpsService.ConvergeAsync)),
        (typeof(OpsService), nameof(OpsService.AssignAsync)),
        (typeof(OpsService), nameof(OpsService.ResolveAsync)),
    ];

    private static readonly string[] HttpWrites =
    [
        "System.Net.Http.HttpMethod.get_Post", "System.Net.Http.HttpMethod.get_Put", "System.Net.Http.HttpMethod.get_Patch", "System.Net.Http.HttpMethod.get_Delete",
        "System.Net.Http.HttpClient.PostAsync", "System.Net.Http.HttpClient.PutAsync", "System.Net.Http.HttpClient.PatchAsync", "System.Net.Http.HttpClient.DeleteAsync",
    ];

    private static bool IsLedgerWrite(MethodBase m) =>
        LedgerWrites.Any(w => m.Name == w.Method && m.DeclaringType is { } t && (t == w.Owner || t.IsGenericType && t.GetGenericTypeDefinition() == w.Owner))
        || m.DeclaringType is { IsGenericType: true } g && g.GetGenericTypeDefinition() == typeof(Lab.EventSourcing.IAggregateRepository<,>) && m.Name.StartsWith("Save", StringComparison.Ordinal)
        || m.DeclaringType is { IsGenericType: true } c && c.GetGenericTypeDefinition() == typeof(Lab.Application.ICommandHandler<,>);

    private static bool IsHttpWrite(MethodBase m) => HttpWrites.Contains($"{m.DeclaringType?.FullName}.{m.Name}");

    private static IEnumerable<MethodBase> MethodsOf(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
        {
            yield return method;
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (var method in MethodsOf(nested))
            {
                yield return method;
            }
        }
    }

    private static IEnumerable<MethodBase> CallsIn(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

        var typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var i = 0;
        while (i < il.Length)
        {
            var op = il[i] == 0xFE ? TwoByte[il[++i]] : OneByte[il[i]];
            i++;
            var size = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, i)),
                _ => 4,
            };
            if (op.OperandType == OperandType.InlineMethod)
            {
                MethodBase? target = null;
                try
                {
                    target = method.Module.ResolveMethod(BitConverter.ToInt32(il, i), typeArgs, methodArgs);
                }
                catch (ArgumentException)
                {
                }

                if (target is not null)
                {
                    yield return target;
                }
            }

            i += size;
        }
    }

    private static List<string> Reach(Type root, Func<MethodBase, bool> isWrite)
    {
        var found = new List<string>();
        var seen = new HashSet<MethodBase>();
        var queue = new Queue<MethodBase>(MethodsOf(root));
        while (queue.Count > 0)
        {
            var method = queue.Dequeue();
            if (!seen.Add(method))
            {
                continue;
            }

            foreach (var target in CallsIn(method))
            {
                if (isWrite(target))
                {
                    found.Add($"{method.DeclaringType?.Name}.{method.Name} -> {target.DeclaringType?.Name}.{target.Name}");
                }
                else if (target.DeclaringType?.Assembly.GetName().Name?.StartsWith("Lab.", StringComparison.Ordinal) == true && !seen.Contains(target))
                {
                    queue.Enqueue(target);
                    foreach (var nested in target.DeclaringType.GetNestedTypes(BindingFlags.NonPublic).SelectMany(MethodsOf))
                    {
                        queue.Enqueue(nested);
                    }
                }
            }
        }

        return found;
    }

    [Fact]
    public void The_scanner_sees_a_write_where_there_is_one()
    {
        Reach(typeof(ReconciliationService), IsLedgerWrite).ShouldNotBeEmpty();
        Reach(typeof(Lab.AgentTools.Api.GetOnlyHandler), m => m.Name == "get_Get").ShouldNotBeEmpty();
    }

    [Fact]
    public void The_divergence_evidence_in_the_ledger_reaches_no_write()
    {
        var writes = Reach(typeof(DivergenceEvidenceService), IsLedgerWrite);

        writes.ShouldBeEmpty(string.Join("; ", writes));
    }

    [Fact]
    public void The_explain_divergence_tool_and_the_ledger_reader_reach_no_http_write()
    {
        var writes = new[] { typeof(DivergenceTool), typeof(DivergenceExplainer), typeof(HttpLedgerReader), typeof(McpServer) }
            .SelectMany(t => Reach(t, IsHttpWrite)).ToList();

        writes.ShouldBeEmpty(string.Join("; ", writes));
    }

    [Fact]
    public void The_agent_tools_building_block_has_no_way_to_send_http_at_all()
    {
        var writes = typeof(McpServer).Assembly.GetTypes().SelectMany(t => Reach(t, m => m.DeclaringType?.Namespace == "System.Net.Http")).ToList();

        writes.ShouldBeEmpty(string.Join("; ", writes));
    }
}
