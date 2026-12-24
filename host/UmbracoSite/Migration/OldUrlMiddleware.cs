using System.Text.RegularExpressions;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Web;
using Umbraco.Extensions;

namespace UmbracoSite.Migration;

/// <summary>Makes the old URL forms work that Umbraco's own redirects never see. Runs before Umbraco; GET and HEAD only.</summary>
public static partial class OldUrlMiddleware
{
    // Kentico serves files by GUID; the migrator keeps the GUID as the key of the media item.
    [GeneratedRegex(@"^/get(?:attachment|media)/(?<key>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediaByGuidRegex();

    private static readonly HashSet<string> PageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".aspx", ".asp", ".htm", ".html", ".php" };

    public static IApplicationBuilder UseOldUrls(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var request = context.Request;
        var path = request.Path.Value;
        if (path is null
            || !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            || request.Path.StartsWithSegments("/umbraco", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        if (MediaByGuidRegex().Match(path) is { Success: true } media)
        {
            if (MediaUrl(context, Guid.Parse(media.Groups["key"].ValueSpan)) is { } url)
            {
                context.Response.Redirect(url, permanent: true);
                return;
            }
        }
        else if (PageExtensions.Contains(Path.GetExtension(path))
            && !context.RequestServices.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider.GetFileInfo(path).Exists)
        {
            // Umbraco never offers a path that ends in a file extension to the content finders, so a registered redirect for
            // /old.aspx answers 404 (research R10). Appending a slash makes the redirect finder see it; the trailing slash is
            // ignored when it looks up. A file that is really in the web root is served as a file.
            request.Path = path + "/";
        }

        await next(context);
    });

    private static string? MediaUrl(HttpContext context, Guid key)
    {
        using var umbraco = context.RequestServices.GetRequiredService<IUmbracoContextFactory>().EnsureUmbracoContext();
        var url = umbraco.UmbracoContext.Media?.GetById(key)?.Url();
        return string.IsNullOrEmpty(url) || url == "#" ? null : url;
    }
}
