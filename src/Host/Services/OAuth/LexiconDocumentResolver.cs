using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Identity;
using BlueNilePds.Core.Repo.Sync;
using DnsClient;
using Microsoft.Extensions.Caching.Memory;
using DidDocument = BlueNilePds.Core.CommonWeb.DidDocument;
using DidDoc = BlueNilePds.Core.CommonWeb.DidDoc;

namespace BlueNilePds.Host.Services.OAuth;

public interface ILexiconDocumentResolver
{
    Task<JsonElement> ResolveAsync(string nsid, CancellationToken cancellationToken);
}

/// <summary>Apart from the other caches and limited in size, because any app can name a Lexicon to look up.</summary>
public sealed class LexiconCache : IDisposable
{
    public const long MaxCharacters = 16 * 1024 * 1024;
    private readonly Microsoft.Extensions.Caching.Memory.MemoryCache _items = new(new MemoryCacheOptions { SizeLimit = MaxCharacters });

    public bool TryGet(string nsid, out JsonElement value) => _items.TryGetValue(nsid, out value);

    public void Set(string nsid, JsonElement value) =>
        _items.Set(nsid, value, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15), Size = nsid.Length + value.GetRawText().Length });

    public void Dispose() => _items.Dispose();
}

public sealed class LexiconDocumentResolver(PublicMetadataClient http, IdResolver identities, LexiconCache cache)
    : ILexiconDocumentResolver
{
    public const string Collection = "com.atproto.lexicon.schema";
    private static readonly LookupClient Dns = new(new LookupClientOptions
    {
        Timeout = TimeSpan.FromSeconds(3),
        Retries = 0
    });

    public async Task<JsonElement> ResolveAsync(string nsid, CancellationToken cancellationToken)
    {
        if (SpacePermission.Parse("space:" + nsid)?.SpaceType != nsid || nsid == "*")
            throw new JsonException("Invalid Lexicon NSID.");

        if (cache.TryGet(nsid, out var cached))
            return cached;

        var labels = nsid.Split('.');
        var domain = string.Join('.', labels[..^1].Reverse());
        var response = await Dns.QueryAsync("_lexicon." + domain + ".", QueryType.TXT, cancellationToken: cancellationToken);
        var dids = response.Answers.TxtRecords().Select(row => string.Concat(row.Text))
            .Where(value => value.StartsWith("did=", StringComparison.Ordinal))
            .Select(value => value[4..]).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (dids.Length != 1)
            throw new JsonException("Expected one Lexicon authority DID.");

        var did = dids[0];
        var document = await ResolveDidAsync(did, cancellationToken);
        var signingKey = document is null ? null : DidDoc.GetSigningDidKey(document);
        var endpoint = document is null ? null : DidDoc.GetPdsEndpoint(document);
        if (signingKey is null || !Uri.TryCreate(endpoint, UriKind.Absolute, out var pds) ||
            !PublicMetadataClient.IsPublicHttps(pds) || pds.Query.Length != 0)
            throw new JsonException("Lexicon authority has no usable PDS or signing key.");

        var proofUrl = new Uri(pds.AbsoluteUri.TrimEnd('/') + "/xrpc/com.atproto.sync.getRecord?did=" +
            Uri.EscapeDataString(did) + "&collection=" + Collection + "&rkey=" + Uri.EscapeDataString(nsid));
        var car = await http.GetAsync(proofUrl, 1024 * 1024, cancellationToken);
        var record = await Consumer.ReadVerifiedRecordAsync(car, did, signingKey, Collection + "/" + nsid);
        var value = DagCborJson.ToJsonElement(record);
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("$type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != Collection ||
            !value.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != nsid)
            throw new JsonException("The Lexicon proof does not match its requested record.");

        cache.Set(nsid, value);
        return value;
    }

    private async Task<DidDocument?> ResolveDidAsync(string did, CancellationToken cancellationToken)
    {
        if (did.StartsWith("did:plc:", StringComparison.Ordinal) && did.Length == 32 &&
            did[8..].All(c => c is >= 'a' and <= 'z' or >= '2' and <= '7'))
            return await identities.DidResolver.ResolveAsync(did).WaitAsync(cancellationToken);

        return await http.ResolveWebDidAsync(did, cancellationToken);
    }
}
