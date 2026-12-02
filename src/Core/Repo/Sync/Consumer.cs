using System.Security.Cryptography;
using BlueNilePds.Core.CID;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Crypto.Secp256k1;
using BlueNilePds.Core.Crypto;
using Multiformats.Codec;
using Multiformats.Hash;
using PeterO.Cbor;
using BlueNilePds.Core.Repo.Car;
using BlueNilePds.Core.Repo.MST;

namespace BlueNilePds.Core.Repo.Sync;

public record CarHeader(List<Cid> Roots);

public static class Consumer
{
    /// <summary>
    /// Verify each block's CID matches its content.
    /// </summary>
    public static async Task VerifyIncomingCarBlocksAsync(IEnumerable<CarBlock> blocks)
    {
        foreach (var block in blocks)
        {
            var hash = Multihash.Encode(SHA256.HashData(block.Bytes), Multiformats.Hash.HashType.SHA2_256);
            var expectedCid = Cid.NewV1((ulong)MulticodecCode.MerkleDAGCBOR, hash);
            if (!expectedCid.Equals(block.Cid))
            {
                throw new RepoException($"Block CID mismatch: expected {expectedCid}, got {block.Cid}");
            }
        }
        await Task.CompletedTask;
    }

    /// <summary>
    /// Verify a full repo from CAR bytes.
    /// </summary>
    public static async Task VerifyRepoAsync(byte[] carBytes, string? did = null, byte[]? key = null)
    {
        var (header, blocks) = ParseCar(carBytes);
        if (header.Roots.Count != 1)
            throw new RepoException("Repo CAR must have exactly 1 root");

        var blockMap = new BlockMap();
        foreach (var block in blocks)
            blockMap.Set(block.Cid, block.Bytes);

        await VerifyRepoAsync(blockMap, header.Roots[0], did, key);
    }

    /// <summary>
    /// Verify a repo from a block map.
    /// </summary>
    public static async Task VerifyRepoAsync(BlockMap blocks, Cid head, string? did = null, byte[]? key = null)
    {
        await VerifyIncomingCarBlocksAsync(blocks.Entries.Select(e => new CarBlock(e.Cid, e.Block)));

        if (!blocks.Has(head))
            throw new RepoException("Head commit block not found");

        var commitObj = CBORObject.DecodeFromBytes(blocks.Get(head)!);
        var commit = Commit.FromCborObject(commitObj);

        if (!string.IsNullOrEmpty(did) && commit.Did != did)
            throw new RepoException($"DID mismatch: expected {did}, got {commit.Did}");

        // Verify signature if key provided
        if (key != null)
        {
            var unsigned = new UnsignedCommit(commit.Did, commit.Data, commit.Rev, commit.Prev);
            var encoded = CborBlock.Encode(unsigned);
            if (!Secp256k1Wrapper.Verify(encoded.Bytes, commit.Sig, key))
                throw new RepoException("Commit signature verification failed");
        }

        // Verify MST structure
        var memStorage = new MemoryBlockStore(blocks);
        var mst = MST.MST.Load(memStorage, commit.Data);
        await mst.AllNodesAsync(); // will throw MissingBlockException if any block is missing
    }

    /// <summary>
    /// Validate an incremental diff.
    /// </summary>
    public static async Task VerifyDiffAsync(Repo repo, BlockMap blocks, Cid root, string? did = null, byte[]? key = null)
    {
        var currRoot = await repo.Data.GetPointerAsync();

        // Load the new commit from blocks
        if (!blocks.Has(root))
            throw new RepoException("Diff root block not found");

        var commitObj = CBORObject.DecodeFromBytes(blocks.Get(root)!);
        var commit = Commit.FromCborObject(commitObj);

        if (commit.Prev == null || !commit.Prev.Value.Equals(currRoot))
            throw new RepoException("Diff is not a forward delta from current root");

        if (!string.IsNullOrEmpty(did) && commit.Did != did)
            throw new RepoException($"DID mismatch in diff");

        // Verify signature if key provided
        if (key != null)
        {
            var unsigned = new UnsignedCommit(commit.Did, commit.Data, commit.Rev, commit.Prev);
            var encoded = CborBlock.Encode(unsigned);
            if (!Secp256k1Wrapper.Verify(encoded.Bytes, commit.Sig, key))
                throw new RepoException("Diff commit signature verification failed");
        }

        // Verify all blocks in diff
        await VerifyIncomingCarBlocksAsync(blocks.Entries.Select(e => new CarBlock(e.Cid, e.Block)));

        // Verify MST can be loaded
        var allBlocks = new BlockMap();
        allBlocks.AddMap(blocks);
        var memStorage = new MemoryBlockStore(allBlocks);
        var mst = MST.MST.Load(memStorage, commit.Data);
        await mst.AllNodesAsync();
    }

    /// <summary>
    /// Validate individual Merkle proofs.
    /// </summary>
    public static async Task VerifyProofsAsync(BlockMap proofs, string[] claims, string did, byte[] key)
    {
        await VerifyIncomingCarBlocksAsync(proofs.Entries.Select(e => new CarBlock(e.Cid, e.Block)));

        var storage = new MemoryBlockStore(proofs);
        var foundClaims = new HashSet<string>();

        foreach (var entry in proofs.Entries)
        {
            var obj = CBORObject.DecodeFromBytes(entry.Block);
            if (obj.Type == CBORType.Map && obj.ContainsKey("e"))
            {
                // MST node
                var nodeData = NodeData.FromCborObject(obj);
                var entries = MST.Util.DeserializeNodeData(storage, nodeData, null);
                foreach (var e in entries)
                {
                    if (e is Leaf leaf)
                    {
                        foundClaims.Add(leaf.Key);
                    }
                }
            }
        }

        foreach (var claim in claims)
        {
            if (!foundClaims.Contains(claim))
                throw new RepoException($"Claim not found in proofs: {claim}");
        }
    }

    /// <summary>
    /// Extract and verify records from proofs.
    /// </summary>
    public static async Task<Dictionary<string, CBORObject>> VerifyRecordsAsync(BlockMap proofs, string did, byte[] key)
    {
        await VerifyIncomingCarBlocksAsync(proofs.Entries.Select(e => new CarBlock(e.Cid, e.Block)));

        var storage = new MemoryBlockStore(proofs);
        var records = new Dictionary<string, CBORObject>();

        foreach (var entry in proofs.Entries)
        {
            var obj = CBORObject.DecodeFromBytes(entry.Block);
            if (obj.Type == CBORType.Map && obj.ContainsKey("e"))
                continue; // skip MST nodes

            // Try to parse as record
            if (obj.Type == CBORType.Map && obj.ContainsKey("$type"))
            {
                var cid = CidForCbor(entry.Block);
                records[cid.ToString()] = obj;
            }
        }

        return records;
    }

    private static Cid CidForCbor(byte[] bytes)
    {
        var hash = Multihash.Encode(SHA256.HashData(bytes), Multiformats.Hash.HashType.SHA2_256);
        return Cid.NewV1((ulong)MulticodecCode.MerkleDAGCBOR, hash);
    }

    /// <summary>Authenticates a record inclusion proof against the DID's repository signing key.</summary>
    public static async Task<CBORObject> ReadVerifiedRecordAsync(byte[] car, string did, string signingKey, string path)
    {
        var (header, blocks) = ParseCar(car);
        if (header.Roots.Count != 1)
            throw new RepoException("A record proof must contain one root.");

        await VerifyIncomingCarBlocksAsync(blocks);
        var map = new BlockMap();
        foreach (var block in blocks)
            map.Set(block.Cid, block.Bytes);

        var commit = Commit.FromCborObject(CBORObject.DecodeFromBytes(
            map.Get(header.Roots[0]) ?? throw new RepoException("The proof has no root commit.")));
        var unsigned = new UnsignedCommit(commit.Did, commit.Data, commit.Rev, commit.Prev);
        var bytes = CanonicalDagCbor.Encode(unsigned.ToCborObject());
        var valid = signingKey.StartsWith("did:key:zDna", StringComparison.Ordinal)
            ? P256Keys.VerifySignature(signingKey, bytes, commit.Sig)
            : Verify.VerifySignature(signingKey, bytes, commit.Sig, null, Const.SECP256K1_JWT_ALG);
        if (commit.Did != did || !valid)
            throw new RepoException("The record proof has an invalid commit signature.");

        var tree = MST.MST.Load(new MemoryBlockStore(map), commit.Data);
        var record = await tree.GetAsync(path);
        if (record is null || map.Get(record.Value) is not { } content)
            throw new RepoException("The requested record is absent from the proof.");

        return CBORObject.DecodeFromBytes(content);
    }

    private static (CarHeader header, List<CarBlock> blocks) ParseCar(byte[] carBytes)
    {
        // Minimal CAR parser for verification
        var offset = 0;
        var headerLength = ReadVarInt(carBytes, ref offset);
        if (headerLength == 0 || headerLength > carBytes.Length - offset)
            throw new RepoException("Invalid CAR header length.");
        var headerBytes = carBytes.AsSpan(offset, headerLength);
        offset += headerLength;

        var headerCbor = CBORObject.DecodeFromBytes(headerBytes.ToArray());
        var roots = new List<Cid>();
        if (headerCbor.ContainsKey("roots"))
        {
            var rootsArr = headerCbor["roots"];
            for (var i = 0; i < rootsArr.Count; i++)
            {
                roots.Add(Cid.FromCBOR(rootsArr[i]));
            }
        }

        var blocks = new List<CarBlock>();
        while (offset < carBytes.Length)
        {
            var blockLength = ReadVarInt(carBytes, ref offset);
            if (blockLength == 0 || blockLength > carBytes.Length - offset)
                throw new RepoException("Invalid CAR block length.");
            var blockData = carBytes.AsSpan(offset, blockLength);
            offset += blockLength;

            var cidLength = ReadCidLength(blockData);
            var cid = Cid.ReadBytes(blockData.Slice(0, cidLength).ToArray());
            var content = blockData.Slice(cidLength).ToArray();
            blocks.Add(new CarBlock(cid, content));
        }

        return (new CarHeader(roots), blocks);
    }

    private static int ReadVarInt(ReadOnlySpan<byte> data, ref int offset)
    {
        uint value = 0;
        for (var shift = 0; shift <= 28 && offset < data.Length; shift += 7)
        {
            var next = data[offset++];
            if (shift == 28 && next > 7)
                break;
            value |= (uint)(next & 0x7f) << shift;
            if ((next & 0x80) == 0)
                return (int)value;
        }

        throw new RepoException("Invalid CAR variable-length integer.");
    }

    private static int ReadCidLength(ReadOnlySpan<byte> blockData)
    {
        var offset = 0;
        var version = ReadVarInt(blockData, ref offset);
        if (version == 1)
        {
            _ = ReadVarInt(blockData, ref offset); // content codec
            _ = ReadVarInt(blockData, ref offset); // multihash codec
        }
        else if (version != 0x12)
        {
            throw new RepoException("Unsupported CAR block CID version.");
        }

        var digest = ReadVarInt(blockData, ref offset);
        if (digest == 0 || digest > blockData.Length - offset)
            throw new RepoException("Invalid CAR block CID length.");
        return offset + digest;
    }
}
