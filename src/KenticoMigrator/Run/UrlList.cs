using System.Globalization;
using System.Text.RegularExpressions;

namespace KenticoMigrator.Run;

/// <summary>A URL of the old site as the list has it: a path, or an absolute URL. <paramref name="Hits"/> is how often it occurs.</summary>
public sealed record ListedUrl(string Url, int Hits);

/// <summary>
/// Reads old URLs from what a site owner has at hand: a plain list, a Google Search Console export (CSV), an IIS log (W3C) or an
/// access log in the common format. From a log only GET and HEAD requests count that the old site did not answer with an error.
/// </summary>
public static partial class UrlList
{
    // "GET /path HTTP/1.1" 200
    [GeneratedRegex("\"(?<method>[A-Z]+) (?<url>\\S+) HTTP/[0-9.]+\" (?<status>\\d{3})", RegexOptions.CultureInvariant)]
    private static partial Regex AccessLogRegex();

    // The first field of a line, quoted or not, when it is a path or an absolute URL.
    [GeneratedRegex("^\\s*(?:\"(?<url>(?:https?://|/)[^\"]*)\"|(?<url>(?:https?://|/)[^\\s,;\"]*))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FirstFieldRegex();

    // Kentico and ASP.NET serve their own scripts and handlers here; every page view logs some of them.
    private static readonly string[] SystemPaths = ["/CMS", "/App_", "/WebResource.axd", "/ScriptResource.axd"];

    public static IReadOnlyList<ListedUrl> Parse(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var hits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        string[]? fields = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim('\uFEFF', ' ', '\r');
            if (line.StartsWith("#Fields:", StringComparison.OrdinalIgnoreCase))
            {
                fields = line["#Fields:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                continue;
            }

            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var url = fields is not null ? FromW3C(line, fields)
                : AccessLogRegex().Match(line) is { Success: true } request ? FromLog(request.Groups["method"].Value, request.Groups["url"].Value, request.Groups["status"].Value)
                : FirstFieldRegex().Match(line) is { Success: true } first ? first.Groups["url"].Value
                : null;
            if (url is null)
            {
                continue;
            }

            var fragment = url.IndexOf('#', StringComparison.Ordinal);
            url = fragment >= 0 ? url[..fragment] : url;
            if (hits.TryAdd(url, 0))
            {
                order.Add(url);
            }

            hits[url]++;
        }

        return [.. order.Select(u => new ListedUrl(u, hits[u]))];
    }

    private static string? FromW3C(string line, string[] fields)
    {
        var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? Value(string name) => Array.IndexOf(fields, name) is >= 0 and var at && at < values.Length ? values[at] : null;

        // IIS writes a space in the path as "+".
        return Value("cs-uri-stem") is { } stem ? FromLog(Value("cs-method") ?? "GET", stem.Replace("+", "%20", StringComparison.Ordinal), Value("sc-status") ?? "200") : null;
    }

    // A query string in a log is mostly tracking and searches, and redirects look at the path, so it is dropped.
    private static string? FromLog(string method, string url, string status)
    {
        var path = url.Split('?')[0];
        return method is "GET" or "HEAD"
            && path.StartsWith('/')
            && int.TryParse(status, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code < 400
            && !SystemPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                ? path
                : null;
    }
}
