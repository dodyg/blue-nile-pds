using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Xrpc;
using Microsoft.Extensions.Caching.Memory;

namespace BlueNilePds.Host.Services.OAuth;

/// <summary>What someone may approve for a group. Member is null when the group's own account signed in.</summary>
public sealed record GroupOffer(OAuthRequest Request, string? Member, string[] Withheld);

/// <summary>Lets the members of a group hosted here approve apps for it, each within their own roles.</summary>
public sealed class GroupSignIn(ActorRepositoryProvider actors, SpacePermissionResolver permissions, ServerEnvironment environment, AccountRepository accounts,
    SpaceAuthorizationService identities, ServiceConfig service, IMemoryCache cache)
{
    private static readonly TimeSpan MovedLifetime = TimeSpan.FromMinutes(5);

    /// <summary>The account someone has here. One that was deactivated because it moved to another server isn't theirs any more.</summary>
    public async Task<ActorAccount?> FindLocalAsync(string handleOrDid, CancellationToken ct) => (await LookUpAsync(handleOrDid, ct)).Account;

    private async Task<(ActorAccount? Account, bool Known)> LookUpAsync(string handleOrDid, CancellationToken ct)
    {
        var account = await accounts.GetAccountAsync(handleOrDid, new AvailabilityFlags(true, true));
        if (account?.DeactivatedAt is null || account.SoftDeleted || account.SuspendedAt is not null)
            return (account, true);

        // Asked on every request of a session. An account that comes back is activated here, and then this isn't looked at.
        var key = "moved-away:" + account.Did;
        if (cache.TryGetValue(key, out _))
            return (null, true);

        try
        {
            var document = await identities.ResolveDidAsync(account.Did, false, ct);
            if (document is not null && DidDoc.GetPdsEndpoint(document) is { } home && home.TrimEnd('/') != service.PublicUrl.TrimEnd('/'))
            {
                cache.Set(key, true, MovedLifetime);
                return (null, true);
            }
        }
        catch (Exception e) when (SpaceAuthorizationService.IsResolutionFailure(e, ct))
        {
            return (account, false);
        }
        return (account, true);
    }

    /// <summary>Whether someone may act for a group. An account of another server is that server's concern. Fails for now when it can't be told which it is.</summary>
    public async Task<bool> MayActAsync(string person, CancellationToken ct)
    {
        var (account, known) = await LookUpAsync(person, ct);
        if (!known)
            throw new XRPCError(ResponseType.NotEnoughResources, new ErrorDetail("TemporarilyUnavailable", "Your account can't be checked at the moment. Try again later."));
        return account is null || AccountStore.FormatAccountStatus(account).Active;
    }

    public async Task<bool> IsGroupAsync(string did, CancellationToken ct)
    {
        if (!environment.PDS_GROUPS_ENABLED || !actors.Exists(did))
            return false;
        await using var actor = actors.Open(did);
        return await actor.Spaces.IsGroupAsync(ct);
    }

    /// <summary>Null when the person isn't a member, or their account isn't active.</summary>
    public async Task<GroupOffer?> OfferAsync(string group, string person, OAuthRequest request, CancellationToken ct)
    {
        if (person == group)
            return new GroupOffer(request, null, []);

        await using var actor = actors.Open(group);
        if (!await MayActAsync(person, ct) || await actor.Spaces.GetGroupMemberAsync(person, ct) is not { } member)
            return null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SpacePermissionResolver.TimeLimit);
        var declarations = new Dictionary<string, SpaceTypeDeclaration>(StringComparer.Ordinal);
        foreach (var type in request.Space.Select(SpacePermission.Parse).OfType<SpacePermission>().Where(item => item.Collections is null && item.SpaceType != "*")
            .Select(item => item.SpaceType).Distinct(StringComparer.Ordinal))
        {
            try
            {
                declarations[type] = await permissions.ResolveTypeAsync(type, limit.Token);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // What such a space holds isn't known, so writing to it isn't offered.
            }
        }

        var withheld = request.Others.Concat(request.Space).Where(scope => member.Narrow([scope], declarations).Length == 0).ToArray();
        var kept = member.Narrow(request.Others.Concat(request.Space), declarations);
        var offered = request with
        {
            Scope = string.Join(' ', kept), Space = kept.Where(SpacePermission.IsSpaceScope).ToArray(), Others = kept.Where(scope => !SpacePermission.IsSpaceScope(scope)).ToArray(), Sets = []
        };
        return new GroupOffer(offered, person, withheld);
    }
}
