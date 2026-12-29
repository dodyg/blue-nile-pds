using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.Sequencer;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Server;

public static class ActivateAccountEndpoints
{
    public static RouteGroupBuilder MapActivateAccountEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.server.activateAccount", HandleAsync).WithMetadata(new AccessFullAttribute());
        return group;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        AccountRepository accountRepository,
        ActorRepositoryProvider actors,
        SequencerRepository sequencer)
    {
        var auth = context.GetAuthOutput();
        var requester = auth.AccessCredentials.Did;

        var account = await accountRepository.GetAccountAsync(requester, new AvailabilityFlags(false, true));
        if (account == null)
            throw new XRPCError(new InvalidRequestErrorDetail("User not found"));

        await ActivateAsync(requester, account.Handle, accountRepository, actors, sequencer, context.RequestAborted);
        return Results.Ok();
    }

    internal static async Task ActivateAsync(string requester, string? handle, AccountRepository accountRepository, ActorRepositoryProvider actors,
        SequencerRepository sequencer, CancellationToken cancellationToken)
    {
        // Held until the events are out, so that no write's commit comes before the older root.
        using var repoLock = await actors.LockRepoAsync(requester, cancellationToken);
        await using var actor = actors.Open(requester);
        var (root, rev) = await actor.Repo.Storage.GetRootDetailedAsync();
        var commit = await actor.Repo.Storage.GetBytesAsync(root) ?? throw new InvalidOperationException($"The root commit of {requester} is missing.");

        await accountRepository.ActivateAccountAsync(requester);

        var status = await accountRepository.GetAccountStatusAsync(requester);
        await sequencer.SequenceAccountEventAsync(requester, status);
        await sequencer.SequenceIdentityEventAsync(requester, handle ?? Constants.INVALID_HANDLE);
        if (status == AccountStore.AccountStatus.Active)
            await sequencer.SequenceSyncEventAsync(requester, root, commit, rev);
    }
}
