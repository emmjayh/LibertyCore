using System.Security.Authentication;
using System.Text;
using LibertyCore.ControlApi.Capture;
using LibertyCore.ControlApi.Configuration;
using LibertyCore.ControlApi.Endpoints;
using LibertyCore.ControlApi.Middleware;
using LibertyCore.ControlApi.Security;
using LibertyCore.Gateway.Configuration;
using LibertyCore.Gateway.Networking;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Sessions;
using LibertyCore.Shared.World;
using LibertyCore.World.Networking;
using LibertyCore.World.Simulation;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddUserSecrets<Program>(optional: true);

// ControlApi (HTTPS bootstrap, launcher config, auth, cloud storage)
builder.Services.Configure<ControlApiOptions>(
    builder.Configuration.GetSection(ControlApiOptions.SectionName));
builder.Services.AddSingleton<HttpCaptureWriter>();
builder.Services.AddSingleton<LocalHttpsCertificateProvider>();
builder.Services.AddSingleton<UpstreamBootstrapRecorder>();

// Gateway (TCP port 7000 upstream for PacketLogger 10000)
builder.Services.Configure<GatewayOptions>(
    builder.Configuration.GetSection(GatewayOptions.SectionName));
builder.Services.AddSingleton<WorldCommandChannel>();
builder.Services.AddSingleton<PacketRouter>();

// Shared session token store, PostgreSQL persistence, and embedded JSON World engine
builder.Services.AddSingleton<ISessionTokenStore>(sp =>
{
    ControlApiOptions apiOpts = sp.GetRequiredService<IOptions<ControlApiOptions>>().Value;
    GatewayOptions gwOpts = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
    string? redisConn = !string.IsNullOrWhiteSpace(apiOpts.RedisConnectionString)
        ? apiOpts.RedisConnectionString
        : !string.IsNullOrWhiteSpace(gwOpts.RedisConnectionString)
            ? gwOpts.RedisConnectionString
            : builder.Configuration.GetConnectionString("Redis");

    var logger = sp.GetRequiredService<ILogger<RedisSessionTokenStore>>();
    return new RedisSessionTokenStore(redisConn, msg => logger.LogWarning("{Message}", msg));
});
builder.Services.AddLibertyCorePersistence(builder.Configuration);
builder.Services.AddLibertyCoreWorldCore(builder.Configuration);

// Hosted TCP & simulation services (Gateway :7000, World :11100/:11103, 20Hz simulation, DevAdmin :11099)
builder.Services.AddHostedService<TcpGatewayService>();
builder.Services.AddHostedService<WorldSimulationService>();
builder.Services.AddHostedService<WorldTcpServerService>();
builder.Services.AddHostedService<LibertyCore.World.DevAdminApiService>();
builder.Services.AddHostedService<LibertyCore.World.CatalogHotReloadService>();

builder.WebHost.ConfigureKestrel(kestrelOptions =>
{
    kestrelOptions.ConfigureHttpsDefaults(httpsOptions =>
    {
        httpsOptions.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        httpsOptions.ServerCertificateSelector = (_, sniHostName) =>
        {
            var provider = kestrelOptions.ApplicationServices.GetRequiredService<LocalHttpsCertificateProvider>();
            return provider.SelectCertificate(sniHostName);
        };
    });
});

var app = builder.Build();

// Eagerly initialize the 2-tier local dev PKI and validate PostgreSQL mutable runtime schema on boot
// (fail fast if PostgreSQL is unreachable or misconfigured; zero JSON file fallback).
_ = app.Services.GetRequiredService<LocalHttpsCertificateProvider>();
await app.Services.GetRequiredService<LibertyCore.Infrastructure.Postgres.PostgresSchemaInitializer>().EnsureInitializedAsync();

app.UseMiddleware<HttpCaptureMiddleware>();

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    service = "LibertyCore.Host",
    target = "net11.0"
}));

app.UseWebSockets();

app.MapBootstrapEndpoints();
app.MapPlatformAuthEndpoints();
app.MapAccountAndStorageEndpoints();
app.MapLimeChatEndpoints();

app.MapFallback("{*path}", () =>
    Results.Text("{}", "application/json", Encoding.UTF8, StatusCodes.Status200OK));

app.Run();
