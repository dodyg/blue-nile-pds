using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Pds.AccountManager.Db;

[Table("space_attestation_replay")]
[PrimaryKey(nameof(ClientId), nameof(TokenId))]
[Index(nameof(Expires))]
public sealed class SpaceAttestationReplay
{
    public required string ClientId { get; init; }
    public required string TokenId { get; init; }
    public required long Expires { get; init; }
}
