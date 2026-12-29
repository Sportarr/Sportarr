# Sportarr API

Sportarr provides a comprehensive REST API for managing your sports media library. The API is designed to be similar to other *arr applications (Sonarr, Radarr) for ease of integration.

## Full Documentation

**Interactive API documentation is available at: https://sportarr.net/docs/api**

The documentation includes:
- Complete endpoint reference with all parameters
- Request/response schemas
- Interactive "Try it out" functionality
- Example requests and responses

## Quick Reference

### Authentication

Most API endpoints require authentication via the `X-Api-Key` header:

```
X-Api-Key: your-api-key-here
```

Your API key can be found in **Settings > General > Security**.

Apps and scripts use the API key with every sign-in method. The two routes of [Single Sign-On](features/single-sign-on.md), `GET /api/auth/sso/start` and `GET /api/auth/sso/callback`, are for a browser only.

### Base URL

```
http://localhost:1867/api
```

### API Versions

| Version | Base Path | Description |
|---------|-----------|-------------|
| Native | `/api/*` | Primary Sportarr API |
| Sonarr v3 | `/api/v3/*` | Sonarr-compatible endpoints for Prowlarr/Maintainerr |
| Legacy | `/api/v1/*` | Legacy endpoints |

## Key Endpoints

### Events (Sports Events)

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/events` | List all events |
| GET | `/api/events/{id}` | Get event by ID |
| POST | `/api/events` | Create event |
| PUT | `/api/events/{id}` | Update event |
| DELETE | `/api/events/{id}` | Delete event |
| POST | `/api/event/{id}/search` | Search for event releases |

### Leagues

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/leagues` | List all leagues |
| GET | `/api/leagues/{id}` | Get league by ID |
| POST | `/api/leagues` | Add league |
| PUT | `/api/leagues/{id}` | Update league |
| DELETE | `/api/leagues/{id}` | Delete league |
| POST | `/api/leagues/{id}/refresh-events` | Refresh league events |
| GET | `/api/leagues/{id}/download-history` | Download-client ids for the league's grabs (for post-delete cleanup) |

### Search & Grabbing

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/release/search` | Manual search |
| POST | `/api/release/grab` | Grab a release |
| POST | `/api/automatic-search/all` | Search all missing |

### Queue

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/queue` | Get download queue |
| GET | `/api/queue/{id}` | Get queue item |
| DELETE | `/api/queue/{id}` | Remove from queue |
| POST | `/api/download/completed` | [Notify Sportarr that a tracked download finished](APPLICATION_API.md#download-completion-notifications) |

### Download Clients

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/downloadclient` | List download clients |
| POST | `/api/downloadclient` | Add download client |
| POST | `/api/downloadclient/test` | Test connection |

### Indexers

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/indexer` | List indexers |
| GET | `/api/indexer/{id}` | Get one indexer |
| GET | `/api/indexer/schema` | Implementation templates (see APPLICATION_API.md) |
| POST | `/api/indexer` | Add indexer |
| PUT | `/api/indexer/{id}` | Update indexer |
| DELETE | `/api/indexer/{id}` | Remove indexer |
| POST | `/api/indexer/test` | Test indexer |

### Quality Profiles

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/qualityprofile` | List quality profiles |
| POST | `/api/qualityprofile` | Create profile |
| PUT | `/api/qualityprofile/{id}` | Update profile |

Profiles created through `POST /api/qualityprofile` are user-managed. The endpoint assigns a new ID, keeps quality and custom format scores, and clears automatic score sync metadata supplied in the request.

### System

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/ping` | Health check |
| GET | `/api/system/status` | System status |
| GET | `/api/system/health` | Health checks |
| GET | `/api/stats` | Application stats |

### IPTV / DVR / EPG

See [IPTV DVR Recording](features/iptv-dvr.md) for the full feature walkthrough. Key endpoints:

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/iptv/sources` | List IPTV sources (M3U/Xtream Codes) |
| POST | `/api/iptv/sources` | Add IPTV source |
| GET | `/api/iptv/channels` | List imported channels |
| GET | `/api/iptv/filtered.m3u` | Filtered M3U playlist for external IPTV apps |
| GET | `/api/iptv/filtered.xml` | Filtered EPG (XMLTV) for external IPTV apps |
| GET | `/api/iptv/stream/{channelId}` | Proxy a channel's live stream |
| GET | `/api/dvr/recordings` | List DVR recordings |
| PATCH | `/api/dvr/recordings/{id}/assignment` | Change a scheduled recording's channel, fallbacks, time window, or quality without replacing other fields |
| GET | `/api/dvr/active` | Currently recording |
| POST | `/api/dvr/events/{eventId}/schedule` | Schedule a recording for an event |
| GET | `/api/dvr/settings` | DVR configuration |
| GET | `/api/epg/guide` | EPG grid data (channels + programs) |
| GET | `/api/epg/sources` | List XMLTV EPG sources |

#### HDHomeRun tuner emulation

Sportarr emulates a [SiliconDust HDHomeRun](https://www.silicondust.com/) network tuner so Plex/Jellyfin/Emby Live TV can add it directly - see [Use Sportarr as a network tuner](features/iptv-dvr.md#use-sportarr-as-a-network-tuner-plexjellyfinemby-live-tv). Unlike most endpoints in this reference, these are served at the **server root**, not under `/api`, to match the real HDHomeRun HTTP API. They need no API key when authentication is off or set to Forms. Basic asks for a password, except from a local address when **Authentication Required** is **Disabled for Local Addresses**. External needs a sign-in header from a trusted proxy, or an API key.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/discover.json` | Device manifest (model, tuner count, BaseURL) |
| GET | `/lineup.json` | Channel lineup |
| GET | `/lineup_status.json` | Tuner status |
| GET | `/device.xml` | UPnP device description (Plex manual-add fallback) |

## Sonarr v3 Compatibility

Sportarr implements Sonarr v3 API endpoints to enable integration with:

- **Prowlarr** - Indexer sync
- **Maintainerr** - Media lifecycle management
- **Decypharr** - Symlink repair and media management
- **Ruddarr** - Library and calendar response models
- **Other tools** expecting Sonarr API

Series responses include the fields required by strict Sonarr clients, including
`ended: false` for ongoing leagues. Calendar events requested with
`includeSeries=true` embed a series with a `seasons` array containing the event's
season number and the league's monitored flag. This shape is checked against
[Ruddarr's Series and Episode models](https://github.com/ruddarr/app/tree/main/Ruddarr/Models/Series).
Interactive release search (`GET /api/v3/release`) is not implemented.

### Mapping

| Sonarr Concept | Sportarr Equivalent |
|----------------|---------------------|
| Series | League |
| Episode | Event |
| tvdbId | Sportarr API League ID |
| Season | Year/Season |

### Sonarr-Compatible Endpoints

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/v3/system/status` | System status |
| GET | `/api/v3/series` | List leagues as series |
| GET | `/api/v3/series/{id}` | Get series by ID |
| GET | `/api/v3/series/lookup` | Look up library and catalog leagues |
| POST | `/api/v3/series` | Add a league |
| PUT | `/api/v3/series/{id}` | Update series (monitored) |
| PUT | `/api/v3/series` | Update series using the ID in the body |
| PUT | `/api/v3/series/editor` | Update tags on multiple series, returns the updated series |
| DELETE | `/api/v3/series/{id}` | Delete series |
| GET | `/api/v3/calendar` | List events, optionally including their series |
| GET | `/api/v3/episode` | Get episodes by seriesId |
| GET | `/api/v3/episode/{id}` | Get episode by ID |
| GET | `/api/v3/episodefile` | Get episode files by seriesId |
| GET | `/api/v3/episodefile/{id}` | Get episode file by ID |
| DELETE | `/api/v3/episodefile/{id}` | Delete episode file |
| DELETE | `/api/v3/episodefile/bulk` | Bulk delete episode files |
| GET | `/api/v3/indexer` | List indexers |
| POST | `/api/v3/indexer` | Create indexer (Prowlarr sync) |
| GET | `/api/v3/rootfolder` | List root folders |
| GET | `/api/v3/qualityprofile` | List quality profiles with their custom format scores |
| GET | `/api/v3/qualityprofile/{id}` | Get a quality profile by ID |
| GET | `/api/v3/qualityprofile/schema` | Blank profile to fill in and create |
| POST | `/api/v3/qualityprofile` | Create a quality profile |
| PUT | `/api/v3/qualityprofile/{id}` | Update a quality profile, scores included |
| GET | `/api/v3/config/naming` | File and folder naming |
| PUT | `/api/v3/config/naming` | Update naming. A format with tokens Sportarr does not have is not saved, nor is one without a part token while multi-part events are on |
| GET | `/api/v3/language` | List languages |
| GET | `/api/v3/history` | Grab and import history. Filters are `eventType`, `seriesIds`, `episodeId` and `downloadId` |
| GET | `/api/v3/command` | List queued, running and recent commands |
| GET | `/api/v3/command/{id}` | Get command status |
| POST | `/api/v3/command` | Run a command, see below |
| DELETE | `/api/v3/command/{id}` | Cancel a command |
| GET | `/api/v3/tag` | List tags |
| GET | `/api/v3/importlistexclusion` | List import exclusions |

### Commands

`POST /api/v3/command` runs these commands. Any other name is accepted and does nothing.

| Command | What runs |
|---------|-----------|
| `RssSync` | RSS sync |
| `RefreshMonitoredDownloads`, `ProcessMonitoredDownloads` | Download status refresh |
| `RefreshSeries` | Refresh of the given leagues, at most once every 5 minutes for each league. Without an ID, a check for changes in all leagues, with the same limit |
| `RescanSeries` | Disk scan of the whole library |
| `EpisodeSearch` | Search for the given events |
| `SeriesSearch`, `SeasonSearch` | Search for the monitored events of a league that have no file, or for all monitored events of a season |
| `MissingEpisodeSearch`, `CutoffUnmetEpisodeSearch` | Backlog search. With a `seriesId`, `MissingEpisodeSearch` covers only that league |
| `ManualImport` | Import of the given files |

One command queues at most 100 searches, newest events first. A search that has started, or is next to start, cannot be cancelled.

## Example: Searching for an Event

```bash
# Search for releases for event ID 123
curl -X POST "http://localhost:1867/api/event/123/search" \
  -H "X-Api-Key: your-api-key"
```

## Example: Grabbing a Release

```bash
curl -X POST "http://localhost:1867/api/release/grab" \
  -H "X-Api-Key: your-api-key" \
  -H "Content-Type: application/json" \
  -d '{
    "indexerId": 1,
    "guid": "release-guid",
    "title": "UFC.300.720p.WEB-DL",
    "downloadUrl": "https://indexer.example/nzb/123"
  }'
```

## Additional Resources

- [Interactive API Docs](https://sportarr.net/docs/api) - Full Swagger/OpenAPI documentation
- [Setup Guide](https://sportarr.net/setup) - Installation and configuration
- [GitHub Issues](https://github.com/Sportarr/Sportarr/issues) - Bug reports and feature requests
