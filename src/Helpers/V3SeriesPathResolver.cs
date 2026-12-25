using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Helpers;

/// <summary>
/// Gives the root folder and league folder that the v3 routes report.
/// The values use the same root folder and naming settings as the importer.
/// </summary>
public sealed class V3SeriesPathResolver
{
    private const string DefaultRoot = "/data";

    private readonly FileNamingService _naming = new(NullLogger<FileNamingService>.Instance);
    private readonly MediaManagementSettings _settings;
    private readonly List<RootFolder> _roots;

    private V3SeriesPathResolver(MediaManagementSettings settings, List<RootFolder> roots)
    {
        _settings = settings;
        _roots = roots;
    }

    public static async Task<V3SeriesPathResolver> LoadAsync(SportarrDbContext db)
    {
        var settings = await db.MediaManagementSettings.AsNoTracking().FirstOrDefaultAsync();
        var roots = await db.RootFolders.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        return new V3SeriesPathResolver(settings ?? new MediaManagementSettings(), roots);
    }

    public string RootFor(League league)
    {
        var root = _roots.FirstOrDefault(r => r.Id == league.RootFolderId) ?? _roots.FirstOrDefault();
        return string.IsNullOrWhiteSpace(root?.Path) ? DefaultRoot : root.Path;
    }

    public string PathFor(League league)
    {
        var folder = _naming.BuildLeagueFolderName(_settings, league);

        // League folders can be off. Clients still need one unique path per league.
        if (string.IsNullOrEmpty(folder))
        {
            folder = league.Name.Replace(" ", "-");
        }

        return Path.Combine(RootFor(league), folder);
    }
}
