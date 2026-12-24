using KenticoMigrator.Kentico;

namespace KenticoMigrator.Tests.Kentico;

public sealed class HostNamesTests
{
    [Theory]
    [InlineData("kayaks.example", "kayaks.example")]
    [InlineData("WWW.Kayaks.example:8080", "www.kayaks.example")]
    [InlineData("https://kayaks.example/shop", "kayaks.example")]
    [InlineData("localhost/Kentico11", "localhost")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void Reads_the_host_of_a_kentico_domain(string? domain, string? expected) => Assert.Equal(expected, HostNames.HostOf(domain));

    [Fact]
    public void Collects_the_hosts_of_both_versions_once()
    {
        var hosts = HostNames.From(
        [
            new Dictionary<string, object?> { ["SiteID"] = 1, ["SiteDomainName"] = "admin.kayaks.example", ["SitePresentationURL"] = "https://kayaks.example" }, // 13
            new Dictionary<string, object?> { ["SiteDomainAliasName"] = "canoes.example", ["SiteDomainDefaultAliasPath"] = "/Canoes" }, // 11
            new Dictionary<string, object?> { ["SiteDomainAliasName"] = "KAYAKS.example", ["SiteDomainDefaultAliasPath"] = DBNull.Value },
        ]);

        Assert.Equal([new SourceHost("admin.kayaks.example", null), new SourceHost("kayaks.example", null), new SourceHost("canoes.example", "/Canoes")], hosts);
    }
}
