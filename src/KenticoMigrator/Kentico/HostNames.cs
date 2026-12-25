namespace KenticoMigrator.Kentico;

/// <summary>Reads host names out of the rows of <c>CMS_Site</c> and <c>CMS_SiteDomainAlias</c>.</summary>
public static class HostNames
{
    private static readonly string[] DomainColumns = ["SiteDomainName", "SiteDomainAliasName", "SitePresentationURL", "SiteDomainPresentationUrl"];
    private const string StartPathColumn = "SiteDomainDefaultAliasPath";

    /// <summary>The distinct hosts in row order; a host listed twice keeps the first start page that is set.</summary>
    public static IReadOnlyList<SourceHost> From(IEnumerable<IDictionary<string, object?>> rows)
    {
        var hosts = new List<SourceHost>();
        foreach (var row in rows)
        {
            var values = new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase);
            var start = values.GetValueOrDefault(StartPathColumn) as string;
            start = string.IsNullOrWhiteSpace(start) ? null : start.Trim();

            foreach (var column in DomainColumns)
            {
                if (HostOf(values.GetValueOrDefault(column) as string) is not { } host)
                {
                    continue;
                }

                var known = hosts.FindIndex(h => h.Host == host);
                if (known < 0)
                {
                    hosts.Add(new SourceHost(host, start));
                }
                else if (hosts[known].StartPath is null)
                {
                    hosts[known] = hosts[known] with { StartPath = start };
                }
            }
        }

        return hosts;
    }

    /// <summary>The host of a Kentico domain, which may carry a protocol, a port and a virtual directory; null when there is none.</summary>
    public static string? HostOf(string? domain)
    {
        var text = domain?.Trim() ?? string.Empty;
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        text = scheme >= 0 ? text[(scheme + 3)..] : text;
        var end = text.IndexOfAny(['/', ':', '?', '#']);
        text = (end >= 0 ? text[..end] : text).ToLowerInvariant();
        return text.Length == 0 ? null : text;
    }
}
