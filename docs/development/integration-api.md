# Integration API

This page is the stable contract for third-party applications that build
first-class Sportarr support. It exists so integrations like Bazarr can
develop against Sportarr's native API instead of the Sonarr compatibility
layer.

Everything documented on this page is covered by a stability promise. The
endpoints, their listed fields, and the event stream semantics will not
change shape without an announced deprecation window. Fields not listed
here may appear in responses and may change without notice. If you need an
additional field kept stable, open an issue and ask, and it gets added to
this page.

The Sonarr-compatible `/api/v3/*` surface remains available for tools that
already speak Sonarr. New integrations should prefer the endpoints below.

## Authentication

Every endpoint except `/api/health` requires the API key, found in
**Settings > General > Security**. Two forms are accepted:

```
X-Api-Key: your-api-key            (header, preferred)
?apikey=your-api-key               (query)
```

The query form works on every endpoint, not only the SSE stream. Clients that
cannot set headers need it, and so does any consumer that already builds its
URLs that way.

Sportarr also supports running under a URL base, set in
**Settings > General**. Build your requests against the configured base rather
than assuming the API sits at the root.

## Connection test

```
GET /api/health
```

Unauthenticated and CORS-open by design, so a settings page can probe it
directly. Returns:

```json
{
  "status": "healthy",
  "version": "4.1.0",
  "build": "4.1.0.1110",
  "timestamp": "2026-08-10T23:30:00Z"
}
```

To validate the API key itself, follow up with any authenticated call.
`GET /api/leagues` is a good choice, since a working integration needs it
anyway.

## Leagues

```
GET /api/leagues            List all leagues
GET /api/leagues?sport=X    Filter by sport
```

Leagues are Sportarr's library unit, the closest analogue to a series in
Sonarr. Guaranteed fields per league:

| Field | Type | Notes |
|---|---|---|
| `id` | int | Internal id, stable per install |
| `externalId` | string? | Metadata id (`lg-` prefix), stable across installs |
| `name` | string | |
| `sport` | string | e.g. `"Soccer"`, `"Fighting"`, `"Motorsport"` |
| `country` | string? | |
| `monitored` | bool | |
| `rootFolderId` | int? | Resolve through `/api/rootfolder` |
| `path` | string? | Absolute folder holding this league's files. See below |
| `tags` | int[] | Tag ids. Resolve labels through `GET /api/tag` |

### One league

```
GET /api/leagues/{id}
```

Returns one league, or 404 with `{"error": "League not found"}`. Guaranteed
fields:

| Field | Type | Notes |
|---|---|---|
| `id` | int | Internal id |
| `externalId` | string? | Metadata id (`lg-` prefix) |
| `name` | string | |
| `sport` | string | |
| `country` | string? | |
| `description` | string? | |
| `monitored` | bool | |
| `qualityProfileId` | int? | |
| `rootFolderId` | int? | |
| `path` | string? | Same rule as the list. See League folders below |
| `tags` | int[] | Tag ids |
| `logoUrl` | string? | |
| `posterUrl` | string? | |
| `bannerUrl` | string? | |
| `added` | datetime | UTC |
| `lastUpdate` | datetime? | UTC |
| `eventCount` | int | Events of the league in the library |
| `monitoredEventCount` | int | Monitored events of the league |
| `fileCount` | int | Events whose `hasFile` is true |

### League folders

`path` is the folder this league's files live in, and it is unique to the
league. It is null in two cases. The league has no root folder bound, or the
user turned OFF **Create League Folders** in Media Management.

That second case matters to any integration that keys a library on one folder
per league. With the setting off every league shares the root folder, so no
league has a folder of its own and Sportarr reports null rather than a path
that identifies nothing. Ask the user to enable Create League Folders.

### Tags

`GET /api/tag` returns every tag as `id` (int), `label` (string) and `color`
(string). League `tags` holds ids only, so read this endpoint to resolve
labels.

## Events

```
GET /api/leagues/{id}/events    All events of a league, monitoring filters applied
GET /api/events/{id}            One event
```

Events are the episode analogue. Guaranteed fields per event:

| Field | Type | Notes |
|---|---|---|
| `id` | int | Internal id |
| `externalId` | string? | Metadata id (`ev-` prefix), stable across installs |
| `title` | string | |
| `sport` | string | |
| `leagueId` | int? | |
| `leagueName` | string? | |
| `season` | string? | Source season label, e.g. `"2026"` |
| `seasonNumber` | int? | Plex-style numbering |
| `episodeNumber` | int? | Plex-style numbering |
| `eventDate` | datetime | Scheduled start, UTC |
| `broadcastDate` | datetime? | Local broadcast date when a timezone is resolved |
| `broadcastTimezone` | string? | IANA zone |
| `monitored` | bool | |
| `hasFile` | bool | True only when every monitored part has a file. Post Show never blocks it. A partly downloaded card reads false. Read `files` for what is on disk |
| `filePath` | string? | Absolute path of the imported file |
| `fileSize` | long? | Bytes |
| `quality` | string? | |

### Files and parts

Every event also carries a `files` array. An event can hold more than one
playable file: a fight card ships prelims and a main card separately, and a
race weekend ships its sessions separately. `filePath` above names only one
of them, so an integration that handles media per file must read `files`
rather than `filePath`.

Guaranteed fields per entry:

| Field | Type | Notes |
| --- | --- | --- |
| `id` | int | Stable id for this file. It changes when the file is replaced |
| `filePath` | string | Absolute path |
| `size` | long | Bytes |
| `quality` | string? | |
| `partName` | string? | e.g. `"Prelims"`, `"Main Card"`, `"Qualifying"`. Null when the event has a single file |
| `partNumber` | int? | Ordering within the event |
| `releaseTitle` | string? | Scene release name, set ONLY when a real grab produced this file. See below |
| `codec` | string? | Video codec, as Sportarr stores it for the file. See Codec values below |
| `audioCodec` | string? | Audio codec, read from the file. `quality` above covers source and resolution |
| `languages` | string[] | English names of the audio track languages, read from the file, e.g. `"English"` |
| `exists` | bool | Always true, unless you read with `includeMissing=true`. See Missing files below |
| `missingSince` | datetime | When the file went missing, UTC. Sent only when `exists` is false. See Missing files below |

Treat a part as the unit of media, not the event. An event with one file is
simply an event with one part, so the same handling covers both.

Watch `id` to detect a replacement. An upgrade can write a better file to
the same path, so `filePath` alone will not tell you the media changed.

### Missing files

By default `files` lists only files that are on disk. Sportarr marks a file
missing when a disk scan cannot find it, for example while a network share
is down, or when the folder watcher sees the file deleted outside Sportarr.
Sportarr keeps the record for a grace period, 30 days by default, and a disk
scan removes it only when the file stays missing that long. A grace period
of 0 days means Sportarr never removes the record on its own. A file that
comes back is listed again with the same `id`.

Only a disk scan starts the grace period. The folder watcher, a rename and
a recording check hide a missing file at once, and the next disk scan
starts its grace period if the scan also finds the file missing.

Sportarr does not trust a root folder that looks like a share that is down.
While a root folder is gone or empty, a disk scan leaves the files under it
as they are, starts no grace period, and removes no records. Apart from
that, a disk scan marks files missing as earlier versions did.

The removal at the end of the grace period has one more guard. While more
than half of the records under a root folder are missing, and the root
folder has at least 10 records, it removes none of them and keeps the
records. Every missing record counts, also one whose grace period still
runs, so records that go missing over a few days do not leave in turns. The
disk scan logs one warning a day for the root folder, and the health notice
for missing files counts those records as kept. The rule reads only the
records, so a restart does not change it. The records go at a later disk
scan once no more than half of the records under the root folder are
missing.

Add `includeMissing=true` to read missing files too:

```
GET /api/events/{id}?includeMissing=true
GET /api/leagues/{id}/events?includeMissing=true
```

A missing file then has `exists` false and `missingSince` set to the time a
disk scan first found it missing. A file that is hidden but not yet
confirmed by a disk scan, or that an older Sportarr marked missing, has no
`missingSince` until the next disk scan stamps it. A file on disk
never has `missingSince`, with or without the flag. The flag changes only
the `files` list. `hasFile` and every other field read the same either way.

With the flag, one part can list two files. A new file for a part, for
example a download at another path, does not replace a record that is
missing, because only files on disk count as the file of a part. The part
then lists the missing record with `exists` false and the new file with
`exists` true, each with its own `id`. Treat the file with `exists` true as
the media of the part, and keep the missing record only until it leaves the
list.

Use this before you delete your own record for a file. A file that is
missing for a moment is not a deleted file, and deleting your record loses
whatever you keep for it. The file is gone for good only when it leaves the
list read with `includeMissing=true`.

The flag is off by default because other readers of these endpoints treat
every listed file as present. Without it, the endpoints send the same files
and fields as they did before the flag existed.

**Missing files raise no stream frame.** `file.removed` fires only when
Sportarr deletes a file itself: a delete from the UI or the API, the
retention cleanup, or an upgrade or manual replace that removes the old
file. An upgrade sends `file.imported` for the new file after that. A file
that goes missing sends nothing, a file that comes back sends nothing, and
the removal of a record at the end of its grace period sends nothing. Find
those changes with a read that uses `includeMissing=true`, for example in
your scheduled full sync.

### Codec values

Sportarr gives one name for each codec, whatever the source of the value.
The names below are the full list Sportarr maps to. A codec that is not in
the list keeps the name its source gave. Map these yourself if your matching
expects a different spelling.

`codec` is the VIDEO codec. Values are `H.264`, `HEVC`, `AV1`, `VP8`, `VP9`,
`MPEG-2`, `MPEG-4`, `VC-1`. Note `H.264` rather than `x264` or `AVC`, and
`HEVC` rather than `x265`.

`audioCodec` is separate. Values are `AAC`, `AC-3`, `E-AC-3`, `DTS`,
`TrueHD`, `FLAC`, `Opus`, `MP3`, `MP2`, `Vorbis`, `PCM`. Note the hyphens in
`AC-3` and `E-AC-3`.

`codec` comes from the codec that Sportarr stores for the file. For a grab
that is the codec of the release. For other imports it is the codec token
in the file name, or the codec that ffprobe reads when the name has none. A
recording stores the codec of the recorder. `codec` is null when none of
these gives a value, and for a file accepted from the pending imports
without a recording or a codec in the editor.

`audioCodec` comes from ffprobe when Sportarr imports the file. When the
probe cannot read the file, or reports no value, it comes from the codec
token in the release name or the file name, in the same names. It is null
when neither names a codec.

`languages` holds English names such as `English` or `Spanish`. A track
whose tag Sportarr does not know keeps the tag as the file wrote it. Tracks
tagged `und` are left out. The list is empty when the probe could not read
the file or no track carries a language tag. Languages never come from the
release name.

A user can set `codec` and `languages` in the file editor, or in the import
editor before an import. Sportarr stores them as given. A saved language
list is final, also when it is empty, and no later probe changes it. A new
file, for example after an upgrade, starts again from what its own probe
reads.

A file is open for a probe until ffprobe has read it or the user has saved
its languages. Files that an older Sportarr imported, and files that the
probe could not read at import, are open. Sportarr probes open files in the
background, one file at a time. A disk scan queues them, and so does a read
of the event through this API. The read that queues a file does not wait
for the probe, so the values appear in a later read. A probe fills only an
empty `audioCodec` and an empty `languages` list. It never changes `codec`.
A probe does not raise a stream frame. A file that the probe still cannot
read stays open and is tried again once after each restart of Sportarr.

### File state during an upgrade

An upgrade replaces a file in place. Sportarr removes the old row and adds the
new one in a single write, and it no longer reports the event as file-less in
between. An integration that deletes its own records for events with no file
will not lose them across an upgrade.
Sportarr removes or recycles subtitles that belong to the replaced file.

### Release names

Use `releaseTitle` when you need the scene release name, for example to match
a subtitle or to identify the source release. It is set only when a real grab
produced the file. It is null for a manual import, a library import and a DVR
recording, because none of those has a release name.

Do NOT use `originalTitle` for this. That field is always populated, but
depending on how the file arrived it holds a filename or an event title. It is
useful for display and for checking which part of an event a file covers. Fed
to something that expects a release name it describes a release that never
existed, which is worse than nothing. A null `releaseTitle` at least lets a
consumer fall back to matching on the file hash.

Sportarr renames files on import, so the name on disk is never the release
name either.

### Season and episode numbers

`seasonNumber` and `episodeNumber` are usually present on imported files.
Sportarr fills missing numbers during download import. Other import paths and
later metadata syncs can still leave either value null, especially for
postponed or cancelled events. Use event `id` to identify a local event and
`externalId` when present for cross-install identity. A file `id` can change
when Sportarr replaces a file, but a same-path library replacement can keep
the same `id` while removing its subtitles. Refresh subtitle state when the
file path or subtitle list changes. Do not require season and episode numbers
for subtitle synchronization.

### Paging

`GET /api/leagues/{id}/events` returns a plain array by default. Pass
`page` and/or `pageSize` to page it instead, which returns an envelope:

```
GET /api/leagues/12/events?page=1&pageSize=200
{ "page": 1, "pageSize": 200, "totalRecords": 2431, "totalPages": 13, "records": [ ... ] }
```

`pageSize` defaults to 100 and is capped at 1000. A full season can run to
a few thousand events, so page it during a first sync.

`GET /api/leagues/{id}/events` applies the league's monitoring filters
(session types for motorsport, monitored teams for team sports), so it
returns the same set of events the Sportarr UI shows. That is almost
always what an integration wants.

`showAll` defaults to false. Pass `showAll=true` and the endpoint returns
every stored event for the league instead, bypassing the monitoring
filters, optionally narrowed by `season`. That is what a complete
reconciliation read uses.

## Root folders

```
GET /api/rootfolder
```

Returns the configured library roots. Guaranteed fields: `id` (int) and
`path` (string). Use it to map `filePath` values into your own path
handling.

## Browsing folders

```
GET /api/filesystem
GET /api/filesystem?path=/library&includeFiles=true
```

Lists folders on the Sportarr host, for a settings screen where a user picks
or maps a path. With no `path` it returns the drives on Windows and the
folders of `/` on other systems, without `proc`, `sys` and `dev`.

`directories` is an array of `type`, `name`, `path` and `lastModified`.
`files` is present only with `includeFiles=true` and has the same shape.
Hidden and system entries are excluded.

## Scanning for video files

```
POST /api/leagues/{id}/scan
```

Scans the league's folder for video files that changed outside Sportarr.
It does not index subtitles. Do not call it after writing a subtitle.
Refresh the configured media server directly so it can read the new subtitle.

## Detecting removals safely

Read this before deleting your own records to match Sportarr.

**Only treat a missing item as removed after a COMPLETE read.** If you page
`GET /api/leagues/{id}/events`, walk every page first. The envelope returns
`totalRecords` and `totalPages` so you can prove the walk finished. A request
that fails halfway looks exactly like a league that lost most of its events,
and acting on that deletes records that were never gone.

**Monitoring filters shrink the list.** `GET /api/leagues/{id}/events` applies
the league's monitoring filters by default, so it returns what the Sportarr UI
shows rather than everything that exists. A user un-monitoring a team removes
events from that response while the events remain in the library. Do not read
that as deletion.

**An event with no file is not a deleted event.** Events exist before they
air and before anything is downloaded. Use `files` to decide which media
exists, and the event's presence to decide whether the event exists.

**A missing file is not a deleted file.** Read with `includeMissing=true`
and keep your record while `exists` is false. See Missing files above.

**`hasFile` is not per part.** It is true only when every monitored part of
an event has a file. A fight card with the prelims on disk and the main card
still missing reads false, but its prelims file is in `files`. Do not drop
parts because `hasFile` is false.

## Event stream (SSE)

```
GET /api/stream?apikey=KEY
GET /api/stream?apikey=KEY&since=123
```

A Server-Sent Events feed of resource changes, so integrations learn about
new, changed, and removed events without polling. Available from the first
release after 4.1.0.

Event names and payloads:

| Event | Fired when |
|---|---|
| `event.added` | An event enters the library (sync or manual add) |
| `event.updated` | An event changes (date, title, numbering, rename) |
| `event.removed` | An event leaves the library |
| `file.imported` | A file is imported for an event |
| `file.removed` | Sportarr deletes an event's file. A file that goes missing sends none |

Deleting a league sends one `event.removed` frame for each of its events,
with `leagueId` set. It sends no `file.removed` frames, because each event's
files go with it.

Every frame names the event it concerns, so there is no league level "events
changed" hint and none is needed. Sync the event named in the frame rather
than re-reading a whole league.

The feed carries real state changes only. Recomputed counts, progress and
other derived values never raise a frame, so a quiet feed means nothing
changed rather than nothing happened.

Each frame carries a monotonically increasing `id` and a JSON `data`
payload:

```
id: 42
event: file.imported
data: {"id":42,"timestamp":"2026-08-10T23:30:45Z","resourceType":"file","action":"imported","eventId":17,"externalId":"ev-848683","path":"/library/UFC/Season 2026/..."}
```

Ids never go backwards while the database stays the same, and a restore that
lowers them makes the next connection receive `stream.resync` with reason
`cursor ahead`.

`eventId`, `externalId`, `leagueId`, and `path` are present when the
change has them and omitted otherwise.

**`file.imported` and `file.removed` carry no `leagueId`.** They name the
event only. Resolve the league from a row you already hold, and read
`GET /api/events/{id}` when you have none yet. A consumer that looks only at
its own table drops the first file frame after a fresh install, because that
table is still empty.

**A missing file sends no `file.removed`.** The frame fires only when
Sportarr deletes a file itself. See Missing files above for what a file
that goes missing, comes back, or ends its grace period sends, which is
nothing.

Reconnect semantics:

- Send `?since=<last seen id>`, or rely on the standard `Last-Event-ID`
  header that EventSource sets automatically. The stream replays every
  missed event in order, then goes live.
- Events are retained for 7 days. A consumer offline longer than that
  should run a full resync through the REST endpoints, which is the same
  thing a scheduled reconciliation job should do anyway.
- The server sends a comment keepalive every 15 seconds. Treat a silent
  minute as a dead connection and reconnect.
- The response headers arrive as soon as the stream opens, before any
  replay or keepalive.

When the stream cannot replay what a consumer missed, it sends a
`stream.resync` frame instead. This frame has no `id` line:

```
event: stream.resync
data: {"reason":"too far behind","lastId":20456}
```

| `reason` | Sent when |
|---|---|
| `too far behind` | The cursor is more than 20,000 events behind, on connect or while connected |
| `cursor ahead` | The cursor is past the newest id this instance holds, for example after a database restore |

On `stream.resync`, take `lastId` as the new cursor, even when it is lower
than the one you hold, and run a full resync through the REST endpoints.
The stream goes live after `lastId`. `lastId` is `0` when the instance holds
no events, so reconnect without `since` in that case.

## Deprecation policy

If any endpoint, field, or semantic documented here has to change, the old
behavior keeps working through a deprecation window announced in release
notes, and this page gets updated with migration guidance first. Breaking
changes without that window are treated as bugs, so report them.
