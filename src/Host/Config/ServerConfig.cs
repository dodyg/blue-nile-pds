using Microsoft.AspNetCore.DataProtection;
using System.ComponentModel.DataAnnotations;
using System.Threading.Channels;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Pds.BlobStore;
using BlueNilePds.Pds.Config;
using BlueNilePds.Core.Crypto.Secp256k1;
using BlueNilePds.Core.Did;
using BlueNilePds.Core.Handle;
using BlueNilePds.Core.Identity;
using BlueNilePds.Pds.Mailer;
using Microsoft.EntityFrameworkCore;
using BlueNilePds.Pds.Sequencer;
using BlueNilePds.Pds.Sequencer.Db;
using StackExchange.Redis;
using BlueNilePds.Pds.PendingAccounts.Services;
using BlueNilePds.Pds.PendingAccounts;

namespace BlueNilePds.Host.Configuration;

public record ServerConfig
{
    private readonly ServerEnvironment _env;

    public ServerConfig(ServerEnvironment env)
    {
        _env = env;
        // run model validation on env
        var validationContext = new ValidationContext(env);
        var validationResults = new List<ValidationResult>();
        if (!Validator.TryValidateObject(env, validationContext, validationResults, true))
        {
            throw new Exception($"Invalid environment configuration: {string.Join(", ", validationResults.Select(x => x.ErrorMessage))}");
        }

        if (env.PDS_DATA_DIRECTORY != null)
        {
            env.PDS_DATA_DIRECTORY = ExpandPath(env.PDS_DATA_DIRECTORY);
            if (!Directory.Exists(env.PDS_DATA_DIRECTORY))
            {
                Directory.CreateDirectory(env.PDS_DATA_DIRECTORY);
            }
        }

        if (env.PDS_DID_CACHE_STALE_TTL > env.PDS_DID_CACHE_MAX_TTL)
        {
            throw new Exception("PDS_DID_CACHE_STALE_TTL must be less than or equal to PDS_DID_CACHE_MAX_TTL");
        }

        var hasEntrywayUrl = !string.IsNullOrWhiteSpace(env.PDS_OAUTH_ENTRYWAY_URL);
        var hasEntrywayDid = !string.IsNullOrWhiteSpace(env.PDS_OAUTH_ENTRYWAY_DID);
        var hasEntrywayJwtVerifyKey = !string.IsNullOrWhiteSpace(env.PDS_OAUTH_ENTRYWAY_JWT_VERIFY_KEY_K256_PUBLIC_KEY_HEX);
        if (hasEntrywayUrl != hasEntrywayDid || hasEntrywayUrl != hasEntrywayJwtVerifyKey)
        {
            throw new Exception("PDS_OAUTH_ENTRYWAY_URL, PDS_OAUTH_ENTRYWAY_DID, and PDS_OAUTH_ENTRYWAY_JWT_VERIFY_KEY_K256_PUBLIC_KEY_HEX must be configured together");
        }

        if (hasEntrywayUrl)
        {
            if (!Uri.TryCreate(env.PDS_OAUTH_ENTRYWAY_URL, UriKind.Absolute, out var entrywayUri) ||
                (entrywayUri.Scheme != Uri.UriSchemeHttp && entrywayUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new Exception("PDS_OAUTH_ENTRYWAY_URL must be an absolute http(s) URL");
            }

            env.PDS_OAUTH_ENTRYWAY_URL = entrywayUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }

        env.PDS_ACTOR_STORE_DIRECTORY = ExpandPath(env.PDS_ACTOR_STORE_DIRECTORY);
        if (!Directory.Exists(env.PDS_ACTOR_STORE_DIRECTORY))
        {
            Directory.CreateDirectory(env.PDS_ACTOR_STORE_DIRECTORY);
        }

        Service = MapServiceConfig(env);
        Subscription = MapSubscriptionConfig(env);
        Db = MapDatabaseConfig(env);
        ActorStore = MapActorStoreConfig(env);
        Blobstore = string.IsNullOrWhiteSpace(env.PDS_BLOBSTORE_S3_BUCKET)
            ? MapDiskBlobstoreConfig(env)
            : MapS3BlobstoreConfig(env);
        Identity = MapIdentityConfig(env);
        Invites = MapInviteConfig(env);
        BskyAppView = MapBskyAppViewConfig(env);
        Proxy = MapProxyConfig(env);
        SecretsConfig = MapSecretsConfig(env);
        Backup = MapBackupConfig(env);
        Crawlers = env.PDS_CRAWLERS.ToArray();
    }
    public ServiceConfig Service { get; init; }
    public string[] Crawlers { get; init; }
    public SubscriptionConfig Subscription { get; init; }
    public DatabaseConfig Db { get; init; }
    public ActorStoreConfig ActorStore { get; init; }
    public BlobStoreConfig Blobstore { get; init; }
    public IdentityConfig Identity { get; init; }
    public InvitesConfig Invites { get; init; }
    public IBskyAppViewConfig BskyAppView { get; init; }
    public ProxyConfig Proxy { get; init; }
    public SecretsConfig SecretsConfig { get; init; }
    public BackupConfig Backup { get; init; }

    public ServiceConfig MapServiceConfig(ServerEnvironment env)
    {
        return new ServiceConfig
        {
            Port = env.PDS_PORT,
            Hostname = env.PDS_HOSTNAME,
            PublicUrl = env.PDS_HOSTNAME == "localhost" ? $"http://localhost:{env.PDS_PORT}" : $"https://{env.PDS_HOSTNAME}",
            Did = env.PDS_SERVICE_DID ?? $"did:web:{env.PDS_HOSTNAME}",
            Version = env.PDS_VERSION,
            BlobUploadLimitInBytes = env.PDS_BLOB_UPLOAD_LIMIT_IN_BYTES,
            DevMode = env.PDS_DEV_MODE
        };
    }

    public SubscriptionConfig MapSubscriptionConfig(ServerEnvironment env)
    {
        return new SubscriptionConfig
        {
            MaxSubscriptionBuffer = env.PDS_MAX_SUBSCRIPTION_BUFFER,
            RepoBackfillLimitMs = env.PDS_REPO_BACKFILL_LIMIT_MS
        };
    }

    private string MapDbLoc(ServerEnvironment env, string name)
    {
        return !string.IsNullOrEmpty(env.PDS_DATA_DIRECTORY)
            ? Path.Combine(env.PDS_DATA_DIRECTORY, name)
            : name;
    }
    public DatabaseConfig MapDatabaseConfig(ServerEnvironment env)
    {
        return new DatabaseConfig
        {
            AccountDbLoc = MapDbLoc(env, env.PDS_ACCOUNT_DB_LOCATION),
            SequencerDbLoc = MapDbLoc(env, env.PDS_SEQUENCER_DB_LOCATION),
            DidCacheDbLoc = MapDbLoc(env, env.PDS_DID_CACHE_DB_LOCATION),
            PendingDbLoc = MapDbLoc(env, env.PDS_PENDING_DB_LOCATION)
        };
    }

    public ActorStoreConfig MapActorStoreConfig(ServerEnvironment env)
    {
        return new ActorStoreConfig
        {
            Directory = MapDbLoc(env, env.PDS_ACTOR_STORE_DIRECTORY),
            CacheSize = env.PDS_ACTOR_SCORE_CACHE_SIZE
        };
    }

    public IdentityConfig MapIdentityConfig(ServerEnvironment env)
    {
        return new IdentityConfig
        {
            PlcUrl = env.PDS_DID_PLC_URL,
            CacheStaleTTL = env.PDS_DID_CACHE_STALE_TTL,
            CacheMaxTTL = env.PDS_DID_CACHE_MAX_TTL,
            ResolverTimeout = env.PDS_ID_RESOLVER_TIMEOUT,
            RecoveryDidKey = env.PDS_RECOVERY_DID_KEY,
            EntrywayPlcRotationKey = env.PDS_ENTRYWAY_PLC_ROTATION_KEY,
            ServiceHandleDomains = env.PDS_SERVICE_HANDLE_DOMAINS?.Count > 0 ? env.PDS_SERVICE_HANDLE_DOMAINS :
                env.PDS_HOSTNAME == "localhost" ? new List<string> { ".test" } : new List<string> { $".{env.PDS_HOSTNAME}" },
            EnableDidDocWithSession = env.PDS_ENABLE_DID_DOC_WITH_SESSION
        };
    }

    public InvitesConfig MapInviteConfig(ServerEnvironment env)
    {
        return env.PDS_INVITE_REQUIRED
            ? new RequiredInvitesConfig
            {
                Interval = env.PDS_INVITE_INTERVAL,
                Epoch = env.InviteEpoch
            }
            : new NonRequiredInvitesConfig();
    }

    public IBskyAppViewConfig MapBskyAppViewConfig(ServerEnvironment env)
    {
        return env.PDS_BSKY_APP_VIEW_URL != null
            ? new BskyAppViewConfig
            {
                Url = env.PDS_BSKY_APP_VIEW_URL,
                Did = env.PDS_BSKY_APP_VIEW_DID ?? throw new Exception("PDS_BSKY_APP_VIEW_URL is set but PDS_BSKY_APP_VIEW_DID is not"),
                CdnUrlPattern = env.PDS_BSKY_APP_VIEW_CDN_URL_PATTERN
            }
            : new DisabledBskyAppViewConfig();
    }


    public SecretsConfig MapSecretsConfig(ServerEnvironment env)
    {
        return new SecretsConfig
        {
            JwtSecret = env.PDS_JWT_SECRET,
            PlcRotationKey = Secp256k1Keypair.Import(env.PDS_PLC_ROTATION_KEY_K256_PRIVATE_KEY_HEX)
        };
    }

    public ProxyConfig MapProxyConfig(ServerEnvironment env)
    {
        return new ProxyConfig
        {
            DisableSsrfProtection = env.PDS_DISABLE_SSRF_PROTECTION ?? env.PDS_DEV_MODE,
            AllowHTTP2 = env.PDS_PROXY_ALLOW_HTTP2 ?? false,
            RequireProxyHeader = env.PDS_PROXY_REQUIRE_HEADER ?? true,
            HeadersTimeout = env.PDS_PROXY_HEADERS_TIMEOUT ?? 10000,
            BodyTimeout = env.PDS_PROXY_BODY_TIMEOUT ?? 30000,
            MaxResponseSize = env.PDS_PROXY_MAX_RESPONSE_SIZE ?? 10 * 1024 * 1024, // 10MB
            MaxRetries = env.PDS_PROXY_MAX_RETRIES is > 0 ? env.PDS_PROXY_MAX_RETRIES.Value : 3,
            PreferCompressed = env.PDS_PROXY_PREFER_COMPRESSED ?? false
        };
    }

    public DiskBlobstoreConfig MapDiskBlobstoreConfig(ServerEnvironment env)
    {
        return new DiskBlobstoreConfig
        {
            Location = env.PDS_BLOBSTORE_DISK_LOCATION,
            TempLocation = env.PDS_BLOBSTORE_DISK_TMP_LOCATION
        };
    }

    public S3BlobstoreConfig MapS3BlobstoreConfig(ServerEnvironment env)
    {
        return new S3BlobstoreConfig
        {
            Bucket = env.PDS_BLOBSTORE_S3_BUCKET ?? throw new Exception("PDS_BLOBSTORE_S3_BUCKET is required for S3 blobstore"),
            Region = string.IsNullOrWhiteSpace(env.PDS_BLOBSTORE_S3_REGION) ? null : env.PDS_BLOBSTORE_S3_REGION,
            Endpoint = string.IsNullOrWhiteSpace(env.PDS_BLOBSTORE_S3_ENDPOINT) ? null : env.PDS_BLOBSTORE_S3_ENDPOINT,
            ForcePathStyle = env.PDS_BLOBSTORE_S3_FORCE_PATH_STYLE,
            AccessKeyId = env.PDS_BLOBSTORE_S3_ACCESS_KEY_ID ?? throw new Exception("PDS_BLOBSTORE_S3_ACCESS_KEY_ID is required for S3 blobstore"),
            SecretAccessKey = env.PDS_BLOBSTORE_S3_SECRET_ACCESS_KEY ?? throw new Exception("PDS_BLOBSTORE_S3_SECRET_ACCESS_KEY is required for S3 blobstore"),
            UploadTimeoutMs = env.PDS_BLOBSTORE_S3_UPLOAD_TIMEOUT_MS
        };
    }

    public BackupConfig MapBackupConfig(ServerEnvironment env)
    {
        var directory = env.PDS_BACKUP_DIRECTORY;
        if (string.IsNullOrWhiteSpace(directory))
        {
            var dataDir = env.PDS_DATA_DIRECTORY;
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                directory = Path.Combine(Path.GetDirectoryName(dataDir) ?? dataDir, "backups");
            }
            else
            {
                directory = "backups";
            }
        }

        directory = ExpandPath(directory);
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        return new BackupConfig
        {
            Directory = directory,
            MaxKeep = env.PDS_BACKUP_MAX_KEEP
        };
    }

    private static string ExpandPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        if (path.StartsWith("~/"))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);

        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return path;
    }

    public static void RegisterServices(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton(config);
        services.AddSingleton(config._env);
        services.AddSingleton(config.Service);
        services.AddSingleton(config.Db);
        services.AddSingleton(config.ActorStore);
        services.AddSingleton(config.Blobstore);
        services.AddSingleton(config.Identity);
        services.AddSingleton(config.Invites);
        services.AddSingleton(config.BskyAppView);
        services.AddSingleton(config.Proxy);
        services.AddSingleton(config.SecretsConfig);
        services.AddSingleton(config.Subscription);
        services.AddSingleton(config.Backup);

        // AccountManager deps
        services.AddScoped<AccountRepository>();
        services.AddDbContext<AccountManagerDb>(x =>
        {
            x.UseSqlite($"Data Source={config.Db.AccountDbLoc}");
#if DEBUG
            x.EnableSensitiveDataLogging();
#endif
        });
        services.AddScoped<AccountStore>();
        services.AddScoped<PasswordStore>();
        services.AddScoped<RepoStore>();
        services.AddScoped<InviteStore>();
        services.AddScoped<EmailTokenStore>();
        services.AddScoped<AppPasswordStore>();
        services.AddScoped<Auth>();

        // Actor store
        // One for the whole host: it holds the lock that puts writes to a repo in order.
        services.AddSingleton<ActorRepositoryProvider>();

        // Service JWT builder
        services.AddScoped<ServiceJwtBuilder>();

        // Captcha verifier
        services.AddSingleton(x =>
        {
            var httpClient = x.GetRequiredService<HttpClient>();
            var logger = x.GetRequiredService<ILogger<CaptchaVerifier>>();
            return new CaptchaVerifier(httpClient, logger, config._env.PDS_HCAPTCHA_SECRET);
        });
        services.AddSingleton(x =>
        {
            var httpClient = x.GetRequiredService<HttpClient>();
            var logger = x.GetRequiredService<ILogger<TurnstileVerifier>>();
            return new TurnstileVerifier(httpClient, logger, config._env.PDS_TURNSTILE_SECRET);
        });
        services.AddSingleton<EmailAddressValidator>();

        // Write snapshot cache
        services.AddSingleton<WriteSnapshotCache>();

        // blobstore
        services.AddSingleton<BlobStoreFactory>();

        // Resolvers
        var didCacheStaleTtl = TimeSpan.FromMilliseconds(config.Identity.CacheStaleTTL);
        var didCacheMaxTtl = TimeSpan.FromMilliseconds(config.Identity.CacheMaxTTL);
        if (!string.IsNullOrWhiteSpace(config._env.PDS_DID_CACHE_DB_LOCATION))
        {
            services.AddSingleton<IDidCache>(x => new SqliteDIDCache(
                config.Db.DidCacheDbLoc,
                didCacheStaleTtl,
                didCacheMaxTtl,
                x.GetRequiredService<ILogger<SqliteDIDCache>>()));
        }
        else
        {
            services.AddSingleton<IDidCache>(new MemoryCache(didCacheStaleTtl, didCacheMaxTtl));
        }

        services.AddSingleton<IdentityResolverOpts>(x => new IdentityResolverOpts
        {
            DidCache = x.GetRequiredService<IDidCache>(),
            PlcUrl = config.Identity.PlcUrl,
            TimeoutMs = config.Identity.ResolverTimeout,
            BackupNameservers = config._env.PDS_HANDLE_BACKUP_NAMESERVERS
        });
        services.AddSingleton<IdResolver>();
        services.AddSingleton<HandleManager>();

        var adminPassword = config._env.PDS_ADMIN_PASSWORD;
        if (string.IsNullOrWhiteSpace(adminPassword))
        {
            if (config.Service.DevMode)
            {
                adminPassword = "secret";
            }
            else
            {
                throw new Exception("PDS_ADMIN_PASSWORD must be set in production. Set PDS_DEV_MODE=true for development with default password.");
            }
        }

        // AuthVerifier
        services.AddScoped<AuthVerifier>();
        services.AddSingleton<AuthVerifierConfig>(x =>
            new AuthVerifierConfig(
                config.SecretsConfig.JwtSecret,
                adminPassword!,
                config.Service.PublicUrl,
                config.Service.Did,
                config._env.PDS_OAUTH_ENTRYWAY_URL,
                config._env.PDS_OAUTH_ENTRYWAY_DID,
                config._env.PDS_OAUTH_ENTRYWAY_JWT_VERIFY_KEY_K256_PUBLIC_KEY_HEX,
                config._env.PDS_ENTRYWAY_ADMIN_TOKEN,
                config._env.PDS_MOD_SERVICE_DID));

        // Sequencer
        services.AddDbContextFactory<SequencerDb>(x => x.UseSqlite($"Data Source={config.Db.SequencerDbLoc}"));
        services.AddScoped<SequencerRepository>();
        services.AddSingleton<SequencerPollingService>();
        services.AddSingleton<ISequencerEventSource>(sp => sp.GetRequiredService<SequencerPollingService>());
        services.AddHostedService(sp => sp.GetRequiredService<SequencerPollingService>());
        services.AddSingleton<BlobGarbageCollectionService>();
        services.AddHostedService(sp => sp.GetRequiredService<BlobGarbageCollectionService>());
        services.AddSingleton<Crawlers>();
        services.AddSingleton(x => new CrawlersConfig(config.Service.Hostname, config.Crawlers));

        // Plc
        services.AddSingleton(new PlcClientConfig(config.Identity.PlcUrl));
        services.AddSingleton<PlcClient>();

        // Mailer
        if (!string.IsNullOrWhiteSpace(config._env.PDS_SMTP_HOST))
        {
            var smtpConfig = new SmtpMailerConfig(
                config._env.PDS_SMTP_HOST,
                config._env.PDS_SMTP_PORT,
                config._env.PDS_SMTP_USERNAME,
                config._env.PDS_SMTP_PASSWORD,
                config._env.PDS_SMTP_FROM_ADDRESS ?? $"noreply@{config._env.PDS_HOSTNAME}");
            services.AddSingleton<IMailer>(sp => new SmtpMailer(smtpConfig, config._env.PDS_SERVICE_NAME,
                sp.GetRequiredService<ILogger<SmtpMailer>>()));
        }
        else
        {
            services.AddSingleton<IMailer, StubMailer>();
        }

        services.AddSingleton<PasswordAttempts>();

        // OAuth
        services.AddSingleton<DpopVerifier>();
        services.AddScoped<OAuthStore>();
        services.AddScoped<OAuthClients>();
        services.AddSingleton<PendingSignIns>();
        services.AddScoped<PersonalSignIn>();
        services.AddScoped<GroupSignIn>();

        // Scratch cache
        if (!string.IsNullOrWhiteSpace(config._env.PDS_REDIS_URL))
        {
            services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(config._env.PDS_REDIS_URL));
            services.AddSingleton<IScratchCache, RedisScratchCache>();
        }
        else
        {
            services.AddSingleton<IScratchCache, MemoryScratchCache>();
        }

        services.AddSingleton<ReservedSigningKeyStore>();
        services.AddDataProtection();
        services.AddSingleton<ReservedKemKeyStore>();
        services.AddScoped<BlueNilePds.Pds.ActorStore.Spaces.ActorKemKeys>();
        services.AddSingleton(TimeProvider.System);
        services.AddHttpClient<PublicMetadataClient>()
            .ConfigurePrimaryHttpMessageHandler(PublicMetadataClient.CreateHandler)
            .RemoveAllLoggers();
        services.AddScoped<ClientAttestationVerifier>();
        services.AddScoped<SpaceAuthorizationService>();
        services.AddScoped<SpaceSyncAccess>();
        services.AddScoped<SpaceFederationProof>();
        services.AddScoped<Endpoints.Xrpc.Org.Atgrp.GroupCaller>();
        services.AddScoped<SpaceFederationService>();
        services.AddScoped<SpaceFederationTransport>();
        if (config._env.PDS_SPACES_ENABLED)
            services.AddHostedService<SpaceNotificationWorker>();
        services.AddScoped<SpaceKemEnrollment>();
        services.AddMemoryCache();
        services.AddSingleton<LexiconCache>();
        services.AddScoped<ILexiconDocumentResolver, LexiconDocumentResolver>();
        services.AddScoped<SpacePermissionResolver>();
        services.AddSingleton<BlueNilePds.Core.CommonWeb.Spaces.SpaceCredentialVerifier>();
        services.AddScoped<EntrywayRelayService>();

        services.AddSingleton<BackgroundJobQueue>();
        services.AddSingleton<IBackgroundJobQueue>(sp => sp.GetRequiredService<BackgroundJobQueue>());
        services.AddSingleton<ChannelWriter<Func<IServiceProvider, Task>>>(sp => sp.GetRequiredService<BackgroundJobQueue>().Writer);
        services.AddSingleton<BackgroundEmailDispatcher>();
        services.AddHostedService<BackgroundJobWorker>();

        services.AddSingleton<BackupService>();
        services.AddSingleton<RepoResyncService>();
        services.AddScoped<UserDataExportService>();

        // Pending accounts
        services.AddDbContext<PendingAccountsDb>(x =>
        {
            x.UseSqlite($"Data Source={config.Db.PendingDbLoc}");
#if DEBUG
            x.EnableSensitiveDataLogging();
#endif
        });
        services.AddScoped<PendingEmailTokenStore>();
        services.AddSingleton(sp => new PendingJwtService(
            config.SecretsConfig.JwtSecret, config.Service.Did));
        services.AddScoped<PendingAccountService>(sp =>
            new PendingAccountService(
                sp.GetRequiredService<PendingAccountsDb>(),
                sp.GetRequiredService<AccountManagerDb>(),
                sp.GetRequiredService<AccountRepository>(),
                sp.GetRequiredService<InviteStore>(),
                sp.GetRequiredService<PendingJwtService>(),
                sp.GetRequiredService<PendingEmailTokenStore>(),
                config.Service.Did));
        services.AddScoped<PendingApprovalService>();
    }
}
