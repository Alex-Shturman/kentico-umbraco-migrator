using System.Net;
using KenticoMigrator.Run;
using KenticoMigrator.Tests.Support;

namespace KenticoMigrator.Tests.Run;

public sealed class UrlCheckTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("km-check-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>A site from a table: "/path" to a status, or to the address it redirects to. Anything else is a 404.</summary>
    private sealed class FakeSite(Dictionary<string, string> answers) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Requested)
            {
                Requested.Add(url);
            }

            var answer = answers.GetValueOrDefault(url) ?? answers.GetValueOrDefault(request.RequestUri.PathAndQuery) ?? "404";
            if (answer == "down")
            {
                throw new HttpRequestException("refused");
            }

            if (int.TryParse(answer, out var status))
            {
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
            }

            var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
            redirect.Headers.Location = new Uri(answer, UriKind.RelativeOrAbsolute);
            return Task.FromResult(redirect);
        }
    }

    private static async Task<UrlCheckResult> CheckOne(string url, Dictionary<string, string> site, bool asWritten = false)
    {
        using var http = new HttpClient(new FakeSite(site));
        var checker = new UrlChecker(http, asWritten ? null : new Uri("https://new.example"), ["kayaks.example", "www.kayaks.example", "canoes.example"]);
        return Assert.Single(await checker.CheckAsync([new ListedUrl(url, 1)], Ct));
    }

    [Theory]
    [InlineData("/about", UrlResults.Ok, 0)]
    [InlineData("/About.aspx", UrlResults.Redirect, 1)]
    [InlineData("/two", UrlResults.Chain, 2)]
    [InlineData("/gone", UrlResults.NotFound, 0)]
    [InlineData("/to-gone", UrlResults.NotFound, 1)]
    [InlineData("/broken", UrlResults.Error, 0)]
    [InlineData("/down", UrlResults.Error, 0)]
    [InlineData("/loop", UrlResults.Error, 2)]
    [InlineData("/partner", UrlResults.OtherHost, 1)]
    [InlineData("/public", UrlResults.OtherHost, 1)]
    [InlineData("https://www.kayaks.example/About.aspx", UrlResults.Redirect, 1)]
    [InlineData("https://elsewhere.example/about", UrlResults.Skipped, 0)]
    public async Task Classifies_what_an_old_url_ends_in(string url, string result, int steps)
    {
        var site = new Dictionary<string, string>
        {
            ["/about"] = "200",
            ["/About.aspx"] = "/about",
            ["/two"] = "/About.aspx",
            ["/to-gone"] = "/gone",
            ["/broken"] = "500",
            ["/down"] = "down",
            ["/loop"] = "/pool",
            ["/pool"] = "/loop",
            ["/partner"] = "https://elsewhere.example/",
            ["/public"] = "https://www.kayaks.example/public",
        };

        var answer = await CheckOne(url, site);

        Assert.Equal(result, answer.Result);
        Assert.Equal(steps, answer.Steps.Count);
    }

    [Fact]
    public async Task As_written_the_other_host_itself_is_asked()
    {
        var site = new Dictionary<string, string>
        {
            ["http://canoes.example/"] = "https://canoes.example/",
            ["https://canoes.example/"] = "https://www.kayaks.example/canoes",
            ["https://www.kayaks.example/canoes"] = "200",
        };

        var answer = await CheckOne("http://canoes.example/", site, asWritten: true);

        Assert.Equal(UrlResults.Chain, answer.Result);
        Assert.Equal(["https://canoes.example/", "https://www.kayaks.example/canoes"], answer.Steps);
        Assert.Equal(UrlResults.Skipped, (await CheckOne("/about", site, asWritten: true)).Result);
    }

    [Fact]
    public async Task Never_requests_a_foreign_host()
    {
        var handler = new FakeSite(new() { ["/partner"] = "https://elsewhere.example/" });
        using var http = new HttpClient(handler);

        await new UrlChecker(http, new Uri("https://new.example"), []).CheckAsync([new("/partner", 1), new("https://elsewhere.example/x", 1)], Ct);

        Assert.Equal(["https://new.example/partner"], handler.Requested);
    }

    [Fact]
    public void Reads_a_plain_list()
    {
        var urls = UrlList.Parse(["# old URLs", "", "/About.aspx", "/about.aspx", "https://kayaks.example/visit#map", "not a url", "\"/a,b\""]);

        Assert.Equal([new("/About.aspx", 2), new("https://kayaks.example/visit", 1), new("/a,b", 1)], urls);
    }

    [Fact]
    public void Reads_a_search_console_export()
    {
        var urls = UrlList.Parse(["Top pages,Clicks,Impressions,CTR,Position", "https://kayaks.example/About.aspx?ref=1,12,340,3.5%,8.1"]);

        Assert.Equal([new("https://kayaks.example/About.aspx?ref=1", 1)], urls);
    }

    [Fact]
    public void Reads_an_iis_log()
    {
        var urls = UrlList.Parse(
        [
            "#Software: Microsoft Internet Information Services 10.0",
            "#Fields: date time cs-method cs-uri-stem cs-uri-query sc-status",
            "2026-12-01 10:00:00 GET /brand-search/Sea+Spirit - 200",
            "2026-12-01 10:00:01 GET /About.aspx utm=1 301",
            "2026-12-01 10:00:02 GET /wp-login.php - 404",
            "2026-12-01 10:00:03 POST /Contact - 200",
            "2026-12-01 10:00:04 GET /CMSPages/GetResource.ashx - 200",
        ]);

        Assert.Equal([new("/brand-search/Sea%20Spirit", 1), new("/About.aspx", 1)], urls);
    }

    [Fact]
    public void Reads_an_access_log()
    {
        var urls = UrlList.Parse(
        [
            "203.0.113.7 - - [01/Dec/2026:10:00:00 +0000] \"GET /visit?x=1 HTTP/1.1\" 200 512 \"-\" \"Mozilla/5.0\"",
            "203.0.113.7 - - [01/Dec/2026:10:00:00 +0000] \"GET /admin.php HTTP/1.1\" 404 12 \"-\" \"bot\"",
        ]);

        Assert.Equal([new("/visit", 1)], urls);
    }

    [Theory]
    [InlineData("/about", ExitCodes.Success)]
    [InlineData("/about\n/two\n/gone", ExitCodes.ItemErrors)]
    public async Task The_command_writes_urls_csv_and_the_exit_code(string list, int expected)
    {
        var path = Path.Combine(_dir, "list.txt");
        File.WriteAllText(path, list);
        var output = new StringWriter();
        using var http = new HttpClient(new FakeSite(new() { ["/"] = "200", ["/about"] = "200", ["/one"] = "/about", ["/two"] = "/one" }));

        var exit = await UrlCheckCommand.RunAsync(path, SourceFactory.SampleProfile(), new Uri("https://new.example"), _dir, http, output, Ct);

        Assert.Equal(expected, exit);
        var csv = File.ReadAllText(Path.Combine(_dir, "urls.csv"));
        Assert.StartsWith("old_url,hits,result,status,redirects,path\n/about,1,ok,200,0,\n", csv);
        if (expected != ExitCodes.Success)
        {
            Assert.Contains("/two,1,chain,200,2,https://new.example/one -> https://new.example/about\n", csv);
            Assert.Contains("/gone,1,not found,404,0,\n", csv);
            Assert.Contains("not found: /gone (404)", output.ToString());
        }
    }

    [Fact]
    public async Task An_unreachable_site_or_an_empty_list_is_a_configuration_error()
    {
        var path = Path.Combine(_dir, "list.txt");
        File.WriteAllText(path, "/about");
        using var down = new HttpClient(new FakeSite(new() { ["/"] = "down" }));
        Task<int> Run() => UrlCheckCommand.RunAsync(path, SourceFactory.SampleProfile(), new Uri("https://new.example"), _dir, down, TextWriter.Null, Ct);

        await Assert.ThrowsAsync<InvalidDataException>(Run);
        File.WriteAllText(path, "# nothing");
        await Assert.ThrowsAsync<InvalidDataException>(Run);
    }
}
