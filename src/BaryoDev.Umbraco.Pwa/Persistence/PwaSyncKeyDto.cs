using NPoco;
using Umbraco.Cms.Infrastructure.Persistence.DatabaseAnnotations;

namespace BaryoDev.Umbraco.Pwa.Persistence;

/// <summary>
/// One row per form submission key that has been claimed. It is what lets a replayed submission be
/// recognised as a duplicate.
/// </summary>
/// <remarks>
/// Holds the SHA-256 of a key the browser generated and the time the row may be deleted, nothing
/// else. No submitted values, no outcome, no device id, no form id and nothing about any visitor.
/// </remarks>
[TableName(TableName)]
[PrimaryKey(nameof(KeyHash), AutoIncrement = false)]
[ExplicitColumns]
internal class PwaSyncKeyDto
{
    internal const string TableName = "BaryoDevPwaSyncKey";

    /// <summary>Lowercase hex SHA-256 of the client's key, always 64 characters.</summary>
    [PrimaryKeyColumn(AutoIncrement = false)]
    [Column("keyHash")]
    [Length(64)]
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>When the row may be deleted, UTC.</summary>
    [Column("expiresAt")]
    [Index(IndexTypes.NonClustered, Name = "IX_BaryoDevPwaSyncKey_expiresAt")]
    public DateTime ExpiresAt { get; set; }
}
