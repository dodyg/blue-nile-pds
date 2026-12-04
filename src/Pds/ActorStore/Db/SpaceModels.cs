using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Pds.ActorStore.Db;

[Table("space_credential_revocation")]
[PrimaryKey(nameof(Space), nameof(CredentialId))]
[Index(nameof(Expires))]
public sealed class SpaceCredentialRevocation
{
    public required string Space { get; init; }
    public required string CredentialId { get; init; }
    public required long Expires { get; init; }
}

[Table("space_repo")]
public sealed class SpaceRepo
{
    public required string Space { get; init; }
    public required string Rev { get; set; }
    public required byte[] HashState { get; set; }
}

[Table("space_record")]
public sealed class SpaceRecord
{
    public required string Space { get; init; }
    public required string Collection { get; init; }
    public required string Rkey { get; init; }
    public required string Cid { get; set; }
    public required byte[] Content { get; set; }
    public required string Rev { get; set; }
}

[Table("space_record_blob")]
public sealed class SpaceRecordBlob
{
    public required string Space { get; init; }
    public required string Collection { get; init; }
    public required string Rkey { get; init; }
    public required string BlobCid { get; init; }
}

[Table("space_repo_op")]
public sealed class SpaceRepoOp
{
    public required string Space { get; init; }
    public required string Rev { get; init; }
    public required int Index { get; init; }
    public required string Collection { get; init; }
    public required string Rkey { get; init; }
    public string? PreviousCid { get; init; }
    public string? Cid { get; init; }
}

[Table("space_writer_notification")]
[Index(nameof(NextAttempt))]
public sealed class SpaceWriterNotification
{
    public required string Space { get; init; }
    public required string Rev { get; init; }
    public required byte[] Digest { get; init; }
    public int Attempts { get; set; }
    public long NextAttempt { get; set; }
}
