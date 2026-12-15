namespace Sportarr.Api.Helpers;

/// <summary>
/// Rewrites the asset paths in the built index.html before serving it.
///
/// Vite emits relative asset paths when the build base is './'. The browser
/// resolves a relative path against the directory of the current route, so a
/// deep route like /iptv/channels would ask for /iptv/assets/... and miss.
/// The rewrite makes every path absolute first, then adds the UrlBase prefix.
/// </summary>
public static class SpaIndexHtmlRewriter
{
    /// <summary>
    /// Make every asset path in the served index.html absolute and prefix it
    /// with the configured UrlBase. An empty UrlBase leaves root-form paths.
    /// </summary>
    public static string RewriteAssetPaths(string html, string urlBase)
    {
        // A relative path resolves against the current route's directory.
        // Make the paths absolute before the base is added.
        html = html.Replace("href=\"./", "href=\"/");
        html = html.Replace("src=\"./", "src=\"/");

        if (!string.IsNullOrEmpty(urlBase))
        {
            // /assets/x.js -> /sportarr/assets/x.js
            html = html.Replace("href=\"/", $"href=\"{urlBase}/");
            html = html.Replace("src=\"/", $"src=\"{urlBase}/");
        }

        return html;
    }
}
