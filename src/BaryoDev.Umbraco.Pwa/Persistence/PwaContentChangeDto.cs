using NPoco;
using Umbraco.Cms.Infrastructure.Persistence.DatabaseAnnotations;

namespace BaryoDev.Umbraco.Pwa.Persistence;

/// <summary>
/// One row per published page, recording when it was last published. It is what the changes
/// endpoint answers from, so an anonymous request never has to scan the content tree.
/// </summary>
/// <remarks>
/// Holds a node key and a time, nothing else and nothing about any visitor. It is a list of
/// candidates: every rule for listing a page is checked live at request time. Rows go when the page
/// is unpublished, trashed or deleted, and when they are older than the retention window.
/// </remarks>
[TableName(TableName)]
[PrimaryKey(nameof(Id), AutoIncrement = true)]
[ExplicitColumns]
internal class PwaContentChangeDto
{
    internal const string TableName = "BaryoDevPwaContentChange";

    [PrimaryKeyColumn(AutoIncrement = true)]
    [Column("id")]
    public int Id { get; set; }

    [Column("nodeKey")]
    [Index(IndexTypes.UniqueNonClustered, Name = "IX_BaryoDevPwaContentChange_nodeKey")]
    public Guid NodeKey { get; set; }

    /// <summary>When the node was last published, UTC.</summary>
    [Column("publishedAt")]
    [Index(IndexTypes.NonClustered, Name = "IX_BaryoDevPwaContentChange_publishedAt")]
    public DateTime PublishedAt { get; set; }
}
