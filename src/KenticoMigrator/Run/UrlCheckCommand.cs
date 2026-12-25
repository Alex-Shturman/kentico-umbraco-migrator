using KenticoMigrator.Migration;
using KenticoMigrator.Umbraco;

namespace KenticoMigrator.Run;

/// <summary>The <c>check</c> command: reads a list of old URLs, checks each and writes <c>urls.csv</c>. Needs neither Kentico nor an API user.</summary>
public static class UrlCheckCommand
{
    private const int MaxListed = 50;

    /// <param name="baseUrl">Address of the new site; null requests absolute URLs as they are written.</param>
    /// <param name="http">A client that does not follow redirects itself.</param>
    public static async Task<int> RunAsync(string listPath, SiteProfile profile, Uri? baseUrl, string runDir, HttpClient http, TextWriter output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        IReadOnlyList<ListedUrl> urls;
        try
        {
            urls = UrlList.Parse(File.ReadLines(listPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Cannot read the URL list '{listPath}': {ex.Message}", ex);
        }

        if (urls.Count == 0)
        {
            throw new InvalidDataException($"The URL list '{listPath}' has no URLs (a path or an http address at the start of a line, or a log).");
        }

        if (baseUrl is not null)
        {
            try
            {
                using var probe = await http.GetAsync(baseUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new InvalidDataException($"Cannot reach the site at {baseUrl}.", ex);
            }
        }

        var results = await new UrlChecker(http, baseUrl, profile.OwnHosts).CheckAsync(urls, ct).ConfigureAwait(false);
        Report.WriteUrls(results, runDir);

        output.WriteLine($"checked {results.Count(r => r.Result != UrlResults.Skipped)} old URLs: {string.Join(", ", results.GroupBy(r => r.Result).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}"))}");
        var work = results.Where(r => r.NeedsWork).OrderByDescending(r => r.Hits).ToList();
        foreach (var result in work.Take(MaxListed))
        {
            output.WriteLine($"{result.Result}: {string.Join(" -> ", result.Steps.Prepend(result.Url))}{(result.Status is { } status ? $" ({status})" : string.Empty)}");
        }

        if (work.Count > MaxListed)
        {
            output.WriteLine($"and {work.Count - MaxListed} more");
        }

        output.WriteLine($"report: {Path.Combine(runDir, "urls.csv")}");
        return work.Count > 0 ? ExitCodes.ItemErrors : ExitCodes.Success;
    }

    /// <summary>A client for the check: redirects are read, not followed.</summary>
    public static HttpClient CreateClient(bool allowUntrustedCertificate)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (allowUntrustedCertificate)
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KenticoMigrator-UrlCheck/1.0");
        return client;
    }
}
