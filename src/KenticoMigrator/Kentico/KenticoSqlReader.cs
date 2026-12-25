using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace KenticoMigrator.Kentico;

/// <summary>
/// Reads a Kentico database through SQL: the parts that Kentico 11 and Kentico Xperience 13 share.
/// <see cref="Kentico11SqlReader"/> and <see cref="Kentico13SqlReader"/> add what differs (the document query,
/// editable regions and aliases). Read-only: only SELECT statements, and the connection string carries
/// <c>ApplicationIntent=ReadOnly</c>. See contracts/kentico-reader.md.
/// </summary>
public abstract partial class KenticoSqlReader : IKenticoReader
{
    private const string DocumentPageTypeFlag = "ClassIsDocumentType";

    private static readonly string[] SkuColumns = ["SKUNumber", "SKUPrice", "SKURetailPrice", "SKUAvailableItems", "SKUEnabled"];

    private readonly string _connectionString;
    private readonly string? _mediaRoot;
    private readonly string? _culture;
    private readonly TimeProvider _time;

    /// <param name="connectionString">Connection string of the Kentico database; the intent is forced to read-only.</param>
    /// <param name="mediaRoot">Folder that contains the media library folders; needed only to open media files.</param>
    /// <param name="culture">
    /// The culture to read (for example <c>en-US</c>) when the site has more than one; null reads a single-culture site.
    /// </param>
    protected KenticoSqlReader(string connectionString, string? mediaRoot = null, TimeProvider? time = null, string? culture = null)
    {
        _connectionString = ReadOnlyConnectionString(connectionString);
        _mediaRoot = string.IsNullOrWhiteSpace(mediaRoot) ? null : mediaRoot;
        _culture = string.IsNullOrWhiteSpace(culture) ? null : culture.Trim();
        _time = time ?? TimeProvider.System;
    }

    /// <summary><c>CMSDBVersion</c> must start with this prefix, for example <c>11.</c>.</summary>
    protected abstract string SupportedVersionPrefix { get; }

    /// <summary>
    /// Selects the site's nodes (linked nodes included) with their documents. Every reader returns the same columns
    /// (<see cref="NodeRow"/>); a version that lacks a column returns a value with the same meaning or NULL.
    /// The query takes the parameters <c>@SiteId</c> and <c>@Culture</c> (null: the site's only culture); a node without a
    /// document in that culture is left out.
    /// </summary>
    protected abstract string NodeQuery { get; }

    /// <summary>Counts the aliases of the site's (not linked) nodes in the culture; takes <c>@SiteId</c> and <c>@Culture</c>.</summary>
    protected abstract string AliasCountQuery { get; }

    /// <summary>Returns the function that turns a node's <c>DocumentContent</c> column into editable regions.</summary>
    protected abstract Task<Func<NodeRow, IReadOnlyList<EditableRegion>>> ReadRegionParserAsync(SqlConnection connection, CancellationToken ct);

    /// <summary>Reads the aliases (other URLs) of the site's nodes in the culture (null: the site's only culture).</summary>
    protected abstract Task<IReadOnlyList<SourceAlias>> ReadAliasesAsync(SqlConnection connection, int siteId, string? culture, CancellationToken ct);

    /// <summary>Returns the connection string with <c>ApplicationIntent=ReadOnly</c>.</summary>
    public static string ReadOnlyConnectionString(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString) { ApplicationIntent = ApplicationIntent.ReadOnly }.ConnectionString;

    /// <inheritdoc />
    public async Task<SourceSite> ReadAsync(IReadOnlyCollection<string> unlinkedRowClasses, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);

        var site = await ReadScopeAsync(connection, ct);
        var version = site.Version;

        var classes = await ReadClassesAsync(connection, unlinkedRowClasses, ct);
        var regionsOf = await ReadRegionParserAsync(connection, ct);
        var skus = await ReadSkusAsync(connection, ct);

        // Every coupled table is read once; documents and unlinked rows both use these rows.
        var coupled = await ReadCoupledRowsAsync(connection, classes.Values, ct);

        // Linked nodes are returned too (without content); a node that is not linked must have a document.
        var nodes = (await connection.QueryAsync<NodeRow>(new CommandDefinition(
            NodeQuery, new { site.SiteId, site.Culture }, cancellationToken: ct))).ToList();

        var documents = nodes.Select(node => ToDocument(node, classes, regionsOf, skus, coupled)).ToList();

        var unlinked = await ReadUnlinkedRowsAsync(connection, site.SiteId, classes, coupled, unlinkedRowClasses, ct);
        var pageTypes = classes.Values
            .Select(c => new SourcePageType(c.ClassName, c.Fields))
            .OrderBy(t => t.ClassName, StringComparer.Ordinal)
            .ToList();

        var attachments = await ReadAttachmentsAsync(connection, nodes, documents, classes, ct);
        var mediaFiles = await ReadMediaFilesAsync(connection, site.SiteId, ct);

        var aliases = await ReadAliasesAsync(connection, site.SiteId, site.Culture, ct);

        return new SourceSite(site.SiteName, version, pageTypes, documents, attachments, aliases, mediaFiles, unlinked)
        {
            Culture = site.Culture,
            PagesOnlyInOtherCultures = await CountPagesOnlyInOtherCulturesAsync(connection, site, ct),
            Hosts = await ReadHostsAsync(connection, site.SiteId, ct),
        };
    }

    /// <inheritdoc />
    /// <remarks>The binary is buffered in memory: one attachment at a time, never the whole table.</remarks>
    public async Task<Stream> OpenAttachmentAsync(Guid attachmentGuid, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        // The GUID is expected to be unique; ORDER BY keeps the pick deterministic if a database ever repeats one.
        await using var command = new SqlCommand(
            "SELECT TOP 1 AttachmentBinary FROM CMS_Attachment WHERE AttachmentGUID = @guid ORDER BY AttachmentID", connection);
        command.Parameters.AddWithValue("@guid", attachmentGuid);

        await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct);
        if (!await reader.ReadAsync(ct) || await reader.IsDBNullAsync(0, ct))
        {
            throw new FileNotFoundException($"Attachment {attachmentGuid} has no binary in the database.");
        }

        var buffer = new MemoryStream();
        await using (var source = reader.GetStream(0))
        {
            await source.CopyToAsync(buffer, ct);
        }

        buffer.Position = 0;
        return buffer;
    }

    /// <inheritdoc />
    public Task<Stream> OpenMediaFileAsync(SourceMediaFile file, CancellationToken ct)
    {
        if (_mediaRoot is null)
        {
            throw new SourceSetupException(
                "No media root is configured (Kentico:MediaRoot or mediaRoot in the profile); media library files cannot be opened.");
        }

        var path = MediaPaths.Resolve(_mediaRoot, file);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Media file '{file.LibraryFolder}/{file.FilePath}' not found under the media root.", path);
        }

        return Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true));
    }

    /// <inheritdoc />
    public async Task<SourceCounts> CountAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);

        // Same checks and the same scope as ReadAsync, so the counts match what the read returns.
        var site = await ReadScopeAsync(connection, ct);
        var args = new { site.SiteId, site.Culture };

        var perClass = await connection.QueryAsync<(string ClassName, int Count)>(new CommandDefinition(
            """
            SELECT c.ClassName, COUNT(*)
            FROM CMS_Tree n
            JOIN CMS_Class c ON c.ClassID = n.NodeClassID
            LEFT JOIN CMS_Document d ON d.DocumentNodeID = n.NodeID AND (@Culture IS NULL OR d.DocumentCulture = @Culture)
            WHERE n.NodeSiteID = @SiteId AND (n.NodeLinkedNodeID IS NOT NULL OR d.DocumentID IS NOT NULL)
            GROUP BY c.ClassName
            """, args, cancellationToken: ct));

        var attachments = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            """
            SELECT COUNT(*)
            FROM CMS_Attachment a
            JOIN CMS_Document d ON d.DocumentID = a.AttachmentDocumentID
            JOIN CMS_Tree n ON n.NodeID = d.DocumentNodeID
            WHERE n.NodeSiteID = @SiteId AND n.NodeLinkedNodeID IS NULL AND (@Culture IS NULL OR d.DocumentCulture = @Culture)
            """, args, cancellationToken: ct));
        var mediaFiles = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            """
            SELECT COUNT(*) FROM Media_File f JOIN Media_Library l ON l.LibraryID = f.FileLibraryID WHERE l.LibrarySiteID = @SiteId
            """, args, cancellationToken: ct));
        var aliases = await connection.ExecuteScalarAsync<int>(new CommandDefinition(AliasCountQuery, args, cancellationToken: ct));

        return new SourceCounts(perClass.ToDictionary(r => r.ClassName, r => r.Count), attachments, mediaFiles, aliases);
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Reads <c>CMSDBVersion</c> (the global value first); "unknown" when the setting is missing.</summary>
    public static async Task<string> ReadDatabaseVersionAsync(SqlConnection connection, CancellationToken ct) =>
        await connection.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT TOP 1 KeyValue FROM CMS_SettingsKey WHERE KeyName = N'CMSDBVersion' ORDER BY CASE WHEN SiteID IS NULL THEN 0 ELSE 1 END",
            cancellationToken: ct)) ?? "unknown";

    private async Task<string> ReadVersionAsync(SqlConnection connection, CancellationToken ct)
    {
        var version = await ReadDatabaseVersionAsync(connection, ct);

        if (!version.StartsWith(SupportedVersionPrefix, StringComparison.Ordinal))
        {
            throw new SourceSetupException($"Kentico {version} is not supported; this reader supports {SupportedVersionPrefix}x");
        }

        return version;
    }

    /// <summary>
    /// Version check, the single-site check and the culture choice (the cultures are the distinct <c>DocumentCulture</c>
    /// values; the <c>CMSDefaultCultureCode</c> setting is not used). A site with more than one culture is read only when a
    /// culture is configured; the configured culture must have pages. Both <see cref="ReadAsync"/> and
    /// <see cref="CountAsync"/> start here.
    /// </summary>
    private async Task<SiteScope> ReadScopeAsync(SqlConnection connection, CancellationToken ct)
    {
        var version = await ReadVersionAsync(connection, ct);

        var sites = (await connection.QueryAsync<(int SiteId, string SiteName)>(new CommandDefinition(
            "SELECT SiteID, SiteName FROM CMS_Site ORDER BY SiteID", cancellationToken: ct))).ToList();
        var cultures = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT DocumentCulture FROM CMS_Document ORDER BY DocumentCulture", cancellationToken: ct))).ToList();

        if (sites.Count != 1)
        {
            throw new SourceSetupException($"Only one site is supported; found {sites.Count} sites.");
        }

        return new SiteScope(version, sites[0].SiteId, sites[0].SiteName, ChooseCulture(cultures, _culture));
    }

    /// <summary>
    /// The culture to read: null for a site with one culture and none configured, otherwise the configured culture in the
    /// database's spelling. Throws <see cref="SourceSetupException"/> when the site has several cultures and none is
    /// configured, or the configured one has no pages.
    /// </summary>
    public static string? ChooseCulture(IReadOnlyList<string> cultures, string? configured)
    {
        var list = string.Join(", ", cultures);
        if (configured is null)
        {
            return cultures.Count <= 1
                ? null
                : throw new SourceSetupException(
                    $"The site has {cultures.Count} cultures ({list}); set \"culture\" in the profile to the one to migrate.");
        }

        return cultures.FirstOrDefault(c => c.Equals(configured, StringComparison.OrdinalIgnoreCase))
            ?? throw new SourceSetupException(
                $"Culture '{configured}' from the profile has no pages; the site has {(cultures.Count == 0 ? "none" : list)}.");
    }

    /// <summary>Pages (not linked nodes) of the site that have a document in another culture but none in the chosen one.</summary>
    private static async Task<int> CountPagesOnlyInOtherCulturesAsync(SqlConnection connection, SiteScope site, CancellationToken ct) =>
        site.Culture is null
            ? 0
            : await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                """
                SELECT COUNT(*) FROM CMS_Tree n
                WHERE n.NodeSiteID = @SiteId AND n.NodeLinkedNodeID IS NULL
                  AND EXISTS (SELECT 1 FROM CMS_Document d WHERE d.DocumentNodeID = n.NodeID)
                  AND NOT EXISTS (SELECT 1 FROM CMS_Document d WHERE d.DocumentNodeID = n.NodeID AND d.DocumentCulture = @Culture)
                """, new { site.SiteId, site.Culture }, cancellationToken: ct));

    /// <summary>Page types used by at least one node, plus those named in the profile.</summary>
    private static async Task<Dictionary<int, ClassInfo>> ReadClassesAsync(
        SqlConnection connection, IReadOnlyCollection<string> unlinkedRowClasses, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<ClassRow>(new CommandDefinition(
            $"""
            SELECT c.ClassID, c.ClassName, c.ClassTableName, c.ClassIsCoupledClass, c.ClassFormDefinition,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM CMS_Tree n WHERE n.NodeClassID = c.ClassID) THEN 1 ELSE 0 END AS bit) AS IsUsedByNodes
            FROM CMS_Class c
            WHERE c.{DocumentPageTypeFlag} = 1
            """, cancellationToken: ct));

        var all = rows.ToList();

        // A class named in the profile must exist and have a table, otherwise its rows cannot be read.
        foreach (var name in unlinkedRowClasses)
        {
            var match = all.FirstOrDefault(r => r.ClassName.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new SourceSetupException($"Page type '{name}' (unlinked rows in the profile) was not found in the Kentico database.");
            if (!match.ClassIsCoupledClass || string.IsNullOrWhiteSpace(match.ClassTableName))
            {
                throw new SourceSetupException($"Page type '{name}' (unlinked rows in the profile) has no coupled table.");
            }
        }

        var wanted = new HashSet<string>(unlinkedRowClasses, StringComparer.OrdinalIgnoreCase);
        return all
            .Where(r => r.IsUsedByNodes || wanted.Contains(r.ClassName))
            .ToDictionary(
                r => r.ClassID,
                r =>
                {
                    var form = FormDefinition.ParseForm(r.ClassFormDefinition);
                    return new ClassInfo(
                        r.ClassID,
                        r.ClassName,
                        r.ClassTableName,
                        r.ClassIsCoupledClass && !string.IsNullOrWhiteSpace(r.ClassTableName),
                        form.Fields,
                        form.PrimaryKey,
                        r.IsUsedByNodes);
                });
    }

    private static async Task<Dictionary<int, IReadOnlyDictionary<string, object?>>> ReadSkusAsync(SqlConnection connection, CancellationToken ct)
    {
        var rows = await connection.QueryAsync(new CommandDefinition(
            $"SELECT SKUID, {string.Join(", ", SkuColumns)} FROM COM_SKU", cancellationToken: ct));

        return rows.Cast<IDictionary<string, object?>>().ToDictionary(
            row => (int)row["SKUID"]!,
            row => (IReadOnlyDictionary<string, object?>)SkuColumns.ToDictionary(c => c, c => row[c]));
    }

    /// <summary>Rows of every coupled table, keyed by class id and primary key value.</summary>
    private static async Task<Dictionary<int, Dictionary<int, IReadOnlyDictionary<string, object?>>>> ReadCoupledRowsAsync(
        SqlConnection connection, IEnumerable<ClassInfo> classes, CancellationToken ct)
    {
        var result = new Dictionary<int, Dictionary<int, IReadOnlyDictionary<string, object?>>>();
        foreach (var info in classes.Where(c => c.IsCoupled))
        {
            result[info.ClassId] = await ReadRowsAsync(connection, info, ct);
        }

        return result;
    }

    private static async Task<Dictionary<int, IReadOnlyDictionary<string, object?>>> ReadRowsAsync(
        SqlConnection connection, ClassInfo info, CancellationToken ct)
    {
        // The table name comes from the database itself; allow a plain identifier only, then quote it.
        var table = QuoteIdentifier(info.TableName!);
        var keyColumn = info.PrimaryKey ?? throw new SourceSetupException($"Page type {info.ClassName} has no primary key field.");
        // Attachment group fields have no column in the table.
        var columns = info.Fields.Where(f => f.DataType != "docattachments").Select(f => f.Column).ToList();

        // Read the table's own column names first: SQL Server names are case-insensitive, the form
        // definition may spell them differently, and only the mapped columns plus the key are selected.
        var actual = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@table)", new { table }, cancellationToken: ct));
        var wanted = columns.Prepend(keyColumn).ToList();
        var resolved = CoupledColumns.Resolve(info.ClassName, info.TableName!, wanted, actual);

        var select = string.Join(", ", resolved.Select(name => $"[{name.Replace("]", "]]")}]"));
        var rows = await connection.QueryAsync(new CommandDefinition($"SELECT {select} FROM {table}", cancellationToken: ct));

        var map = new Dictionary<int, IReadOnlyDictionary<string, object?>>();
        foreach (var row in rows.Cast<IDictionary<string, object?>>())
        {
            var id = (int)row[resolved[0]]!;
            // Index 0 is the key; the values keep the form definition's column names.
            map[id] = columns.Select((c, i) => (Column: c, Value: row[resolved[i + 1]])).ToDictionary(x => x.Column, x => x.Value);
        }

        return map;
    }

    /// <summary>
    /// Rows of the requested classes that no document of the site points at, in any culture (rows were read once, with the
    /// documents). A row behind a page in another culture is a page's row, not an unlinked one.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<SourceRow>>> ReadUnlinkedRowsAsync(
        SqlConnection connection,
        int siteId,
        Dictionary<int, ClassInfo> classes,
        Dictionary<int, Dictionary<int, IReadOnlyDictionary<string, object?>>> coupled,
        IReadOnlyCollection<string> requested,
        CancellationToken ct)
    {
        var result = new Dictionary<string, IReadOnlyList<SourceRow>>(StringComparer.OrdinalIgnoreCase);
        var wanted = classes.Values.Where(c => c.IsCoupled && requested.Contains(c.ClassName, StringComparer.OrdinalIgnoreCase)).ToList();
        if (wanted.Count == 0)
        {
            return result;
        }

        var keys = (await connection.QueryAsync<(int ClassId, int Key)>(new CommandDefinition(
            """
            SELECT n.NodeClassID, d.DocumentForeignKeyValue
            FROM CMS_Document d
            JOIN CMS_Tree n ON n.NodeID = d.DocumentNodeID
            WHERE n.NodeSiteID = @siteId AND d.DocumentForeignKeyValue IS NOT NULL
            """, new { siteId }, cancellationToken: ct))).ToList();

        foreach (var info in wanted)
        {
            var linked = keys.Where(k => k.ClassId == info.ClassId).Select(k => k.Key).ToHashSet();

            result[info.ClassName] = coupled[info.ClassId]
                .Where(r => !linked.Contains(r.Key))
                .OrderBy(r => r.Key)
                .Select(r => new SourceRow(r.Key, r.Value))
                .ToList();
        }

        return result;
    }

    /// <summary>Current attachments of the site's documents, with the field each one belongs to.</summary>
    private static async Task<IReadOnlyList<SourceAttachment>> ReadAttachmentsAsync(
        SqlConnection connection,
        List<NodeRow> nodes,
        List<SourceDocument> documents,
        Dictionary<int, ClassInfo> classes,
        CancellationToken ct)
    {
        var rows = await connection.QueryAsync<AttachmentRow>(new CommandDefinition(
            """
            SELECT AttachmentGUID, AttachmentDocumentID, AttachmentName, AttachmentExtension, AttachmentMimeType,
                   AttachmentIsUnsorted, AttachmentOrder, AttachmentGroupGUID
            FROM CMS_Attachment
            WHERE AttachmentDocumentID IS NOT NULL
            """, cancellationToken: ct));

        // Linked nodes own no attachments; the originals keep them.
        var ownerByDocument = nodes
            .Select((n, i) => (Node: n, Document: documents[i]))
            .Where(x => x.Node.NodeLinkedNodeID is null && x.Node.DocumentID is not null)
            .ToDictionary(x => x.Node.DocumentID!.Value);
        var result = new List<SourceAttachment>();
        foreach (var row in rows)
        {
            // Attachments of documents that are not read (linked nodes, other sites) are skipped.
            if (!ownerByDocument.TryGetValue(row.AttachmentDocumentID, out var owner))
            {
                continue;
            }

            // Group fields match AttachmentGroupGUID to the field guid; file fields hold the attachment guid.
            var fields = classes[owner.Node.NodeClassID].Fields;
            var column = row.AttachmentGroupGUID is { } group
                ? fields.FirstOrDefault(f => f.DataType == "docattachments" && f.FieldGuid == group)?.Column
                : fields.FirstOrDefault(f => f.DataType == "file"
                    && owner.Document.Fields.TryGetValue(f.Column, out var value) && value is Guid g && g == row.AttachmentGUID)?.Column;

            result.Add(new SourceAttachment(
                row.AttachmentGUID,
                owner.Node.NodeID,
                row.AttachmentName,
                NormalizeExtension(row.AttachmentExtension),
                row.AttachmentMimeType,
                column,
                row.AttachmentIsUnsorted ?? false,
                row.AttachmentOrder ?? 0));
        }

        return result.OrderBy(a => a.NodeId).ThenBy(a => a.Order).ThenBy(a => a.FileName, StringComparer.Ordinal).ToList();
    }

    private static async Task<IReadOnlyList<SourceMediaFile>> ReadMediaFilesAsync(SqlConnection connection, int siteId, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<MediaFileRow>(new CommandDefinition(
            """
            SELECT f.FileGUID, l.LibraryName, l.LibraryFolder, f.FilePath, f.FileName, f.FileExtension, f.FileMimeType
            FROM Media_File f
            JOIN Media_Library l ON l.LibraryID = f.FileLibraryID
            WHERE l.LibrarySiteID = @siteId
            ORDER BY l.LibraryName, f.FilePath
            """, new { siteId }, cancellationToken: ct));

        // Kentico stores the file name without its extension; the reader returns the name as it is on disk.
        return rows.Select(r => new SourceMediaFile(
            r.FileGUID,
            r.LibraryName,
            r.LibraryFolder,
            r.FilePath.Replace('\\', '/'),
            r.FileName + r.FileExtension,
            NormalizeExtension(r.FileExtension),
            r.FileMimeType)).ToList();
    }

    /// <summary>
    /// The site's host names. Kentico 11 and 13 keep different columns in <c>CMS_SiteDomainAlias</c> (13 has a presentation URL, 11 a
    /// start page), so the rows are read as they are and a column that is not there is skipped.
    /// </summary>
    private static async Task<IReadOnlyList<SourceHost>> ReadHostsAsync(SqlConnection connection, int siteId, CancellationToken ct)
    {
        var rows = new List<IDictionary<string, object?>>();
        rows.AddRange((await connection.QueryAsync(new CommandDefinition(
            "SELECT * FROM CMS_Site WHERE SiteID = @siteId", new { siteId }, cancellationToken: ct))).Cast<IDictionary<string, object?>>());

        var hasAliases = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT CASE WHEN OBJECT_ID(N'CMS_SiteDomainAlias', N'U') IS NULL THEN 0 ELSE 1 END", cancellationToken: ct)) == 1;
        if (hasAliases)
        {
            rows.AddRange((await connection.QueryAsync(new CommandDefinition(
                "SELECT * FROM CMS_SiteDomainAlias WHERE SiteID = @siteId", new { siteId }, cancellationToken: ct))).Cast<IDictionary<string, object?>>());
        }

        return HostNames.From(rows);
    }

    /// <summary>Extensions are returned lower case without the leading dot.</summary>
    private static string NormalizeExtension(string extension) => extension.TrimStart('.').ToLowerInvariant();

    private SourceDocument ToDocument(
        NodeRow node,
        Dictionary<int, ClassInfo> classes,
        Func<NodeRow, IReadOnlyList<EditableRegion>> regionsOf,
        Dictionary<int, IReadOnlyDictionary<string, object?>> skus,
        Dictionary<int, Dictionary<int, IReadOnlyDictionary<string, object?>>> coupled)
    {
        var info = classes[node.NodeClassID];
        var isLinked = node.NodeLinkedNodeID is not null;

        // A linked node carries no content of its own: no fields, regions or SKU.
        IReadOnlyDictionary<string, object?> fields = new Dictionary<string, object?>();
        if (!isLinked && info.IsCoupled && node.DocumentForeignKeyValue is { } foreignKey
            && coupled.TryGetValue(info.ClassId, out var rows) && rows.TryGetValue(foreignKey, out var row))
        {
            fields = row;
        }

        var sku = !isLinked && node.NodeSKUID is { } skuId && skus.TryGetValue(skuId, out var s) ? s : null;
        var regions = isLinked ? [] : regionsOf(node);

        return new SourceDocument(
            node.NodeGUID,
            node.NodeID,
            node.NodeParentID,
            info.ClassName,
            node.DocumentName ?? node.NodeName,
            node.NodeAlias,
            node.NodeAliasPath,
            node.NodeOrder ?? 0,
            PublishWindow.IsPublished(node.DocumentCanBePublished ?? false, node.DocumentPublishFrom, node.DocumentPublishTo, _time),
            node.DocumentPublishFrom,
            node.DocumentPublishTo,
            node.DocumentMenuItemHideInNavigation ?? false,
            node.DocumentShowInSiteMap ?? false,
            node.DocumentPageTitle,
            node.DocumentPageDescription,
            node.DocumentPageKeyWords,
            node.DocumentCreatedWhen ?? default,
            node.DocumentModifiedWhen ?? default,
            node.DocumentUrlPath,
            node.DocumentExtensions,
            fields,
            regions,
            sku,
            node.NodeLinkedNodeID);
    }

    private static string QuoteIdentifier(string name)
    {
        if (!SafeIdentifier().IsMatch(name))
        {
            throw new InvalidDataException($"Unexpected character in database identifier '{name}'.");
        }

        return $"[{name}]";
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SafeIdentifier();

    private sealed record ClassInfo(
        int ClassId,
        string ClassName,
        string? TableName,
        bool IsCoupled,
        IReadOnlyList<SourceField> Fields,
        string? PrimaryKey,
        bool IsUsedByNodes);

    private sealed record ClassRow(
        int ClassID,
        string ClassName,
        string? ClassTableName,
        bool ClassIsCoupledClass,
        string ClassFormDefinition,
        bool IsUsedByNodes);

    private sealed record AttachmentRow(
        Guid AttachmentGUID,
        int AttachmentDocumentID,
        string AttachmentName,
        string AttachmentExtension,
        string AttachmentMimeType,
        bool? AttachmentIsUnsorted,
        int? AttachmentOrder,
        Guid? AttachmentGroupGUID);

    private sealed record MediaFileRow(
        Guid FileGUID,
        string LibraryName,
        string LibraryFolder,
        string FilePath,
        string FileName,
        string FileExtension,
        string FileMimeType);

    private sealed record SiteScope(string Version, int SiteId, string SiteName, string? Culture);

    /// <summary>
    /// A node with its document, as <see cref="NodeQuery"/> returns it. The document columns are nullable because a
    /// linked node may have no document row. <c>DocumentContent</c> holds what the version keeps the editable text in.
    /// </summary>
    protected sealed record NodeRow(
        int NodeID,
        Guid NodeGUID,
        int? NodeParentID,
        int NodeClassID,
        string NodeName,
        string NodeAlias,
        string NodeAliasPath,
        int? NodeOrder,
        int? NodeSKUID,
        int? NodeLinkedNodeID,
        int? DocumentID,
        string? DocumentName,
        int? DocumentForeignKeyValue,
        string? DocumentPageTitle,
        string? DocumentPageDescription,
        string? DocumentPageKeyWords,
        bool? DocumentMenuItemHideInNavigation,
        bool? DocumentShowInSiteMap,
        bool? DocumentCanBePublished,
        DateTime? DocumentPublishFrom,
        DateTime? DocumentPublishTo,
        DateTime? DocumentCreatedWhen,
        DateTime? DocumentModifiedWhen,
        string? DocumentUrlPath,
        string? DocumentExtensions,
        string? DocumentContent,
        int? DocumentPageTemplateID);
}
