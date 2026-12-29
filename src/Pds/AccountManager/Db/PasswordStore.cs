using Microsoft.EntityFrameworkCore;
using Scrypt;

namespace BlueNilePds.Pds.AccountManager.Db;

public class PasswordStore
{
    private readonly AccountManagerDb _db;

    public PasswordStore(AccountManagerDb db)
    {
        _db = db;
    }

    public async Task<bool> VerifyAccountPasswordAsync(string did, string password)
    {
        return await FindMatchAsync(did, password) != null;
    }

    /// <summary>The stored hash the password matches. Whoever acts on it later can tell with it whether the password has changed since.</summary>
    public async Task<string?> FindMatchAsync(string did, string password)
    {
        var hash = await _db.Accounts.Where(x => x.Did == did).Select(x => x.PasswordSCrypt).FirstOrDefaultAsync();
        if (hash == null || !new ScryptEncoder().Compare(password, hash))
        {
            return null;
        }

        return hash;
    }

    public Task<bool> IsCurrentAsync(string did, string hash)
    {
        return _db.Accounts.AnyAsync(x => x.Did == did && x.PasswordSCrypt == hash);
    }
}