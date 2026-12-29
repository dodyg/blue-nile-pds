using System.Buffers.Text;
using System.Security.Cryptography;
using BlueNilePds.Core.Crypto;
using PeterO.Cbor;
using SimpleBase;

namespace BlueNilePds.Core.Did;

public static class Operations
{
    public static Task<string> GetSignatureAsync(CBORObject obj, IKeyPair keyPair)
    {
        var memBuf = obj.EncodeToBytes();
        var sig = keyPair.Sign(memBuf);
        var b64Url = Base64Url.EncodeToString(sig);
        return Task.FromResult(b64Url);
    }

    public static async Task<SignedOp<AtProtoOp>> AtProtoOpAsync(string signingKey, string handle, string pds, string[] rotationKeys, string? cid, IKeyPair keyPair, string? kemKey = null)
    {
        var op = FormatAtProtoOp(signingKey, handle, pds, rotationKeys, cid, kemKey);
        var sig = await GetSignatureAsync(op.ToCborObject(), keyPair);

        return new SignedOp<AtProtoOp>
        {
            Sig = sig,
            Op = op
        };
    }

    public static async Task<(string Did, SignedOp<AtProtoOp> Op)> CreateOpAsync(string signingKey, string handle, string pds, string[] rotationKeys, IKeyPair keyPair, string? kemKey = null)
    {
        var op = await AtProtoOpAsync(signingKey, handle, pds, rotationKeys, null, keyPair, kemKey);
        var did = await DidForCreateOpAsync(op);
        return (did, op);
    }

    public static Task<string> DidForCreateOpAsync(SignedOp<AtProtoOp> op)
    {
        var memBuf = op.ToCborObject().EncodeToBytes();
        var hashOfGenesis = SHA256.HashData(memBuf);
        var hashB32 = Base32.Rfc4648.Encode(hashOfGenesis, false);
        var truncated = hashB32[..24].ToLower();
        return Task.FromResult($"did:plc:{truncated}");
    }

    public static AtProtoOp FormatAtProtoOp(string signingKey, string handle, string pds, string[] rotationKeys, string? cid, string? kemKey = null)
    {
        var verificationMethods = new Dictionary<string, string> { ["atproto"] = signingKey };
        if (kemKey is not null)
            verificationMethods[SpaceKem.VerificationMethod] = kemKey;

        return new AtProtoOp
        {
            Type = "plc_operation",
            VerificationMethods = verificationMethods,
            RotationKeys = rotationKeys,
            AlsoKnownAs = [EnsureAtProtoPrefix(handle)],
            Services = new Dictionary<string, Service>
            {
                {"atproto_pds", new Service {Type = "AtprotoPersonalDataServer", Endpoint = EnsureHttpPrefix(pds)}}
            },
            Prev = cid
        };
    }

    public static AtProtoOp FormatHandleUpdate(AtProtoOp last, string lastCid, string handle, string pds, string signingKey, string? kemKey, string? pendingKemKey = null)
    {
        var alsoKnownAs = last.AlsoKnownAs.ToList();
        var current = alsoKnownAs.FindIndex(name => name.StartsWith("at://", StringComparison.Ordinal));
        if (current >= 0)
            alsoKnownAs[current] = EnsureAtProtoPrefix(handle);
        else
            alsoKnownAs.Insert(0, EnsureAtProtoPrefix(handle));

        // Earlier versions published the rotation key as the signing key here, so the right one is put back.
        var methods = new Dictionary<string, string>(last.VerificationMethods);
        if (last.Services.TryGetValue("atproto_pds", out var service) &&
            string.Equals(service.Endpoint.TrimEnd('/'), EnsureHttpPrefix(pds).TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            methods["atproto"] = signingKey;
            // A rotation that is published but not confirmed yet stays.
            if (kemKey is not null && (pendingKemKey is null || methods.GetValueOrDefault(SpaceKem.VerificationMethod) != pendingKemKey))
                methods[SpaceKem.VerificationMethod] = kemKey;
        }

        return new AtProtoOp
        {
            Type = "plc_operation",
            VerificationMethods = methods,
            RotationKeys = last.RotationKeys,
            AlsoKnownAs = [.. alsoKnownAs],
            Services = last.Services,
            Prev = lastCid
        };
    }

    private static string EnsureAtProtoPrefix(string str)
    {
        if (str.StartsWith("at://"))
        {
            return str;
        }
        var stripped = str.Replace("http://", "").Replace("https://", "");
        return $"at://{stripped}";
    }

    private static string EnsureHttpPrefix(string str)
    {
        if (str.StartsWith("http://") || str.StartsWith("https://"))
        {
            return str;
        }
        return $"https://{str}";
    }
}