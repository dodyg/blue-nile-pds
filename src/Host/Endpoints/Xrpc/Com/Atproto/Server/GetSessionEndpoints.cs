using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Server;

public static class GetSessionEndpoints
{
    public static RouteGroupBuilder MapGetSessionEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("com.atproto.server.getSession", HandleAsync).WithMetadata(new AccessStandardAttribute());
        return group;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        AccountRepository accountRepository)
    {
        var auth = context.GetAuthOutput();
        var did = auth.AccessCredentials.Did;

        var account = await accountRepository.GetAccountAsync(did, new AvailabilityFlags(true, true));
        if (account == null)
            throw new XRPCError(new InvalidRequestErrorDetail("Account not found"));

        var (active, status) = AccountStore.FormatAccountStatus(account);

        var email = account.Email;
        bool? emailConfirmed = account.EmailConfirmedAt != null;
        if (auth.AccessCredentials.Permissions?.AllowsAccount("email", false) == false)
        {
            email = null;
            emailConfirmed = null;
        }

        return Results.Ok(new
        {
            did,
            handle = account.Handle,
            email,
            emailConfirmed,
            active,
            status = status.ToString().ToLowerInvariant()
        });
    }
}
