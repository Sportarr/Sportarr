# Silo

Silo-Server provides and maintains a Sportarr metadata plugin for Silo that maps leagues, seasons, and events to TV shows, so sports content shows up in your library with real titles, artwork, and episode organization instead of raw filenames. See [silo-plugin-metadata-sportarr](https://github.com/Silo-Server/silo-plugin-metadata-sportarr).

## Setup

1. In Silo, go to **Admin > Plugins > Catalog** and install **Sportarr** from the catalog. You can also upload the release file on the Catalog tab instead.
2. Enable the Sportarr metadata provider in the plugin settings. It ships disabled. A self-hosted Sportarr instance with a protected image API also needs its API key entered there.
3. Configure the Sportarr base URL if you do not use `https://sportarr.net`.
4. Create a **TV Shows** library that uses Sportarr metadata.

The plugin points at sportarr.net by default.

The plugin looks up the show by its folder title on the Sportarr metadata service, so name the folder after the league exactly as Sportarr does. See the [File naming convention](https://github.com/Sportarr/Sportarr/blob/main/agents/README.md#file-naming-convention) for the folder and file layout.

## Wrong match

If a folder matches the wrong league, use Silo's **Identify / Fix Match** on the show to pick the right league. A generic folder title can match the wrong show.

See the [plugin repository](https://github.com/Silo-Server/silo-plugin-metadata-sportarr) for the install walkthrough and releases.
