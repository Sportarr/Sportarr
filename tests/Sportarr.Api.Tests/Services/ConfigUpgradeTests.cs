using System.Xml.Serialization;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The disk scan default moved from hourly to twice a day so drives can
/// spin down, and the owner wanted every install on the new default, not
/// only fresh ones. The upgrade runs once per config file. The stamp is what
/// makes that safe: a user who goes back to a faster interval afterwards
/// must never be re-upgraded on the next start.
/// </summary>
public class ConfigUpgradeTests
{
    private static string WriteConfig(Config config)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sportarr-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var serializer = new XmlSerializer(typeof(Config));
        using var stream = File.Create(Path.Combine(dir, "config.xml"));
        serializer.Serialize(stream, config);
        return dir;
    }

    private static ConfigService NewService(string dataPath)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = dataPath })
            .Build();
        return new ConfigService(configuration, NullLogger<ConfigService>.Instance);
    }

    [Fact]
    public async Task An_old_config_on_the_hourly_default_is_raised_once()
    {
        var dir = WriteConfig(new Config { DiskScanIntervalMinutes = 60, SettingsUpgradeLevel = 0 });
        try
        {
            var config = await NewService(dir).GetConfigAsync();

            config.DiskScanIntervalMinutes.Should().Be(720);
            config.SettingsUpgradeLevel.Should().BeGreaterThan(0);

            // The stamp must be on disk, not only in memory.
            var reread = await NewService(dir).GetConfigAsync();
            reread.DiskScanIntervalMinutes.Should().Be(720);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task A_value_the_user_sets_after_the_upgrade_stays()
    {
        var dir = WriteConfig(new Config { DiskScanIntervalMinutes = 60, SettingsUpgradeLevel = 1 });
        try
        {
            var config = await NewService(dir).GetConfigAsync();

            config.DiskScanIntervalMinutes.Should().Be(60, "an already-upgraded install chose this on purpose");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task A_slower_interval_is_left_alone_even_on_first_upgrade()
    {
        var dir = WriteConfig(new Config { DiskScanIntervalMinutes = 1440, SettingsUpgradeLevel = 0 });
        try
        {
            var config = await NewService(dir).GetConfigAsync();

            config.DiskScanIntervalMinutes.Should().Be(1440);
            config.SettingsUpgradeLevel.Should().BeGreaterThan(0);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("External", 0)]
    [InlineData("external", 1)]
    public async Task An_existing_external_install_gets_the_upgrade_marker(string method, int level)
    {
        var dir = WriteConfig(new Config { AuthenticationMethod = method, SettingsUpgradeLevel = level });
        try
        {
            (await NewService(dir).GetConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeTrue();

            // The marker must be on disk, not only in memory.
            (await NewService(dir).GetConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeTrue();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("Forms", "")]
    [InlineData("None", "")]
    [InlineData("External", "172.18.0.2")]
    public async Task Other_installs_get_no_legacy_marker(string method, string trustedProxies)
    {
        var dir = WriteConfig(new Config { AuthenticationMethod = method, TrustedProxies = trustedProxies, SettingsUpgradeLevel = 1 });
        try
        {
            (await NewService(dir).GetConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeFalse();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("Forms")]
    [InlineData("None")]
    public async Task A_stale_legacy_marker_is_cleared_at_load(string method)
    {
        var dir = WriteConfig(new Config { AuthenticationMethod = method, ExternalAuthLegacyProxyTrust = true, SettingsUpgradeLevel = 999 });
        try
        {
            (await NewService(dir).GetConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeFalse();
            (await NewService(dir).GetConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeFalse("the change must be on disk");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task The_legacy_marker_stays_while_external_is_on()
    {
        var dir = WriteConfig(new Config { AuthenticationMethod = "External", ExternalAuthLegacyProxyTrust = true, SettingsUpgradeLevel = 999 });
        try
        {
            (await NewService(dir).GetConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeTrue();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task An_install_already_on_this_level_is_not_given_the_legacy_marker()
    {
        // External turned on after the upgrade ran is a new setup.
        var dir = WriteConfig(new Config { AuthenticationMethod = "external", SettingsUpgradeLevel = 2 });
        try
        {
            (await NewService(dir).GetConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeFalse();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task A_fresh_install_is_born_stamped()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sportarr-cfg-{Guid.NewGuid():N}");
        try
        {
            var config = await NewService(dir).GetConfigAsync();

            config.DiskScanIntervalMinutes.Should().Be(720);
            config.SettingsUpgradeLevel.Should().BeGreaterThan(0);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // Issue #506. Merged provider guides run past the old 256 MB stock
    // limit. An install already running carries 256 in config.xml, written
    // on every settings save, so the raised default alone never reached it.

    [Fact]
    public async Task An_install_still_on_the_old_guide_limit_is_raised_once()
    {
        var dir = WriteConfig(new Config { EpgMaxDownloadSizeMb = 256, SettingsUpgradeLevel = 2 });
        try
        {
            var config = await NewService(dir).GetConfigAsync();

            config.EpgMaxDownloadSizeMb.Should().Be(Config.DefaultEpgMaxDownloadSizeMb);

            // The raised value must be on disk, not only in memory.
            var reread = await NewService(dir).GetConfigAsync();
            reread.EpgMaxDownloadSizeMb.Should().Be(Config.DefaultEpgMaxDownloadSizeMb);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task A_custom_guide_limit_is_left_alone_by_the_upgrade()
    {
        var dir = WriteConfig(new Config { EpgMaxDownloadSizeMb = 300, SettingsUpgradeLevel = 2 });
        try
        {
            (await NewService(dir).GetConfigAsync())
                .EpgMaxDownloadSizeMb.Should().Be(300, "a value the user set on purpose stays");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // Startup stops on this error. Without it, a typing error in config.xml
    // would replace the stored sign-in settings with no authentication.
    [Fact]
    public async Task A_broken_config_reports_the_error_and_keeps_the_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sportarr-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.xml");
        const string broken = "<Config><AuthenticationMethod>external</AuthenticationMethod><TrustedProxies>10.0.0.5</TrustedProxie></Config>";
        await File.WriteAllTextAsync(path, broken);
        try
        {
            var service = NewService(dir);
            await service.GetConfigAsync();

            service.LoadError.Should().Contain("XML document (1,", "the user needs the line");
            service.LoadError.Should().NotContain("TrustedProxie", "the error must not quote the file");
            (await File.ReadAllTextAsync(path)).Should().Be(broken);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task An_upgrade_that_cannot_be_saved_keeps_the_loaded_settings()
    {
        var dir = WriteConfig(new Config { AuthenticationMethod = "External", ApiKey = "kept", SettingsUpgradeLevel = 0 });
        // A folder with the name of the temporary file makes the save fail.
        Directory.CreateDirectory(Path.Combine(dir, "config.xml.tmp"));
        try
        {
            var service = NewService(dir);
            var config = await service.GetConfigAsync();

            config.AuthenticationMethod.Should().Be("External");
            config.ApiKey.Should().Be("kept");
            service.LoadError.Should().BeNull();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task A_good_config_reports_no_error()
    {
        var dir = WriteConfig(new Config());
        try
        {
            var service = NewService(dir);
            await service.GetConfigAsync();

            service.LoadError.Should().BeNull();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
