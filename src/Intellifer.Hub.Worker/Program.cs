using Intellifer.Hub.Application;
using Intellifer.Hub.Infrastructure;
using Intellifer.Hub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Serilog;

var checkOnly = args.Contains(Intellifer.Hub.Worker.EncryptedMailCheck.Flag);
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog(configuration => configuration
    // The manual check prints its own results; only warnings from the hub around them.
    .MinimumLevel.Is(checkOnly ? Serilog.Events.LogEventLevel.Warning : Serilog.Events.LogEventLevel.Information)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console());
builder.Services.AddHubApplication(builder.Configuration);
builder.Services.AddHubInfrastructure(builder.Configuration);
builder.Services.AddHostedService<Intellifer.Hub.Worker.GmailPoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.PlaneIntakePoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.PlaneStatusPoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.OutboundPoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.AttachmentPoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.WhatsAppSetupPoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.TeamNotifyPoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.AppErrorPoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.InsightReportPoller>();
builder.Services.AddHostedService<Intellifer.Hub.Worker.EncryptedMailPoller>();

var host = builder.Build();
// A manual check inside the running container: no database, no background work.
if (checkOnly)
    return await Intellifer.Hub.Worker.EncryptedMailCheck.RunAsync(host.Services, args);

await using (var scope = host.Services.CreateAsyncScope())
{
    var database = scope.ServiceProvider.GetRequiredService<HubDbContext>();
    await database.Database.MigrateAsync();
}

await host.RunAsync();
return 0;
