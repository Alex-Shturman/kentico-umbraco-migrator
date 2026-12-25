using KenticoMigrator.Kentico;
using KenticoMigrator.Migration;
using KenticoMigrator.Tests.Support;
using static KenticoMigrator.Tests.Support.SourceFactory;

namespace KenticoMigrator.Tests.Migration;

public sealed class IisRulesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("km-iis-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string name, string xml)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, xml);
        return path;
    }

    private IisRuleSet LoadRules(string rules, string maps = "") =>
        IisRules.Load(Write("web.config", $"<configuration><system.webServer><rewrite>{maps}<rules>{rules}</rules></rewrite></system.webServer></configuration>"));

    private static string Rule(string pattern, string destination, string extra = "", string action = "type=\"Redirect\" redirectType=\"Permanent\"") =>
        $"<rule name=\"r\"><match url=\"{pattern}\" />{extra}<action {action} url=\"{destination}\" /></rule>";

    /// <summary>The plan of the sample site (Home, About, Catalog/Brands/Sea-Spirit, Catalog/Products/Tandem, Articles/First-trip).</summary>
    private static MigrationPlan Import(IisRuleSet rules, params SourceAlias[] aliases)
    {
        var site = SampleSite() with { Aliases = aliases };
        return IisRuleImporter.Apply(PlanBuilder.Build(site, SampleProfile()), rules, aliases, SampleProfile());
    }

    private static string[] Imported(MigrationPlan plan) =>
        [.. plan.Documents.SelectMany(d => d.ImportedUrls.Select(u => $"{u} -> {d.OldPath}")).Order(StringComparer.Ordinal)];

    private static string[] Reasons(MigrationPlan plan) =>
        [.. plan.Skipped.Where(s => s.Category == SkipCategories.IisRule).Select(s => $"{s.OldPath}: {s.Reason}")];

    [Fact]
    public void A_rule_for_one_url_is_imported()
    {
        var plan = Import(LoadRules(Rule("^company\\.html$", "/About")));

        Assert.Equal(["/company.html -> /About"], Imported(plan));
        Assert.Empty(Reasons(plan));
    }

    [Theory]
    [InlineData("about")]
    [InlineData("~/About.aspx")]
    [InlineData("https://www.kayaks.example/about/")]
    [InlineData("https://{HTTP_HOST}/About")]
    public void Every_way_to_write_the_destination_reaches_the_page(string destination) =>
        Assert.Equal(["/company -> /About"], Imported(Import(LoadRules(Rule("^company$", destination)))));

    [Fact]
    public void A_moved_section_covers_the_pages_below_it()
    {
        var plan = Import(LoadRules(Rule("^blog/(.*)$", "/Articles/{R:1}")));

        Assert.Equal(["/blog/ -> /Articles", "/blog/First-trip -> /Articles/First-trip", "/blog/First-trip.aspx -> /Articles/First-trip"], Imported(plan));
        Assert.Contains("matches more URLs", Assert.Single(Reasons(plan)));
    }

    [Fact]
    public void An_optional_tail_covers_the_section_and_its_pages()
    {
        var imported = Imported(Import(LoadRules(Rule("^blog(/.*)?$", "/Articles{R:1}"))));

        // "/blog.aspx" would lead to a page too, but the rule does not match it.
        Assert.Equal(["/blog -> /Articles", "/blog/First-trip -> /Articles/First-trip", "/blog/First-trip.aspx -> /Articles/First-trip"], imported);
    }

    [Fact]
    public void A_chain_of_rules_becomes_one_redirect()
    {
        var plan = Import(LoadRules(Rule("^a$", "/b") + Rule("^b$", "/c") + Rule("^c$", "/About")));

        Assert.Equal(["/a -> /About", "/b -> /About", "/c -> /About"], Imported(plan));
    }

    [Fact]
    public void A_loop_is_reported()
    {
        var plan = Import(LoadRules(Rule("^a$", "/b") + Rule("^b$", "/a")));

        Assert.Empty(Imported(plan));
        Assert.All(Reasons(plan), r => Assert.Contains("lead back", r));
    }

    [Fact]
    public void The_first_rule_for_a_url_wins() =>
        Assert.Equal(["/x -> /About"], Imported(Import(LoadRules(Rule("^x$", "/About") + Rule("^x$", "/Articles")))));

    [Fact]
    public void A_rewrite_map_is_read_in_both_forms()
    {
        const string map = "<rewriteMaps><rewriteMap name=\"Old\"><add key=\"/one\" value=\"/About\" /><add key=\"/two?id=1\" value=\"/About\" /></rewriteMap></rewriteMaps>";

        var byCondition = Import(LoadRules(Rule(".*", "{C:1}", "<conditions><add input=\"{Old:{REQUEST_URI}}\" pattern=\"(.+)\" /></conditions>"), map));
        var byAction = Import(LoadRules(Rule(".*", "{Old:{REQUEST_URI}}"), map));

        Assert.Equal(["/one -> /About"], Imported(byCondition));
        Assert.Equal(["/one -> /About"], Imported(byAction));
        Assert.Contains("query string", Assert.Single(Reasons(byCondition)));
    }

    [Fact]
    public void Leaving_out_or_switching_off_the_query_string_makes_no_difference()
    {
        // IIS passes the query string on unless appendQueryString is false; Umbraco always does. The page is the same either way.
        var plan = Import(LoadRules(Rule("^a$", "/About") + Rule("^b$", "/About", action: "type=\"Redirect\" appendQueryString=\"false\"")));

        Assert.Equal(["/a -> /About", "/b -> /About"], Imported(plan));
        Assert.Empty(Reasons(plan));
    }

    [Fact]
    public void Server_wide_rules_are_named_when_the_file_has_them()
    {
        var rules = IisRules.Load(Write("applicationHost.config",
            $"<configuration><system.webServer><rewrite><globalRules>{Rule("^x$", "/About")}</globalRules></rewrite></system.webServer></configuration>"));

        var plan = Import(rules);

        Assert.Empty(Imported(plan));
        Assert.Contains("whole server", Assert.Single(Reasons(plan)));
    }

    [Theory]
    [InlineData("(.*)", "{R:1}")]
    [InlineData("^(.+)$", "{R:1}")]
    [InlineData(".*", "{R:0}")]
    [InlineData(".*", "{ToLower:{REQUEST_URI}}")]
    [InlineData(".*", "{UrlDecode:{REQUEST_URI}}")]
    [InlineData("(.*)", "{ToLower:{UrlDecode:{R:1}}}")]
    public void A_map_lookup_may_use_the_captured_path_and_built_in_functions(string pattern, string path)
    {
        const string map = "<rewriteMaps><rewriteMap name=\"Old\"><add key=\"one\" value=\"/About\" /></rewriteMap></rewriteMaps>";

        var byCondition = Import(LoadRules(Rule(pattern, "{C:1}", $"<conditions><add input=\"{{Old:{path}}}\" pattern=\"(.+)\" /></conditions>"), map));
        var byAction = Import(LoadRules(Rule(pattern, $"{{Old:{path}}}"), map));

        Assert.Equal(["/one -> /About"], Imported(byCondition));
        Assert.Equal(["/one -> /About"], Imported(byAction));
        Assert.Empty(Reasons(byCondition));
        Assert.Empty(Reasons(byAction));
    }

    [Theory]
    [InlineData(".*", "{R:1}")] // the pattern captures nothing
    [InlineData("(.*)", "{R:2}")]
    [InlineData("(.*)", "{QUERY_STRING}")]
    [InlineData("^blog/(.*)$", "{R:1}")] // only a part of the path is looked up
    public void A_map_lookup_of_something_else_than_the_path_is_reported(string pattern, string path)
    {
        const string map = "<rewriteMaps><rewriteMap name=\"Old\"><add key=\"one\" value=\"/About\" /></rewriteMap></rewriteMaps>";

        var plan = Import(LoadRules(Rule(pattern, "{C:1}", $"<conditions><add input=\"{{Old:{path}}}\" pattern=\"(.+)\" /></conditions>"), map));

        Assert.Empty(Imported(plan));
        Assert.Contains(Reasons(plan), r => r.Contains("1 entries"));
    }

    [Fact]
    public void A_map_no_rule_uses_is_reported()
    {
        var plan = Import(LoadRules("", "<rewriteMaps><rewriteMap name=\"Old\"><add key=\"/one\" value=\"/About\" /></rewriteMap></rewriteMaps>"));

        Assert.Contains("1 entries", Assert.Single(Reasons(plan)));
    }

    [Fact]
    public void Rules_and_maps_in_their_own_files_are_read()
    {
        Write("rules.config", $"<rules>{Rule("^company$", "/About")}</rules>");

        var rules = IisRules.Load(Write("web.config", "<configuration><system.webServer><rewrite><rules configSource=\"rules.config\" /></rewrite></system.webServer></configuration>"));

        Assert.Equal(["/company -> /About"], Imported(Import(rules)));
    }

    [Fact]
    public void A_config_source_outside_the_folder_is_refused()
    {
        var path = Write("web.config", "<configuration><system.webServer><rewrite><rules configSource=\"../other.config\" /></rewrite></system.webServer></configuration>");

        Assert.Contains("outside", Assert.Throws<InvalidDataException>(() => IisRules.Load(path)).Message);
    }

    [Fact]
    public void Http_redirect_and_url_mappings_are_read()
    {
        var rules = IisRules.Load(Write("web.config",
            """
            <configuration xmlns="http://schemas.microsoft.com/.NetConfiguration/v2.0">
              <system.web><urlMappings enabled="true"><add url="~/mapped.aspx" mappedUrl="~/About.aspx" /></urlMappings></system.web>
              <location path="company.html"><system.webServer>
                <httpRedirect enabled="true" destination="/About" exactDestination="true" httpResponseStatus="Permanent" />
              </system.webServer></location>
              <location path="promo"><system.webServer><httpRedirect enabled="true" destination="/About" exactDestination="true" /></system.webServer></location>
              <location path="off"><system.webServer><httpRedirect enabled="false" destination="/About" /></system.webServer></location>
            </configuration>
            """));

        var plan = Import(rules);

        Assert.Equal(["/company.html -> /About", "/mapped.aspx -> /About"], Imported(plan));
        Assert.StartsWith("/promo: A temporary redirect", Assert.Single(Reasons(plan)));
    }

    [Fact]
    public void Wildcard_and_exact_syntax_are_read()
    {
        var wildcard = Rule("blog/*", "/Articles/{R:1}").Replace("<rule ", "<rule patternSyntax=\"Wildcard\" ");
        var exact = Rule("a.b", "/About").Replace("<rule ", "<rule patternSyntax=\"ExactMatch\" ");

        // "a.b" ends in something that looks like a file extension, so it is reported, not registered.
        var plan = Import(LoadRules(wildcard + exact));

        Assert.Contains("/blog/First-trip -> /Articles/First-trip", Imported(plan));
        Assert.Contains(Reasons(plan), r => r.StartsWith("/a.b: The URL of a file", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<rule name=\"r\"><match url=\"^x$\" /><action type=\"CustomResponse\" statusCode=\"410\" /></rule>", "CustomResponse")]
    [InlineData("<rule name=\"r\"><match url=\"^x$\" /><action type=\"Redirect\" redirectType=\"Found\" url=\"/About\" /></rule>", "temporary")]
    [InlineData("<rule name=\"r\"><match url=\"^x$\" negate=\"true\" /><action type=\"Redirect\" url=\"/About\" /></rule>", "does not match")]
    [InlineData("<rule name=\"r\"><match url=\"(.*)\" /><conditions><add input=\"{HTTP_HOST}\" pattern=\"^old\\.example$\" /></conditions><action type=\"Redirect\" url=\"/{R:1}\" /></rule>", "host name (^old\\.example$)")]
    [InlineData("<rule name=\"r\"><match url=\"(.*)\" /><conditions><add input=\"{HTTPS}\" pattern=\"off\" /></conditions><action type=\"Redirect\" url=\"https://{HTTP_HOST}/{R:1}\" /></rule>", "depends on {HTTPS}")]
    [InlineData("<rule name=\"r\"><match url=\"[A-Z]\" /><action type=\"Redirect\" url=\"{ToLower:{URL}}\" /></rule>", "kind of URL")]
    [InlineData("<rule name=\"r\"><match url=\"^x$\" /><action type=\"Redirect\" url=\"https://elsewhere.example/\" /></rule>", "another host")]
    [InlineData("<rule name=\"r\"><match url=\"^x$\" /><action type=\"Redirect\" url=\"/cart\" /></rule>", "application")]
    [InlineData("<rule name=\"r\"><match url=\"^x$\" /><action type=\"Redirect\" url=\"/nowhere\" /></rule>", "not a migrated page")]
    [InlineData("<rule name=\"r\"><match url=\"^x$\" /><action type=\"Redirect\" url=\"/About?tab=2\" /></rule>", "query string")]
    [InlineData("<rule name=\"r\"><match url=\"^x\\.pdf$\" /><action type=\"Redirect\" url=\"/About\" /></rule>", "URL of a file")]
    [InlineData("<rule name=\"r\"><match url=\"^Articles$\" /><action type=\"Redirect\" url=\"/About\" /></rule>", "has this URL too")]
    public void What_cannot_become_a_redirect_is_reported_with_the_reason(string rule, string reason)
    {
        var plan = Import(LoadRules(rule));

        Assert.Empty(Imported(plan));
        Assert.Contains(reason, Assert.Single(Reasons(plan)));
    }

    [Fact]
    public void Disabled_rules_and_urls_the_page_already_has_are_silent()
    {
        var plan = Import(LoadRules(
            "<rule name=\"off\" enabled=\"false\"><match url=\"^x$\" /><action type=\"Redirect\" url=\"/About\" /></rule>" + Rule("^About\\.aspx$", "/About")));

        Assert.Empty(Imported(plan));
        Assert.Empty(Reasons(plan));
    }

    [Fact]
    public void A_condition_that_only_excludes_existing_files_does_not_matter() =>
        Assert.Equal(["/company -> /About"], Imported(Import(LoadRules(Rule("^company$", "/About",
            "<conditions><add input=\"{REQUEST_FILENAME}\" matchType=\"IsFile\" negate=\"true\" /></conditions>")))));

    [Fact]
    public void Imported_urls_get_redirects_and_resolve_links()
    {
        var plan = Import(LoadRules(Rule("^company$", "/About")));
        var about = plan.Documents.Single(d => d.OldPath == "/About");

        var redirects = RedirectPlanner.Plan(plan.Documents, new Dictionary<Guid, string> { [about.Key] = "/about/" }).Redirects;

        Assert.Contains(new PlannedRedirect("/company", about.Key, "/about/", RedirectReasons.IisRule), redirects);
        Assert.Equal((LinkKind.Document, about.Key), UrlIndex.Create(plan, [], SampleProfile()).Resolve("/company"));
    }

    [Fact]
    public void Broken_xml_is_refused_without_quoting_it()
    {
        var path = Write("web.config", "<configuration><connectionStrings password='secret-value'><oops></configuration>");

        var error = Assert.Throws<InvalidDataException>(() => IisRules.Load(path));

        Assert.DoesNotContain("secret-value", error.Message);
        Assert.Contains("line 1", error.Message);
    }

    [Fact]
    public void The_sample_web_config_is_read()
    {
        var plan = Import(IisRules.Load(RepoPaths.Combine("sample", "webroot", "web.config")));

        Assert.Contains("/company.html -> /About", Imported(plan));
        Assert.Contains("/makers/Sea-Spirit -> /Catalog/Brands/Sea-Spirit", Imported(plan));
        Assert.Contains("(.*): The rule depends on {HTTPS}.", Reasons(plan));
    }
}
