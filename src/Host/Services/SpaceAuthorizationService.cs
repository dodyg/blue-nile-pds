using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Core.Identity;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Xrpc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Services;

public sealed class SpaceAuthorizationService(ActorRepositoryProvider actors, AccountRepository accounts,
    AccountManagerDb accountDb, SpaceCredentialVerifier credentials, ClientAttestationVerifier attestations,
    IdResolver identities, PublicMetadataClient http, ServiceJwtBuilder serviceJwt, SpaceFederationTransport transport, TimeProvider clock)
{
    private const int CredentialLifetime = 600;
    private const string CheckAccessMethod = "com.atproto.managedspace.checkAccess";

    public string IssueDelegation(SpaceReference space, string memberDid) =>
        Issue("atproto-space-delegation+jwt", space, memberDid, 60, "aud", space.Authority + "#atproto_pds");

    public async Task<SpaceSyncAuthorization> AuthorizeSyncAsync(SpaceReference space, string? holder,
        string? delegationToken, string? clientAttestation, SpaceNotifyTarget? notify, CancellationToken ct)
    {
        if (holder is null)
            throw Error("InvalidRequest", "Expected a P-256 credential key.");
        try
        {
            P256Keys.ReadPublicKey(holder);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or FormatException)
        {
            throw Error("InvalidRequest", "Expected a P-256 credential key.");
        }

        var account = await accounts.GetAccountAsync(space.Authority, new(true, true));
        if (account is null || !actors.Exists(space.Authority))
            throw Error("SpaceNotFound", "The space was not found.");
        if (account.SoftDeleted || account.SuspendedAt is not null)
            throw Error("RepoTakendown", "The space authority is unavailable.");
        if (account.DeactivatedAt is not null)
            throw Error("RepoDeactivated", "The space authority is deactivated.");

        await using var actor = actors.Open(space.Authority);
        if (await actor.SpaceAuthority.IsDeletedAsync(space, ct))
            throw Error("SpaceDeleted", "The space has been deleted.");

        var member = delegationToken is null ? null :
            await credentials.VerifyDelegationAsync(delegationToken, space, ResolveSigningKeyAsync, ConsumeDelegationAsync, ct)
            ?? throw Error("InvalidDelegationToken", "The delegation token is invalid or has been used.");
        var client = clientAttestation is null ? null :
            await attestations.VerifyAsync(clientAttestation, space, ct)
            ?? throw Error("InvalidClientAttestation", "The client attestation is invalid or has been used.");

        var registration = notify is null ? null :
            await actor.SpaceAuthority.GetRegistrationAsync(space.ToString(), notify.Endpoint, notify.Token, ct);
        var state = await actor.SpaceAuthority.GetAsync(space, member, ct, exposeDeleted: true);
        var access = await EvaluateAsync(space, state, member, client, ct);
        var appAllowed = state.Policy.AllowedApps is not { } apps || client is not null && apps.Contains(client, StringComparer.Ordinal);
        if (!access.Read || !appAllowed)
        {
            if (registration is not null)
                await actor.SpaceAuthority.WithdrawAsync(space, registration.Endpoint, registration.Token, registration.Version, ct);
            throw !access.Read ? Error("SpaceNotFound", "The space was not found.") :
                Error("AppNotAuthorized", "The app is not allowed to read this space.");
        }

        if (notify is not null && registration is null && !await transport.ConfirmAsync(notify, space, ct))
            throw Error("RegistrationNotConfirmed", "The notification endpoint did not confirm registration.");

        var issued = clock.GetUtcNow().ToUnixTimeSeconds();
        var revision = notify is null ? state.Rev : await actor.SpaceAuthority.RegisterAsync(space, notify.Endpoint,
            notify.Token, member, state, issued + CredentialLifetime, registration is null, ct);
        var credential = Issue("atproto-space-credential+jwt", space, space.Authority, CredentialLifetime, "cnf",
            new { kid = holder }, issued);
        return new(credential, revision);
    }

    public async Task<SpaceAccess> EvaluateAsync(SpaceReference space, SpaceAuthorityView state, string? member,
        string? client, CancellationToken ct)
    {
        if (space.Authority == member)
            return new(true, true);

        var access = await EvaluatePolicyAsync(space, state, member, client, ct);
        if (state.TakenDown)
            return access with { Write = false };
        return access;
    }

    private async Task<SpaceAccess> EvaluatePolicyAsync(SpaceReference space, SpaceAuthorityView state, string? member, string? client, CancellationToken ct)
    {
        var policy = state.Policy;
        return policy.Type switch
        {
            Member => new(policy.PublicRead || state.MemberRead == true,
                member is not null && (state.MemberWrite ?? policy.PublicWrite)),
            Group => new(policy.PublicRead || state.MemberRead == true, state.MemberWrite == true),
            Managed => await CheckManagedAccessAsync(space, policy.ManagingApp!, member, client, ct),
            _ => new(false, false)
        };
    }

    private async Task<SpaceAccess> CheckManagedAccessAsync(SpaceReference space, string managingApp, string? member,
        string? client, CancellationToken ct)
    {
        TryParseService(managingApp, out var did, out var service);
        try
        {
            var document = await ResolveDidAsync(did, false, ct);
            var endpoint = document is null ? null : DidDoc.GetServiceEndpoint(document, service, null);
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !PublicMetadataClient.IsPublicHttps(uri) ||
                uri.Query.Length != 0)
                throw new HttpRequestException("Invalid managing app endpoint.");

            var target = QueryHelpers.AddQueryString(uri.AbsoluteUri.TrimEnd('/') + "/xrpc/" + CheckAccessMethod,
                new Dictionary<string, string?> { ["space"] = space.ToString(), ["repo"] = member, ["clientId"] = client });
            var jwt = serviceJwt.CreateServiceJwt(space.Authority, managingApp, CheckAccessMethod);
            using var result = JsonDocument.Parse(await http.GetAsync(new Uri(target), 8192, ct, jwt));
            var value = result.RootElement;
            if (value.ValueKind == JsonValueKind.Object &&
                value.EnumerateObject().Count(property => property.Name is "read" or "write") == 2 &&
                value.TryGetProperty("read", out var read) && read.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                value.TryGetProperty("write", out var write) && write.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return new(read.GetBoolean(), write.GetBoolean());
        }
        catch (Exception e) when (IsResolutionFailure(e, ct))
        {
            // The managing app is the policy decision point. Fail closed.
        }

        throw new XRPCError(ResponseType.UpstreamFailure, "UpstreamFailure", "Could not check access with the managing app.");
    }

    internal async Task<string?> ResolveSigningKeyAsync(string did, bool fresh, CancellationToken ct)
    {
        try
        {
            var doc = await ResolveDidAsync(did, fresh, ct);
            return doc is null ? null : DidDoc.GetSigningDidKey(doc);
        }
        catch (Exception e) when (IsResolutionFailure(e, ct))
        {
            return null;
        }
    }

    internal Task<DidDocument?> ResolveDidAsync(string did, bool fresh, CancellationToken ct)
    {
        if (did.StartsWith("did:web:", StringComparison.Ordinal))
            return http.ResolveWebDidAsync(did, ct);

        return did.Length == 32 && did.StartsWith("did:plc:", StringComparison.Ordinal) &&
            did.AsSpan(8).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz234567") < 0
            ? identities.DidResolver.ResolveAsync(did, fresh).WaitAsync(ct)
            : Task.FromResult<DidDocument?>(null);
    }

    internal static bool IsResolutionFailure(Exception e, CancellationToken ct) =>
        e is HttpRequestException or IOException or JsonException or FormatException or ArgumentException or PoorlyFormattedDidDocumentError ||
        e is OperationCanceledException && !ct.IsCancellationRequested;

    private Task<bool> ConsumeDelegationAsync(string issuer, string id, long expires, CancellationToken ct) =>
        SpaceAssertionReplay.TryConsumeAsync(accountDb, "delegation:" + issuer, id, expires, clock, ct);

    private string Issue(string type, SpaceReference space, string issuer, int lifetime, string claim, object value, long? issued = null)
    {
        var key = actors.KeyPair(issuer);
        var now = issued ?? clock.GetUtcNow().ToUnixTimeSeconds();
        var header = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { typ = type, alg = key.JwtAlg, kid = "#atproto" }));
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = issuer, ["sub"] = space.ToString(), ["iat"] = now, ["exp"] = now + lifetime,
            ["jti"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), [claim] = value
        }));
        var input = header + "." + payload;
        return input + "." + Base64Url.EncodeToString(key.Sign(Encoding.ASCII.GetBytes(input)));
    }
}

public sealed record SpaceAccess(bool Read, bool Write);
public sealed record SpaceSyncAuthorization(string Credential,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SpaceRev);
