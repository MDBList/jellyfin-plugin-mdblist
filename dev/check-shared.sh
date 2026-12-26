#!/bin/sh
# Checks that what the plugins share is identical in all of them, if their
# repositories are next to this one. Exits with an error if it isn't.
#   Sync/Core and the SyncCore tests: Jellyfin and Emby
#   sync_scenarios.json: also the Kodi add-on
cd "$(dirname "$0")/../.." || exit 1
jellyfin=jellyfin-plugin-mdblist/Jellyfin.Plugin.MDBList
emby=emby-plugin-mdblist/Emby.Plugin.MDBList
failed=0

check() {
    diff -r "$1" "$2" || failed=1
}

check $jellyfin/Sync/Core $emby/Sync/Core
for file in SyncCoreWorld.cs SyncCoreScenarioTests.cs SyncCoreTests.cs sync_scenarios.json; do
    check $jellyfin.Tests/$file $emby.Tests/$file
done
check $jellyfin.Tests/sync_scenarios.json kodi-mdblist-scrobbler/tests/sync_scenarios.json
check jellyfin-plugin-mdblist/dev/check-shared.sh emby-plugin-mdblist/dev/check-shared.sh

[ $failed = 0 ] && echo "The shared sync code is identical"
exit $failed
