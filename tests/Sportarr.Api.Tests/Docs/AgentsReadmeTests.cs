using FluentAssertions;

namespace Sportarr.Api.Tests.Docs;

/// <summary>
/// agents/README.md must count its metadata agents consistently, so the Kodi
/// section, the note about the API URL and the intro list all agree.
/// </summary>
public class AgentsReadmeTests
{
    [Fact]
    public void Agents_readme_counts_all_four_above_kodi()
    {
        var repoRoot = FindRepoRoot();
        var page = File.ReadAllText(Path.Combine(repoRoot, "agents", "README.md"));

        page.Should().Contain("the four above", "the Kodi section names the four agents above it");
        page.Should().NotContain("the three above");
        page.Should().Contain("All four can point at", "the note about the API URL covers the four agents");

        var introEnd = page.IndexOf("## How Sportarr maps", StringComparison.Ordinal);
        var intro = page.Substring(0, introEnd);
        intro.Should().Contain("Plex").And.Contain("Jellyfin").And.Contain("Emby").And.Contain("Silo");
    }

    [Fact]
    public void Agents_readme_silo_section_links_to_repo_and_wiki_and_names_folder_title_match()
    {
        var repoRoot = FindRepoRoot();
        var page = File.ReadAllText(Path.Combine(repoRoot, "agents", "README.md"));

        var start = page.IndexOf("### Silo", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, "agents/README.md has a ### Silo section");
        var afterStart = page.Substring(start + "### Silo".Length);
        var end = afterStart.IndexOf("### ", StringComparison.Ordinal);
        var section = end == -1 ? afterStart : afterStart.Substring(0, end);

        section.Should().Contain("https://github.com/Silo-Server/silo-plugin-metadata-sportarr", "the Silo section links the plugin repository");
        section.Should().Contain("https://wiki.sportarr.net/integrations/silo/", "the Silo section links the wiki page");
        section.ToLower().Should().Contain("folder title", "the Silo section states the plugin matches by folder title");
    }

    [Fact]
    public void Agents_readme_scopes_event_id_matching_to_plex_jellyfin_emby()
    {
        var repoRoot = FindRepoRoot();
        var page = File.ReadAllText(Path.Combine(repoRoot, "agents", "README.md"));

        page.Should().Contain("match key for Plex, Jellyfin and Emby", "the match-key claim names its agents");
        page.Should().NotContain("**The Sportarr id is the match key.**", "the unqualified match-key claim is gone");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "agents", "README.md")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate the repository root");
    }
}
