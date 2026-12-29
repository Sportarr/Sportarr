namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// The port and the URL base that the settings held when this process
/// started. A change of either takes effect at the next restart, so the
/// stored values can be ahead of these. Both are null until the startup
/// has set them.
/// </summary>
public sealed class SsoRunningAddress
{
    public int? Port { get; private set; }
    public string? UrlBase { get; private set; }

    public void Set(int port, string? urlBase)
    {
        Port = port;
        UrlBase = SsoSettingsRules.NormalizeUrlBase(urlBase);
    }
}
