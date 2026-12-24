# jellyfin-plugin-mdblist

A Jellyfin server plugin that syncs watched status and ratings two-way with
[MDBList](https://mdblist.com), pushes library/collection membership, and
reports live playback progress via scrobbling. Uses MDBList's incremental
sync API (`/sync/last_activities` + `/sync/journal`) for cursor-based
updates rather than full-library reconciliation on every run.

This is a port of the design proven in
[kodi-mdblist-scrobbler](https://github.com/linaspurinis/kodi-mdblist-scrobbler),
an equivalent Kodi addon.

## Features

- Two-way watched-status sync; a movie or episode played to the end is
  marked watched at the time playback finished, not when it started
- Two-way ratings sync
- Collection/library push (Jellyfin → MDBList)
- Live playback scrobbling: start, pause, resume, seek and stop are sent
  right away, plus the current progress every 15 minutes while playing;
  pre-rolls (cinema mode intros), trailers and other extras are ignored.
  A play counts on MDBList only when it stops at or past 80%; a pause keeps
  the position to resume from, and a play already recorded in the last 24
  hours isn't recorded again
- Incremental, cursor-based sync with automatic full-reconciliation fallback
- A 24h scheduled full sync plus a 15-minute activity-gated cheap poll
- Per-category toggles, and a "sync after library scan" option
- An item Jellyfin can't save watched status or a rating for is skipped
  with a warning in the log (naming the item and its user data keys), and
  the rest of the sync carries on. The next sync tries that item once
  more, on its own (for watched status, the daily one or "Sync now"),
  unless you've changed it in Jellyfin since -- that change is sent to
  MDBList instead. If Jellyfin refuses it again, it stays out of sync until it's changed again
  after its metadata is fixed
- A change you make in Jellyfin isn't overwritten by what a sync pulls
  from MDBList before it's sent, including one made while a sync is
  running: it's sent to MDBList on the next sync
- Deleting a title from Jellyfin leaves its watched status and rating on
  MDBList; only the collection follows what's in the library. Marking it
  unwatched, or clearing its rating, while it's in the library does remove
  it from MDBList
- Starting a watched title again and stopping partway leaves it watched on
  MDBList, though Jellyfin shows it unplayed until you finish it: the
  rewatch is sent when you do
- A full sync (for example after the server was off for over a month)
  unwatches in Jellyfin only titles MDBList's watched list doesn't have. It
  leaves alone titles MDBList couldn't identify when they were sent
  (recorded from 1.0.0.23 on), and a second library entry of a listed title

## Installing

1. In Jellyfin, go to **Dashboard → Plugins → Repositories → Add Repository**.
2. Add this repository URL:
   ```
   https://raw.githubusercontent.com/linaspurinis/jellyfin-plugin-mdblist/gh-pages/manifest.json
   ```
3. Go to **Dashboard → Plugins → Catalog**, find **MDBList**, and install it.
4. Restart Jellyfin.
5. Go to **Dashboard → Plugins → My Plugins → MDBList** to open its config page:
   - Pick the Jellyfin user to link.
   - Click **Connect to MDBList** and follow the device code flow (visit the
     shown URL, enter the code, approve on MDBList).
   - Choose which categories to sync (watched status, ratings, collection,
     live scrobbling) and save.

## Local development

Requires the .NET 9 SDK (`brew install dotnet@9` on macOS) and Docker.

```sh
cd dev
docker compose up -d
```

This starts a local Jellyfin 10.11.11 server on `http://localhost:8096`.
