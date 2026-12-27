using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;

namespace BlueNilePds.Host.Services.OAuth;

/// <summary>What someone may approve for a group. Member is null when the group's own account signed in.</summary>
public sealed record GroupOffer(OAuthRequest Request, string? Member, string[] Withheld);

/// <summary>Lets the members of a group hosted here approve apps for it, each within their own roles.</summary>
public sealed class GroupSignIn(ActorRepositoryProvider actors, SpacePermissionResolver permissions, ServerEnvironment environment)
{
    public async Task<bool> IsGroupAsync(string did, CancellationToken ct)
    {
        if (!environment.PDS_GROUPS_ENABLED || !actors.Exists(did))
            return false;
        await using var actor = actors.Open(did);
        return await actor.Spaces.IsGroupAsync(ct);
    }

    /// <summary>Null when the person isn't a member.</summary>
    public async Task<GroupOffer?> OfferAsync(string group, string person, OAuthRequest request, CancellationToken ct)
    {
        if (person == group)
            return new GroupOffer(request, null, []);

        await using var actor = actors.Open(group);
        if (await actor.Spaces.GetGroupMemberAsync(person, ct) is not { } member)
            return null;

        var declarations = new Dictionary<string, SpaceTypeDeclaration>(StringComparer.Ordinal);
        foreach (var type in request.Space.Select(SpacePermission.Parse).OfType<SpacePermission>().Where(item => item.Collections is null && item.SpaceType != "*")
            .Select(item => item.SpaceType).Distinct(StringComparer.Ordinal))
        {
            try
            {
                declarations[type] = await permissions.ResolveTypeAsync(type, ct);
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
