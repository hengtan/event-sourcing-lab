using Lab.Accounts.Api;
using Lab.Accounts.Application;
using Lab.Accounts.Infrastructure;
using Lab.Web;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddLabWeb(builder.Configuration, builder.Environment);
builder.Services.AddAccountsApplication(builder.Configuration.GetValue("Snapshots:Every", 50), builder.Configuration.GetValue("Projections:Run", true));
builder.Services.AddAccountsInfrastructure(builder.Configuration);
builder.Services.AddStatementSearchLanguages();
builder.Services.AddSeedClock(builder.Configuration, builder.Environment);

var app = builder.Build();

app.UseLabWeb();
app.UseSeedClock();
app.MapAccountEndpoints();
app.MapEventFeedEndpoints();
app.MapStatementExportEndpoints();
app.MapKycDocumentEndpoints();
app.MapStatementSearchEndpoints();
app.MapAnalyticsEndpoints();

app.Run();

public partial class Program;
