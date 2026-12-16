using Lab.Payments;
using Lab.Payments.Host;
using Lab.PaymentsProcess;
using Lab.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

var holdFirst = TimeSpan.FromMilliseconds(int.Parse(Environment.GetEnvironmentVariable(AnnouncingGateway.HoldVariable) ?? "0", System.Globalization.CultureInfo.InvariantCulture));
var app = PaymentsService.Build(args, new HostOverrides(Services: services =>
{
    services.RemoveAll<IPaymentGateway>();
    services.AddSingleton<IPaymentGateway>(new AnnouncingGateway(new LimitPaymentGateway(10_000m), holdFirst, Console.Out));
}));
await app.RunAsync();
