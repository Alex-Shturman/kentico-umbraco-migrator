using Dapper;
using Microsoft.Data.SqlClient;

namespace KenticoMigrator.Kentico;

/// <summary>
/// Reads a Kentico Xperience 13 database. Differences from Kentico 11:
/// editable text comes from the Page Builder JSON (<c>DocumentPageBuilderWidgets</c>), the page URL from
/// <c>CMS_PageUrlPath</c>, and the old URLs from <c>CMS_PageFormerUrlPath</c> and <c>CMS_AlternativeUrl</c>.
/// "Show in menu" becomes the inverse of "hide in navigation"; a page is in the sitemap when its page type has URLs.
/// </summary>
public sealed class Kentico13SqlReader : KenticoSqlReader
{
    private readonly IReadOnlyDictionary<string, string> _textWidgets;

    /// <param name="connectionString">Connection string of the Kentico database; the intent is forced to read-only.</param>
    /// <param name="mediaRoot">Folder that contains the media library folders; needed only to open media files.</param>
    /// <param name="textWidgets">Page Builder widget type → property that holds its HTML; see <see cref="PageBuilderWidgets.Parse"/>.</param>
    /// <param name="culture">The culture to read when the site has more than one; see <see cref="KenticoSqlReader"/>.</param>
    public Kentico13SqlReader(
        string connectionString,
        string? mediaRoot = null,
        IReadOnlyDictionary<string, string>? textWidgets = null,
        TimeProvider? time = null,
        string? culture = null)
        : base(connectionString, mediaRoot, time, culture)
    {
        _textWidgets = textWidgets ?? new Dictionary<string, string>();
    }

    /// <inheritdoc />
    protected override string SupportedVersionPrefix => "13.";

    // The columns keep the Kentico 11 names so both readers share one row type.
    /// <inheritdoc />
    protected override string NodeQuery =>
        """
        SELECT n.NodeID, n.NodeGUID, n.NodeParentID, n.NodeClassID, n.NodeName, n.NodeAlias, n.NodeAliasPath, n.NodeOrder, n.NodeSKUID,
               n.NodeLinkedNodeID,
               d.DocumentID, d.DocumentName, d.DocumentForeignKeyValue, d.DocumentPageTitle, d.DocumentPageDescription, d.DocumentPageKeyWords,
               CAST(CASE WHEN d.DocumentID IS NULL THEN NULL WHEN d.DocumentShowInMenu = 1 THEN 0 ELSE 1 END AS bit) AS DocumentMenuItemHideInNavigation,
               CAST(CASE WHEN d.DocumentID IS NULL THEN NULL ELSE c.ClassHasURL END AS bit) AS DocumentShowInSiteMap,
               d.DocumentCanBePublished, d.DocumentPublishFrom, d.DocumentPublishTo, d.DocumentCreatedWhen, d.DocumentModifiedWhen,
               u.PageUrlPathUrlPath AS DocumentUrlPath,
               CAST(NULL AS nvarchar(100)) AS DocumentExtensions,
               d.DocumentPageBuilderWidgets AS DocumentContent,
               CAST(NULL AS int) AS DocumentPageTemplateID
        FROM CMS_Tree n
        JOIN CMS_Class c ON c.ClassID = n.NodeClassID
        LEFT JOIN CMS_Document d ON d.DocumentNodeID = n.NodeID AND (@Culture IS NULL OR d.DocumentCulture = @Culture)
        OUTER APPLY (
            SELECT TOP 1 p.PageUrlPathUrlPath
            FROM CMS_PageUrlPath p
            WHERE p.PageUrlPathNodeID = n.NodeID AND p.PageUrlPathCulture = d.DocumentCulture
            ORDER BY p.PageUrlPathID) u
        WHERE n.NodeSiteID = @SiteId AND (n.NodeLinkedNodeID IS NOT NULL OR d.DocumentID IS NOT NULL)
        ORDER BY n.NodeLevel, n.NodeOrder, n.NodeID
        """;

    /// <inheritdoc />
    protected override string AliasCountQuery =>
        """
        SELECT
            (SELECT COUNT(*) FROM CMS_PageFormerUrlPath f JOIN CMS_Tree n ON n.NodeID = f.PageFormerUrlPathNodeID
             WHERE n.NodeSiteID = @SiteId AND n.NodeLinkedNodeID IS NULL
               AND (@Culture IS NULL OR f.PageFormerUrlPathCulture = @Culture))
          + (SELECT COUNT(*) FROM CMS_AlternativeUrl a
             JOIN CMS_Document d ON d.DocumentID = a.AlternativeUrlDocumentID
             JOIN CMS_Tree n ON n.NodeID = d.DocumentNodeID
             WHERE n.NodeSiteID = @SiteId AND n.NodeLinkedNodeID IS NULL
               AND (@Culture IS NULL OR d.DocumentCulture = @Culture))
        """;

    /// <inheritdoc />
    protected override Task<Func<NodeRow, IReadOnlyList<EditableRegion>>> ReadRegionParserAsync(SqlConnection connection, CancellationToken ct) =>
        Task.FromResult<Func<NodeRow, IReadOnlyList<EditableRegion>>>(
            node => PageBuilderWidgets.Parse(node.DocumentContent, _textWidgets, node.NodeAliasPath));

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<SourceAlias>> ReadAliasesAsync(SqlConnection connection, int siteId, string? culture, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(int NodeId, string Path)>(new CommandDefinition(
            """
            SELECT n.NodeID, f.PageFormerUrlPathUrlPath
            FROM CMS_PageFormerUrlPath f
            JOIN CMS_Tree n ON n.NodeID = f.PageFormerUrlPathNodeID
            WHERE n.NodeSiteID = @siteId AND n.NodeLinkedNodeID IS NULL
              AND (@culture IS NULL OR f.PageFormerUrlPathCulture = @culture)
            UNION ALL
            SELECT n.NodeID, a.AlternativeUrlUrl
            FROM CMS_AlternativeUrl a
            JOIN CMS_Document d ON d.DocumentID = a.AlternativeUrlDocumentID
            JOIN CMS_Tree n ON n.NodeID = d.DocumentNodeID
            WHERE n.NodeSiteID = @siteId AND n.NodeLinkedNodeID IS NULL
              AND (@culture IS NULL OR d.DocumentCulture = @culture)
            """, new { siteId, culture }, cancellationToken: ct));

        // Kentico keeps alternative URLs without the leading slash; neither table has wildcard rules.
        return rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Path))
            .Select(r => new SourceAlias(r.NodeId, r.Path.StartsWith('/') ? r.Path : "/" + r.Path, false))
            .OrderBy(a => a.NodeId).ThenBy(a => a.UrlPath, StringComparer.Ordinal)
            .ToList();
    }
}
