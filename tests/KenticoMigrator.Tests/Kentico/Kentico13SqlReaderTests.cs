using KenticoMigrator.Kentico;

namespace KenticoMigrator.Tests.Kentico;

/// <summary>
/// Runs against the Kentico Xperience 13 sample database created by scripts/restore-sample13.sh (the Kentico 11 sample
/// converted to the 13 schema; see sample/kentico13-sample-README.md).
/// </summary>
[Trait("Category", "Integration")]
public sealed class Kentico13SqlReaderTests
{
    private static readonly Dictionary<string, string> TextWidgets = new() { ["KayakShop.Widget.Text"] = "text" };

    private static Kentico13SqlReader CreateReader() =>
        new(SampleDatabase.Kentico13ConnectionString!, SampleDatabase.MediaRoot, TextWidgets);

    private static Task<SourceSite> ReadSiteAsync() => CreateReader().ReadAsync([], CancellationToken.None);

    [Integration13Fact]
    public async Task Counts_match_what_read_returns()
    {
        var counts = await CreateReader().CountAsync(CancellationToken.None);
        var site = await ReadSiteAsync();

        Assert.Equal(
            site.Documents.GroupBy(d => d.ClassName).ToDictionary(g => g.Key, g => g.Count()).OrderBy(p => p.Key),
            counts.DocumentsByClass.OrderBy(p => p.Key));
        Assert.Equal(site.Attachments.Count, counts.Attachments);
        Assert.Equal(site.MediaFiles.Count, counts.MediaFiles);
        Assert.Equal(site.Aliases.Count, counts.Aliases);
        Assert.StartsWith("13.", site.KenticoVersion);
        Assert.Equal([new SourceHost("kayaks.example", null)], site.Hosts);
    }

    [Integration13Fact]
    public async Task Page_builder_text_widgets_become_regions_and_personalised_variants_are_left_out()
    {
        var site = await ReadSiteAsync();

        var home = site.Documents.Single(d => d.AliasPath == "/Home");
        var region = Assert.Single(home.Regions);
        Assert.Contains("Welcome to the Kayak Shop", region.Html);

        // The call-to-action widget has no text property and gives no region.
        var story = site.Documents.Single(d => d.AliasPath == "/Story");
        Assert.Equal(["intro", "story"], story.Regions.Select(r => r.Id.Split('/')[0]));
    }

    [Integration13Fact]
    public async Task Url_path_comes_from_the_page_url_and_old_urls_from_former_and_alternative_urls()
    {
        var site = await ReadSiteAsync();

        var about = site.Documents.Single(d => d.AliasPath == "/About");
        Assert.Equal("/about-the-shop", about.UrlPath);
        Assert.Null(about.Extension);

        var contact = site.Documents.Single(d => d.AliasPath == "/Contact");
        var storage = site.Documents.Single(d => d.AliasPath == "/Articles/Winter-Storage");
        var brands = site.Documents.Single(d => d.AliasPath == "/Catalog/Brands");
        Assert.Equal(
            new[]
            {
                (about.NodeId, "/About"),
                (contact.NodeId, "/contact"),
                (contact.NodeId, "/visit"),
                (storage.NodeId, "/Articles/Storing-Your-Kayak"),
                (brands.NodeId, "/catalog"),
            }.OrderBy(a => a.Item1).ThenBy(a => a.Item2, StringComparer.Ordinal),
            site.Aliases.Select(a => (a.NodeId, a.UrlPath)));
        Assert.All(site.Aliases, a => Assert.False(a.IsWildcard));
    }

    [Integration13Fact]
    public async Task Show_in_menu_becomes_hide_in_navigation_and_sitemap_follows_page_type_urls()
    {
        var site = await ReadSiteAsync();

        Assert.True(site.Documents.Single(d => d.AliasPath == "/Account").HideInNavigation);
        Assert.False(site.Documents.Single(d => d.AliasPath == "/Story").HideInNavigation);
        Assert.True(site.Documents.Single(d => d.AliasPath == "/Story").ShowInSitemap);
        Assert.All(site.Documents.Where(d => d.ClassName == "CMS.Folder"), d => Assert.False(d.ShowInSitemap));
    }

    /// <summary>
    /// The 13 sample holds the same content as the 11 sample, so both readers must return the same pages, fields,
    /// regions, attachments and media. Needs both sample databases.
    /// </summary>
    [Integration13Fact]
    public async Task Same_content_as_the_kentico_11_sample()
    {
        Assert.SkipWhen(SampleDatabase.ConnectionString is null, $"{SampleDatabase.ConnectionStringVariable} is not set");

        var k11 = await new Kentico11SqlReader(SampleDatabase.ConnectionString!, SampleDatabase.MediaRoot).ReadAsync([], CancellationToken.None);
        var k13 = await ReadSiteAsync();

        Assert.Equal(k11.Documents.Select(d => d.NodeGuid), k13.Documents.Select(d => d.NodeGuid));
        foreach (var (a, b) in k11.Documents.Zip(k13.Documents))
        {
            Assert.Equal(
                (a.ClassName, a.Name, a.AliasPath, a.ParentNodeId, a.Order, a.IsPublished, a.HideInNavigation, a.PageTitle, a.LinkedNodeId),
                (b.ClassName, b.Name, b.AliasPath, b.ParentNodeId, b.Order, b.IsPublished, b.HideInNavigation, b.PageTitle, b.LinkedNodeId));
            Assert.Equal(a.Fields.OrderBy(p => p.Key), b.Fields.OrderBy(p => p.Key));
            Assert.Equal(a.Regions.Select(r => r.Html), b.Regions.Select(r => r.Html));
            Assert.Equal(a.Sku?.OrderBy(p => p.Key), b.Sku?.OrderBy(p => p.Key));
        }

        Assert.Equal(k11.Attachments.Select(x => x.AttachmentGuid), k13.Attachments.Select(x => x.AttachmentGuid));
        Assert.Equal(k11.MediaFiles.Select(x => x.FileGuid), k13.MediaFiles.Select(x => x.FileGuid));
    }
}
