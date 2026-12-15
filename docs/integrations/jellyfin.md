# Jellyfin

<p align="center" class="integration-logo">
  <img src="../../assets/integrations/jellyfin.svg" alt="" width="72" height="72" />
</p>

Sportarr provides a metadata plugin for Jellyfin that fetches posters, banners, descriptions, and episode organization from sportarr.net. Requires Jellyfin 10.9 or later.

## Local NFO metadata

Sportarr can also write local NFO files for a Jellyfin **Shows** library. In **Settings > Local Metadata**, turn on the local metadata provider with **Enabled**, turn on **Episode NFO**, and save. Then import an event and point a Jellyfin Shows library at the same sports folder. This writes metadata during future imports; it does not rewrite every file already in the library. Files without a season and episode number cannot get an episode NFO.

Use the plugin below when you want Jellyfin to look up metadata from Sportarr instead of relying on local files.

## Plugin repository (recommended)

Installing through a plugin repository means Jellyfin checks for plugin updates automatically.

1. In Jellyfin, go to **Dashboard > Plugins > Repositories** and click **Add**
2. Enter repository name `Sportarr` and repository URL:

    ```
    https://raw.githubusercontent.com/Sportarr/Sportarr/main/agents/jellyfin/manifest.json
    ```

3. Save, then open the **Catalog** tab, find **Sportarr** under Metadata, and click **Install**
4. Restart Jellyfin

## Manual install

Download `sportarr-jellyfin-plugin_*.zip` from the [latest release](https://github.com/Sportarr/Sportarr/releases/latest), extract it into your Jellyfin plugins directory, and restart Jellyfin. On Jellyfin 12 or later, download `sportarr-jellyfin12-plugin_*.zip` instead:

- Docker: `/config/plugins/Sportarr/` (some images use `/config/data/plugins/`)
- Windows: `%APPDATA%\Jellyfin\Server\plugins\Sportarr\`
- Linux/macOS: `~/.local/share/jellyfin/plugins/Sportarr/`

The two zips serve different server lines. `sportarr-jellyfin-plugin_*.zip` is the Jellyfin 10.x build. `sportarr-jellyfin12-plugin_*.zip` is the Jellyfin 12.x build.

The in-app Jellyfin plugin download is the 10.x build. The `/api/system/agents/jellyfin/download` endpoint always points at the `sportarr-jellyfin-plugin_*.zip` asset, whatever Jellyfin version you run, and falls back to the releases page when GitHub cannot be reached. On Jellyfin 12 or later, use the releases page instead: the **Download Jellyfin Plugin** button in the **Media Server Agents** section of the app's settings opens it, and it lists both zips. The rolling development build carries only the 10.x `sportarr-jellyfin-plugin_*-dev.zip`. On Jellyfin 12 or later, use the stable `sportarr-jellyfin12-plugin_*.zip`.

## Configure and add a library

1. Go to **Dashboard > Plugins > Sportarr**. The API URL defaults to `https://sportarr.net`; point it at your own Sportarr install (e.g. `http://localhost:1867`) to serve metadata locally, then use **Test Connection**
2. Create a library: select **Shows**, add your sports folder
3. Under **Metadata Downloaders** and **Image Fetchers**, enable **Sportarr** and drag it to the top of both lists

Files the Sportarr app names carry the event's id (`sportarr-ev-2338110`), and the plugin matches by it first, like a tvdb id. The folder name and the season and episode numbers only serve files without one. See [File naming](../features/file-naming.md#the-sportarr-id-token).

See [agents/jellyfin/README.md](https://github.com/Sportarr/Sportarr/blob/main/agents/jellyfin/README.md) for the full walkthrough and troubleshooting.

!!! warning "Installed the plugin before August 2026?"
    Early plugin builds shipped with a placeholder ID that could collide
    with unrelated plugins in the Jellyfin catalog, making Sportarr show
    up merged into another plugin's entry instead of its own. The ID is
    now permanent and unique, but Jellyfin treats it as a different
    plugin: uninstall the old Sportarr plugin, restart Jellyfin, and
    install it again from the catalog. Your library and metadata are
    untouched by the swap.
