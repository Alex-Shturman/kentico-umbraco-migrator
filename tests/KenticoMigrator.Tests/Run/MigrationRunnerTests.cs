using System.Net;
using System.Text.Json;
using KenticoMigrator.Kentico;
using KenticoMigrator.Migration;
using KenticoMigrator.Run;
using KenticoMigrator.Tests.Support;
using KenticoMigrator.Umbraco;
using static KenticoMigrator.Tests.Support.SourceFactory;

namespace KenticoMigrator.Tests.Run;

public sealed class MigrationRunnerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _runDir = Path.Combine(Path.GetTempPath(), "km-runner-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public void Dispose()
    {
        if (Directory.Exists(_runDir))
        {
            Directory.Delete(_runDir, recursive: true);
        }
    }

    private static FakeUmbracoApi NewApi()
    {
        var plan = PlanBuilder.Build(SampleSite(), SampleProfile());
        var api = new FakeUmbracoApi();
        foreach (var builtIn in plan.DataTypes.Where(d => d.IsBuiltIn))
        {
            api.BuiltInDataTypes[builtIn.Name] = Guid.NewGuid();
        }

        return api;
    }

    private RunRequest Request(string command, SiteProfile? profile = null, bool overwrite = false) =>
        new(command, profile ?? SampleProfile(), _runDir, overwrite);

    private MigrationRunner Runner(IKenticoReader reader, IUmbracoApi? api, ITargetTreeClient? tree = null) => new(reader, api, _output, tree);

    private static FakeKenticoReader Reader(params SourceCounts[] counts) => new(SampleSite(), counts);

    private JsonElement ReadReport() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(_runDir, "report.json"))).RootElement.Clone();

    /// <summary>A target whose document counts come from a script: snapshot n returns the n-th entry.</summary>
    private sealed class ScriptedTree(params int[] documentsPerSnapshot) : ITargetTreeClient
    {
        private int _snapshot = -1;

        public Task<IReadOnlyList<TargetTreeNode>> GetDocumentChildrenAsync(Guid? parentKey, CancellationToken ct)
        {
            if (parentKey is not null)
            {
                return Task.FromResult<IReadOnlyList<TargetTreeNode>>([]);
            }

            _snapshot++;
            var count = documentsPerSnapshot[Math.Min(_snapshot, documentsPerSnapshot.Length - 1)];
            return Task.FromResult<IReadOnlyList<TargetTreeNode>>([.. Enumerable.Range(0, count).Select(i => new TargetTreeNode(Guid.NewGuid(), "contentPage", false))]);
        }

        public Task<int> CountMediaAsync(CancellationToken ct) => Task.FromResult(0);

        public Task<int> CountRedirectsAsync(CancellationToken ct) => Task.FromResult(0);
    }

    [Fact]
    public async Task Migrate_writes_everything_and_reports_success()
    {
        var api = NewApi();

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        var report = ReadReport();
        Assert.Equal(0, report.GetProperty("exitCode").GetInt32());
        Assert.Equal("migrate", report.GetProperty("command").GetString());
        Assert.True(report.GetProperty("items").GetArrayLength() > 0 || File.Exists(Path.Combine(_runDir, "items.csv")));
        Assert.True(File.Exists(Path.Combine(_runDir, "report.md")));
        Assert.NotEqual(JsonValueKind.Null, report.GetProperty("targetCountsBefore").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, report.GetProperty("targetCountsAfter").ValueKind);
        Assert.Contains("documents:", _output.ToString());
        Assert.Contains(api.Writes, c => c.Path == "/document");
    }

    [Fact]
    public async Task Count_drop_stops_with_exit_code_3()
    {
        var api = NewApi();

        var exit = await Runner(Reader(), api, new ScriptedTree(5, 4)).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.CountDrop, exit);
        var drops = ReadReport().GetProperty("countDrops");
        var drop = Assert.Single(drops.EnumerateArray());
        Assert.Equal("contentPage", drop.GetProperty("type").GetString());
        Assert.Equal(5, drop.GetProperty("before").GetInt32());
        Assert.Equal(4, drop.GetProperty("after").GetInt32());
    }

    /// <summary>A target whose first snapshot throws like an API refusal.</summary>
    private sealed class FailingTree : ITargetTreeClient
    {
        public Task<IReadOnlyList<TargetTreeNode>> GetDocumentChildrenAsync(Guid? parentKey, CancellationToken ct) =>
            throw new UmbracoApiException(HttpStatusCode.BadGateway, "Bad gateway", null);

        public Task<int> CountMediaAsync(CancellationToken ct) => Task.FromResult(0);

        public Task<int> CountRedirectsAsync(CancellationToken ct) => Task.FromResult(0);
    }

    /// <summary>A target whose snapshots come from a script, and where a snapshot can fail from a given number on.</summary>
    private sealed class ScriptedTreeFailingFrom(int failFromSnapshot, params int[] documentsPerSnapshot) : ITargetTreeClient
    {
        private readonly ScriptedTree _inner = new(documentsPerSnapshot);
        private int _snapshot = -1;

        public Task<IReadOnlyList<TargetTreeNode>> GetDocumentChildrenAsync(Guid? parentKey, CancellationToken ct)
        {
            if (parentKey is null && ++_snapshot >= failFromSnapshot)
            {
                throw new UmbracoApiException(HttpStatusCode.BadGateway, "Bad gateway", null);
            }

            return _inner.GetDocumentChildrenAsync(parentKey, ct);
        }

        public Task<int> CountMediaAsync(CancellationToken ct) => Task.FromResult(0);

        public Task<int> CountRedirectsAsync(CancellationToken ct) => Task.FromResult(0);
    }

    // Lets the probe through and fails everything after it, like a rejected token in the middle of a run.
    private static FakeUmbracoApi ApiThatFailsAfterTheProbe()
    {
        var api = NewApi();
        api.Failure = c => c.Path.StartsWith("/tree/document/root", StringComparison.Ordinal) ? null : new UmbracoAuthException("The token was rejected.");
        return api;
    }

    [Fact]
    public async Task Failure_in_the_read_phase_still_writes_a_report_with_exit_code_2()
    {
        var api = NewApi();
        var reader = Reader();
        reader.FailOnCountCall = 0;

        var exit = await Runner(reader, api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ConfigurationOrPlanError, exit);
        Assert.Empty(api.Writes);
        var report = ReadReport();
        Assert.Equal(2, report.GetProperty("exitCode").GetInt32());
        var issue = Assert.Single(report.GetProperty("issues").EnumerateArray());
        Assert.Equal("error", issue.GetProperty("severity").GetString());
        Assert.Contains("InvalidOperationException", issue.GetProperty("message").GetString()); // type only, never the message
        Assert.DoesNotContain("The source went away", File.ReadAllText(Path.Combine(_runDir, "report.json")));
        Assert.True(File.Exists(Path.Combine(_runDir, "report.md")));
    }

    [Fact]
    public async Task Source_setup_error_in_the_read_phase_is_reported_with_its_reason()
    {
        var api = NewApi();
        var reader = Reader();
        reader.ReadFailure = new KenticoMigrator.Kentico.SourceSetupException("The site has 2 cultures (en-US, es-ES); set \"culture\" in the profile to the one to migrate.");

        var exit = await Runner(reader, api).RunAsync(Request(CliArguments.Plan), Ct);

        Assert.Equal(ExitCodes.ConfigurationOrPlanError, exit);
        var issue = Assert.Single(ReadReport().GetProperty("issues").EnumerateArray());
        Assert.Equal("The read phase failed: The site has 2 cultures (en-US, es-ES); set \"culture\" in the profile to the one to migrate.",
            issue.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Pages_left_out_by_the_profile_culture_are_reported_as_a_warning()
    {
        var api = NewApi();
        var site = SampleSite() with { Culture = "en-US", PagesOnlyInOtherCultures = 3 };

        var exit = await Runner(new FakeKenticoReader(site), api).RunAsync(Request(CliArguments.Plan), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        var issue = Assert.Single(ReadReport().GetProperty("issues").EnumerateArray(), i => i.GetProperty("oldPath").GetString() == "source");
        Assert.Equal("warning", issue.GetProperty("severity").GetString());
        Assert.Equal("3 pages have no en-US version and are not migrated (profile culture en-US).", issue.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Failure_in_the_plan_phase_still_writes_a_report_with_exit_code_2()
    {
        var api = NewApi();
        var request = Request(CliArguments.Migrate) with { MediaFileExists = _ => throw new InvalidOperationException("The file system went away") };

        var site = SampleSite() with { MediaFiles = [MediaFile(GuidFor(100), "Gallery", "a.jpg")] };

        var exit = await Runner(new FakeKenticoReader(site), api).RunAsync(request, Ct);

        Assert.Equal(ExitCodes.ConfigurationOrPlanError, exit);
        Assert.Empty(api.Writes);
        var report = ReadReport();
        Assert.Equal(2, report.GetProperty("exitCode").GetInt32());
        var issue = Assert.Single(report.GetProperty("issues").EnumerateArray());
        Assert.Equal("plan", issue.GetProperty("oldPath").GetString());
        Assert.Contains("InvalidOperationException", issue.GetProperty("message").GetString()); // type only, never the message
        Assert.DoesNotContain("The file system went away", File.ReadAllText(Path.Combine(_runDir, "report.json")));
        Assert.True(File.Exists(Path.Combine(_runDir, "report.md")));
    }

    [Fact]
    public async Task Failure_in_the_first_snapshot_still_writes_a_report_with_exit_code_2()
    {
        var api = NewApi();

        var exit = await Runner(Reader(), api, new FailingTree()).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ConfigurationOrPlanError, exit);
        Assert.Empty(api.Writes);
        var report = ReadReport();
        Assert.Equal(2, report.GetProperty("exitCode").GetInt32());
        var issue = Assert.Single(report.GetProperty("issues").EnumerateArray());
        Assert.Contains("HTTP 502 Bad gateway", issue.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Run_that_throws_after_a_count_dropped_returns_3_after_a_second_snapshot()
    {
        var api = ApiThatFailsAfterTheProbe();

        var exit = await Runner(Reader(), api, new ScriptedTree(5, 4)).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.CountDrop, exit);
        var report = ReadReport();
        Assert.Equal(3, report.GetProperty("exitCode").GetInt32());
        Assert.Equal(5, Assert.Single(report.GetProperty("countDrops").EnumerateArray()).GetProperty("before").GetInt32());
        Assert.Contains("The run stopped early", File.ReadAllText(Path.Combine(_runDir, "report.json")));
    }

    [Fact]
    public async Task Run_that_throws_without_a_drop_returns_1_and_reports_the_second_snapshot()
    {
        var api = ApiThatFailsAfterTheProbe();

        var exit = await Runner(Reader(), api, new ScriptedTree(5, 5)).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        Assert.NotEqual(JsonValueKind.Null, ReadReport().GetProperty("targetCountsAfter").ValueKind);
    }

    [Fact]
    public async Task Run_that_throws_and_cannot_take_the_second_snapshot_returns_1_and_says_so()
    {
        var api = ApiThatFailsAfterTheProbe();

        var exit = await Runner(Reader(), api, new ScriptedTreeFailingFrom(1, 5)).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        var report = ReadReport();
        Assert.Equal(JsonValueKind.Null, report.GetProperty("targetCountsAfter").ValueKind);
        Assert.Contains("second snapshot", File.ReadAllText(Path.Combine(_runDir, "report.json")));
    }

    [Fact]
    public async Task Failed_item_gives_exit_code_1_and_run_finishes()
    {
        var api = NewApi();
        var failingKey = GuidFor(2);
        api.Failure = c => c.Method == HttpMethod.Post && c.Path == "/document" && c.Body?["id"]?.GetValue<string>() == failingKey.ToString("D")
            ? FakeUmbracoApi.Problem(HttpStatusCode.BadRequest, "Validation failed")
            : null;

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        Assert.True(File.Exists(Path.Combine(_runDir, "report.json")), "the report is written although an item failed");
        Assert.Contains("HTTP 400 Validation failed", File.ReadAllText(Path.Combine(_runDir, "items.csv")));
        Assert.DoesNotContain("detail that must never", File.ReadAllText(Path.Combine(_runDir, "report.json")));
        Assert.True(api.Writes.Count(c => c.Path == "/document") > 1, "the other pages were still written");
    }

    [Fact]
    public async Task Plan_errors_give_exit_code_2_and_no_writes()
    {
        var api = NewApi();
        var profile = SampleProfile();
        var broken = profile with { Types = [profile.Types[0] with { AllowedChildren = ["contentPage", "ghostType"] }, .. profile.Types.Skip(1)] };

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate, broken), Ct);

        Assert.Equal(ExitCodes.ConfigurationOrPlanError, exit);
        Assert.Empty(api.Writes);
        Assert.Contains("ghostType", File.ReadAllText(Path.Combine(_runDir, "report.json")));
    }

    [Fact]
    public async Task Preview_falls_back_to_plan_only_when_target_unreachable()
    {
        var api = NewApi();
        api.Failure = _ => new UmbracoAuthException("The Umbraco token endpoint answered HTTP 400.");

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Plan), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        var report = ReadReport();
        Assert.Equal(JsonValueKind.Null, report.GetProperty("targetCountsBefore").ValueKind);
        Assert.Contains("not reachable", File.ReadAllText(Path.Combine(_runDir, "report.md")));
        Assert.Empty(api.Writes);
    }

    [Fact]
    public async Task Preview_without_umbraco_configuration_is_plan_only()
    {
        var exit = await Runner(Reader(), api: null).RunAsync(Request(CliArguments.Plan), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("not reachable", File.ReadAllText(Path.Combine(_runDir, "report.md")));
    }

    [Fact]
    public async Task Preview_on_empty_target_reports_would_create_and_writes_nothing()
    {
        var api = NewApi();

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Plan), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(api.Writes);
        var items = File.ReadAllText(Path.Combine(_runDir, "items.csv"));
        Assert.Contains("WouldCreate", items);
        Assert.DoesNotContain(",Created,", items);
    }

    [Fact]
    public async Task Migrate_with_unreachable_target_gives_exit_code_2()
    {
        var api = NewApi();
        api.Failure = _ => FakeUmbracoApi.Problem(HttpStatusCode.BadGateway, "Bad gateway");

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ConfigurationOrPlanError, exit);
        Assert.Empty(api.Writes);
    }

    [Fact]
    public async Task Migrate_without_umbraco_configuration_gives_exit_code_2()
    {
        var exit = await Runner(Reader(), api: null).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ConfigurationOrPlanError, exit);
    }

    [Fact]
    public async Task Changed_source_counts_are_a_warning_not_a_failure()
    {
        var api = NewApi();
        var before = FakeKenticoReader.Of(SampleSite());
        var after = before with { Aliases = before.Aliases + 1 };

        var exit = await Runner(Reader(before, after), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        var issues = ReadReport().GetProperty("issues").EnumerateArray().ToList();
        Assert.Contains(issues, i => i.GetProperty("severity").GetString() == "warning" && i.GetProperty("message").GetString()!.Contains("source", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Missing_in_source_items_are_reported()
    {
        var api = NewApi();
        var runner = Runner(Reader(), api);
        await runner.RunAsync(Request(CliArguments.Migrate), Ct);
        var home = PlanBuilder.Build(SampleSite(), SampleProfile()).Documents.Single(d => d.OldPath == "/Home");
        api.Seed("document", Guid.NewGuid(), new System.Text.Json.Nodes.JsonObject
        {
            ["documentType"] = new System.Text.Json.Nodes.JsonObject { ["id"] = Guid.NewGuid().ToString("D") },
            ["variants"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["name"] = "Removed page" }),
            ["values"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["alias"] = PlanAliases.SourceKey, ["value"] = "node-gone" }),
        }, parent: home.Key);

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        var missing = Assert.Single(ReadReport().GetProperty("missingInSource").EnumerateArray());
        Assert.Equal("node-gone", missing.GetProperty("sourceKey").GetString());
        Assert.Contains("missing in source", _output.ToString());
    }

    [Fact]
    public async Task Counts_command_prints_both_sides_and_writes_nothing()
    {
        var api = NewApi();

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Counts), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(api.Writes);
        Assert.False(Directory.Exists(_runDir));
        var text = _output.ToString();
        Assert.Contains("source:", text);
        Assert.Contains("target:", text);
        Assert.Contains("CMS.MenuItem", text);
    }

    [Fact]
    public async Task Overwrite_option_reaches_the_document_sync()
    {
        var api = NewApi();
        await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);
        var docKey = PlanBuilder.Build(SampleSite(), SampleProfile()).Documents.First(d => d.OldPath == "/About").Key;
        api.Stored("document", docKey)!["values"]!.AsArray().Single(v => v!["alias"]!.GetValue<string>() == "title")!["value"] = "Edited";

        var skipped = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);
        var overwritten = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate, overwrite: true), Ct);

        Assert.Equal(ExitCodes.Success, skipped);
        Assert.Equal(ExitCodes.Success, overwritten);
        Assert.Contains("edited in Umbraco, overwritten: 1", _output.ToString());
        Assert.Contains("edited in Umbraco, not updated: 1", _output.ToString());
    }

    [Fact]
    public async Task Media_is_synced_before_pages_and_a_rerun_changes_nothing()
    {
        var site = SampleSite() with
        {
            Attachments = [Attachment(GuidFor(900), 11, "teaser.jpg", fieldColumn: "ArticleTeaserImage")],
        };
        var plan = PlanBuilder.Build(site, SampleProfile());
        var article = plan.Documents.Single(d => d.OldPath == "/Articles/First-trip");
        Assert.NotNull(article.Values["teaserImage"].Raw);
        var api = NewApi();
        var reader = new FakeKenticoReader(site);

        await Runner(reader, api).RunAsync(Request(CliArguments.Migrate), Ct);

        var firstMedia = api.Writes.ToList().FindIndex(c => c.Path == "/media");
        var firstDocument = api.Writes.ToList().FindIndex(c => c.Path == "/document");
        Assert.InRange(firstMedia, 0, firstDocument - 1);
        var picker = api.Stored("document", article.Key)!["values"]!.AsArray()
            .Single(v => v!["alias"]!.GetValue<string>() == "teaserImage")!["value"]!.AsArray();
        Assert.Equal(GuidFor(900).ToString("D"), picker.Single()!["mediaKey"]!.GetValue<string>());

        var second = await Runner(reader, api).RunAsync(Request(CliArguments.Migrate), Ct);
        Assert.Equal(ExitCodes.Success, second);
        var items = File.ReadAllText(Path.Combine(_runDir, "items.csv"));
        Assert.DoesNotContain(",Created,", items);
        Assert.DoesNotContain(",Updated,", items);
        Assert.Contains("media,", items);
    }

    [Fact]
    public async Task A_picker_does_not_point_at_media_that_failed()
    {
        var site = SampleSite() with
        {
            Attachments = [Attachment(GuidFor(900), 11, "teaser.jpg", fieldColumn: "ArticleTeaserImage")],
        };
        var plan = PlanBuilder.Build(site, SampleProfile());
        var article = plan.Documents.Single(d => d.OldPath == "/Articles/First-trip");
        var api = NewApi();
        var reader = new FakeKenticoReader(site);
        reader.MissingFiles.Add(GuidFor(900));

        var exit = await Runner(reader, api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        var picker = api.Stored("document", article.Key)!["values"]!.AsArray()
            .Single(v => v!["alias"]!.GetValue<string>() == "teaserImage")!["value"];
        Assert.Null(picker);
        Assert.Contains("failed media: FileNotFoundException", _output.ToString());
    }

    [Fact]
    public async Task Link_statistics_and_unresolved_links_reach_the_report()
    {
        var site = SampleSite();
        site = site with
        {
            Documents =
            [
                .. site.Documents.Where(d => d.NodeId != 11),
                Doc(11, 10, "CMS.Article", "/Articles/First-trip", name: "First trip", order: 1,
                    fields: Fields(("ArticleName", "First trip"), ("ArticleText", "<p><a href=\"/About\">a</a> <a href=\"/gone.aspx\">b</a> <a href=\"https://elsewhere.example/\">c</a></p>"))),
            ],
        };
        var api = NewApi();

        var exit = await Runner(new FakeKenticoReader(site), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        var links = ReadReport().GetProperty("links");
        Assert.Equal(1, links.GetProperty("rewritten").GetInt32());
        Assert.Equal(1, links.GetProperty("external").GetInt32());
        var unresolved = Assert.Single(links.GetProperty("unresolved").EnumerateArray());
        Assert.Equal("/Articles/First-trip", unresolved.GetProperty("oldPath").GetString());
        Assert.Equal("/gone.aspx", unresolved.GetProperty("href").GetString());
        Assert.Contains("/Articles/First-trip links to /gone.aspx", File.ReadAllText(Path.Combine(_runDir, "report.md")));
        Assert.Contains("links: 1 rewritten, 1 external", _output.ToString());
    }

    [Fact]
    public async Task Redirects_are_registered_from_the_urls_read_back_and_reported_by_reason()
    {
        var api = NewApi();
        var plan = PlanBuilder.Build(SampleSite(), SampleProfile());
        var about = plan.Documents.Single(d => d.OldPath == "/About");
        api.DocumentUrls[about.Key] = "/about-us/";

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.NotEmpty(api.Redirects);
        Assert.All(api.Redirects, r => Assert.Equal(about.Key.ToString("D"), r.ContentKey));
        Assert.Contains(api.Redirects, r => r.Url == "/About.aspx");
        var csv = File.ReadAllText(Path.Combine(_runDir, "redirects.csv"));
        Assert.Contains("/About.aspx,/about-us/,", csv);
        var summaries = ReadReport().GetProperty("redirects").EnumerateArray().ToList();
        Assert.Equal(api.Redirects.Count, summaries.Sum(s => s.GetProperty("created").GetInt32()));
        Assert.Contains("redirects:", _output.ToString());

        var second = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);
        Assert.Equal(ExitCodes.Success, second);
        Assert.Equal(0, ReadReport().GetProperty("redirects").EnumerateArray().Sum(s => s.GetProperty("created").GetInt32()));
        Assert.Equal(api.Redirects.Count, ReadReport().GetProperty("redirects").EnumerateArray().Sum(s => s.GetProperty("existing").GetInt32()));
    }

    [Fact]
    public async Task Preview_plans_redirects_but_sends_none()
    {
        var api = NewApi();
        var plan = PlanBuilder.Build(SampleSite(), SampleProfile());
        api.DocumentUrls[plan.Documents.Single(d => d.OldPath == "/About").Key] = "/about-us/";

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Plan), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(api.Redirects);
        Assert.DoesNotContain(api.Calls, c => c.Path == "/kentico-migration/redirects");
        Assert.Contains("planned for pages that already exist, nothing sent", _output.ToString());
    }

    [Fact]
    public async Task A_page_planned_as_published_but_unpublished_stays_so_and_is_listed_in_the_report()
    {
        var api = NewApi();
        var plan = PlanBuilder.Build(SampleSite(), SampleProfile());
        var about = plan.Documents.Single(d => d.OldPath == "/About");
        await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);
        await api.SendAsync(HttpMethod.Put, $"/document/{about.Key:D}/unpublish", new { cultures = (string[]?)null }, Ct);
        api.Calls.Clear();

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.DoesNotContain(api.Writes, c => c.Path.EndsWith("/publish", StringComparison.Ordinal));
        Assert.Equal("Draft", api.Stored("document", about.Key)!["variants"]![0]!["state"]!.GetValue<string>());
        var report = File.ReadAllText(Path.Combine(_runDir, "report.md"));
        Assert.Contains($"/About: Page {about.Key:D} is planned as published but not published in Umbraco", report);
        Assert.Contains("planned as published but not published in Umbraco, review: 1", _output.ToString());
    }

    [Fact]
    public async Task A_failed_url_read_is_a_failed_redirect_item_and_the_run_still_reports()
    {
        var api = NewApi();
        api.Failure = c => c.Path.StartsWith("/document/urls", StringComparison.Ordinal) ? FakeUmbracoApi.Problem(HttpStatusCode.BadGateway, "Bad gateway") : null;

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        var items = File.ReadAllText(Path.Combine(_runDir, "items.csv"));
        Assert.Contains("redirect,", items);
        Assert.Contains("HTTP 502 Bad gateway", items);
        Assert.Contains("verify:", _output.ToString());
        Assert.Contains("failed redirect: HTTP 502 Bad gateway", _output.ToString());
        Assert.Equal(1, ReadReport().GetProperty("exitCode").GetInt32());
        Assert.Empty(api.Redirects);
    }

    [Fact]
    public async Task Failure_after_the_writes_still_writes_the_report_and_gives_exit_code_1()
    {
        var api = NewApi();
        var redirectCalls = 0;
        // The first redirect read is the snapshot before the run; the second one is the snapshot after the writes.
        api.Failure = c => c.Path.StartsWith("/redirect-management", StringComparison.Ordinal) && ++redirectCalls == 2
            ? FakeUmbracoApi.Problem(HttpStatusCode.BadGateway, "Bad gateway")
            : null;

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        Assert.True(File.Exists(Path.Combine(_runDir, "report.json")));
        Assert.Contains("Created", File.ReadAllText(Path.Combine(_runDir, "items.csv")));
        Assert.Contains("stopped", File.ReadAllText(Path.Combine(_runDir, "report.md")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unexpected_exception_after_the_writes_still_writes_the_report_and_gives_exit_code_1()
    {
        var api = NewApi();
        var reader = new FakeKenticoReader(SampleSite()) { FailOnCountCall = 1 };

        var exit = await Runner(reader, api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        Assert.Contains("Created", File.ReadAllText(Path.Combine(_runDir, "items.csv")));
        var report = File.ReadAllText(Path.Combine(_runDir, "report.md"));
        Assert.Contains("InvalidOperationException", report);
        Assert.DoesNotContain("went away", report);
    }

    [Fact]
    public async Task Cancel_after_the_writes_started_writes_the_report_and_gives_exit_code_1()
    {
        var api = NewApi();
        using var cancel = new CancellationTokenSource();
        var posts = 0;
        api.Failure = c =>
        {
            if (c.Method == HttpMethod.Post && c.Path == "/document" && ++posts == 3)
            {
                cancel.Cancel();
                return new OperationCanceledException(cancel.Token);
            }

            return null;
        };

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), cancel.Token);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        Assert.Contains("cancelled", File.ReadAllText(Path.Combine(_runDir, "report.md")), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_runDir, "items.csv")).Count(l => l.StartsWith("document,", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Pages_written_before_an_abort_are_in_the_report()
    {
        var api = NewApi();
        var posts = 0;
        api.Failure = c => c.Method == HttpMethod.Post && c.Path == "/document" && ++posts == 4
            ? new UmbracoAuthException("The Umbraco API rejected a freshly issued token (HTTP 401).")
            : null;

        var exit = await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Equal(ExitCodes.ItemErrors, exit);
        var documents = File.ReadAllLines(Path.Combine(_runDir, "items.csv")).Where(l => l.StartsWith("document,", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, documents.Count);
        Assert.All(documents, l => Assert.Contains(",Created,", l));
    }

    [Fact]
    public async Task Edited_template_is_counted_and_the_overwrite_option_reaches_the_schema_sync()
    {
        var api = NewApi();
        await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);
        var templateKey = PlanBuilder.Build(SampleSite(), SampleProfile()).Templates.Single(t => t.Alias == "migratedPage").Key;
        api.Stored("template", templateKey)!["content"] = "<p>changed in the back office</p>";

        await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);
        Assert.Contains("edited in Umbraco, not updated: 1", _output.ToString());
        Assert.Equal("<p>changed in the back office</p>", api.Stored("template", templateKey)!["content"]!.GetValue<string>());

        await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate, overwrite: true), Ct);
        Assert.Contains("edited in Umbraco, overwritten: 1", _output.ToString());
        Assert.Contains("migrator-fingerprint", api.Stored("template", templateKey)!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Edited_items_are_labelled_by_kind_on_the_console()
    {
        var api = NewApi();
        await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);
        var templateKey = PlanBuilder.Build(SampleSite(), SampleProfile()).Templates.Single(t => t.Alias == "migratedPage").Key;
        api.Stored("template", templateKey)!["content"] = "<p>changed</p>";
        var aboutKey = PlanBuilder.Build(SampleSite(), SampleProfile()).Documents.First(d => d.OldPath == "/About").Key;
        api.Stored("document", aboutKey)!["values"]!.AsArray().Single(v => v!["alias"]!.GetValue<string>() == "title")!["value"] = "Edited";
        _output.GetStringBuilder().Clear();

        await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);

        Assert.Contains("edited in Umbraco, not updated: 2 (documents 1, templates 1)", _output.ToString());
    }

    [Fact]
    public async Task Documents_summary_counts_pages_and_reports_sorts_separately()
    {
        var api = NewApi();
        var site = SampleSite();
        await Runner(Reader(), api).RunAsync(Request(CliArguments.Migrate), Ct);
        var homeKey = GuidFor(1);
        var reversed = api.ChildrenOf(homeKey).Reverse().Select((key, index) => new { id = key, sortOrder = index }).ToArray();
        await api.SendAsync(HttpMethod.Put, "/document/sort", new { parent = new { id = homeKey }, sorting = reversed }, Ct);
        // One page changes in the source, so the run writes under Home and puts its children in the planned order again.
        var changed = site with { Documents = [.. site.Documents.Select(d => d.NodeId == 2 ? d with { Name = "About the shop" } : d)] };
        _output.GetStringBuilder().Clear();

        await Runner(new FakeKenticoReader(changed), api).RunAsync(Request(CliArguments.Migrate), Ct);

        var line = _output.ToString().Split('\n').First(l => l.StartsWith("documents:", StringComparison.Ordinal));
        var pages = PlanBuilder.Build(site, SampleProfile()).Documents.Count;
        Assert.StartsWith($"documents: 1 Updated, {pages - 1} Unchanged; sorts: 1 Updated", line);
    }

    [Fact]
    public async Task Iis_rules_and_files_on_disk_reach_the_target_and_the_report()
    {
        var web = Directory.CreateTempSubdirectory("km-web-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(web, "ads.txt"), "x");
            File.WriteAllText(Path.Combine(web, "web.config"),
                """
                <configuration><system.webServer><rewrite><rules>
                  <rule name="company"><match url="^company$" /><action type="Redirect" url="/About" /></rule>
                  <rule name="https"><match url="(.*)" /><conditions><add input="{HTTPS}" pattern="off" /></conditions><action type="Redirect" url="https://{HTTP_HOST}/{R:1}" /></rule>
                </rules></rewrite></system.webServer></configuration>
                """);
            var api = NewApi();
            api.DocumentUrls[GuidFor(2)] = "/about/";
            var request = Request(CliArguments.Migrate) with
            {
                IisRules = IisRules.Load(Path.Combine(web, "web.config")),
                DiskFiles = DiskFiles.Find(web, null),
            };

            var exit = await Runner(Reader(), api).RunAsync(request, Ct);

            Assert.Equal(ExitCodes.Success, exit);
            Assert.Contains(api.Redirects, r => r.Url == "/company");
            Assert.Contains("/company,/about/,", File.ReadAllText(Path.Combine(_runDir, "redirects.csv")));
            Assert.Contains("iis rule,https,(.*),", File.ReadAllText(Path.Combine(_runDir, "skipped.csv")));
            Assert.Equal("url,bytes\n/ads.txt,1\n", File.ReadAllText(Path.Combine(_runDir, "files.csv")));
            Assert.Equal("x", File.ReadAllText(Path.Combine(_runDir, "wwwroot", "ads.txt")));
            var report = File.ReadAllText(Path.Combine(_runDir, "report.md"));
            Assert.Contains("## Files on disk", report);
            Assert.Contains("- Old URLs planned as redirects: 1 ", report);
            Assert.Contains("- Rules and URLs to look at: 1 ", report);
            Assert.Contains("applicationHost.config", report);
        }
        finally
        {
            Directory.Delete(web, recursive: true);
        }
    }

    [Fact]
    public async Task Without_a_web_config_the_report_says_that_server_rules_are_missing()
    {
        await Runner(Reader(), null).RunAsync(Request(CliArguments.Plan), Ct);

        var report = File.ReadAllText(Path.Combine(_runDir, "report.md"));
        Assert.Contains("No web.config was given", report);
        Assert.Contains("applicationHost.config", report);
    }

    [Fact]
    public async Task Host_names_missing_in_the_profile_are_a_warning()
    {
        var site = SampleSite() with
        {
            Hosts = [new SourceHost("kayaks.example", null), new SourceHost("canoes.example", "/Catalog"), new SourceHost("www.kayaks.example", null)],
        };

        await Runner(new FakeKenticoReader(site), null).RunAsync(Request(CliArguments.Plan), Ct);

        var issues = ReadReport().GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("message").GetString()!).Where(m => m.Contains(".example")).ToList();
        Assert.Equal(2, issues.Count);
        Assert.Contains("canoes.example, which is not in ownHosts", issues[0]);
        Assert.Contains("opens /Catalog", issues[1]);
    }
}
