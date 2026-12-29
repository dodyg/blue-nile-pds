using System.Data.Common;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto.Secp256k1;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.BlobStore;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Xrpc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueNilePds.ActorStore.Tests;

public class SpaceWriterStorageTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AccessChangesTakeTheSameQueriesInALargeGroupAsync(bool deleteRole)
    {
        await Assert.That(await CountAccessQueriesAsync(60, deleteRole)).IsEqualTo(await CountAccessQueriesAsync(3, deleteRole));
    }

    // Everyone also holds a second role that lets them write, so nobody has to be taken out.
    private static async Task<int> CountAccessQueriesAsync(int people, bool deleteRole)
    {
        const string did = "did:plc:testtesttesttesttesttest";
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var queries = new QueryCounter();
        await using var db = new ActorStoreDb(new DbContextOptionsBuilder<ActorStoreDb>().UseSqlite(connection).AddInterceptors(queries).Options);
        await db.Database.MigrateAsync();
        var disk = new BlobStoreFactory(new DiskBlobstoreConfig { Location = Path.GetTempPath(), TempLocation = Path.GetTempPath() }).Create(did);
        await using var actor = new ActorRepository(db, did, Secp256k1Keypair.Create(exportable: false), disk, NullLogger<ActorRepository>.Instance);

        var policy = AuthorityPolicy.Parse(JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["$type"] = AuthorityPolicy.Group, ["grants"] = new[] { new { role = "poster", write = true }, new { role = "member", write = true } }
        }));
        var members = Space($"at:space/{did}/{GroupRecords.MembersSpace}/self");
        await actor.SpaceAuthority.CreateAsync(members, policy, default);
        var writes = new List<SpaceWrite> { Write(GroupRecords.Role, "poster", new { }), Write(GroupRecords.Role, "member", new { }) };
        var names = Enumerable.Range(0, people).Select(index => $"did:web:person{index}.example.test").ToArray();
        writes.AddRange(names.Select(name => Write(GroupRecords.Membership, name, new { roles = new[] { "poster", "member" }, createdAt = "2026-12-27T00:00:00.000Z" })));
        await actor.Spaces.ApplyUserWritesAsync(members, writes, true, null, default);
        for (var index = 0; index < 3; index++)
        {
            var space = Space($"at:space/{did}/com.example.forum/s{index}");
            await actor.SpaceAuthority.CreateAsync(space, policy, default);
            foreach (var name in names)
                await actor.SpaceAuthority.RecordWriterAsync(space, name, BlueNilePds.Core.Common.TID.NextStr(), new byte[32], await actor.SpaceAuthority.GetAsync(space, name, default), default);
        }

        var change = Write(GroupRecords.Membership, names[0], new { roles = new[] { "member" }, createdAt = "2026-12-27T00:00:00.000Z" });
        if (deleteRole)
            change = Write(GroupRecords.Role, "poster", null);
        queries.Count = 0;
        await actor.Spaces.ApplyUserWritesAsync(members, [change], true, null, default);
        var count = queries.Count;
        foreach (var index in Enumerable.Range(0, 3))
            await Assert.That((await actor.SpaceAuthority.ListWritersAsync(Space($"at:space/{did}/com.example.forum/s{index}"), null, 1000, default)).Count(row => !row.Removed && row.Did != did)).IsEqualTo(people);
        return count;

        SpaceReference Space(string value) => SpaceReference.TryParse(value, out var space) ? space : throw new InvalidOperationException(value);

        SpaceWrite Write(string collection, string key, object? value)
        {
            if (!SpaceRecordUri.TryParse($"{members}/{did}/{collection}/{key}", out var uri))
                throw new InvalidOperationException(key);
            if (value is null)
                return new(uri, SpaceWriteAction.Delete);
            var record = JsonSerializer.SerializeToNode(value)!.AsObject();
            record["$type"] = collection;
            return new(uri, SpaceWriteAction.Put, JsonSerializer.SerializeToElement(record));
        }
    }

    private sealed class QueryCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    public async Task UpgradesExistingStoreAndCommitsInOrderAsync()
    {
        var fixture = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "SpaceReference.json")));
        var did = fixture.GetProperty("repo").GetString()!;
        var uriText = fixture.GetProperty("uri").GetString()!;
        if (!SpaceRecordUri.TryParse(uriText, out var first) ||
            !SpaceRecordUri.TryParse(uriText.Replace("/general/", "/other/"), out var second))
            throw new InvalidOperationException("Invalid test fixture URI.");

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ActorStoreDb>().UseSqlite(connection).Options;

        const string publicRev = "3kbcq3p7ad422";
        await using (var oldDb = new ActorStoreDb(options))
        {
            await oldDb.GetService<IMigrator>().MigrateAsync("20260112165417_BlobStatus");
            oldDb.RepoRoots.Add(new RepoRoot { Did = did, Cid = "public-cid", Rev = publicRev, IndexedAt = DateTime.UtcNow });
            oldDb.Records.Add(new Record
            {
                Uri = $"at://{did}/{first.Collection}/{first.Key}", Cid = "public-cid",
                Rkey = first.Key, Collection = first.Collection, RepoRev = publicRev, IndexedAt = DateTime.UtcNow
            });
            await oldDb.SaveChangesAsync();
        }

        var key = Secp256k1Keypair.Create(exportable: false);
        var disk = new BlobStoreFactory(new DiskBlobstoreConfig
        {
            Location = Path.GetTempPath(),
            TempLocation = Path.GetTempPath()
        }).Create(did);
        var sample = fixture.GetProperty("sample");
        var changed = JsonSerializer.SerializeToElement(new { text = "different record" });
        string firstRev;

        await using (var db = new ActorStoreDb(options))
        {
            await db.Database.MigrateAsync();
            await using var actor = new ActorRepository(db, did, key, disk, NullLogger<ActorRepository>.Instance);
            var commit = await actor.Spaces.ApplyWritesAsync(first.Space,
            [
                new(first, SpaceWriteAction.Create, changed),
                new(first, SpaceWriteAction.Update, sample)
            ]);
            firstRev = commit.Rev;
            await Assert.That(Convert.ToHexStringLower(commit.Data)).IsEqualTo(fixture.GetProperty("digestHex").GetString());

            var ops = await db.SpaceRepoOps.OrderBy(op => op.Index).ToListAsync();
            await Assert.That(ops.Count).IsEqualTo(2);
            await Assert.That(ops[1].PreviousCid).IsEqualTo(ops[0].Cid);

            await actor.Spaces.ApplyWritesAsync(second.Space, [new(second, SpaceWriteAction.Create, changed)]);
            await Assert.That(async () => await actor.Spaces.ApplyWritesAsync(first.Space,
            [
                new(first, SpaceWriteAction.Delete),
                new(first, SpaceWriteAction.Create, changed),
                new(first, SpaceWriteAction.Create, sample)
            ])).Throws<XRPCError>();

            await Assert.That(await db.SpaceRepoOps.CountAsync()).IsEqualTo(3);
            await Assert.That(await db.SpaceWriterNotifications.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.RepoRoots.SingleAsync()).Rev).IsEqualTo(publicRev);
            await Assert.That((await db.Records.SingleAsync()).Cid).IsEqualTo("public-cid");
            await Assert.That(await db.RepoBlocks.CountAsync()).IsEqualTo(0);
        }

        await using var reopenedDb = new ActorStoreDb(options);
        await using var reopened = new ActorRepository(reopenedDb, did, key, disk, NullLogger<ActorRepository>.Instance);
        var stored = (await reopened.Spaces.GetRecordAsync(first))!;
        await Assert.That(stored.Cid).IsEqualTo(fixture.GetProperty("cid").GetString());
        await Assert.That(Convert.ToBase64String(stored.Content)).IsEqualTo(fixture.GetProperty("recordCbor").GetString());
        await Assert.That((await reopened.Spaces.GetRecordAsync(second))!.Cid == stored.Cid).IsFalse();
        await Assert.That((await reopened.Spaces.GetLatestCommitAsync(first.Space))!.Rev).IsEqualTo(firstRev);
        var next = await reopened.Spaces.ApplyWritesAsync(first.Space, [new(first, SpaceWriteAction.Delete)]);
        await Assert.That(string.CompareOrdinal(next.Rev, firstRev) > 0).IsTrue();
        await Assert.That(Convert.ToHexStringLower(next.Data))
            .IsEqualTo("e5a00aa9991ac8a5ee3109844d84a55583bd20572ad3ffcd42792f3c36b183ad");
    }

    [Test]
    public async Task ImportsReferenceStarAndReexportsReferenceMetadataAsync()
    {
        var vector = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "SpaceReference.json")));
        var repoBytes = Convert.FromBase64String(vector.GetProperty("repoStar").GetString()!);
        using var repoStream = new MemoryStream(repoBytes);
        var repoReader = await SpaceStar.OpenAsync(repoStream, repoBytes.Length, CancellationToken.None);
        var commit = SpaceRepoStar.ReadCommit(repoReader.Metadata);
        var archive = await SpaceRepoArchive.ReadAsync(repoReader, commit, CancellationToken.None);
        await Assert.That(archive.Records.Single().Cid).IsEqualTo(vector.GetProperty("cid").GetString());

        var metaBytes = Convert.FromBase64String(vector.GetProperty("metaStar").GetString()!);
        using var metaStream = new MemoryStream(metaBytes);
        var metaReader = await SpaceStar.OpenAsync(metaStream, metaBytes.Length, CancellationToken.None);
        var reference = SpaceMetaArchive.ReadReference(metaReader.Metadata);
        var metadata = await SpaceMetaArchive.ReadAsync(metaReader, reference, CancellationToken.None);
        await Assert.That(metadata.Writers.Single().Did).IsEqualTo(commit.Repo.Value);
        await Assert.That(metadata.Members.Single().Read).IsTrue();
        using var serialized = new MemoryStream();
        await metadata.WriteAsync(serialized, CancellationToken.None);
        await Assert.That(Convert.ToBase64String(serialized.ToArray())).IsEqualTo(Convert.ToBase64String(metaBytes));

        using var oversized = new MemoryStream(metaBytes);
        var limited = await SpaceStar.OpenAsync(oversized, metaBytes.Length - 1, CancellationToken.None);
        await Assert.That(async () => await SpaceMetaArchive.ReadAsync(limited, reference, CancellationToken.None))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task ConcurrentWritersPreserveBothCommitsAsync()
    {
        const string did = "did:web:writer.example";
        const string prefix = "at:space/did:example:authority/com.example.forum/general/"
            + did + "/com.example.forum.post/";
        if (!SpaceRecordUri.TryParse(prefix + "first", out var first) ||
            !SpaceRecordUri.TryParse(prefix + "second", out var second))
            throw new InvalidOperationException("Invalid test URIs.");

        var path = Path.GetTempFileName();
        var options = new DbContextOptionsBuilder<ActorStoreDb>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString())
            .Options;
        var key = Secp256k1Keypair.Create(exportable: false);
        var store = new BlobStoreFactory(new DiskBlobstoreConfig
        {
            Location = Path.GetTempPath(),
            TempLocation = Path.GetTempPath()
        }).Create(did);
        var record = JsonSerializer.SerializeToElement(new { text = "same value at different paths" });

        try
        {
            await using (var db = new ActorStoreDb(options))
                await db.Database.MigrateAsync();

            var commits = await Task.WhenAll(Task.Run(() => WriteAsync(first)), Task.Run(() => WriteAsync(second)));
            await Assert.That(commits[0] == commits[1]).IsFalse();

            await using var actor = OpenActor();
            await Assert.That(await actor.Spaces.GetRecordAsync(first)).IsNotNull();
            await Assert.That(await actor.Spaces.GetRecordAsync(second)).IsNotNull();
            var latest = (await actor.Spaces.GetLatestCommitAsync(first.Space))!;
            await Assert.That(latest.Rev).IsEqualTo(commits.Max(StringComparer.Ordinal));

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new List<string>();
            var read = Task.Run(async () =>
            {
                await using var reader = OpenActor();
                await reader.Spaces.WriteSnapshotAsync(first.Space, async (commit, records) =>
                {
                    opened.SetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Assert.That(commit.Rev).IsEqualTo(latest.Rev);
                    await foreach (var item in records)
                        observed.Add(item.Rkey);
                }, CancellationToken.None);
            });
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                await using var writer = OpenActor();
                await writer.Spaces.ApplyWritesAsync(first.Space, [new(second, SpaceWriteAction.Delete)])
                    .WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                release.SetResult();
                await read;
            }

            await Assert.That(observed.SequenceEqual(["first", "second"])).IsTrue();
            var empty = await actor.Spaces.ApplyWritesAsync(first.Space,
                [new(first, SpaceWriteAction.Delete)]);
            await Assert.That(Convert.ToHexStringLower(empty.Data))
                .IsEqualTo("e5a00aa9991ac8a5ee3109844d84a55583bd20572ad3ffcd42792f3c36b183ad");
        }
        finally
        {
            File.Delete(path);
        }

        ActorRepository OpenActor() =>
            new(new ActorStoreDb(options), did, key, store, NullLogger<ActorRepository>.Instance);

        async Task<string> WriteAsync(SpaceRecordUri uri)
        {
            await using var actor = OpenActor();
            var commit = await actor.Spaces.ApplyWritesAsync(uri.Space, [new(uri, SpaceWriteAction.Create, record)]);
            return commit.Rev;
        }
    }
}
