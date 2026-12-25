using KenticoMigrator.Run;

namespace KenticoMigrator.Tests.Run;

public sealed class DiskFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("km-disk-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Add(params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_root, "site", file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }
    }

    private DiskFileList Find(string? mediaRoot = null) => DiskFiles.Find(Path.Combine(_root, "site"), mediaRoot);

    [Fact]
    public void Lists_static_files_and_leaves_out_kentico_code_and_settings()
    {
        Add("ads.txt", "feeds/boats.xml", ".well-known/apple-app-site-association", "landing/Summer.html",
            "web.config", "Default.aspx", "appsettings.json", ".git/config.txt", "bin/readme.txt",
            "CMSScripts/jquery.js", "App_Themes/Default/style.css", "App_Data/export.csv", "aspnet_client/x.js", "secrets.json");

        var found = Find();

        Assert.Equal(["/.well-known/apple-app-site-association", "/ads.txt", "/feeds/boats.xml", "/landing/Summer.html"], found.Files.Select(f => f.Url).Order(StringComparer.Ordinal));
        Assert.Equal(1, found.LeftOut[".config"]);
        Assert.Equal(1, found.LeftOut[".aspx"]);
        Assert.Equal(2, found.LeftOut[".json"]);
    }

    [Fact]
    public void Leaves_the_media_library_to_the_media_phase()
    {
        Add("ads.txt", "KayakShop/media/Gallery/dock.jpg");

        Assert.Equal(["/ads.txt"], Find(Path.Combine(_root, "site", "KayakShop", "media")).Files.Select(f => f.Url));
    }

    [Fact]
    public void Does_not_follow_links_out_of_the_web_root()
    {
        Add("ads.txt");
        Directory.CreateDirectory(Path.Combine(_root, "outside"));
        File.WriteAllText(Path.Combine(_root, "outside", "private.txt"), "x");
        Directory.CreateSymbolicLink(Path.Combine(_root, "site", "link"), Path.Combine(_root, "outside"));
        File.CreateSymbolicLink(Path.Combine(_root, "site", "link.txt"), Path.Combine(_root, "outside", "private.txt"));

        Assert.Equal(["/ads.txt"], Find().Files.Select(f => f.Url));
    }

    [Fact]
    public void Copies_to_the_paths_of_the_urls()
    {
        Add("feeds/boats.xml");
        var target = Path.Combine(_root, "wwwroot");

        DiskFiles.Copy(Find().Files, target);

        Assert.Equal("feeds/boats.xml", File.ReadAllText(Path.Combine(target, "feeds", "boats.xml")));
    }

    [Fact]
    public void A_missing_folder_is_a_configuration_error() => Assert.Throws<InvalidDataException>(() => Find());
}
