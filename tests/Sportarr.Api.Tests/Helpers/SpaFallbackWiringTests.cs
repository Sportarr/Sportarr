using FluentAssertions;

namespace Sportarr.Api.Tests.Helpers;

/// <summary>
/// The build base is './', so the raw built index.html carries relative
/// asset paths. The endpoint fallback must serve the same rewritten
/// document the SPA middleware serves, or a miss like /legacy/bundle.js
/// resolves ./assets/... against the miss's own directory and 404s.
/// </summary>
public class SpaFallbackWiringTests
{
    [Fact]
    public void The_spa_fallback_serves_the_rewritten_index_html()
    {
        var program = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Program.cs"));

        program.Should().NotContain("MapFallbackToFile",
            "the raw built index.html carries relative ./assets/ paths");

        var fallbackAt = program.IndexOf("app.MapFallback(", StringComparison.Ordinal);
        fallbackAt.Should().BeGreaterThan(-1, "unmatched paths still need an index.html document");
        program[(fallbackAt + "app.MapFallback(".Length)..]
            .Should().Contain("ServeIndexHtmlAsync",
                "the fallback must go through the same serve and rewrite as the middleware");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Sportarr.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate the repository root");
    }
}