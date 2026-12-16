namespace KenticoMigrator.Kentico;

/// <summary>
/// The source cannot be read as configured: an unsupported version, more than one site or culture, a page type or table the
/// profile names but the database lacks, a missing media root. The message is built only from versions, counts, culture codes,
/// class, table and column names and paths, never from field content, so reports and the console may show it as it is (FR-028).
/// It derives from <see cref="InvalidOperationException"/> so that, for one media file, it stays an item failure.
/// </summary>
public sealed class SourceSetupException(string message) : InvalidOperationException(message);
