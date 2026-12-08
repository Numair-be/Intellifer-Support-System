using Intellifer.Hub.Application;
using Intellifer.Hub.Infrastructure.Gmail;
using Intellifer.Hub.Infrastructure.Odoo;
using Intellifer.Hub.Infrastructure.Plane;
using Intellifer.Hub.Infrastructure.Replies;
using Intellifer.Hub.Infrastructure.OpenWa;
using Intellifer.Hub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Intellifer.Hub.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddHubInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Hub");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("ConnectionStrings:Hub is required.");

        services.AddDbContext<HubDbContext>(options => HubDbContext.Configure(options, connectionString));
        services.AddScoped<IInboundStore, InboundStore>();
        services.AddScoped<IGmailSyncStateStore, GmailSyncStateStore>();
        services.AddScoped<IChannelHealthStore, ChannelHealthStore>();
        services.AddScoped<IInboundQuery, InboundQuery>();
        services.AddSingleton<SmimeReader>();
        services.AddSingleton<GmailMailboxClient>();
        services.AddSingleton<IGmailMailbox>(provider => provider.GetRequiredService<GmailMailboxClient>());
        services.AddScoped<IPlaneStatusStore, PlaneStatusStore>();
        services.AddScoped<IOutboundQueue, OutboundQueue>();
        services.AddScoped<IAttachmentStore, AttachmentStore>();
        services.AddScoped<ITeamNotificationStore, TeamNotificationStore>();
        services.AddScoped<IAppErrorStore, AppErrorStore>();
        services.AddScoped<IInsightReportStore, InsightReportStore>();
        services.AddScoped<IEncryptedMailOutbox, EncryptedMailOutbox>();
        services.AddHttpClient(EncryptedMailApiClient.HttpClientName);
        services.AddScoped<IEncryptedMailApi, EncryptedMailApiClient>();
        // Employees assigned to the project in Odoo.
        services.AddScoped<IProjectTeamDirectory, OdooTeamDirectory>();
        services.AddSingleton<IReplySender, GmailReplySender>();

        // WhatsApp gateway (OpenWA by rmyndharis). Singleton: it remembers the session id it looked up.
        services.AddHttpClient(OpenWaGateway.HttpClientName);
        services.AddSingleton<OpenWaGateway>();
        services.AddSingleton<IWhatsAppGateway>(provider => provider.GetRequiredService<OpenWaGateway>());
        services.AddSingleton<IOpenWaSessionProbe>(provider => provider.GetRequiredService<OpenWaGateway>());
        services.AddSingleton<IReplySender, OpenWaReplySender>();
        services.AddSingleton<IWhatsAppMedia, OpenWaMediaClient>();
        services.AddScoped<IPlaneQueue, PlaneQueue>();
        services.AddHttpClient<IPlaneGateway, PlaneClient>();
        services.AddHttpClient(OdooCustomerDirectory.HttpClientName);
        // Singleton so the Odoo login and field list are fetched once, not per message.
        services.AddSingleton<OdooCustomerDirectory>();
        services.AddSingleton<IEmployeeDirectory>(provider => provider.GetRequiredService<OdooCustomerDirectory>());
        services.AddSingleton<ICustomerDirectory>(provider => provider.GetRequiredService<OdooCustomerDirectory>());
        return services;
    }
}
