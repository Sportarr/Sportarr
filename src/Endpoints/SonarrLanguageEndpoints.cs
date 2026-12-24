using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Sportarr.Api.Services;

namespace Sportarr.Api.Endpoints;

public static class SonarrLanguageEndpoints
{
    public static IEndpointRouteBuilder MapSonarrLanguageEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/v3/language - Language list (v3 format).
        // Sync tools read it before they write a quality profile.
        app.MapGet("/api/v3/language", () => Results.Ok(LanguageDetector.CustomFormatLanguages.Select(ToV3Language)));

        app.MapGet("/api/v3/language/{id:int}", (int id) =>
        {
            var match = LanguageDetector.CustomFormatLanguages.Where(l => l.Id == id).ToList();
            return match.Count == 0
                ? Results.NotFound(new { message = "Language not found" })
                : Results.Ok(ToV3Language(match[0]));
        });

        return app;
    }

    private static object ToV3Language((int Id, string Name) language) => new
    {
        id = language.Id,
        name = language.Name,
        nameLower = language.Name.ToLowerInvariant()
    };
}
