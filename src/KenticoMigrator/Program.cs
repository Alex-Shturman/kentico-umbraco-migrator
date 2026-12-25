using System.Reflection;
using KenticoMigrator.Kentico;
using KenticoMigrator.Migration;
using KenticoMigrator.Run;
using KenticoMigrator.Umbraco;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

if (!CliArguments.TryParse(args, out var cli, out var parseError))
{
    Console.Error.WriteLine(parseError);
    Console.Error.WriteLine("Usage: KenticoMigrator <counts|plan|migrate|check> --profile <path> [--overwrite-edited] [--run-dir <path>] [--urls <path> [--as-written]] [--Section:Key=Value ...]");
    return ExitCodes.ConfigurationOrPlanError;
}

try
{
    var config = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddEnvironmentVariables("KM_")
        .AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true)
        .AddCommandLine([.. cli!.ConfigArguments])
        .Build();

    var profile = SiteProfile.Load(cli.Profile);

    var runDir = cli.RunDir ?? Path.Combine("runs", DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
    var baseUrl = config["Umbraco:BaseUrl"] is { Length: > 0 } url ? url : UmbracoOptions.DefaultBaseUrl;
    var allowUntrusted = bool.TryParse(config["Umbraco:AllowUntrustedCertificate"], out var untrusted) && untrusted;

    if (cli.Command == CliArguments.Check)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var site) || site.Scheme is not ("http" or "https"))
        {
            throw new InvalidDataException("Umbraco:BaseUrl must be an absolute http or https URL.");
        }

        using var http = UrlCheckCommand.CreateClient(allowUntrusted);
        return await UrlCheckCommand.RunAsync(cli.Urls!, profile, cli.AsWritten ? null : site, runDir, http, Console.Out, cancellation.Token);
    }

    var connectionString = config["Kentico:ConnectionString"];
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        Console.Error.WriteLine("Kentico:ConnectionString is not configured (user secret, KM_Kentico__ConnectionString or --Kentico:ConnectionString=...).");
        return ExitCodes.ConfigurationOrPlanError;
    }

    var mediaRoot = config["Kentico:MediaRoot"] is { Length: > 0 } configured ? configured : profile.MediaRoot;
    var iisConfig = config["Kentico:IisConfig"] is { Length: > 0 } iisFile ? iisFile : profile.IisConfig;
    var siteRoot = config["Kentico:SiteRoot"] is { Length: > 0 } rootFolder ? rootFolder : profile.SiteRoot;
    var plans = cli.Command != CliArguments.Counts;
    var iisRules = plans && !string.IsNullOrWhiteSpace(iisConfig) ? IisRules.Load(iisConfig) : null;
    var diskFiles = plans && !string.IsNullOrWhiteSpace(siteRoot) ? DiskFiles.Find(siteRoot, mediaRoot) : null;
    var textWidgets = profile.PageBuilderTextWidgets.ToDictionary(w => w.Type, w => w.Property, StringComparer.OrdinalIgnoreCase);
    var reader = await KenticoReaderFactory.CreateAsync(connectionString, mediaRoot, textWidgets, profile.Culture, cancellation.Token);

    ManagementApiClient? client = null;
    try
    {
        // The secret is the switch: without it Umbraco counts as not configured. The other keys default to the local host
        // of host/README.md (the quickstart sets only the two secrets).
        if (!string.IsNullOrWhiteSpace(config["Umbraco:ClientSecret"]))
        {
            client = ManagementApiClient.Create(new UmbracoOptions(
                baseUrl,
                config["Umbraco:ClientId"] is { Length: > 0 } id ? id : UmbracoOptions.DefaultClientId,
                config["Umbraco:ClientSecret"]!,
                allowUntrusted));
        }

        Func<SourceMediaFile, bool>? mediaExists = string.IsNullOrWhiteSpace(mediaRoot)
            ? null
            : file => MediaPaths.Exists(mediaRoot, file);

        var request = new RunRequest(cli.Command, profile, runDir, cli.OverwriteEdited, mediaExists) { IisRules = iisRules, DiskFiles = diskFiles };
        var runner = new MigrationRunner(reader, client is null ? null : new UmbracoApi(client), Console.Out);
        var exit = await runner.RunAsync(request, cancellation.Token);
        Console.WriteLine($"Exit code {exit}");
        return exit;
    }
    finally
    {
        client?.Dispose();
    }
}
catch (Exception ex) when (ex is SourceSetupException or InvalidDataException or NotSupportedException or SqlException or UmbracoAuthException or UmbracoApiException)
{
    // Configuration, connection or version problem: nothing was written before this point (contracts/cli.md).
    Console.Error.WriteLine($"Error: {(ex is UmbracoApiException or UmbracoAuthException ? ApiErrors.Describe(ex) : ex.Message)}");
    return ExitCodes.ConfigurationOrPlanError;
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    // A bug or an unreadable answer: report the type only (a message could carry field content) and keep the documented exit codes.
    Console.Error.WriteLine($"Unexpected error ({ex.GetType().Name}); nothing is printed about its content.");
    return ExitCodes.ConfigurationOrPlanError;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelled.");
    return ExitCodes.ConfigurationOrPlanError;
}
