using System.Text.Json.Serialization;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Endpoints;
using BlueNilePds.Host.ExceptionHandler;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.Config;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using BlueNilePds.Pds.Sequencer.Db;
using BlueNilePds.Pds.PendingAccounts;
namespace BlueNilePds.Host;

public class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });

        // Configure OpenTelemetry Logging
        builder.Logging.AddOpenTelemetry(options =>
        {
            options.IncludeFormattedMessage = true;
            options.IncludeScopes = true;
            options.ParseStateValues = true;

            options.AddOtlpExporter();
        });

        // Register OpenTelemetry for tracing
        builder.Services.AddOpenTelemetry().WithTracing(static builder =>
        {
            builder
                .AddAspNetCoreInstrumentation(options =>
                {
                    options.RecordException = true;
                })
                .AddHttpClientInstrumentation(options =>
                {
                    options.RecordException = true;
                })
                .AddOtlpExporter();
        });

        builder.Services.AddCors();
        builder.Services.AddHttpClient();

        // validate server environment
        var environment = builder.Configuration.GetSection("Config").Get<ServerEnvironment>() ?? throw new Exception("Missing server environment configuration");
        var serverConfig = new ServerConfig(environment);

        ServerConfig.RegisterServices(builder.Services, serverConfig);

        // response serialize, ignore when writing default
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault;
        });


        builder.Services.AddExceptionHandler<XRPCExceptionHandler>();

        builder.Services.AddPdsRateLimiting(environment.PDS_RATE_LIMITS_ENABLED, environment.PDS_RATE_LIMIT_BYPASS_KEY, environment.PDS_RATE_LIMIT_BYPASS_IPS);

        var app = builder.Build();

        using (var scope = app.Services.CreateScope())
        {
            var accountManager = scope.ServiceProvider.GetRequiredService<AccountManagerDb>();
            await accountManager.Database.MigrateAsync();
            await accountManager.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
            await accountManager.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout=5000");
            await accountManager.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL");

            var seqDb = scope.ServiceProvider.GetRequiredService<SequencerDb>();
            await seqDb.Database.MigrateAsync();
            await seqDb.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
            await seqDb.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout=5000");
            await seqDb.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL");

            var pendingDb = scope.ServiceProvider.GetRequiredService<PendingAccountsDb>();
            await pendingDb.Database.MigrateAsync();
            await pendingDb.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
            await pendingDb.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout=5000");
            await pendingDb.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL");
        }

        app.UseExceptionHandler("/error");
        app.UseCors(cors => cors.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader().WithExposedHeaders("DPoP-Nonce", "WWW-Authenticate"));
        app.UseWebSockets();
        app.UseRouting();

        if (environment.PDS_RATE_LIMITS_ENABLED)
        {
            app.UseRateLimiter();
        }

        app.UseAuthMiddleware();
        app.UsePendingAuth();
        app.UseStaticFiles();
        app.UseNotFoundMiddleware();

        app.MapEndpoints(
            environment,
            app.Services.GetRequiredService<ServiceConfig>(),
            app.Services.GetRequiredService<IdentityConfig>());

        app.MapFallbackToFile("index.html");

        await app.RunAsync();
    }
}
