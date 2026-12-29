using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services;
using ComAtproto.Server;
using BlueNilePds.Pds.Sequencer;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Server;

public static class DeleteAccountEndpoints
{
    public static RouteGroupBuilder MapDeleteAccountEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.server.requestAccountDelete", RequestDeleteAsync).WithMetadata(new AccessFullAttribute(true));
        group.MapPost("com.atproto.server.deleteAccount", DeleteAsync);
        return group;
    }

    private static async Task RequestDeleteAsync(
        HttpContext context,
        AccountRepository accountRepository,
        BackgroundEmailDispatcher mailer,
        CancellationToken cancellationToken)
    {
        var auth = context.GetAuthOutput();
        var did = auth.AccessCredentials.Did;
        var account = await accountRepository.GetAccountAsync(did, new AvailabilityFlags(true, true));
        if (account == null)
            throw new XRPCError(new InvalidRequestErrorDetail("Account not found."));

        if (account.Email == null)
            throw new XRPCError(new InvalidRequestErrorDetail("Account has no email."));

        var emailToken = await accountRepository.CreateEmailTokenAsync(did, EmailToken.EmailTokenPurpose.delete_account);
        await mailer.SendAccountDeleteAsync(emailToken, account.Email, account.Handle);
    }

    private static async Task<IResult> DeleteAsync(
        HttpContext context,
        DeleteAccountInput input,
        PasswordAttempts attempts,
        AccountRepository accountRepository,
        SequencerRepository sequencer,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var did = input.Did.Value;
        if (string.IsNullOrWhiteSpace(did))
            throw new XRPCError(new InvalidRequestErrorDetail("InvalidDid", "Invalid DID."));

        var account = await accountRepository.GetAccountAsync(did, new AvailabilityFlags(true, true));
        if (account == null)
            throw new XRPCError(new InvalidRequestErrorDetail("AccountNotFound", "Account not found."));

        attempts.Begin(context, account.Did);
        var validPass = await accountRepository.VerifyAccountPasswordAsync(did, input.Password!);
        if (!validPass)
            throw new XRPCError(new AuthRequiredErrorDetail("Invalid did or password"));
        attempts.Accept(context, account.Did);

        await accountRepository.AssertValidEmailTokenAsync(did, input.Token!, EmailToken.EmailTokenPurpose.delete_account);
        await accountRepository.DeleteAccountAsync(did);
        var logger = loggerFactory.CreateLogger("DeleteAccountEndpoints");
        logger.LogWarning("Account deleted: {Did}", did);
        var accountSeq = await sequencer.SequenceAccountEventAsync(did, AccountStore.AccountStatus.Deleted);
        var tombstoneSeq = await sequencer.SequenceTombstoneEventAsync(did);
        await sequencer.DeleteAllForUserAsync(did, [accountSeq, tombstoneSeq]);

        return Results.Ok();
    }
}
