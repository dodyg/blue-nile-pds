namespace BlueNilePds.Pds.Config;

public record IdentityConfig
{
    public required string PlcUrl { get; init; }
    public int ResolverTimeout { get; init; }
    public int CacheStaleTTL { get; init; }
    public int CacheMaxTTL { get; init; }
    public string? RecoveryDidKey { get; init; }
    public string? EntrywayPlcRotationKey { get; init; }
    public required List<string> ServiceHandleDomains { get; init; }
    public bool EnableDidDocWithSession { get; init; }

    // The rotation keys of an account hosted here, highest priority first.
    public string[] RotationKeys(string ownKey) =>
        new[] { EntrywayPlcRotationKey, RecoveryDidKey, ownKey }.OfType<string>().Where(key => key.Length > 0).Distinct().ToArray();
}