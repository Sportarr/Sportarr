using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Sportarr.Api.Endpoints;

public static class SystemAgentEndpoints
{
    public static IEndpointRouteBuilder MapSystemAgentEndpoints(this IEndpointRouteBuilder app)
    {
        // API: Download Media Server Agents
        app.MapGet("/api/system/agents", () =>
        {
            var agents = new List<object>
            {
                new
                {
                    name = "Plex",
                    type = "plex",
                    available = true,
                    downloadUrl = "/api/system/agents/plex/download"
                },
                new
                {
                    name = "Jellyfin",
                    type = "jellyfin",
                    available = true,
                    downloadUrl = "/api/system/agents/jellyfin/download",
                    repositoryUrl = "https://raw.githubusercontent.com/sportarr/Sportarr/main/agents/jellyfin/manifest.json"
                },
                new
                {
                    name = "Emby",
                    type = "emby",
                    available = true,
                    downloadUrl = "/api/system/agents/emby/download"
                },
                new
                {
                    name = "Kodi",
                    type = "kodi",
                    available = true,
                    // Not required - Kodi reads Sportarr's local NFO writer output
                    // natively (Settings > Local Metadata). This is the optional
                    // dynamic-lookup scraper addon instead.
                    downloadUrl = "/api/system/agents/kodi/download",
                    repositoryUrl = "https://raw.githubusercontent.com/Sportarr/Sportarr/main/agents/kodi/repo/addons.xml"
                },
                new
                {
                    name = "Silo",
                    type = "silo",
                    available = true,
                    downloadUrl = "/api/system/agents/silo/download",
                    repositoryUrl = "https://github.com/Silo-Server/silo-plugin-metadata-sportarr"
                }
            };

            return Results.Ok(new { agents });
        });

        app.MapGet("/api/system/agents/plex/download", async (HttpContext context, IHttpClientFactory httpClientFactory, ILogger<Program> logger) =>
        {
            var downloadUrl = await Sportarr.Api.Helpers.PluginDownloadHelper.GetPluginDownloadUrlAsync("plex-legacy", httpClientFactory.CreateClient("GitHub"), logger);
            if (downloadUrl != null)
            {
                context.Response.Redirect(downloadUrl, permanent: false);
                return;
            }

            logger.LogWarning("Could not find Plex legacy bundle asset in GitHub releases, redirecting to releases page");
            context.Response.Redirect("https://github.com/Sportarr/Sportarr/releases/latest", permanent: false);
        });

        app.MapGet("/api/system/agents/jellyfin/download", async (HttpContext context, IHttpClientFactory httpClientFactory, ILogger<Program> logger) =>
        {
            var downloadUrl = await Sportarr.Api.Helpers.PluginDownloadHelper.GetPluginDownloadUrlAsync("jellyfin", httpClientFactory.CreateClient("GitHub"), logger);
            if (downloadUrl != null)
            {
                context.Response.Redirect(downloadUrl, permanent: false);
                return;
            }

            logger.LogWarning("Could not find Jellyfin plugin asset in GitHub releases, redirecting to releases page");
            context.Response.Redirect("https://github.com/Sportarr/Sportarr/releases/latest", permanent: false);
        });

        app.MapGet("/api/system/agents/emby/download", async (HttpContext context, IHttpClientFactory httpClientFactory, ILogger<Program> logger) =>
        {
            var downloadUrl = await Sportarr.Api.Helpers.PluginDownloadHelper.GetPluginDownloadUrlAsync("emby", httpClientFactory.CreateClient("GitHub"), logger);
            if (downloadUrl != null)
            {
                context.Response.Redirect(downloadUrl, permanent: false);
                return;
            }

            logger.LogWarning("Could not find Emby plugin asset in GitHub releases, redirecting to releases page");
            context.Response.Redirect("https://github.com/Sportarr/Sportarr/releases/latest", permanent: false);
        });

        app.MapGet("/api/system/agents/kodi/download", async (HttpContext context, IHttpClientFactory httpClientFactory, ILogger<Program> logger) =>
        {
            var downloadUrl = await Sportarr.Api.Helpers.PluginDownloadHelper.GetPluginDownloadUrlAsync("kodi", httpClientFactory.CreateClient("GitHub"), logger);
            if (downloadUrl != null)
            {
                context.Response.Redirect(downloadUrl, permanent: false);
                return;
            }

            logger.LogWarning("Could not find Kodi addon asset in GitHub releases, redirecting to releases page");
            context.Response.Redirect("https://github.com/Sportarr/Sportarr/releases/latest", permanent: false);
        });

        // Silo-Server builds and releases this plugin, so the link goes to their releases.
        app.MapGet("/api/system/agents/silo/download", (HttpContext context) => context.Response.Redirect("https://github.com/Silo-Server/silo-plugin-metadata-sportarr/releases/latest", permanent: false));

        return app;
    }
}
