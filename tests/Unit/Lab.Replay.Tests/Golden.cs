using System.Text;

namespace Lab.Replay.Tests;

/// <summary>
/// Compares a replayed read model with the approved file in golden/. The default mode only reads: any difference fails, prints a line diff
/// and leaves the new output under the test binaries as *.received.json. Approving is a deliberate act: REPLAY_APPROVE=1 (make replay-approve)
/// rewrites the golden files, and the diff then goes through code review like any other change.
/// </summary>
public static class Golden
{
    public const string ApproveVariable = "REPLAY_APPROVE";

    private const int MaxDiffLines = 40;

    public static bool Approving => Environment.GetEnvironmentVariable(ApproveVariable) == "1";

    public static string Directory => Path.Combine(Repo.Project, "golden");

    public static void Verify(string name, object? model)
    {
        var actual = Canonical.Pretty(model);
        var path = Path.Combine(Directory, name + ".json");
        if (Approving)
        {
            if (Environment.GetEnvironmentVariable("CI") == "true")
            {
                throw new Xunit.Sdk.XunitException($"{ApproveVariable}=1 is refused in CI: golden files are approved on a workstation and reviewed in the diff.");
            }

            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(path, actual, new UTF8Encoding(false));
            return;
        }

        if (!File.Exists(path))
        {
            throw new Xunit.Sdk.XunitException(
                $"No approved golden file for '{name}' at {Relative(path)}. Review the output, then run make replay-approve to approve it.");
        }

        var expected = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (expected == actual)
        {
            return;
        }

        var received = Path.Combine(AppContext.BaseDirectory, "replay-received", name + ".received.json");
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(received)!);
        File.WriteAllText(received, actual, new UTF8Encoding(false));

        throw new Xunit.Sdk.XunitException(
            $"The replay of '{name}' no longer matches {Relative(path)}.{Environment.NewLine}" +
            $"{Diff(expected, actual)}{Environment.NewLine}" +
            $"Full output: {received}{Environment.NewLine}" +
            $"If the change is intended, run make replay-approve and commit the golden diff with the code that caused it.");
    }

    public static string Diff(string expected, string actual)
    {
        var a = expected.Split('\n');
        var b = actual.Split('\n');
        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[^(suffix + 1)] == b[^(suffix + 1)])
        {
            suffix++;
        }

        var left = a[prefix..(a.Length - suffix)];
        var right = b[prefix..(b.Length - suffix)];
        var lines = left.Length * (long)right.Length <= 4_000_000 ? Lcs(left, right, prefix) : Naive(left, right, prefix);

        var output = new StringBuilder();
        output.Append(System.Globalization.CultureInfo.InvariantCulture, $"--- golden (approved)  +++ replay (now), first change at line {prefix + 1}:");
        foreach (var line in lines.Take(MaxDiffLines))
        {
            output.Append(Environment.NewLine).Append(line);
        }

        if (lines.Count > MaxDiffLines)
        {
            output.Append(System.Globalization.CultureInfo.InvariantCulture, $"{Environment.NewLine}... {lines.Count - MaxDiffLines} more changed lines");
        }

        return output.ToString();
    }

    private static List<string> Naive(string[] left, string[] right, int offset)
    {
        var lines = new List<string>();
        lines.AddRange(left.Select((l, i) => Format('-', offset + i, l)));
        lines.AddRange(right.Select((l, i) => Format('+', offset + i, l)));
        return lines;
    }

    private static List<string> Lcs(string[] left, string[] right, int offset)
    {
        var table = new int[left.Length + 1, right.Length + 1];
        for (var i = left.Length - 1; i >= 0; i--)
        {
            for (var j = right.Length - 1; j >= 0; j--)
            {
                table[i, j] = left[i] == right[j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);
            }
        }

        var lines = new List<string>();
        int x = 0, y = 0;
        while (x < left.Length || y < right.Length)
        {
            if (x < left.Length && y < right.Length && left[x] == right[y])
            {
                x++;
                y++;
            }
            else if (x < left.Length && (y == right.Length || table[x + 1, y] >= table[x, y + 1]))
            {
                lines.Add(Format('-', offset + x, left[x]));
                x++;
            }
            else
            {
                lines.Add(Format('+', offset + y, right[y]));
                y++;
            }
        }

        return lines;
    }

    private static string Format(char sign, int index, string line) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{sign} {index + 1,5} | {line}");

    private static string Relative(string path) => Path.GetRelativePath(Repo.Root, path).Replace('\\', '/');
}

