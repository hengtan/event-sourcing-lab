using Lab.Ledger.Api;
using Lab.Ledger.Application;
using Lab.Ledger.Infrastructure;
using Lab.Web;

if (args is ["cells", ..] or ["migrate"] or ["verify"] or ["repair-balances", ..] or ["accept-journal", ..] or ["correct-journal", ..] or ["reconcile-internal"])
{
    var configuration = new ConfigurationBuilder()
        .AddJsonFile("appsettings.json", optional: true)
        .AddEnvironmentVariables()
        .Build();
    return args switch
    {
        ["cells", .. var command] => await LedgerCellsCommand.RunAsync(command, configuration, Console.Out, CancellationToken.None),
        ["reconcile-internal"] => await InternalReconciliationCommand.RunAsync(configuration, Console.Out, CancellationToken.None),
        ["migrate"] => await LedgerMigrateCommand.RunAsync(configuration, Console.Out, CancellationToken.None),
        ["repair-balances", ..] or ["accept-journal", ..] or ["correct-journal", ..] => await LedgerRepairCommand.RunAsync(args, configuration, Console.Out, CancellationToken.None),
        _ => await LedgerVerifyCommand.RunAsync(configuration, Console.Out, CancellationToken.None),
    };
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddLabWeb(builder.Configuration, builder.Environment);
builder.Services.AddLedgerApplication();
builder.Services.AddLedgerInfrastructure(builder.Configuration);

var app = builder.Build();

app.UseLabWeb();
app.MapLedgerEndpoints();

app.Run();
return 0;

public partial class Program;
