using System.Text.RegularExpressions;
using KenticoMigrator.Kentico;

namespace KenticoMigrator.Migration;

/// <summary>
/// Adds the old URLs of IIS rules to the planned pages they lead to, so the redirect planner registers them like the URLs from the
/// Kentico database. A rule that leads to another rule's URL is followed to the page, so the new site answers with one redirect.
/// What cannot become a redirect to a migrated page is added to the skipped items with the reason. Pure.
/// </summary>
public static partial class IisRuleImporter
{
    private const int MaxSteps = 10;
    private const string PartialReason = "The rule matches more URLs than could be listed; only the ones that lead to a migrated page and could be named are redirected.";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // Umbraco hands a path with a file extension to its redirects only when the host lets it through (host/UmbracoSite/Program.cs).
    private static readonly HashSet<string> PageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".aspx", ".asp", ".htm", ".html", ".php",
    };

    [GeneratedRegex(@"\{(?:(?:ToLower|UrlDecode|UrlEncode):)?\{?R:(?<group>\d)\}\}?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BackReferenceRegex();

    [GeneratedRegex(@"^https?://\{HTTP_HOST\}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RequestHostRegex();

    public static MigrationPlan Apply(MigrationPlan plan, IisRuleSet rules, IReadOnlyList<SourceAlias> aliases, SiteProfile profile)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(rules);

        var index = UrlIndex.Create(plan, aliases, profile);
        var pages = plan.Documents.Where(d => d.Publish && d.TypeAlias != PlanAliases.Folder).ToList();
        var pageByRoute = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var page in ClaimOrder.Sort(pages))
        {
            foreach (var url in page.OldUrls.Prepend(page.OldPath))
            {
                pageByRoute.TryAdd(Route(url), page.Key);
            }
        }

        var skipped = new List<SkippedItem>(rules.NotUsed);
        void Skip(string rule, string url, string reason) => skipped.Add(new SkippedItem(SkipCategories.IisRule, rule, url, reason));

        // Every URL the rules name, with its destination. IIS stops at the first redirect, so the first rule for a URL wins.
        var byUrl = new Dictionary<string, (string Url, string Destination, string Rule)>(StringComparer.Ordinal);
        foreach (var rule in rules.Rules)
        {
            var found = Expand(rule, pages, out var reason);
            foreach (var (url, destination) in found)
            {
                byUrl.TryAdd(Route(url), (url, destination, rule.Name));
            }

            if (reason is not null)
            {
                Skip(rule.Name, rule.Pattern, reason);
            }
        }

        var imported = new Dictionary<Guid, List<string>>();
        foreach (var (route, (url, destination, rule)) in byUrl)
        {
            var (page, reason) = Follow(route, destination, byUrl, index);
            var extension = Path.GetExtension(route);
            if (page is null)
            {
                Skip(rule, url, reason!);
            }
            else if (pageByRoute.TryGetValue(route, out var owner))
            {
                if (owner != page)
                {
                    Skip(rule, url, "A migrated page has this URL too. IIS hid that page behind the rule; on the new site the page answers. Check which one is wanted.");
                }
            }
            else if (extension.Length > 0 && !PageExtensions.Contains(extension))
            {
                Skip(rule, url, "The URL of a file; Umbraco redirects are not tried for it. Set the rule up on the new server.");
            }
            else
            {
                if (!imported.TryGetValue(page.Value, out var urls))
                {
                    imported[page.Value] = urls = [];
                }

                urls.Add(url);
            }
        }

        return plan with
        {
            Documents = [.. plan.Documents.Select(d => imported.TryGetValue(d.Key, out var urls) ? d with { ImportedUrls = urls } : d)],
            Skipped = [.. plan.Skipped, .. skipped],
        };
    }

    // The page a destination ends at, through other rules if need be; otherwise why there is none.
    private static (Guid? Page, string? Reason) Follow(string start, string destination, Dictionary<string, (string Url, string Destination, string Rule)> byUrl, UrlIndex index)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { start };
        for (var step = 0; step < MaxSteps; step++)
        {
            var target = RequestHostRegex().Replace(destination, string.Empty);
            if (target.Contains('{'))
            {
                return (null, "The destination uses a variable of the request.");
            }

            if (target.Contains('?'))
            {
                return (null, "The destination has a query string; an Umbraco redirect leads to a page only.");
            }

            if (target.Length == 0)
            {
                target = "/";
            }

            var (kind, key) = index.Resolve(target);
            if (kind == LinkKind.External)
            {
                return (null, "The destination is on another host.");
            }

            var route = index.PathOf(target);
            if (byUrl.TryGetValue(route, out var next))
            {
                if (!seen.Add(route))
                {
                    return (null, "The rules lead back to the same URL.");
                }

                destination = next.Destination;
                continue;
            }

            return kind switch
            {
                LinkKind.Document => (key, null),
                LinkKind.Media => (null, "The destination is a media file; an Umbraco redirect leads to a page only."),
                LinkKind.Application => (null, "The destination belongs to the application, which is not migrated."),
                _ => (null, "The destination is not a migrated page."),
            };
        }

        return (null, "The rules lead through too many steps.");
    }

    private static List<(string Url, string Destination)> Expand(IisRule rule, IReadOnlyList<TargetDocument> pages, out string? reason)
    {
        var found = new List<(string, string)>();
        reason = null;

        Regex expression;
        try
        {
            expression = new Regex(rule.Expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        }
        catch (ArgumentException)
        {
            reason = "The pattern is not a regular expression this tool can read.";
            return found;
        }

        if (UrlPattern.List(rule.Expression) is not { } list || list.Urls.All(u => u.Length == 0))
        {
            reason = "The pattern stands for a kind of URL, not for URLs that can be listed (for example https, www or letter case rules).";
            return found;
        }

        // A URL counts only when the rule itself matches it; the destination comes from that match.
        void Try(string url)
        {
            if (url.Trim('/').Length > 0 && Matches(expression, url) is { } match)
            {
                found.Add(("/" + url, BackReferenceRegex().Replace(rule.Destination, m => match.Groups[int.Parse(m.Groups["group"].ValueSpan, System.Globalization.CultureInfo.InvariantCulture)].Value)));
            }
        }

        foreach (var url in list.Urls)
        {
            Try(url);
        }

        // "old/(.*)" to "new/{R:1}": the pages below /new are known, so their old URLs are too.
        var last = BackReferenceRegex().Matches(rule.Destination).LastOrDefault();
        if (list.OpenEnd && last is not null && last.Index + last.Length == rule.Destination.Length)
        {
            var whole = last.Groups["group"].Value == "0";
            var newStart = RequestHostRegex().Replace(rule.Destination[..last.Index], string.Empty).TrimStart('/');
            foreach (var start in list.Urls)
            {
                var prefix = whole ? newStart + start : newStart;
                foreach (var path in pages.SelectMany(p => p.OldUrls.Prepend(p.OldPath)).Select(u => u.TrimStart('/')).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        Try(start + path[prefix.Length..]);
                    }
                }
            }
        }

        reason = list.MatchesMore ? PartialReason : null;
        return found;
    }

    private static Match? Matches(Regex expression, string url)
    {
        try
        {
            return expression.Match(url) is { Success: true } match ? match : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static string Route(string url) => UrlIndex.NormalizeRoute(url, null, ignoreCase: true, stripAspx: false);
}
