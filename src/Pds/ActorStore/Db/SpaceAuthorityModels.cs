using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Pds.ActorStore.Db;

[Table("space_authority")]
[PrimaryKey(nameof(Space))]
public sealed class SpaceAuthority
{
    public required string Space { get; init; }
    public required string PolicyJson { get; set; }
    public string? Rev { get; set; }
    public bool Deleted { get; set; }
}

[Table("space_member")]
[PrimaryKey(nameof(Space), nameof(Did))]
public sealed class SpaceMember
{
    public required string Space { get; init; }
    public required string Did { get; init; }
    public bool Read { get; set; }
    public bool Write { get; set; }
}

[Table("space_writer")]
[PrimaryKey(nameof(Space), nameof(Did))]
[Index(nameof(Space), nameof(SpaceRev))]
public sealed class SpaceWriter
{
    public required string Space { get; init; }
    public required string Did { get; init; }
    public required string SpaceRev { get; set; }
    public string? RepoRev { get; set; }
    public byte[]? Digest { get; set; }
    public bool Removed { get; set; }
}

[Table("space_registration")]
[PrimaryKey(nameof(Space), nameof(Endpoint), nameof(Token))]
public sealed class SpaceRegistration
{
    public required string Space { get; init; }
    public required string Endpoint { get; init; }
    public required string Token { get; init; }
    public long Expires { get; set; }
    public Guid Version { get; set; }
}

[Table("space_sync_delivery")]
[PrimaryKey(nameof(Space), nameof(Rev), nameof(Endpoint), nameof(Token))]
[Index(nameof(NextAttempt))]
public sealed class SpaceSyncDelivery
{
    public required string Space { get; init; }
    public required string Rev { get; init; }
    public required string Endpoint { get; init; }
    public required string Token { get; init; }
    public required string UpdateJson { get; init; }
    public required bool Deleted { get; init; }
    public int Attempts { get; set; }
    public long NextAttempt { get; set; }
}
