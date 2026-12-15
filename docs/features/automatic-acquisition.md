# Automatic Acquisition Windows

Every league can decide how old an event may be before automatic acquisition
stops working on it. The windows answer one question per league: "preserve
files and monitoring, but stop automatically acquiring old events." They are
set in the league editor, on the add league modal and on the league detail
page, under **Automatic Acquisition Windows**.

## The two windows

Each league has two independent switches, each with its own event-age window:

- **Automatic missing downloads.** Covers events that have no file yet. RSS,
  pushed releases, scheduled searches, the backlog pass and automatic DVR of
  a missing event all fall on this side.
- **Automatic upgrade downloads.** Covers events that already have a file.
  Quality upgrades, cutoff passes and automatic DVR of a held event fall on
  this side.

A switch turns the side off entirely. A window sets the oldest event age the
side accepts, in days. `0` means unlimited. The defaults are enabled and
unlimited, so a league behaves exactly as it did before the windows existed
until you change something.

With missing set to 30 days and upgrade set to 7 days, a 14-day-old event
with no file is still searched for, and the same event with a file is refused
for upgrade.

## Event age, not release age

The windows measure the age of the event: now minus the event's air date. The
publish date of a release plays no part. A fresh release for an old event is
still an old event.

An event exactly at the cutoff is eligible. Only events older than the window
are refused.

## What the windows gate

The windows are checked on every automatic path before any work is spent:

- RSS sync and release push, before a matched release is grabbed.
- Automatic searches: the scheduled search, the backlog pass, league and
  wanted search-all, and search-on-add. A search is refused before the
  indexers are queried when the event itself is outside the window, and each
  release is judged again by the part it would fill.
- Delayed-release holds. A held release whose event left the window is
  cancelled with the reason instead of being promoted.
- Automatic DVR. The event DVR path and the EPG auto-scheduler create no row
  for an event outside the window. An automatic row that reaches its start
  time, or its catchup download, after the event left the window is cancelled
  once, with the reason.

A refused automatic search shows its plain reason in the search history, and
a release dropped by a window shows as rejected with the same reason.

## Packs

A pack covers more than one event, so a window cannot see all of the events
it would acquire. Under a restrictive policy, meaning the side is switched
off or its window is above `0`, a pack is refused with the reason
"pack coverage cannot be verified". An unlimited policy judges packs
normally. A held release of unknown pack origin counts as a pack, because
the conservative answer is the only safe one.

## What the windows never touch

- **Manual actions.** A manual search, a manual grab, a regrab, a manual DVR
  schedule and a manual DVR start are the user's own decisions. They bypass
  the windows. "Blocklist and search" from the queue and from history queues
  a manual search.
- **Files and retention.** No file is deleted by any window. Retention,
  which is what deletes files, is a separate setting.
- **Monitoring.** Turning a window off does not unmonitor events. The league
  keeps its monitored state and its season selection.
- **Running work.** Downloads already in the client and imports already
  running are not touched.

## The 14-day preset

The league editor offers a **Recent 14 Days** preset. It fills both windows
with 14 once. The values stay editable afterwards, and editing one window
never moves the other. The preset is a convenience, not a limit.
