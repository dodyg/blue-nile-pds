// ReSharper disable InconsistentNaming
// ReSharper disable PropertyCanBeMadeInitOnly.Global

using System.ComponentModel.DataAnnotations;

namespace BlueNilePds.Host.Configuration;

public class ServerEnvironment
{

    // Identity
    private const int SECOND = 1000;
    private const int MINUTE = 60 * SECOND;
    private const int HOUR = 60 * MINUTE;

    private const int DAY = 24 * HOUR;

    // Service Configuration
    public string PDS_SERVICE_NAME { get; set; } = "Blue Nile PDS";
    public int PDS_PORT { get; set; } = 2583;
    public string PDS_HOSTNAME { get; set; } = "localhost";
    public string? PDS_SERVICE_DID { get; set; }
    public string? PDS_VERSION { get; set; }
    public long PDS_BLOB_UPLOAD_LIMIT_IN_BYTES { get; set; } = 5 * 1024 * 1024; // 5MB
    public bool PDS_DEV_MODE { get; set; } = false;

    // Data Directories
    public string? PDS_DATA_DIRECTORY { get; set; }
    public string PDS_ACCOUNT_DB_LOCATION { get; set; } = "account.sqlite";
    public string PDS_SEQUENCER_DB_LOCATION { get; set; } = "sequencer.sqlite";
    public string PDS_DID_CACHE_DB_LOCATION { get; set; } = "did_cache.sqlite";

    // Actor Store
    public string PDS_ACTOR_STORE_DIRECTORY { get; set; } = "actors";
    public long PDS_ACTOR_SCORE_CACHE_SIZE { get; set; } = 100;

    // Blobstore
    public required string PDS_BLOBSTORE_DISK_LOCATION { get; set; }

    public required string PDS_BLOBSTORE_DISK_TMP_LOCATION { get; set; }


    // s3 blobstore
    public string? PDS_BLOBSTORE_S3_BUCKET { get; set; }
    public string? PDS_BLOBSTORE_S3_REGION { get; set; }
    public string? PDS_BLOBSTORE_S3_ENDPOINT { get; set; }
    public bool PDS_BLOBSTORE_S3_FORCE_PATH_STYLE { get; set; } = false;
    public string? PDS_BLOBSTORE_S3_ACCESS_KEY_ID { get; set; }
    public string? PDS_BLOBSTORE_S3_SECRET_ACCESS_KEY { get; set; }
    public int PDS_BLOBSTORE_S3_UPLOAD_TIMEOUT_MS { get; set; } = 20000;


    public string PDS_DID_PLC_URL { get; set; } = "https://plc.directory";
    public int PDS_DID_CACHE_STALE_TTL { get; set; } = HOUR;
    public int PDS_DID_CACHE_MAX_TTL { get; set; } = DAY;
    public int PDS_ID_RESOLVER_TIMEOUT { get; set; } = 3 * SECOND;
    public string? PDS_RECOVERY_DID_KEY { get; set; }
    public List<string> PDS_SERVICE_HANDLE_DOMAINS { get; set; } = [];
    public bool PDS_ENABLE_DID_DOC_WITH_SESSION { get; set; } = false;

    // DPoP
    public string? PDS_DPOP_SECRET { get; set; }

    // Pending
    public string PDS_PENDING_DB_LOCATION { get; set; } = "pending.sqlite";

    // Invites
    public bool PDS_INVITE_REQUIRED { get; set; } = true;
    public int? PDS_INVITE_INTERVAL { get; set; }
    public int InviteEpoch { get; set; } = 0;

    // Account approval
    public bool PDS_ACCOUNT_APPROVAL_REQUIRED { get; set; } = false;
    public string? PDS_ADMIN_EMAIL { get; set; }

    // Subscription
    public int PDS_MAX_SUBSCRIPTION_BUFFER { get; set; } = 500;
    public int PDS_REPO_BACKFILL_LIMIT_MS { get; set; } = DAY;

    // Bsky App View
    public string? PDS_BSKY_APP_VIEW_URL { get; set; }
    public string? PDS_BSKY_APP_VIEW_DID { get; set; }
    public string? PDS_BSKY_APP_VIEW_CDN_URL_PATTERN { get; set; }

    // Crawlers
    public List<string> PDS_CRAWLERS { get; set; } = [];

    // Secrets
    [Required]
    // openssl rand --hex 16
    public required string PDS_JWT_SECRET { get; set; }

    // Keys
    [Required]
    // openssl ecparam --name secp256k1 --genkey --noout --outform DER | tail --bytes=+8 | head --bytes=32 | xxd --plain --cols 32
    public required string PDS_PLC_ROTATION_KEY_K256_PRIVATE_KEY_HEX { get; set; }

    // Fetch
    public bool? PDS_DISABLE_SSRF_PROTECTION { get; set; }
    public long? PDS_FETCH_MAX_RESPONSE_SIZE { get; set; }

    // Proxy
    public bool? PDS_PROXY_ALLOW_HTTP2 { get; set; }
    public bool? PDS_PROXY_REQUIRE_HEADER { get; set; }
    public int? PDS_PROXY_HEADERS_TIMEOUT { get; set; }
    public int? PDS_PROXY_BODY_TIMEOUT { get; set; }
    public long? PDS_PROXY_MAX_RESPONSE_SIZE { get; set; }
    public int? PDS_PROXY_MAX_RETRIES { get; set; }
    public bool? PDS_PROXY_PREFER_COMPRESSED { get; set; }

    // Server metadata
    public string? PDS_PRIVACY_POLICY_URL { get; set; }
    public string? PDS_TERMS_OF_SERVICE_URL { get; set; }
    public string? PDS_HOME_URL { get; set; }
    public string? PDS_SUPPORT_URL { get; set; }
    public string? PDS_LOGO_URL { get; set; }
    public string? PDS_CONTACT_EMAIL { get; set; }
    public bool PDS_PHONE_VERIFICATION_REQUIRED { get; set; } = false;

    // SMTP Mailer
    public string? PDS_SMTP_HOST { get; set; }
    public int PDS_SMTP_PORT { get; set; } = 587;
    public string? PDS_SMTP_USERNAME { get; set; }
    public string? PDS_SMTP_PASSWORD { get; set; }
    public string? PDS_SMTP_FROM_ADDRESS { get; set; }


    // Rate Limiting
    public bool PDS_RATE_LIMITS_ENABLED { get; set; } = true;
    public string? PDS_RATE_LIMIT_BYPASS_KEY { get; set; }
    public List<string> PDS_RATE_LIMIT_BYPASS_IPS { get; set; } = [];

    // Anti-Abuse
    public string? PDS_HCAPTCHA_SECRET { get; set; }
    public string? PDS_HCAPTCHA_SITE_KEY { get; set; }
    public string? PDS_TURNSTILE_SECRET { get; set; }
    public string? PDS_TURNSTILE_SITE_KEY { get; set; }

    // OAuth
    public string? PDS_OAUTH_ENTRYWAY_URL { get; set; }
    public string? PDS_OAUTH_ENTRYWAY_DID { get; set; }
    public string? PDS_OAUTH_ENTRYWAY_JWT_VERIFY_KEY_K256_PUBLIC_KEY_HEX { get; set; }
    public List<string> PDS_OAUTH_TRUSTED_CLIENTS { get; set; } = [];

    // Moderation
    public string? PDS_REPORT_SERVICE_URL { get; set; }
    public string? PDS_REPORT_SERVICE_DID { get; set; }

    // Admin
    public string? PDS_ADMIN_PASSWORD { get; set; }
    public string? PDS_ENTRYWAY_ADMIN_TOKEN { get; set; }
    public string? PDS_ENTRYWAY_PLC_ROTATION_KEY { get; set; }

    // OAuth
    public List<string> PDS_OAUTH_ALLOWED_REDIRECT_URIS { get; set; } = [];

    // Redis
    public string? PDS_REDIS_URL { get; set; }
    public string? PDS_REDIS_SCRATCH_PASSWORD { get; set; }

    // SQLite
    public bool PDS_SQLITE_DISABLE_WAL_AUTO_CHECKPOINT { get; set; } = false;

    // Handle Resolution
    public List<string> PDS_HANDLE_BACKUP_NAMESERVERS { get; set; } = [];

    // Moderation / Ozone
    public string? PDS_MOD_SERVICE_URL { get; set; }
    public string? PDS_MOD_SERVICE_DID { get; set; }

    // Chat
    public string? PDS_CHAT_SERVICE_URL { get; set; }
    public string? PDS_CHAT_SERVICE_DID { get; set; }

    // Moderation Email
    public string? PDS_MODERATION_EMAIL_SMTP_URL { get; set; }
    public string? PDS_MODERATION_EMAIL_ADDRESS { get; set; }

    // hCaptcha
    public string? PDS_HCAPTCHA_TOKEN_SALT { get; set; }

    // Lexicon
    public string? PDS_LEXICON_AUTHORITY_DID { get; set; }

    // Logging
    public string? LOG_LEVEL { get; set; }
    public string? LOG_DESTINATION { get; set; }

    // OAuth Branding
    public string? PDS_PRIMARY_COLOR { get; set; }
    public string? PDS_ERROR_COLOR { get; set; }
    public string? PDS_CONTRAST_SATURATION { get; set; }

    // Spaces
    public bool PDS_SPACES_ENABLED { get; set; }
    public bool PDS_ACCEPTING_SPACE_IMPORTS { get; set; }
    public bool PDS_GROUPS_ENABLED { get; set; }

    // Repo Import
    public bool PDS_ACCEPTING_REPO_IMPORTS { get; set; } = true;
    public long PDS_MAX_REPO_IMPORT_SIZE { get; set; } = 100 * 1024 * 1024; // 100MB

    // Backup
    public string? PDS_BACKUP_DIRECTORY { get; set; }
    public int PDS_BACKUP_MAX_KEEP { get; set; } = 5;

    // Record Validation
    public int PDS_RECORD_CREATED_AT_FUTURE_TOLERANCE_MS { get; set; } = 60_000; // 1 minute

}
