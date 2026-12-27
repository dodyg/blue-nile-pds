using System.Collections.Concurrent;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.BlobStore;
using BlueNilePds.Pds.Config;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Core.Crypto.Secp256k1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Pds.ActorStore;

public class ActorRepositoryProvider
{
    private readonly ActorStoreConfig _config;
    private readonly BlobStoreFactory _blobStoreFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ConcurrentDictionary<string, byte> _migratedStores = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _repoLocks = new();

    public ActorRepositoryProvider(ActorStoreConfig config, BlobStoreFactory blobStoreFactory, ILoggerFactory loggerFactory)
    {
        _config = config;
        _blobStoreFactory = blobStoreFactory;
        _loggerFactory = loggerFactory;
    }

    public (string Directory, string DbLocation, string KeyLocation) GetLocation(string did)
    {
        var didHash = Utils.Sha256Hex(did);
        // note: Sha256Hex doesn't return 0x prefix so no need to substring
        // TODO: This is for windows compat
        did = did.Replace(":", "_");
        var directory = Path.Join(_config.Directory, didHash, did);
        var dbLocation = Path.Join(directory, "store.sqlite");
        var keyLocation = Path.Join(directory, "key");
        // normalize path

        return (directory, dbLocation, keyLocation);
    }

    /// <summary>
    ///     Hold this from reading the public repo's root until its new commit is sequenced, so commits build on each other
    ///     and reach the firehose in order. It is not reentrant.
    /// </summary>
    public async Task<IDisposable> LockRepoAsync(string did, CancellationToken cancellationToken = default)
    {
        var gate = _repoLocks.GetOrAdd(did, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new RepoLock(gate);
    }

    private sealed class RepoLock(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    public bool Exists(string did)
    {
        var (directory, dbLocation, _) = GetLocation(did);
        return Directory.Exists(directory) && File.Exists(dbLocation);
    }

    public IKeyPair KeyPair(string did, bool exportable = false)
    {
        var (_, _, keyLocation) = GetLocation(did);
        var privKey = File.ReadAllBytes(keyLocation);
        var kp = Secp256k1Keypair.Import(privKey, exportable);
        return kp;
    }

    /// <summary>
    ///     open an actor store. Remember to call Dispose on the returned object when done.
    /// </summary>
    public ActorRepository Open(string did)
    {
        var (_, dbLocation, _) = GetLocation(did);
        if (!File.Exists(dbLocation))
        {
            throw new XRPCError(new InvalidRequestErrorDetail("Repo not found"));
        }

        var connectionString = $"Data Source={dbLocation};";
        if (_config.DisableWalAutoCheckpoint)
        {
            connectionString += "wal_autocheckpoint=0;";
        }

        var options = new DbContextOptionsBuilder<ActorStoreDb>()
            .UseSqlite(connectionString)
            .UseLoggerFactory(_loggerFactory);

        var actorStoreDb = new ActorStoreDb(options.Options);
        try
        {
            if (!_migratedStores.ContainsKey(dbLocation))
            {
                if (actorStoreDb.Database.GetPendingMigrations().Any())
                    actorStoreDb.Database.Migrate();

                _migratedStores.TryAdd(dbLocation, 0);
            }
            _ = actorStoreDb.RepoRoots.AsNoTracking().FirstOrDefault();
        }
        catch
        {
            actorStoreDb.Dispose();
            throw;
        }

        var blobStore = _blobStoreFactory.Create(did);
        var logger = _loggerFactory.CreateLogger<ActorRepository>();
        return new ActorRepository(actorStoreDb, did, KeyPair(did), blobStore, logger);
    }


    /// <summary>
    ///     Create a new actor store. Remember to call Dispose on the returned object when done.
    /// </summary>
    public ActorRepository Create(string did, IExportableKeyPair keyPair)
    {
        var location = GetLocation(did);
        Directory.CreateDirectory(location.Directory);
        if (File.Exists(location.DbLocation))
        {
            throw new XRPCError(new InvalidRequestErrorDetail("Repo already exists"));
        }

        var privKey = keyPair.Export();
        File.WriteAllBytes(location.KeyLocation, privKey);

        var connectionString = $"Data Source={location.DbLocation};";
        if (_config.DisableWalAutoCheckpoint)
        {
            connectionString += "wal_autocheckpoint=0;";
        }

        var options = new DbContextOptionsBuilder<ActorStoreDb>()
            .UseSqlite(connectionString)
            .UseLoggerFactory(_loggerFactory);


        var actorStoreDb = new ActorStoreDb(options.Options);
        actorStoreDb.Database.Migrate();
        _migratedStores.TryAdd(location.DbLocation, 0);

        var blobStore = _blobStoreFactory.Create(did);
        var logger = _loggerFactory.CreateLogger<ActorRepository>();
        return new ActorRepository(actorStoreDb, did, keyPair, blobStore, logger);
    }

    public void Destroy(string did)
    {
        // TODO: delete blobstore
        var location = GetLocation(did);

        _migratedStores.TryRemove(location.DbLocation, out _);
        if (Directory.Exists(location.Directory))
        {
            Directory.Delete(location.Directory, true);
        }
    }
}