using BlueNilePds.Core.CID;
using BlueNilePds.Host.Services;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.BlobStore;
using BlueNilePds.Pds.Config;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueNilePds.Host.Tests;

public class BlobGarbageCollectionTests
{
    private const string Did = "did:plc:gctest";

    [Test]
    public async Task RunOnceAsync_CollectsOnlyOrphanedBlobsAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "blob-gc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var actorsDir = Path.Combine(tempRoot, "actors");
            var storeDir = Path.Combine(actorsDir, "shard", "did_plc_gctest");
            Directory.CreateDirectory(storeDir);
            var storePath = Path.Combine(storeDir, "store.sqlite");

            var options = new DbContextOptionsBuilder<ActorStoreDb>()
                .UseSqlite($"Data Source={storePath};Pooling=False")
                .Options;
            using (var seed = new ActorStoreDb(options))
            {
                await seed.Database.MigrateAsync();
            }

            var now = DateTime.UtcNow;
            var orphanTempCid = Cid.Create("orphan-temp").ToString();
            var orphanPermCid = Cid.Create("orphan-perm").ToString();
            var referencedCid = Cid.Create("referenced").ToString();
            var freshTempCid = Cid.Create("fresh-temp").ToString();
            var factory = new BlobStoreFactory(new DiskBlobstoreConfig
            {
                Location = Path.Combine(tempRoot, "blobs"),
                TempLocation = Path.Combine(tempRoot, "temp")
            });
            var blobStore = factory.Create(Did);
            var orphanKey = await blobStore.PutTempAsync("blob-bytes"u8.ToArray());
            var freshKey = await blobStore.PutTempAsync("blob-bytes"u8.ToArray());

            using (var seed = new ActorStoreDb(options))
            {
                seed.RepoRoots.Add(new RepoRoot { Did = Did, Cid = Cid.Create("root").ToString(), Rev = "rev-1", IndexedAt = now });
                seed.Blobs.Add(new Blob { Cid = orphanTempCid, MimeType = "image/png", Size = 3, CreatedAt = now.AddDays(-2), Status = BlobStatus.Temporary, TempKey = orphanKey });
                seed.Blobs.Add(new Blob { Cid = orphanPermCid, MimeType = "image/png", Size = 3, CreatedAt = now.AddDays(-2), Status = BlobStatus.Permanent });
                seed.Blobs.Add(new Blob { Cid = referencedCid, MimeType = "image/png", Size = 3, CreatedAt = now.AddDays(-2), Status = BlobStatus.Permanent });
                seed.Blobs.Add(new Blob { Cid = freshTempCid, MimeType = "image/png", Size = 3, CreatedAt = now, Status = BlobStatus.Temporary, TempKey = freshKey });
                seed.RecordBlobs.Add(new RecordBlob { BlobCid = referencedCid, RecordUri = $"at://{Did}/app.bsky.feed.post/abc" });
                await seed.SaveChangesAsync();
            }

            // A second store without a repo root must be skipped, not fail the cycle.
            var emptyStoreDir = Path.Combine(actorsDir, "shard", "did_plc_empty");
            Directory.CreateDirectory(emptyStoreDir);
            var emptyOptions = new DbContextOptionsBuilder<ActorStoreDb>()
                .UseSqlite($"Data Source={Path.Combine(emptyStoreDir, "store.sqlite")};Pooling=False")
                .Options;
            using (var empty = new ActorStoreDb(emptyOptions))
            {
                await empty.Database.MigrateAsync();
            }

            foreach (var cid in new[] { orphanTempCid, orphanPermCid, referencedCid, freshTempCid })
                await blobStore.PutPermanentAsync(Cid.FromString(cid), "blob-bytes"u8.ToArray());

            var services = new ServiceCollection();
            services.AddSingleton(new ActorStoreConfig { Directory = actorsDir });
            services.AddSingleton(factory);
            await using var provider = services.BuildServiceProvider();
            var svc = new BlobGarbageCollectionService(provider, NullLogger<BlobGarbageCollectionService>.Instance);

            await svc.RunOnceAsync();

            using (var check = new ActorStoreDb(options))
            {
                var remaining = await check.Blobs.Select(b => b.Cid).ToListAsync();
                await Assert.That(remaining.Contains(orphanTempCid)).IsFalse();
                await Assert.That(remaining.Contains(orphanPermCid)).IsFalse();
                await Assert.That(remaining.Contains(referencedCid)).IsTrue();
                await Assert.That(remaining.Contains(freshTempCid)).IsTrue();
            }

            await Assert.That(async () => await blobStore.GetTempSizeAsync(orphanKey)).Throws<Exception>();
            await Assert.That(await blobStore.GetTempSizeAsync(freshKey)).IsEqualTo(10);
            await Assert.That(async () => await blobStore.GetBytesAsync(Cid.FromString(orphanTempCid))).Throws<BlobNotFoundException>();
            await Assert.That(async () => await blobStore.GetBytesAsync(Cid.FromString(orphanPermCid))).Throws<BlobNotFoundException>();
            await Assert.That((await blobStore.GetBytesAsync(Cid.FromString(referencedCid))).Length).IsEqualTo(10);
            await Assert.That((await blobStore.GetBytesAsync(Cid.FromString(freshTempCid))).Length).IsEqualTo(10);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                foreach (var store in Directory.EnumerateFiles(tempRoot, "store.sqlite", SearchOption.AllDirectories))
                {
                    using var connection = new SqliteConnection($"Data Source={store};");
                    SqliteConnection.ClearPool(connection);
                }
                Directory.Delete(tempRoot, true);
            }
        }
    }
}
