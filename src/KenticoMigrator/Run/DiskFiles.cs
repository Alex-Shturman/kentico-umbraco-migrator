namespace KenticoMigrator.Run;

/// <summary>A static file of the old web root; <paramref name="Url"/> is the address IIS served it at.</summary>
public sealed record DiskFile(string Url, string FullPath, long Bytes);

/// <summary><paramref name="LeftOut"/> counts the files that are not static content, by extension.</summary>
public sealed record DiskFileList(IReadOnlyList<DiskFile> Files, IReadOnlyDictionary<string, int> LeftOut);

/// <summary>
/// Finds the files IIS served straight from the old web root (<c>ads.txt</c>, feeds, documents, landing pages in plain HTML), which no
/// database query shows, and copies them to a folder laid out like the new site's <c>wwwroot</c>, where Umbraco serves them at the same
/// URLs. The old web root is only read. Folders of Kentico and ASP.NET, the media libraries, code and configuration are left out.
/// </summary>
public static class DiskFiles
{
    private static readonly HashSet<string> StaticExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".xml", ".json", ".webmanifest", ".html", ".htm", ".css", ".js", ".map",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".svg", ".ico", ".bmp",
        ".pdf", ".csv", ".zip", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".mp3", ".mp4", ".webm", ".woff", ".woff2", ".ttf", ".otf", ".eot",
    };

    // First folders of the web root that belong to Kentico, ASP.NET or a build, not to the site's visitors.
    private static readonly string[] SystemPrefixes = ["CMS", "App_", "Old_App_", "aspnet_client"];
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "packages", "node_modules", "Properties", "Views", "umbraco",
    };

    /// <summary>Throws <see cref="InvalidDataException"/> when the folder does not exist.</summary>
    public static DiskFileList Find(string siteRoot, string? mediaRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(siteRoot));
        if (!Directory.Exists(root))
        {
            throw new InvalidDataException($"The site root '{siteRoot}' is not a folder.");
        }

        var media = string.IsNullOrWhiteSpace(mediaRoot) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(mediaRoot));
        var files = new List<DiskFile>();
        var leftOut = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Links are not followed, so nothing outside the web root is read.
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(folder, "*", options))
            {
                var name = Path.GetFileName(child);
                var system = folder == root && (SystemFolders.Contains(name) || SystemPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)));
                if (!system && child != media && (name[0] != '.' || name == ".well-known"))
                {
                    pending.Push(child);
                }
            }

            foreach (var path in Directory.EnumerateFiles(folder, "*", options))
            {
                var name = Path.GetFileName(path);
                var extension = Path.GetExtension(name);
                // Files below .well-known often have no extension (apple-app-site-association).
                var isStatic = StaticExtensions.Contains(extension)
                    || (extension.Length == 0 && Path.GetRelativePath(root, path).StartsWith(".well-known", StringComparison.Ordinal));
                if (name[0] == '.' || !isStatic || IsSettings(name))
                {
                    var key = extension.Length == 0 ? "(none)" : extension.ToLowerInvariant();
                    leftOut[key] = leftOut.GetValueOrDefault(key) + 1;
                    continue;
                }

                files.Add(new DiskFile("/" + Path.GetRelativePath(root, path).Replace('\\', '/'), path, new FileInfo(path).Length));
            }
        }

        return new DiskFileList([.. files.OrderBy(f => f.Url, StringComparer.OrdinalIgnoreCase)], leftOut);
    }

    /// <summary>Copies the files below <paramref name="targetRoot"/> at the paths of their URLs.</summary>
    public static void Copy(IReadOnlyList<DiskFile> files, string targetRoot)
    {
        foreach (var file in files)
        {
            var target = Path.Combine(targetRoot, file.Url.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file.FullPath, target, overwrite: true);
        }
    }

    // JSON files of a project that can hold secrets or say what the server runs.
    private static bool IsSettings(string name) =>
        name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
        || name.Equals("secrets.json", StringComparison.OrdinalIgnoreCase)
        || name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase);
}
