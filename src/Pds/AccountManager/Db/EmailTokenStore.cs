using BlueNilePds.Core.Crypto;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Pds.AccountManager.Db;

public class EmailTokenStore
{
    private readonly AccountManagerDb _db;
    private readonly ILogger<EmailTokenStore> _logger;
    public EmailTokenStore(AccountManagerDb db, ILogger<EmailTokenStore> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<string> CreateEmailTokenAsync(string did, EmailToken.EmailTokenPurpose purpose)
    {
        var encoded = Utils.RandomBase32String(8);
        var token = $"{encoded[..5]}-{encoded[5..10]}";
        var now = DateTime.UtcNow;


        // check for conflict on {purpose, did}, we only want one token per purpose per did at a time
        var existingToken = await _db.EmailTokens
            .Where(x => x.Did == did && x.Purpose == purpose)
            .FirstOrDefaultAsync();

        if (existingToken != null)
        {
            // update
            existingToken.Token = token;
            existingToken.RequestedAt = now;
            _db.EmailTokens.Update(existingToken);
        }
        else
        {
            var emailToken = new EmailToken
            {
                Did = did,
                Token = token,
                Purpose = purpose,
                RequestedAt = now
            };
            _db.EmailTokens.Add(emailToken);
        }
        await _db.SaveChangesAsync();
        return token;
    }
    // Codes are stored lowercase and shown in capitals, so what people type is compared without case or stray spaces.
    public static string Normalize(string token) => token.Trim().ToLowerInvariant();

    public async Task AssertValidTokenAsync(string did, string token, EmailToken.EmailTokenPurpose purpose)
    {
        token = Normalize(token);
        var emailToken = await _db.EmailTokens
            .Where(x => x.Did == did && x.Token == token && x.Purpose == purpose)
            .FirstOrDefaultAsync();

        if (emailToken == null)
        {
            throw new XRPCError(new InvalidRequestErrorDetail("InvalidToken", "Token is invalid."));
        }

        var expired = emailToken.RequestedAt + TimeSpan.FromMinutes(15);
        if (DateTime.UtcNow > expired)
        {
            throw new XRPCError(new InvalidRequestErrorDetail("ExpiredToken", "Token has expired."));
        }
    }

    /// <summary>Checks a token and uses it up. Of two requests with the same one, only the first succeeds.</summary>
    public async Task ConsumeTokenAsync(string did, string token, EmailToken.EmailTokenPurpose purpose)
    {
        await AssertValidTokenAsync(did, token, purpose);
        token = Normalize(token);
        if (await _db.EmailTokens.Where(x => x.Did == did && x.Token == token && x.Purpose == purpose).ExecuteDeleteAsync() == 0)
        {
            throw new XRPCError(new InvalidRequestErrorDetail("InvalidToken", "Token is invalid."));
        }
    }

    public async Task<string> GetDidByTokenAsync(string token, EmailToken.EmailTokenPurpose purpose)
    {
        token = Normalize(token);
        var emailToken = await _db.EmailTokens
            .Where(x => x.Token == token && x.Purpose == purpose)
            .Select(x => new { x.Did, x.RequestedAt })
            .FirstOrDefaultAsync();

        if (emailToken == null)
            throw new XRPCError(new InvalidRequestErrorDetail("InvalidToken", "Token is invalid."));

        var expired = emailToken.RequestedAt + TimeSpan.FromMinutes(15);
        if (DateTime.UtcNow > expired)
            throw new XRPCError(new InvalidRequestErrorDetail("ExpiredToken", "Token has expired."));

        return emailToken.Did;
    }

    public Task DeleteTokenAsync(string did, EmailToken.EmailTokenPurpose purpose)
    {
        return _db.EmailTokens
            .Where(x => x.Did == did && x.Purpose == purpose)
            .ExecuteDeleteAsync();
    }
}
