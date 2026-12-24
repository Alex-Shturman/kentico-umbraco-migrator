using KenticoMigrator.Migration;

namespace KenticoMigrator.Tests.Migration;

public sealed class UrlPatternTests
{
    [Theory]
    [InlineData(@"^old-page$", "old-page")]
    [InlineData(@"^/?old-page/?$", "old-page/|old-page")]
    [InlineData(@"^old\.aspx$", "old.aspx")]
    [InlineData(@"^old.aspx$", "old.aspx")]
    [InlineData(@"^(shop|store)/tents$", "shop/tents|store/tents")]
    [InlineData(@"^about(?:-us)?$", "about-us|about")]
    [InlineData(@"^a$|^b$", "a|b")]
    [InlineData(@"^20[12]/news$", "201/news|202/news")]
    public void Lists_a_closed_pattern(string pattern, string expected)
    {
        var list = UrlPattern.List(pattern);

        Assert.NotNull(list);
        Assert.Equal(expected.Split('|').Order(), list.Value.Urls.Order());
        Assert.False(list.Value.OpenEnd);
        Assert.False(list.Value.MatchesMore);
    }

    [Theory]
    [InlineData(@"^old/(.*)$", "old/")]
    [InlineData(@"^old/.*", "old/")]
    [InlineData(@"^old(/.*)?$", "old")]
    [InlineData(@"^old/(.+)$", "old/")]
    public void Lists_the_start_of_an_open_pattern(string pattern, string expected)
    {
        var list = UrlPattern.List(pattern);

        Assert.NotNull(list);
        Assert.Equal([expected], list.Value.Urls);
        Assert.True(list.Value.OpenEnd);
        Assert.True(list.Value.MatchesMore);
    }

    [Theory]
    [InlineData("old-page")]
    [InlineData("^old-page")]
    [InlineData("old-page$")]
    public void A_pattern_without_both_anchors_matches_more(string pattern)
    {
        var list = UrlPattern.List(pattern);

        Assert.Equal(["old-page"], list!.Value.Urls);
        Assert.True(list.Value.MatchesMore);
    }

    [Theory]
    [InlineData(@"^news/(\d+)$")]
    [InlineData(@"^news/([0-9]+)/(.*)$")]
    [InlineData(@"^(.*)/print$")]
    [InlineData(@"[A-Z]")]
    [InlineData(@"^[^/]+$")]
    [InlineData(@"^(?!admin)old$")]
    [InlineData(@"^a{2}$")]
    [InlineData(@"^(old$")]
    [InlineData(@"^([abcdefghij][abcdefghij][abcdefghij])$")]
    public void Refuses_a_pattern_that_cannot_be_listed(string pattern) => Assert.Null(UrlPattern.List(pattern));
}
