using System.Text.RegularExpressions;

namespace KenticoMigrator.Migration;

/// <summary>
/// Lists the URLs an IIS rule pattern stands for, when they can be listed: <c>^old-page/?$</c> or <c>^(a|b)\.aspx$</c> is a fixed
/// set, <c>^old/(.*)$</c> is a fixed start with an open end, and anything with another repetition or a character range is neither.
/// </summary>
public sealed partial class UrlPattern
{
    /// <summary>More URLs than this from one pattern count as "cannot be listed".</summary>
    public const int MaxUrls = 200;

    // The open end of a pattern: ".*", ".+", "(.*)", "(.+)" or "(/.*)?", with or without the closing "$".
    [GeneratedRegex(@"(?<!\\)(\(\.[*+]\)|\(/\.[*+]\)\??|(?<!\()\.[*+])\$?$", RegexOptions.CultureInvariant)]
    private static partial Regex OpenEndRegex();

    private readonly string _text;
    private int _at;

    private UrlPattern(string text) => _text = text;

    /// <summary>
    /// The URLs without a leading slash. With <c>OpenEnd</c> they are the starts before the open end. Null when they cannot be listed.
    /// <c>MatchesMore</c>: the pattern also matches URLs that are not in the list.
    /// </summary>
    public static (IReadOnlyList<string> Urls, bool OpenEnd, bool MatchesMore)? List(string pattern)
    {
        var end = OpenEndRegex().Match(pattern);
        var head = end.Success ? pattern[..end.Index] : pattern;
        var parser = new UrlPattern(head);
        if (parser.Alternatives() is not { } urls || parser._at < head.Length)
        {
            return null;
        }

        var anchored = pattern.StartsWith('^') && pattern.EndsWith('$') && !pattern.EndsWith("\\$", StringComparison.Ordinal);
        return ([.. urls.Select(u => u.TrimStart('/')).Distinct(StringComparer.OrdinalIgnoreCase)], end.Success, end.Success || !anchored);
    }

    private List<string>? Alternatives()
    {
        var all = Sequence();
        while (all is not null && _at < _text.Length && _text[_at] == '|')
        {
            _at++;
            all = Sequence() is { } next && all.Count + next.Count <= MaxUrls ? [.. all, .. next] : null;
        }

        return all;
    }

    private List<string>? Sequence()
    {
        List<string> built = [string.Empty];
        var start = _at;
        while (_at < _text.Length && _text[_at] is not ('|' or ')'))
        {
            if (_text[_at] == '^' && _at == start)
            {
                _at++;
                continue;
            }

            if (_text[_at] == '$' && (_at + 1 == _text.Length || _text[_at + 1] is '|' or ')'))
            {
                _at++;
                continue;
            }

            if (Atom() is not { } atom)
            {
                return null;
            }

            if (_at < _text.Length && _text[_at] == '?')
            {
                _at++;
                atom.Add(string.Empty);
            }

            if (_at < _text.Length && _text[_at] is '*' or '+' or '{' || built.Count * atom.Count > MaxUrls)
            {
                return null;
            }

            built = [.. built.SelectMany(b => atom.Select(a => b + a))];
        }

        return built;
    }

    private List<string>? Atom()
    {
        var c = _text[_at++];
        switch (c)
        {
            case '(':
                if (string.CompareOrdinal(_text, _at, "?:", 0, 2) == 0)
                {
                    _at += 2;
                }

                var inner = Alternatives();
                return inner is not null && _at < _text.Length && _text[_at++] == ')' ? inner : null;
            case '[':
                return CharacterSet();
            case '\\':
                return Escaped() is { } escaped ? [escaped.ToString()] : null;
            case '^' or '$' or '*' or '+' or '?' or '{':
                return null;
            default:
                // An unescaped "." matches the dot people mean ("old.aspx"), so the listed URL is one the rule really matches.
                return [c.ToString()];
        }
    }

    // Single characters only: a range or a negated set stands for more than one can sensibly list.
    private List<string>? CharacterSet()
    {
        var set = new List<string>();
        while (_at < _text.Length && _text[_at] != ']')
        {
            var c = _text[_at++];
            if (c == '^' && set.Count == 0)
            {
                return null;
            }

            if (c == '-' && set.Count > 0 && _at < _text.Length && _text[_at] != ']')
            {
                return null;
            }

            if (c == '\\')
            {
                if (Escaped() is not { } escaped)
                {
                    return null;
                }

                c = escaped;
            }

            set.Add(c.ToString());
        }

        return _at++ < _text.Length && set.Count > 0 ? set : null;
    }

    // "\." is a dot; "\d", "\w" and the like stand for many characters.
    private char? Escaped() => _at < _text.Length && !char.IsLetterOrDigit(_text[_at]) ? _text[_at++] : null;
}
