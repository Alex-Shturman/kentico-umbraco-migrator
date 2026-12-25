using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using KenticoMigrator.Kentico;

namespace KenticoMigrator.Migration;

/// <summary>
/// One permanent redirect (or rewrite) of the old server. <paramref name="Expression"/> is a regular expression over the path without
/// its leading slash, whatever syntax the rule used; <paramref name="Pattern"/> is the text from the file, for the report.
/// </summary>
public sealed record IisRule(string Name, string Pattern, string Expression, string Destination);

/// <summary>The rules a redirect may come from, in file order, and those that cannot become one, each with the reason.</summary>
public sealed record IisRuleSet(IReadOnlyList<IisRule> Rules, IReadOnlyList<SkippedItem> NotUsed);

/// <summary>
/// Reads the redirects a Kentico site keeps outside its database: URL Rewrite rules and rewrite maps, <c>httpRedirect</c> and
/// <c>urlMappings</c> of its <c>web.config</c> (files named by <c>configSource</c> included). The file is only read.
/// </summary>
public static partial class IisRules
{
    private const string TemporaryReason = "A temporary redirect; Umbraco redirects are permanent (301).";

    // "{Map:{REQUEST_URI}}", also with the path inside built-in functions: "{Map:{ToLower:{R:1}}}". Letter case and escapes do not matter
    // for a redirect in Umbraco, so the functions need no work of their own.
    [GeneratedRegex(@"^\{(?<map>[^:{}]+):(?<function>\{(?:ToLower|UrlDecode):)*\{(?<path>REQUEST_URI|PATH_INFO|URL|UNENCODED_URL|R:0|R:1)\}(?<-function>\})*(?(function)(?!))\}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MapLookupRegex();

    // The whole path; "(.*)" captures it as {R:1} too.
    [GeneratedRegex(@"^\^?(?:\.[*+]|(?<captured>\(\.[*+]\)))\$?$", RegexOptions.CultureInvariant)]
    private static partial Regex AnythingRegex();

    /// <summary>Loads the file. Anything that cannot be read or parsed is an <see cref="InvalidDataException"/> (exit code 2).</summary>
    public static IisRuleSet Load(string path)
    {
        var root = LoadXml(path);
        var reader = new Reader(Path.GetDirectoryName(Path.GetFullPath(path))!);

        // A file that holds only the rules (<rewrite>), as ASP.NET Core sites use it, is read too.
        if (Is(root, "rewrite"))
        {
            reader.Rewrite(root);
            return reader.Result();
        }

        foreach (var server in Children(root, "system.webServer"))
        {
            reader.Server(server, null);
        }

        foreach (var mapping in Children(root, "system.web").SelectMany(w => Children(w, "urlMappings")).Where(m => !IsFalse(m, "enabled")).SelectMany(m => Children(m, "add")))
        {
            reader.Fixed("urlMappings", Text(mapping, "url"), Text(mapping, "mappedUrl"));
        }

        foreach (var location in Children(root, "location"))
        {
            var folder = Text(location, "path").Trim('/');
            foreach (var server in Children(location, "system.webServer"))
            {
                reader.Server(server, folder is "" or "." ? null : folder);
            }
        }

        return reader.Result();
    }

    private static XElement LoadXml(string path)
    {
        try
        {
            return SafeXml.Parse(File.ReadAllText(path)).Root!;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            // An XML message quotes the file, which can hold connection strings, so only the position is passed on.
            var why = ex is XmlException xml ? $"not valid XML (line {xml.LineNumber})" : ex.Message;
            throw new InvalidDataException($"Cannot read the IIS configuration '{path}': {why}", ex);
        }
    }

    // Some web.config files carry the old .NetConfiguration namespace, so elements are found by local name.
    private static bool Is(XElement element, string name) => element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<XElement> Children(XElement parent, string name) => parent.Elements().Where(e => Is(e, name));

    private static string Text(XElement? element, string attribute) => element?.Attribute(attribute)?.Value.Trim() ?? string.Empty;

    private static bool IsTrue(XElement? element, string attribute) => Text(element, attribute).Equals("true", StringComparison.OrdinalIgnoreCase);

    private static bool IsFalse(XElement? element, string attribute) => Text(element, attribute).Equals("false", StringComparison.OrdinalIgnoreCase);

    private static bool IsPermanent(string status) => status.ToLowerInvariant() is "permanent" or "permredirect" or "301" or "308";

    private sealed class Reader(string directory)
    {
        private readonly List<IisRule> _rules = [];
        private readonly List<SkippedItem> _notUsed = [];

        public IisRuleSet Result() => new(_rules, _notUsed);

        /// <summary>A <c>system.webServer</c> section; <paramref name="folder"/> is the path of its <c>location</c>, null for the site.</summary>
        public void Server(XElement server, string? folder)
        {
            foreach (var redirect in Children(server, "httpRedirect").Where(r => IsTrue(r, "enabled")))
            {
                HttpRedirect(redirect, folder);
            }

            foreach (var rewrite in Children(server, "rewrite"))
            {
                if (folder is null)
                {
                    Rewrite(rewrite);
                    continue;
                }

                foreach (var rule in Children(rewrite, "rules").SelectMany(r => Children(Resolve(r), "rule")).Where(r => !IsFalse(r, "enabled")))
                {
                    NotUsed(Text(rule, "name"), Text(Children(rule, "match").FirstOrDefault(), "url"), $"The rule belongs to the folder '/{folder}' only.");
                }
            }
        }

        public void Rewrite(XElement rewrite)
        {
            var maps = Children(rewrite, "rewriteMaps").SelectMany(m => Children(Resolve(m), "rewriteMap"))
                .GroupBy(m => Text(m, "name"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rule in Children(rewrite, "rules").SelectMany(r => Children(Resolve(r), "rule")).Where(r => !IsFalse(r, "enabled")))
            {
                Rule(rule, maps, used);
            }

            foreach (var rule in Children(rewrite, "globalRules").SelectMany(r => Children(Resolve(r), "rule")).Where(r => !IsFalse(r, "enabled")))
            {
                NotUsed(Text(rule, "name"), Text(Children(rule, "match").FirstOrDefault(), "url"), "A rule of the whole server.");
            }

            foreach (var name in maps.Keys.Where(n => !used.Contains(n)))
            {
                NotUsed(name, string.Empty, $"No rule that can be read looks URLs up in this rewrite map ({Children(maps[name], "add").Count()} entries).");
            }
        }

        /// <summary>A rule for one URL.</summary>
        public void Fixed(string name, string url, string destination)
        {
            if (url.Contains('?'))
            {
                NotUsed(name, url, "The old URL has a query string; Umbraco redirects look at the path only.");
                return;
            }

            var path = url.TrimStart('~').TrimStart('/');
            _rules.Add(new IisRule(name, url, $"^{Regex.Escape(path)}$", destination));
        }

        private void NotUsed(string name, string pattern, string reason) =>
            _notUsed.Add(new SkippedItem(SkipCategories.IisRule, name, pattern, reason));

        private void Rule(XElement rule, Dictionary<string, XElement> maps, HashSet<string> used)
        {
            var name = Text(rule, "name");
            var match = Children(rule, "match").FirstOrDefault();
            var pattern = Text(match, "url");
            var action = Children(rule, "action").FirstOrDefault();
            var type = Text(action, "type");
            var redirect = type.Equals("Redirect", StringComparison.OrdinalIgnoreCase);

            if (!redirect && !type.Equals("Rewrite", StringComparison.OrdinalIgnoreCase))
            {
                NotUsed(name, pattern, $"The action '{(type.Length == 0 ? "None" : type)}' does not lead to another URL.");
                return;
            }

            if (redirect && Text(action, "redirectType") is { Length: > 0 } status && !IsPermanent(status))
            {
                NotUsed(name, pattern, TemporaryReason);
                return;
            }

            if (IsTrue(match, "negate"))
            {
                NotUsed(name, pattern, "The rule applies to every URL that does not match its pattern.");
                return;
            }

            // "Only when no such file exists" is true for every URL of a page, so these conditions change nothing here.
            var conditions = Children(rule, "conditions").SelectMany(c => Children(c, "add"))
                .Where(c => !(IsTrue(c, "negate") && Text(c, "matchType").ToLowerInvariant() is "isfile" or "isdirectory"))
                .ToList();
            var destination = Text(action, "url");

            if (MapOf(conditions, destination) is { } lookup
                && maps.TryGetValue(lookup.Map, out var map)
                && AnythingRegex().Match(pattern) is { Success: true } anything
                && (anything.Groups["captured"].Success || !lookup.Path.Equals("R:1", StringComparison.OrdinalIgnoreCase)))
            {
                used.Add(lookup.Map);
                foreach (var entry in Children(map, "add"))
                {
                    Fixed(name, Text(entry, "key"), lookup.Template.Replace("{value}", Text(entry, "value"), StringComparison.Ordinal));
                }

                return;
            }

            if (conditions.Count > 0)
            {
                NotUsed(name, pattern, ConditionReason(conditions));
                return;
            }

            _rules.Add(new IisRule(name, pattern, Expression(pattern, Text(rule, "patternSyntax")), destination));
        }

        // The two ways to use a rewrite map: a condition "{Map:{REQUEST_URI}}" with the action "{C:1}", or the lookup in the action itself.
        private static (string Map, string Path, string Template)? MapOf(List<XElement> conditions, string destination)
        {
            if (conditions.Count == 0 && MapLookupRegex().Match(destination) is { Success: true } direct)
            {
                return (direct.Groups["map"].Value, direct.Groups["path"].Value, "{value}");
            }

            return conditions.Count == 1
                && !IsTrue(conditions[0], "negate")
                && MapLookupRegex().Match(Text(conditions[0], "input")) is { Success: true } lookup
                && Text(conditions[0], "pattern") is "(.+)" or "(.*)" or "^(.+)$" or "^(.*)$"
                && destination.Contains("{C:1}", StringComparison.OrdinalIgnoreCase)
                    ? (lookup.Groups["map"].Value, lookup.Groups["path"].Value, destination.Replace("{C:1}", "{value}", StringComparison.OrdinalIgnoreCase))
                    : null;
        }

        private static string ConditionReason(List<XElement> conditions)
        {
            var host = conditions.FirstOrDefault(c => Text(c, "input").Equals("{HTTP_HOST}", StringComparison.OrdinalIgnoreCase));
            return host is not null
                ? $"The rule depends on the host name ({(IsTrue(host, "negate") ? "not " : string.Empty)}{Text(host, "pattern")})."
                : $"The rule depends on {string.Join(", ", conditions.Select(c => Text(c, "input")).Distinct(StringComparer.OrdinalIgnoreCase))}.";
        }

        private void HttpRedirect(XElement redirect, string? folder)
        {
            const string name = "httpRedirect";
            var permanent = IsPermanent(Text(redirect, "httpResponseStatus")); // the default is Found (302)
            var destination = Text(redirect, "destination");

            foreach (var entry in Children(redirect, "add"))
            {
                var wildcard = Text(entry, "wildcard");
                var target = Text(entry, "destination");
                if (!permanent || folder is not null || target.Contains('$'))
                {
                    NotUsed(name, wildcard, !permanent ? TemporaryReason
                        : folder is not null ? $"The rule belongs to the folder '/{folder}' only."
                        : "The destination uses a variable of the request.");
                    continue;
                }

                _rules.Add(new IisRule(name, wildcard, Expression(wildcard.TrimStart('/'), "Wildcard"), target));
            }

            if (destination.Length == 0)
            {
                return;
            }

            if (folder is null)
            {
                NotUsed(name, string.Empty, "The whole site is redirected.");
            }
            else if (!permanent)
            {
                NotUsed(name, "/" + folder, TemporaryReason);
            }
            else
            {
                Fixed(name, "/" + folder, destination);
                if (!IsTrue(redirect, "exactDestination"))
                {
                    NotUsed(name, "/" + folder + "/*", "Only the URL itself is redirected; for the URLs below it set the rule up on the new server.");
                }
            }
        }

        private static string Expression(string pattern, string syntax) => syntax.ToLowerInvariant() switch
        {
            "wildcard" => "^" + Regex.Escape(pattern).Replace(@"\*", "(.*)", StringComparison.Ordinal).Replace(@"\?", "(.)", StringComparison.Ordinal) + "$",
            "exactmatch" => "^" + Regex.Escape(pattern) + "$",
            _ => pattern,
        };

        // <rules configSource="rules.config"/>: the section is the root element of another file below the folder of web.config.
        private XElement Resolve(XElement section)
        {
            var source = Text(section, "configSource").Replace('\\', '/');
            if (source.Length == 0)
            {
                return section;
            }

            var file = Path.GetFullPath(Path.Combine(directory, source));
            if (!file.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"The configSource '{source}' points outside the folder of the IIS configuration.");
            }

            return LoadXml(file);
        }
    }
}
