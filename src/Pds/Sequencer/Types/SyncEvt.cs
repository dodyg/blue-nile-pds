using BlueNilePds.Core.Common;
using PeterO.Cbor;

namespace BlueNilePds.Pds.Sequencer.Types;

public record SyncEvt : ICborEncodable<SyncEvt>
{
    public required string Did { get; init; }

    /// <summary>A CAR file with the current commit as its root and only block.</summary>
    public required byte[] Blocks { get; init; }
    public required string Rev { get; init; }

    public CBORObject ToCborObject()
    {
        var cbor = CBORObject.NewMap();
        cbor.Add("did", Did);
        cbor.Add("blocks", Blocks);
        cbor.Add("rev", Rev);
        return cbor;
    }

    public static SyncEvt FromCborObject(CBORObject cbor) =>
        new() { Did = cbor["did"].AsString(), Blocks = cbor["blocks"].GetByteString(), Rev = cbor["rev"].AsString() };
}

public class TypedSyncEvt : ISeqEvt
{
    public required SyncEvt Evt { get; init; }
    public TypedCommitType Type => TypedCommitType.Sync;
    public required int Seq { get; init; }
    public required DateTime Time { get; init; }
}
