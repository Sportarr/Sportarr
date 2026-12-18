using System.Text.Json;
using FluentAssertions;

namespace Sportarr.Api.Tests.Docs;

/// <summary>
/// The Jellyfin plugin ships two builds: one for the Jellyfin 10.x server and
/// one for the 12.x server, which runs on .NET 10.
/// </summary>
public class JellyfinPluginBuildTests
{
    [Fact]
    public void Jellyfin_plugin_build_file_has_a_net8_build_for_jellyfin_10_and_a_net10_build_for_jellyfin_12()
    {
        var csproj = File.ReadAllText(Path.Combine(FindRepoRoot(), "agents", "jellyfin", "Sportarr", "Sportarr.csproj"));

        csproj.Should().Contain("Condition=\"'$(JellyfinLine)' == '12'\">net10.0<");
        csproj.Should().Contain("Condition=\"'$(JellyfinLine)' != '12'\">net8.0<");
        csproj.Should().Contain("Include=\"Jellyfin.Controller\" Version=\"10.10.*\"");
        csproj.Should().Contain("Include=\"Jellyfin.Controller\" Version=\"12.0.*\"");
        csproj.Should().Contain("Include=\"Microsoft.Extensions.Http\" Version=\"10.0.*\"");
    }

    [Fact]
    public void Release_workflow_builds_and_publishes_a_jellyfin_12_zip_beside_the_jellyfin_10_zip()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        workflow.Should().Contain("-p:JellyfinLine=12");
        workflow.Should().Contain("checksum12=");
        workflow.Should().Contain("sportarr-jellyfin12-plugin_${{ steps.bump_version.outputs.version_number }}.zip");
        workflow.Should().Contain("sportarr-jellyfin-plugin_${{ steps.bump_version.outputs.version_number }}.zip");
    }

    [Fact]
    public void Release_manifest_lists_the_jellyfin_12_entry_before_the_jellyfin_10_entry()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        var index12 = workflow.IndexOf("'targetAbi': '12.0.0.0'", StringComparison.Ordinal);
        var index10 = workflow.IndexOf("'targetAbi': '10.10.0.0'", StringComparison.Ordinal);
        index12.Should().BeGreaterThan(-1, "the manifest step sets a 12.0.0.0 entry");
        index12.Should().BeLessThan(index10, "the 12.0.0.0 entry comes first");
    }

    [Fact]
    public void Jellyfin_12_zip_meta_json_gets_the_12_target_abi_from_the_published_copy()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        // The tracked meta.json must stay at 10.10.0.0. The 10.x zip packs
        // from it and every later release checks it out again. Only the copy
        // inside publish12 may carry the 12 ABI.
        var publishedCopy = workflow.IndexOf("with open('publish12/meta.json'", StringComparison.Ordinal);
        publishedCopy.Should().BeGreaterThan(-1, "the ABI rewrite edits the published copy, not the tracked source file");

        var rewrite = workflow.IndexOf("meta['targetAbi'] = '12.0.0.0'", StringComparison.Ordinal);
        rewrite.Should().BeGreaterThan(-1, "the build step rewrites meta.json for the Jellyfin 12 zip");
        publishedCopy.Should().BeLessThan(rewrite, "the rewrite reads the published copy");

        var publish12 = workflow.IndexOf("dotnet publish Sportarr.csproj -c Release -p:JellyfinLine=12", StringComparison.Ordinal);
        publish12.Should().BeGreaterThan(-1, "the workflow publishes the Jellyfin 12 line");
        publish12.Should().BeLessThan(publishedCopy, "the published copy exists before the rewrite touches it");

        var zip12 = workflow.IndexOf("zip -j ../sportarr-jellyfin12-plugin_${VERSION}.zip", StringComparison.Ordinal);
        zip12.Should().BeGreaterThan(-1, "the workflow names the Jellyfin 12 zip");
        rewrite.Should().BeLessThan(zip12, "the rewritten meta.json lands in the Jellyfin 12 zip");

        // The tracked file's own rewrite only stamps version and timestamp.
        var sourceRewrite = workflow.IndexOf("with open('meta.json', 'r')", StringComparison.Ordinal);
        sourceRewrite.Should().BeGreaterThan(-1, "the workflow stamps the tracked meta.json");
        var sourceBlock = workflow[sourceRewrite..workflow.IndexOf("json.dump", sourceRewrite, StringComparison.Ordinal)];
        sourceBlock.Should().NotContain("targetAbi", "the tracked meta.json keeps the 10.10.0.0 ABI");
    }

    [Fact]
    public void Release_workflow_compiles_the_jellyfin_12_line_before_it_ships()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        var check = workflow.IndexOf("dotnet build agents/jellyfin/Sportarr/Sportarr.csproj -c Release -p:JellyfinLine=12", StringComparison.Ordinal);
        check.Should().BeGreaterThan(-1, "CI compiles the Jellyfin 12 line as its own step");

        var buildPlugin = workflow.IndexOf("- name: Build Jellyfin Plugin", StringComparison.Ordinal);
        buildPlugin.Should().BeGreaterThan(-1, "the workflow builds the plugin zips");
        check.Should().BeLessThan(buildPlugin, "the compile check runs before the release build steps");
    }

    [Fact]
    public void Docs_explain_the_two_zips_the_in_app_download_and_the_dev_build()
    {
        var docs = File.ReadAllText(Path.Combine(FindRepoRoot(), "docs", "integrations", "jellyfin.md"));

        docs.Should().Contain("sportarr-jellyfin12-plugin_*.zip", "the manual install section points Jellyfin 12 at its own zip");
        docs.Should().Contain("sportarr-jellyfin-plugin_*.zip", "the manual install section names the Jellyfin 10 zip");
        docs.Should().Contain("/api/system/agents/jellyfin/download", "the docs name the endpoint the in-app download uses");
        docs.Should().Contain("in-app Jellyfin plugin download is the 10.x build", "the docs say the in-app download serves the 10.x build");
        docs.Should().Contain("Download Jellyfin Plugin", "the docs name the button that opens the releases page with both zips");
        docs.Should().Contain("carries only the 10.x", "the docs say the dev build carries only the 10.x zip");
        docs.Should().Contain("sportarr-jellyfin-plugin_*-dev.zip", "the docs name the dev Jellyfin 10 zip");
    }

    [Fact]
    public void Agent_readme_sends_jellyfin_12_users_to_the_jellyfin12_zip()
    {
        var readme = File.ReadAllText(Path.Combine(FindRepoRoot(), "agents", "jellyfin", "README.md"));

        readme.Should().Contain("sportarr-jellyfin12-plugin_*.zip", "the install section names the Jellyfin 12 zip");
        readme.Should().Contain("-p:JellyfinLine=12", "the build-from-source section names the Jellyfin 12 build flag");

        var troubleshooting = readme.IndexOf("### Plugin Not Loading", StringComparison.Ordinal);
        troubleshooting.Should().BeGreaterThan(-1, "the README keeps its plugin-not-loading section");
        var nextSection = readme.IndexOf("\n### ", troubleshooting + 1, StringComparison.Ordinal);
        var section = readme[troubleshooting..(nextSection > -1 ? nextSection : readme.Length)];
        section.Should().Contain("sportarr-jellyfin12-plugin", "the troubleshooting section names the Jellyfin 12 zip");
    }

    [Fact]
    public void Release_workflow_writes_the_plugins_real_guid_into_the_manifest()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        workflow.Should().Contain("'guid': 'aeb8dfd3-eb78-4785-9b14-34bfd2dfc4dd'",
            "the manifest step writes the GUID the plugin itself uses");
        workflow.Should().NotContain("a1b2c3d4-e5f6-7890-abcd-ef1234567890",
            "the placeholder GUID must not reappear on any release");
    }

    [Fact]
    public void Jellyfin_manifest_guid_matches_the_plugin_meta_json_and_plugin_id()
    {
        var root = FindRepoRoot();
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "agents", "jellyfin", "manifest.json")));
        var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "agents", "jellyfin", "Sportarr", "meta.json")));
        var plugin = File.ReadAllText(Path.Combine(root, "agents", "jellyfin", "Sportarr", "SportarrPlugin.cs"));

        var manifestGuid = manifest.RootElement[0].GetProperty("guid").GetString();
        var metaGuid = meta.RootElement.GetProperty("guid").GetString();

        manifestGuid.Should().Be(metaGuid, "Jellyfin matches the repository manifest GUID against the installed plugin");
        plugin.Should().Contain($"new Guid(\"{metaGuid}\")", "the plugin identifies itself with the same GUID");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            // The test output directory carries a copy of agents/, so a single
            // marker there is not enough. The solution file only exists at the
            // repository root.
            if (File.Exists(Path.Combine(dir.FullName, "Sportarr.sln"))
                && File.Exists(Path.Combine(dir.FullName, "agents", "README.md")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root");
    }
}
