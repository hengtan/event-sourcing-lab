using Lab.Ledger.Api;
using Lab.Ledger.Application;
using Lab.Ledger.Infrastructure;
using Lab.Web;

if (args is ["cells", .. var command])
{
    var configuration = new ConfigurationBuilder()
        .AddJsonFile("appsettings.json", optional: true)
        .AddEnvironmentVariables()
        .Build();
    return await LedgerCellsCommand.RunAsync(command, configuration, Console.Out, CancellationToken.None);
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
