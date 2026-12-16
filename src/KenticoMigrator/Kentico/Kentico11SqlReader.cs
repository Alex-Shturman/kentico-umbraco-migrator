using Dapper;
using Microsoft.Data.SqlClient;

namespace KenticoMigrator.Kentico;

/// <summary>
/// Reads a Kentico 11 database: editable regions come from <c>DocumentContent</c> in the order of the page
/// template, and aliases from <c>CMS_DocumentAlias</c>.
/// </summary>
public sealed class Kentico11SqlReader : KenticoSqlReader
{
    /// <param name="connectionString">Connection string of the Kentico database; the intent is forced to read-only.</param>
    /// <param name="mediaRoot">Folder that contains the media library folders; needed only to open media files.</param>
    /// <param name="culture">The culture to read when the site has more than one; see <see cref="KenticoSqlReader"/>.</param>
    public Kentico11SqlReader(string connectionString, string? mediaRoot = null, TimeProvider? time = null, string? culture = null)
        : base(connectionString, mediaRoot, time, culture)
    {
    }

    /// <inheritdoc />
    protected override string SupportedVersionPrefix => "11.";

    /// <inheritdoc />
    protected override string NodeQuery =>
        """
        SELECT n.NodeID, n.NodeGUID, n.NodeParentID, n.NodeClassID, n.NodeName, n.NodeAlias, n.NodeAliasPath, n.NodeOrder, n.NodeSKUID,
               n.NodeLinkedNodeID,
               d.DocumentID, d.DocumentName, d.DocumentForeignKeyValue, d.DocumentPageTitle, d.DocumentPageDescription, d.DocumentPageKeyWords,
               d.DocumentMenuItemHideInNavigation, d.DocumentShowInSiteMap, d.DocumentCanBePublished, d.DocumentPublishFrom,
               d.DocumentPublishTo, d.DocumentCreatedWhen, d.DocumentModifiedWhen, d.DocumentUrlPath, d.DocumentExtensions,
               d.DocumentContent, d.DocumentPageTemplateID
        FROM CMS_Tree n
        LEFT JOIN CMS_Document d ON d.DocumentNodeID = n.NodeID AND (@Culture IS NULL OR d.DocumentCulture = @Culture)
        WHERE n.NodeSiteID = @SiteId AND (n.NodeLinkedNodeID IS NOT NULL OR d.DocumentID IS NOT NULL)
        ORDER BY n.NodeLevel, n.NodeOrder, n.NodeID
        """;

    /// <inheritdoc />
    protected override string AliasCountQuery =>
        """
        SELECT COUNT(*) FROM CMS_DocumentAlias a JOIN CMS_Tree n ON n.NodeID = a.AliasNodeID
        WHERE n.NodeSiteID = @SiteId AND n.NodeLinkedNodeID IS NULL
          AND (@Culture IS NULL OR ISNULL(a.AliasCulture, N'') = N'' OR a.AliasCulture = @Culture)
        """;

    /// <inheritdoc />
    protected override async Task<Func<NodeRow, IReadOnlyList<EditableRegion>>> ReadRegionParserAsync(SqlConnection connection, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(int PageTemplateID, string? PageTemplateWebParts)>(new CommandDefinition(
            "SELECT PageTemplateID, PageTemplateWebParts FROM CMS_PageTemplate", cancellationToken: ct));
        var templates = rows.ToDictionary(r => r.PageTemplateID, r => EditableRegions.TemplateOrder(r.PageTemplateWebParts, $"id {r.PageTemplateID}"));

        return node =>
        {
            var order = node.DocumentPageTemplateID is { } templateId && templates.TryGetValue(templateId, out var o) ? o : [];
            return EditableRegions.Parse(node.DocumentContent, order, node.NodeAliasPath);
        };
    }

    /// <inheritdoc />
    /// <remarks>An alias without a culture applies to every culture.</remarks>
    protected override async Task<IReadOnlyList<SourceAlias>> ReadAliasesAsync(SqlConnection connection, int siteId, string? culture, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<AliasRow>(new CommandDefinition(
            """
            SELECT a.AliasNodeID, a.AliasURLPath, a.AliasWildcardRule
            FROM CMS_DocumentAlias a
            JOIN CMS_Tree n ON n.NodeID = a.AliasNodeID
            WHERE n.NodeSiteID = @siteId AND n.NodeLinkedNodeID IS NULL
              AND (@culture IS NULL OR ISNULL(a.AliasCulture, N'') = N'' OR a.AliasCulture = @culture)
            ORDER BY a.AliasNodeID, a.AliasID
            """, new { siteId, culture }, cancellationToken: ct));

        // An alias without a path can only be a pure wildcard rule; keep the rule text as its path.
        return rows.Select(r =>
        {
            var path = r.AliasURLPath ?? r.AliasWildcardRule ?? string.Empty;
            var wildcard = !string.IsNullOrWhiteSpace(r.AliasWildcardRule) || path.Contains('{');
            return new SourceAlias(r.AliasNodeID, path, wildcard);
        }).ToList();
    }

    private sealed record AliasRow(int AliasNodeID, string? AliasURLPath, string? AliasWildcardRule);
}
