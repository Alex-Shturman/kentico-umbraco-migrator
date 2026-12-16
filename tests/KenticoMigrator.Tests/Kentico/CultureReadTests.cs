using KenticoMigrator.Kentico;

namespace KenticoMigrator.Tests.Kentico;

/// <summary>
/// The culture filter of both readers against the single-culture samples: naming the site's culture reads the same site as
/// naming none, and a culture without pages is rejected before anything is read.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CultureReadTests
{
    private static readonly Dictionary<string, string> TextWidgets = new() { ["KayakShop.Widget.Text"] = "text" };

    [IntegrationFact]
    public async Task Kentico11_reads_the_same_site_with_its_culture_named()
    {
        var all = new Kentico11SqlReader(SampleDatabase.ConnectionString!, SampleDatabase.MediaRoot);
        var named = new Kentico11SqlReader(SampleDatabase.ConnectionString!, SampleDatabase.MediaRoot, culture: "en-us");

        await AssertSameSiteAsync(all, named);
    }

    [Integration13Fact]
    public async Task Kentico13_reads_the_same_site_with_its_culture_named()
    {
        var all = new Kentico13SqlReader(SampleDatabase.Kentico13ConnectionString!, SampleDatabase.MediaRoot, TextWidgets);
        var named = new Kentico13SqlReader(SampleDatabase.Kentico13ConnectionString!, SampleDatabase.MediaRoot, TextWidgets, culture: "en-us");

        await AssertSameSiteAsync(all, named);
    }

    [Integration13Fact]
    public async Task Culture_without_pages_is_rejected()
    {
        var reader = new Kentico13SqlReader(SampleDatabase.Kentico13ConnectionString!, SampleDatabase.MediaRoot, TextWidgets, culture: "de-DE");

        var ex = await Assert.ThrowsAsync<SourceSetupException>(() => reader.ReadAsync([], CancellationToken.None));

        Assert.StartsWith("Culture 'de-DE' from the profile has no pages", ex.Message);
    }

    private static async Task AssertSameSiteAsync(KenticoSqlReader all, KenticoSqlReader named)
    {
        var expected = await all.ReadAsync([], CancellationToken.None);
        var actual = await named.ReadAsync([], CancellationToken.None);

        Assert.Null(expected.Culture);
        Assert.Equal("en-US", actual.Culture);
        Assert.Equal(0, actual.PagesOnlyInOtherCultures);
        Assert.Equal(expected.Documents.Select(d => (d.NodeId, d.AliasPath, d.UrlPath)), actual.Documents.Select(d => (d.NodeId, d.AliasPath, d.UrlPath)));
        Assert.Equal(expected.Attachments.Select(a => a.AttachmentGuid), actual.Attachments.Select(a => a.AttachmentGuid));
        Assert.Equal(expected.Aliases, actual.Aliases);

        var expectedCounts = await all.CountAsync(CancellationToken.None);
        var actualCounts = await named.CountAsync(CancellationToken.None);
        Assert.Equal(expectedCounts.DocumentsByClass.OrderBy(p => p.Key), actualCounts.DocumentsByClass.OrderBy(p => p.Key));
        Assert.Equal(expectedCounts.Attachments, actualCounts.Attachments);
        Assert.Equal(expectedCounts.Aliases, actualCounts.Aliases);
    }
}
