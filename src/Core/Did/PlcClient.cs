using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Crypto;
using PeterO.Cbor;

namespace BlueNilePds.Core.Did;

public record PlcClientConfig(string Host);

public class PlcClient
{
    private readonly HttpClient _client;
    private readonly PlcClientConfig _config;

    public PlcClient(HttpClient client, PlcClientConfig config)
    {
        _client = client;
        _config = config;
    }

    /// <summary>Changes a DID's handle and keeps the rest of its last operation. While the account is hosted here its keys are the ones given.</summary>
    public async Task UpdateHandleAsync(string did, string handle, string pds, string signingKey, string? kemKey, IKeyPair rotationKey, string? pendingKemKey = null)
    {
        var (last, cid) = await GetCurrentOperationAsync(did) ?? throw new Exception($"{did} has no operation that can be updated.");
        var op = Operations.FormatHandleUpdate(last, cid, handle, pds, signingKey, kemKey, pendingKemKey);
        await SendOperationAsync(did, new SignedOp<AtProtoOp> { Op = op, Sig = Base64Url.EncodeToString(rotationKey.Sign(CanonicalDagCbor.Encode(op.ToCborObject()))) });
    }

    public async Task<(AtProtoOp Operation, string Cid)?> GetCurrentOperationAsync(string did,
        CancellationToken cancellationToken = default)
    {
        using var response = await _client.GetAsync($"{_config.Host}/{did}/log", cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var entries = document.RootElement;
        if (entries.GetArrayLength() == 0)
            return null;

        var value = CBORObject.FromJSONString(entries[entries.GetArrayLength() - 1].GetRawText());
        if (value["type"].AsString() != "plc_operation")
            return null;
        var bytes = CanonicalDagCbor.Encode(value);
        var hash = Multiformats.Hash.Multihash.Encode(System.Security.Cryptography.SHA256.HashData(bytes), Multiformats.Hash.HashType.SHA2_256);
        var cid = BlueNilePds.Core.CID.Cid.NewV1((ulong)Multiformats.Codec.MulticodecCode.MerkleDAGCBOR, hash);
        return (AtProtoOp.FromCborObject(value), cid.ToString());
    }

    public async Task SendOperationAsync(string did, SignedOp<AtProtoOp> op)
    {
        using var postReq = new HttpRequestMessage(HttpMethod.Post, $"{_config.Host}/{did}");
        postReq.Content = new StringContent(op.ToCborObject().ToJSONString(), Encoding.UTF8, "application/json");
        var resp = await _client.SendAsync(postReq);
        var respStr = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            throw new Exception($"Failed to send operation: {respStr}");
        }
    }

    public async Task SendTombstoneAsync(string did, SignedOp<Tombstone> op)
    {
        using var postReq = new HttpRequestMessage(HttpMethod.Post, $"{_config.Host}/{did}");
        postReq.Content = new StringContent(op.ToCborObject().ToJSONString(), Encoding.UTF8, "application/json");
        var resp = await _client.SendAsync(postReq);
        var respStr = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            throw new Exception($"Failed to send operation: {respStr}");
        }
    }
}