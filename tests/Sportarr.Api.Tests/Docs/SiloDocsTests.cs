using FluentAssertions;

namespace Sportarr.Api.Tests.Docs;

/// <summary>
/// The Silo card on the media-servers page must exist with its link and icon,
/// like every other integration card.
/// </summary>
public class SiloDocsTests
{
    [Fact]
    public void Silo_card_exists_on_the_media_servers_page()
    {
        var page = File.ReadAllText(Path.Combine(FindRepoRoot(), "docs", "integrations", "media-servers.md"));
        var start = page.IndexOf("href=\"../silo/\"", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, "media-servers lists a Silo card");
        var end = page.IndexOf("</a>", start, StringComparison.Ordinal);
        var block = page.Substring(start, end - start);
        block.Should().Contain("<strong>Silo</strong>");
        block.Should().Contain("Metadata plugin from the Silo plugin catalog");
        block.Should().Contain("<svg ", "the card carries the Silo icon like the sibling cards do");
        block.Should().Contain("viewBox=\"0 0 512 512\"");
        block.Should().Contain("width=\"48\" height=\"48\"");
    }

    [Fact]
    public void Silo_page_does_not_claim_event_id_matching_and_mentions_enable()
    {
        var page = File.ReadAllText(Path.Combine(FindRepoRoot(), "docs", "integrations", "silo.md"));
        page.Should().NotContain("sportarr-ev");
        page.ToLower().Should().Contain("enable");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "docs", "integrations", "media-servers.md")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate the repository root");
    }
}
