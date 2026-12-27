using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.ActorStore.Repo;
using BlueNilePds.Core.Crypto;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using BlueNilePds.Core.Repo;
using System.Text.Json;

namespace BlueNilePds.Pds.ActorStore;

public class ActorRepository : IDisposable, IAsyncDisposable
{
    private readonly ActorStoreDb _db;
    private readonly SqlRepoTransactor _sqlRepoTransactor;

    public ActorRepository(ActorStoreDb db, string did, IKeyPair keyPair, IBlobStore blobStore, ILogger<ActorRepository> logger)
    {
        _db = db;
        _sqlRepoTransactor = new SqlRepoTransactor(db, did, logger);
        Record = new RecordRepository(db, did, keyPair, _sqlRepoTransactor);
        Repo = new RepoRepository(db, did, keyPair, _sqlRepoTransactor, Record, blobStore);
        Spaces = new SpaceWriterRepository(db, did, Repo.Blob);
        SpaceAuthority = new SpaceAuthorityRepository(db, did, Spaces);
        Spaces.GroupAccessChanged = (members, ct) => SpaceAuthority.RemoveUnauthorizedWritersAsync(null, members, ct);
    }
    public SqliteConnection? Connection => _db.Database.GetDbConnection() as SqliteConnection;
    public RepoRepository Repo { get; }
    public RecordRepository Record { get; }
    public SpaceWriterRepository Spaces { get; }
    public SpaceAuthorityRepository SpaceAuthority { get; }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
    }

    public void Dispose()
    {
        _db.Dispose();
    }

    public string[] ListCollections(string did, ActorStoreDb db)
    {
        return db.Records
            .Where(r => r.RepoRev == did)
            .Select(r => r.Collection)
            .Distinct()
            .ToArray();
    }

    public async Task<string[]> ListCollectionsAsync()
    {
        return (await _db.Records
            .Select(r => r.Collection)
            .Distinct()
            .OrderBy(c => c)
            .ToListAsync()).ToArray();
    }

    public async Task<T> TransactDbAsync<T>(Func<ActorStoreDb, Task<T>> fn)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();
        try
        {
            var result = await fn(_db);
            await tx.CommitAsync();
            return result;
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    public async Task<T> TransactRepoAsync<T>(Func<ActorRepository, Task<T>> fn)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();
        try
        {
            var result = await fn(this);
            await tx.CommitAsync();
            return result;
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    public async Task<List<JsonElement>> GetPreferencesAsync(string scope)
    {
        var scopePrefix = $"{scope}:";
        var rows = await _db.AccountPrefs
            .Where(x => x.Name.StartsWith(scopePrefix))
            .OrderBy(x => x.Name)
            .Select(x => x.ValueJson)
            .ToListAsync();

        var preferences = new List<JsonElement>(rows.Count);
        foreach (var row in rows)
        {
            using var document = JsonDocument.Parse(row);
            preferences.Add(document.RootElement.Clone());
        }

        return preferences;
    }

    public async Task PutPreferencesAsync(string scope, IReadOnlyList<JsonElement> preferences)
    {
        var scopePrefix = $"{scope}:";
        await _db.AccountPrefs
            .Where(x => x.Name.StartsWith(scopePrefix))
            .ExecuteDeleteAsync();

        for (var i = 0; i < preferences.Count; i++)
        {
            _db.AccountPrefs.Add(new AccountPref
            {
                Name = $"{scopePrefix}{i:D4}",
                ValueJson = preferences[i].GetRawText()
            });
        }

        await _db.SaveChangesAsync();
    }
}
