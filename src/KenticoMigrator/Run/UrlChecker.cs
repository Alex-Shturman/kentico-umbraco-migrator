using System.Net;

namespace KenticoMigrator.Run;

/// <summary>Values for <see cref="UrlCheckResult.Result"/>.</summary>
public static class UrlResults
{
    public const string Ok = "ok";
    public const string Redirect = "redirect";
    public const string OtherHost = "other host";
    public const string Skipped = "skipped";

    // The results that need work.
    public const string Chain = "chain";
    public const string NotFound = "not found";
    public const string Error = "error";
}

/// <summary>What became of one old URL. <paramref name="Steps"/> are the addresses it was redirected to, in order.</summary>
public sealed record UrlCheckResult(string Url, int Hits, string Result, int? Status, IReadOnlyList<string> Steps)
{
    public bool NeedsWork => Result is UrlResults.Chain or UrlResults.NotFound or UrlResults.Error;
}

/// <summary>
/// Requests old URLs on the new site and follows their redirects one by one: 200 directly or after one redirect is fine, a 404 or a
/// chain of redirects is not. URLs on the site's own hosts are requested from <paramref name="baseUrl"/>, so the check works before
/// the domain is switched; with a null base address absolute URLs are requested as they are written, which also covers DNS, the
/// other host names and the server's own rules. URLs on foreign hosts are never requested.
/// </summary>
/// <param name="http">A client that does not follow redirects itself.</param>
/// <param name="baseUrl">The new site, or null to request absolute URLs as written.</param>
/// <param name="ownHosts">Host names of the old site.</param>
public sealed class UrlChecker(HttpClient http, Uri? baseUrl, IReadOnlyList<string> ownHosts)
{
    private const int MaxSteps = 10;
    private const int Parallel = 4;

    public async Task<IReadOnlyList<UrlCheckResult>> CheckAsync(IReadOnlyList<ListedUrl> urls, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(urls);

        var results = new UrlCheckResult[urls.Count];
        await System.Threading.Tasks.Parallel.ForEachAsync(
            Enumerable.Range(0, urls.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct },
            async (i, token) => results[i] = await CheckAsync(urls[i], token).ConfigureAwait(false)).ConfigureAwait(false);
        return results;
    }

    private async Task<UrlCheckResult> CheckAsync(ListedUrl listed, CancellationToken ct)
    {
        UrlCheckResult Answer(string result, int? status, IReadOnlyList<string> steps) => new(listed.Url, listed.Hits, result, status, steps);

        var steps = new List<string>();
        if (Address(listed.Url) is not { } current)
        {
            return Answer(UrlResults.Skipped, null, steps);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { current.AbsoluteUri };
        while (true)
        {
            int status;
            Uri? location;
            try
            {
                using var response = await http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                status = (int)response.StatusCode;
                location = response.Headers.Location;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Answer(UrlResults.Error, null, steps);
            }

            if (status is < 300 or >= 400 || location is null)
            {
                return Answer(
                    status is (int)HttpStatusCode.NotFound or (int)HttpStatusCode.Gone ? UrlResults.NotFound
                    : status is < 200 or >= 300 ? UrlResults.Error
                    : steps.Count switch { 0 => UrlResults.Ok, 1 => UrlResults.Redirect, _ => UrlResults.Chain },
                    status,
                    steps);
            }

            var next = new Uri(current, location);
            steps.Add(next.AbsoluteUri);

            if (Address(next.AbsoluteUri) is not { } address)
            {
                return Answer(steps.Count > 1 ? UrlResults.Chain : UrlResults.OtherHost, status, steps);
            }

            if (!seen.Add(address.AbsoluteUri) || steps.Count >= MaxSteps)
            {
                // Seen before: a loop, unless the redirect only named the public host of the same page. That host is not the new site
                // yet, so the check cannot go on there.
                var publicHost = address != next && address == current;
                return Answer(!publicHost ? UrlResults.Error : steps.Count > 1 ? UrlResults.Chain : UrlResults.OtherHost, status, steps);
            }

            current = address;
        }
    }

    // Where a URL is requested, or null when it is on a foreign host (or is a path and there is no base address).
    private Uri? Address(string url)
    {
        if (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal))
        {
            return baseUrl is null ? null : Under(baseUrl, url);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var absolute) || absolute.Scheme is not ("http" or "https"))
        {
            return null;
        }

        if (baseUrl is not null && absolute.Authority.Equals(baseUrl.Authority, StringComparison.OrdinalIgnoreCase))
        {
            return absolute;
        }

        return !ownHosts.Contains(absolute.Host, StringComparer.OrdinalIgnoreCase) ? null
            : baseUrl is null ? absolute
            : Under(baseUrl, absolute.PathAndQuery);
    }

    private static Uri? Under(Uri baseUrl, string pathAndQuery) =>
        Uri.TryCreate(baseUrl.GetLeftPart(UriPartial.Authority) + pathAndQuery, UriKind.Absolute, out var uri) ? uri : null;
}
