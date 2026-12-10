using Lab.Ledger.Api;
using Lab.Ledger.Application;
using Lab.Ledger.Infrastructure;
using Lab.Web;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddLabWeb(builder.Configuration);
builder.Services.AddLedgerApplication();
builder.Services.AddLedgerInfrastructure(builder.Configuration);

var app = builder.Build();

app.UseLabWeb();
app.MapLedgerEndpoints();

app.Run();

public partial class Program;
