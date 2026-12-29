using BlueNilePds.Core.CID;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Repo.MST;

namespace BlueNilePds.Core.Repo.Tests;

public class MstTests
{
    private static MemoryBlockStore CreateStorage()
    {
        return new MemoryBlockStore(null);
    }

    private static MST.MST CreateEmptyMst()
    {
        var storage = CreateStorage();
        return MST.MST.Create(storage, []);
    }

    [Test]
    public async Task EmptyMst_HasNoLeaves()
    {
        var mst = CreateEmptyMst();

        var leaves = await mst.LeavesAsync();

        await Assert.That(leaves.Count).IsEqualTo(0);
    }

    [Test]
    public async Task EmptyMst_LeafCountIsZero()
    {
        var mst = CreateEmptyMst();

        var count = await mst.LeafCountAsync();

        await Assert.That(count).IsEqualTo(0);
    }

    [Test]
    public async Task EmptyMst_GetReturnsNull()
    {
        var mst = CreateEmptyMst();

        var result = await mst.GetAsync("app.bsky.feed.post/abc123");

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task AddEntry_CanRetrieve()
    {
        var storage = CreateStorage();
        var mst = MST.MST.Create(storage, []);
        var cid = Cid.Create("test-value-1");
        var key = $"app.bsky.feed.post/{TID.NextStr()}";

        var updated = await mst.AddAsync(key, cid);
        var result = await updated.GetAsync(key);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.ToString()).IsEqualTo(cid.ToString());
    }

    [Test]
    public async Task AddMultipleEntries_AllRetrievable()
    {
        var storage = CreateStorage();
        var mst = MST.MST.Create(storage, []);
        var cid1 = Cid.Create("value-1");
        var cid2 = Cid.Create("value-2");
        var cid3 = Cid.Create("value-3");
        var key1 = $"app.bsky.feed.post/{TID.NextStr()}";
        var key2 = $"app.bsky.feed.post/{TID.NextStr()}";
        var key3 = $"app.bsky.feed.like/{TID.NextStr()}";

        mst = await mst.AddAsync(key1, cid1);
        mst = await mst.AddAsync(key2, cid2);
        mst = await mst.AddAsync(key3, cid3);

        var result1 = await mst.GetAsync(key1);
        var result2 = await mst.GetAsync(key2);
        var result3 = await mst.GetAsync(key3);

        await Assert.That(result1!.ToString()).IsEqualTo(cid1.ToString());
        await Assert.That(result2!.ToString()).IsEqualTo(cid2.ToString());
        await Assert.That(result3!.ToString()).IsEqualTo(cid3.ToString());
    }

    [Test]
    public async Task AddMultipleEntries_LeafCountMatches()
    {
        var storage = CreateStorage();
        var mst = MST.MST.Create(storage, []);
        var cid1 = Cid.Create("value-a");
        var cid2 = Cid.Create("value-b");
        var key1 = $"app.bsky.feed.post/{TID.NextStr()}";
        var key2 = $"app.bsky.feed.post/{TID.NextStr()}";

        mst = await mst.AddAsync(key1, cid1);
        mst = await mst.AddAsync(key2, cid2);

        var count = await mst.LeafCountAsync();

        await Assert.That(count).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteEntry_NoLongerRetrievable()
    {
        var storage = CreateStorage();
        var mst = MST.MST.Create(storage, []);
        var cid = Cid.Create("delete-me");
        var key = $"app.bsky.feed.post/{TID.NextStr()}";

        mst = await mst.AddAsync(key, cid);
        mst = await mst.DeleteAsync(key);

        var result = await mst.GetAsync(key);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task DeleteOneEntry_OtherEntriesRemain()
    {
        var storage = CreateStorage();
        var mst = MST.MST.Create(storage, []);
        var cid1 = Cid.Create("keep-me");
        var cid2 = Cid.Create("delete-me");
        var key1 = $"app.bsky.feed.post/{TID.NextStr()}";
        var key2 = $"app.bsky.feed.post/{TID.NextStr()}";

        mst = await mst.AddAsync(key1, cid1);
        mst = await mst.AddAsync(key2, cid2);
        mst = await mst.DeleteAsync(key2);

        var result1 = await mst.GetAsync(key1);
        var result2 = await mst.GetAsync(key2);

        await Assert.That(result1!.ToString()).IsEqualTo(cid1.ToString());
        await Assert.That(result2).IsNull();
    }

    [Test]
    public async Task DeleteAllEntries_TreeIsEmpty()
    {
        var storage = CreateStorage();
        var mst = MST.MST.Create(storage, []);
        var cid = Cid.Create("temp");
        var key = $"app.bsky.feed.post/{TID.NextStr()}";

        mst = await mst.AddAsync(key, cid);
        mst = await mst.DeleteAsync(key);

        var count = await mst.LeafCountAsync();

        await Assert.That(count).IsEqualTo(0);
    }

    [Test]
    public async Task WalkAsync_EmptyTree_YieldsOnlyRoot()
    {
        var mst = CreateEmptyMst();
        var nodes = new List<INodeEntry>();

        await foreach (var node in mst.WalkAsync())
        {
            nodes.Add(node);
        }

        await Assert.That(nodes.Count).IsEqualTo(1);
        await Assert.That(nodes[0]).IsTypeOf<MST.MST>();
    }

    [Test]
    public async Task WalkAsync_WithEntries_YieldsAllNodes()
    {
        var storage = CreateStorage();
        var mst = MST.MST.Create(storage, []);
        var cid = Cid.Create("walk-value");
        var key = $"app.bsky.feed.post/{TID.NextStr()}";

        mst = await mst.AddAsync(key, cid);

        var nodes = new List<INodeEntry>();
        await foreach (var node in mst.WalkAsync())
        {
            nodes.Add(node);
        }

        var leaves = nodes.OfType<Leaf>().ToList();
        await Assert.That(leaves.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(leaves[0].Key).IsEqualTo(key);
    }

    [Test]
    public async Task AllNodesAsync_AWholeTree_GivesWhatTheWalkGives()
    {
        var mst = MST.MST.Create(CreateStorage(), []);
        for (var index = 0; index < 200; index++)
            mst = await mst.AddAsync($"app.example.note/{index:D4}", Cid.Create("value"));
        var walked = new List<INodeEntry>();
        await foreach (var node in mst.WalkAsync())
            walked.Add(node);
        var trees = walked.OfType<MST.MST>().Count();

        await Assert.That((await mst.AllNodesAsync(trees)).SequenceEqual(walked)).IsTrue();
        await Assert.That(async () => await mst.AllNodesAsync(trees - 1)).Throws<RepoException>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.That(async () => await mst.AllNodesAsync(trees, cancelled.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    [Timeout(10_000)]
    public async Task AllNodesAsync_ATreeThatIsNone_IsRefused(CancellationToken cancellationToken)
    {
        var storage = CreateStorage();
        var empty = await StoreAsync(null);
        var twice = await StoreAsync(empty, (KeyAbove("m", 0), empty));
        await Assert.That(async () => await MST.MST.Load(storage, twice).AllNodesAsync(cancellationToken: cancellationToken)).Throws<RepoException>().WithMessageContaining("more than once");

        var late = await StoreAsync(null, (KeyAbove("z", -1), null));
        var unordered = await StoreAsync(late, (KeyAbove("m", 0), null));
        await Assert.That(async () => await MST.MST.Load(storage, unordered).AllNodesAsync(cancellationToken: cancellationToken)).Throws<RepoException>().WithMessageContaining("out of order");

        var deep = empty;
        for (var depth = 0; depth < 200; depth++)
            deep = await StoreAsync(deep);
        await Assert.That(async () => await MST.MST.Load(storage, deep).AllNodesAsync(cancellationToken: cancellationToken)).Throws<RepoException>().WithMessageContaining("too many");

        async Task<Cid> StoreAsync(Cid? left, params (string Key, Cid? Tree)[] entries)
        {
            var block = CborBlock.Encode(new NodeData
            {
                Left = left,
                Entries = entries.Select(entry => new TreeEntry { Key = System.Text.Encoding.ASCII.GetBytes(entry.Key), Value = Cid.Create("value"), Tree = entry.Tree }).ToList()
            });
            await storage.PutBlockAsync(block.Cid, block.Bytes, "");
            return block.Cid;
        }

        static string KeyAbove(string name, int layer) => Enumerable.Range(0, int.MaxValue).Select(index => $"app.example.note/{name}{index}")
            .First(key => MST.Util.LeadingZerosOnHash(System.Text.Encoding.ASCII.GetBytes(key)) > layer);
    }
}
