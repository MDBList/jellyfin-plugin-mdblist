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
  right away (a seek once you stop skipping), plus the current progress
  every 15 minutes while playing;
  pre-rolls (cinema mode intros), trailers and other extras are ignored.
  A play counts on MDBList only when it stops at or past 80%; a pause keeps
  the position to resume from, and a play already recorded in the last 24
  hours isn't recorded again
- Incremental, cursor-based sync with automatic full-reconciliation fallback
- A cheap check for changes on MDBList every 15 minutes, which does a full sync
  instead once 24 hours have passed since the last complete one, also after a
  server restart. Titles deleted from Jellyfin are removed from the collection
  only by that one or "Sync now". The "MDBList Sync" scheduled task has no
  schedule of its own: it's there to start one by hand
- Resume points from MDBList (off by default): continue in Jellyfin what you
  paused on another device. Checked every 15 minutes. Only unwatched
  titles get one, along with the date it was paused, and only when it was paused after it was last played
  in Jellyfin. Left out: anything under 5% in or shorter than 5 minutes, and
  files with several episodes. Clearing a resume point on MDBList doesn't
  clear it in Jellyfin
- Per-category toggles, and a "sync after library scan" option
- An item Jellyfin can't save watched status or a rating for is skipped
  with a warning in the log (naming the item and its user data keys), and
  the rest of the sync carries on. Later syncs try it again, unless you've
  changed it in Jellyfin since -- that change is sent to MDBList instead
- A change you make in Jellyfin is sent right away. If that fails, it's kept,
  also through a restart, and sent on the next sync. When a title changed on
  both sides, the later watch wins, and otherwise the later change
- If MDBList rejects a watched change or rating in a batch, the plugin retries it once. A second rejection is logged and skipped. Rejected collection items are tried again by the daily sync or "Sync now", not after every library scan.
- A title added to Jellyfin gets the watched status and rating it has on
  MDBList, which finds it by its IMDb, TMDb or TVDB id
- Deleting a title from Jellyfin leaves its watched status and rating on
  MDBList; only the collection follows what's in the library. Marking it
  unwatched, or clearing its rating, while it's in the library does remove
  it from MDBList
- Starting a watched title again and stopping partway leaves it watched on
  MDBList, though Jellyfin shows it unplayed until you finish it: the
  rewatch is sent when you do
- Several copies of a title in the library (e.g. in two libraries, or a
  replaced file) have the same watched status and rating: watching, rating
  or clearing one does it for all, and a new copy of a title you've watched
  or rated gets them too
- A file with several episodes has one watched status in Jellyfin: watching
  one of them on MDBList marks the file watched, and the others on MDBList
  with it. It stays watched while any of them is watched on MDBList
- Only marking a title unwatched or clearing its rating removes it on MDBList,
  not finding it without them. So one cleared while the plugin is off isn't
  sent: do it again with the plugin on
- After more than 30 days without a sync, titles unwatched or un-rated on
  MDBList meanwhile stay as they are in Jellyfin. Watches and ratings from both
  sides are still synced
- If over 30% of your collection (and more than 15 titles) would be removed at
  once, nothing is: it's more likely that the library wasn't read right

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
