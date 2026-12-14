namespace KenticoMigrator.Kentico;

/// <summary>Picks the reader for the database's Kentico version (<c>CMSDBVersion</c>).</summary>
public static class KenticoReaderFactory
{
    /// <exception cref="NotSupportedException">The database is neither Kentico 11 nor Kentico Xperience 13.</exception>
    public static async Task<KenticoSqlReader> CreateAsync(
        string connectionString,
        string? mediaRoot,
        IReadOnlyDictionary<string, string>? pageBuilderTextWidgets,
        CancellationToken ct)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(KenticoSqlReader.ReadOnlyConnectionString(connectionString));
        await connection.OpenAsync(ct);
        var version = await KenticoSqlReader.ReadDatabaseVersionAsync(connection, ct);

        if (version.StartsWith("11.", StringComparison.Ordinal))
        {
            return new Kentico11SqlReader(connectionString, mediaRoot);
        }

        if (version.StartsWith("13.", StringComparison.Ordinal))
        {
            return new Kentico13SqlReader(connectionString, mediaRoot, pageBuilderTextWidgets);
        }

        throw new NotSupportedException($"Kentico {version} is not supported; this tool reads Kentico 11.x and 13.x");
    }
}
