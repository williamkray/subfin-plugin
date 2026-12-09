#!/usr/bin/env bash
# Integration checks against a Jellyfin prepared by setup-jellyfin.sh (fixture library).
# Usage: checks.sh [env-file]   (default /tmp/subfin-it/env)
# Exits non-zero if any check fails. Requires curl, jq, ffmpeg.
set -uo pipefail

ENV_FILE="${1:-/tmp/subfin-it/env}"
# shellcheck source=/dev/null
. "$ENV_FILE"
R="$BASE/rest"
OQ="u=owner&p=$OWNER_P&v=1.16.1&c=it&f=json"
RQ="u=restricted&p=$RESTRICTED_P&v=1.16.1&c=it&f=json"
AH="Authorization: MediaBrowser Token=\"$ADMIN_TOKEN\""
TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT

PASS=0; FAIL=0
pass() { printf '  ok    %s\n' "$1"; PASS=$((PASS+1)); }
fail() { printf '  FAIL  %s  (got: %s)\n' "$1" "$2"; FAIL=$((FAIL+1)); }
# expect <name> <actual> <expected>
expect() { if [ "$2" = "$3" ]; then pass "$1"; else fail "$1" "$2"; fi; }
api()  { curl -s "$R/$1.view?$2&${3:-}"; }                       # api <method> <authq> [params]
sr()   { jq -c "$1" <<< "$2" 2>/dev/null; }                       # select from a response
code() { api "$1" "$2" "${3:-}" | jq -r '."subsonic-response".error.code // "ok"'; }
http() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
seconds() { ffmpeg -v error -i "$1" -f null - -stats 2>&1 | tr '\r' '\n' | grep -o 'time=[0-9:.]*' | tail -1 \
            | awk -F'[=:]' '{printf "%d", $2*3600 + $3*60 + $4 + 0.5}'; }
item() { curl -s "$BASE/Items?Recursive=true&IncludeItemTypes=$1&SearchTerm=$(jq -rn --arg s "$2" '$s|@uri')" -H "$AH" | jq -r '.Items[0].Id'; }
song() { api getSong "$OQ" "id=$1" | jq -r ".\"subsonic-response\".song.$2"; }   # song <id> <field> (owner)
ctype() { curl -s -o /dev/null -w '%{content_type}' "$R/$1.view?$OQ&id=$2"; }       # ctype <method> <id>

DOUBLE=$(item MusicAlbum "Double Album"); SINGLE=$(item MusicAlbum "Single Album"); OTHER=$(item MusicAlbum "Other Album")
LOOSE=$(item Audio "Loose Track 1"); SONG1=$(item Audio "Single 1"); SONG2=$(item Audio "Single 2"); OTHERSONG=$(item Audio "Other 1")
M4A=$(item Audio "M4A Track 1")
# Fail fast on a missed lookup: an id of "null" would make the "denied"/"not found" checks pass vacuously
for v in DOUBLE SINGLE OTHER LOOSE SONG1 SONG2 OTHERSONG M4A; do
  [[ "${!v}" =~ ^[0-9a-f]{32}$ ]] || { echo "fixture lookup failed: $v='${!v}'" >&2; exit 1; }
done

echo "== endpoint sweep (owner)"
PL=$(api createPlaylist "$OQ" "name=it-sweep&songId=$SONG1" | jq -r '."subsonic-response".playlist.id')
ARTIST=$(api getAlbum "$OQ" "id=$SINGLE" | jq -r '."subsonic-response".album.artistId')
[[ "$PL" == pl-* && "$ARTIST" =~ ^[0-9a-f]{32}$ ]] || { echo "setup failed: PL='$PL' ARTIST='$ARTIST'" >&2; exit 1; }
while read -r m params; do
  expect "$m" "$(code "$m" "$OQ" "$params")" ok
done <<EOF
getLicense
getOpenSubsonicExtensions
getMusicFolders
getArtists
getIndexes
getUser
getScanStatus
getArtist id=$ARTIST
getAlbum id=$SINGLE
getSong id=$SONG1
getMusicDirectory id=$ARTIST
getAlbumList type=newest&size=5
getAlbumList2 type=alphabeticalByName
getRandomSongs size=5
getGenres
getSongsByGenre genre=Rock
getPlaylists
getPlaylist id=$PL
search3 query=Single
getStarred
getStarred2
getArtistInfo id=$ARTIST
getArtistInfo2 id=$ARTIST
getAlbumInfo id=$SINGLE
getAlbumInfo2 id=$SINGLE
getSimilarSongs id=$SONG1
getSimilarSongs2 id=$SONG1
getTopSongs artist=Fixture%20Artist
getLyricsBySongId id=$SONG1
getNowPlaying
getPlayQueue
getShares
EOF

echo "== response shapes"
expect "getAlbumInfo2 wraps in albumInfo (GH #6)" "$(api getAlbumInfo2 "$OQ" "id=$SINGLE" | jq -r '."subsonic-response" | has("albumInfo")')" true
expect "getArtistInfo2 keeps artistInfo2" "$(api getArtistInfo2 "$OQ" "id=$ARTIST" | jq -r '."subsonic-response" | has("artistInfo2")')" true
expect "album artistId is a getArtists id" \
  "$(api getArtists "$OQ" | jq --arg a "$ARTIST" '[."subsonic-response".artists.index[].artist[].id] | index($a) != null')" true

echo "== library model (GH #4)"
expect "multi-disc getAlbum has all tracks" "$(api getAlbum "$OQ" "id=$DOUBLE" | jq '."subsonic-response".album.song | length')" 4
expect "multi-disc getMusicDirectory has all tracks" "$(api getMusicDirectory "$OQ" "id=$DOUBLE" | jq '."subsonic-response".directory.child | length')" 4
expect "disc-folder song reports the real album" \
  "$(api search3 "$OQ" "query=Disc%201%20Track%201" | jq -r --arg d "$DOUBLE" '."subsonic-response".searchResult3.song[0].albumId == $d')" true
LCOVER=$(api getSong "$OQ" "id=$LOOSE" | jq -r '."subsonic-response".song.coverArt')
expect "loose song uses its own cover id" "$LCOVER" "$LOOSE"
expect "loose song cover resolves" "$(http -L "$R/getCoverArt.view?$OQ&id=$LCOVER")" 200

echo "== streaming (GH #5)"
curl -s -o "$TMP/full.mp3" "$R/stream.view?$OQ&id=$SONG1&format=mp3"
curl -s -o "$TMP/seek.mp3" "$R/stream.view?$OQ&id=$SONG1&format=mp3&timeOffset=12"
curl -s -o "$TMP/br.mp3" "$R/stream.view?$OQ&id=$SONG1&format=mp3&maxBitRate=64"
expect "transcode full length (20s)" "$(seconds "$TMP/full.mp3")" 20
expect "timeOffset=12 after a prior transcode → 8s" "$(seconds "$TMP/seek.mp3")" 8
BR=$(ffprobe -v error -show_entries format=bit_rate -of csv=p=0 "$TMP/br.mp3"); BR=$(( ${BR:-0} / 1000 ))
expect "maxBitRate=64 honoured" "$([ "$BR" -ge 60 ] && [ "$BR" -le 70 ] && echo yes || echo "$BR kbps")" yes

echo "== file types (GH #8)"
expect "mp3 suffix" "$(song "$SONG1" suffix)" mp3
expect "mp3 contentType" "$(song "$SONG1" contentType)" audio/mpeg
expect "m4a suffix is one file type" "$(song "$M4A" suffix)" m4a
expect "m4a contentType" "$(song "$M4A" contentType)" audio/mp4
expect "m4a transcodedSuffix" "$(song "$M4A" transcodedSuffix)" m4a
expect "m4a raw stream Content-Type" "$(ctype stream "$M4A")" audio/mp4
expect "m4a download Content-Type" "$(ctype download "$M4A")" audio/mp4

echo "== share credentials are scoped"
SHARE=$(api createShare "$OQ" "id=$SONG1")
SURL=$(sr '."subsonic-response".shares.share[0].url' "$SHARE" | tr -d '"')
SUID=$(sr '."subsonic-response".shares.share[0].id' "$SHARE" | tr -d '"')
SQ="u=share_$SUID&p=${SURL#*secret=}&v=1.16.1&c=it&f=json"
expect "share login: getAlbumList2 denied" "$(code getAlbumList2 "$SQ" "type=random")" 50
expect "share login: createPlaylist denied" "$(code createPlaylist "$SQ" "name=x")" 50
expect "share login: stream shared song" "$(http "$R/stream.view?$SQ&id=$SONG1")" 200
expect "share login: stream other song" "$(http "$R/stream.view?$SQ&id=$SONG2")" 403
expect "share login: download other song" "$(http "$R/download.view?$SQ&id=$SONG2")" 403
expect "share page" "$(http "$SURL")" 200
expect "share page, bad secret" "$(http "$BASE/subfin/share/$SUID?secret=nope")" 401
api updateShare "$OQ" "id=$SUID&expires=$(( ($(date +%s) - 60) * 1000 ))" >/dev/null
expect "expired share: stream" "$(api stream "$SQ" "id=$SONG1" | jq -r '."subsonic-response".error.code')" 40
expect "expired share: page" "$(http "$SURL")" 410

echo "== library access + ownership (restricted user: lib1 only)"
expect "restricted: getMusicFolders lists only lib1" "$(api getMusicFolders "$RQ" | jq -c '[."subsonic-response".musicFolders.musicFolder[].name]')" '["lib1"]'
expect "restricted: getAlbum in lib2" "$(code getAlbum "$RQ" "id=$OTHER")" 70
expect "restricted: getSong in lib2" "$(code getSong "$RQ" "id=$OTHERSONG")" 70
expect "restricted: download from lib2" "$(http "$R/download.view?$RQ&id=$OTHERSONG")" 404
expect "restricted: createShare of lib2 song" "$(code createShare "$RQ" "id=$OTHERSONG")" 70
expect "restricted: getAlbum in lib1" "$(code getAlbum "$RQ" "id=$SINGLE")" ok
expect "restricted: getPlaylist (owner's private)" "$(code getPlaylist "$RQ" "id=$PL")" 70
expect "restricted: updatePlaylist (owner's private)" "$(code updatePlaylist "$RQ" "playlistId=$PL&name=pwned")" 70
expect "restricted: deletePlaylist (owner's private)" "$(code deletePlaylist "$RQ" "id=$PL")" 70
expect "restricted: deleteShare (owner's)" "$(code deleteShare "$RQ" "id=$SUID")" 70
expect "owner: playlist intact" "$(api getPlaylist "$OQ" "id=$PL" | jq -r '."subsonic-response".playlist.name')" it-sweep
expect "owner: deleteShare" "$(code deleteShare "$OQ" "id=$SUID")" ok
expect "owner: deletePlaylist" "$(code deletePlaylist "$OQ" "id=$PL")" ok

echo "== bookmarks (Jellyfin resume point; music tracks are a no-op)"
OWNER_ID=$(curl -s "$BASE/Users/Me" -H "$AH" | jq -r .Id)
PLAYED0=$(curl -s "$BASE/Users/$OWNER_ID/Items/$SONG1" -H "$AH" | jq -c '[.UserData.Played, .UserData.PlaybackPositionTicks]')
expect "createBookmark on a music track" "$(code createBookmark "$OQ" "id=$SONG1&position=30000")" ok
expect "music bookmark leaves user data untouched" "$(curl -s "$BASE/Users/$OWNER_ID/Items/$SONG1" -H "$AH" | jq -c '[.UserData.Played, .UserData.PlaybackPositionTicks]')" "$PLAYED0"
expect "getBookmarks has no music track" "$(api getBookmarks "$OQ" | jq -r --arg id "$SONG1" '[."subsonic-response".bookmarks.bookmark[]?.entry.id] | index($id) == null')" true
expect "createBookmark invalid position" "$(code createBookmark "$OQ" "id=$SONG1&position=abc")" 10
expect "createBookmark missing position" "$(code createBookmark "$OQ" "id=$SONG1")" 10
expect "deleteBookmark on a music track" "$(code deleteBookmark "$OQ" "id=$SONG1")" ok
expect "restricted: createBookmark in lib2" "$(code createBookmark "$RQ" "id=$OTHERSONG&position=30000")" 70
expect "restricted: deleteBookmark in lib2" "$(code deleteBookmark "$RQ" "id=$OTHERSONG")" 70
SH3=$(api createShare "$OQ" "id=$SONG1")
SU3=$(sr '."subsonic-response".shares.share[0].url' "$SH3" | tr -d '"'); SID3=$(sr '."subsonic-response".shares.share[0].id' "$SH3" | tr -d '"')
SQ3="u=share_$SID3&p=${SU3#*secret=}&v=1.16.1&c=it&f=json"
expect "share login: createBookmark denied" "$(code createBookmark "$SQ3" "id=$SONG1&position=30000")" 50
expect "share login: getBookmarks denied" "$(code getBookmarks "$SQ3")" 50
api deleteShare "$OQ" "id=$SID3" >/dev/null

echo "== bookmarks on a resumable audiobook (Books library)"
BOOK=$(item AudioBook "Fixture Book")
[[ "$BOOK" =~ ^[0-9a-f]{32}$ ]] || { echo "audiobook lookup failed: '$BOOK'" >&2; exit 1; }
bmk() { api getBookmarks "$OQ" | jq -c --arg id "$BOOK" '[."subsonic-response".bookmarks.bookmark[]? | select(.entry.id==$id)][0] // null'; }
jfpos() { curl -s "$BASE/Users/$OWNER_ID/Items/$BOOK" -H "$AH" | jq -c '[.UserData.Played, .UserData.PlaybackPositionTicks]'; }
curl -s -o /dev/null -X DELETE "$BASE/UserPlayedItems/$BOOK?userId=$OWNER_ID" -H "$AH"   # clean slate
T0=$(date -u +%Y-%m-%dT%H:%M:%S)
expect "createBookmark on audiobook" "$(code createBookmark "$OQ" "id=$BOOK&position=400000")" ok
expect "Jellyfin resume point set" "$(jfpos)" '[false,4000000000]'
B1=$(bmk)
expect "getBookmarks lists it" "$(jq -c '[.position, .entry.type, (.entry | has("path"))]' <<< "$B1")" '[400000,"audiobook",false]'
expect "bookmark changed is recent" "$(jq -r --arg t "$T0" '.changed[0:19] >= $t' <<< "$B1")" true
expect "bookmark created = changed when new" "$(jq -r '.created == .changed' <<< "$B1")" true
sleep 1.2
# Position moved by a Jellyfin client (not Subsonic): changed advances, created stays
curl -s -o /dev/null -X POST "$BASE/UserItems/$BOOK/UserData?userId=$OWNER_ID" -H "$AH" -H 'Content-Type: application/json' -d '{"PlaybackPositionTicks":5000000000}'
B2=$(bmk)
expect "Jellyfin-side move shows in getBookmarks" "$(jq -r .position <<< "$B2")" 500000
expect "changed advances after a Jellyfin-side move" "$(jq -r --arg p "$(jq -r .changed <<< "$B1")" '.changed > $p' <<< "$B2")" true
expect "created unchanged after a move" "$(jq -r .created <<< "$B2")" "$(jq -r .created <<< "$B1")"
sleep 1.2
# Same position re-reported (paused player): changed does not move
curl -s -o /dev/null -X POST "$BASE/UserItems/$BOOK/UserData?userId=$OWNER_ID" -H "$AH" -H 'Content-Type: application/json' -d '{"PlaybackPositionTicks":5000000000}'
expect "re-reported position keeps changed" "$(bmk | jq -r .changed)" "$(jq -r .changed <<< "$B2")"
# Marked played in Jellyfin: bookmark gone
curl -s -o /dev/null -X POST "$BASE/UserPlayedItems/$BOOK?userId=$OWNER_ID" -H "$AH"
expect "mark played clears the bookmark" "$(bmk)" null
sleep 1.2
expect "createBookmark after played" "$(code createBookmark "$OQ" "id=$BOOK&position=420000")" ok
B3=$(bmk)
expect "new bookmark after a clear has a new created" "$(jq -r --arg c "$(jq -r .created <<< "$B2")" '.created > $c' <<< "$B3")" true
expect "deleteBookmark on audiobook" "$(code deleteBookmark "$OQ" "id=$BOOK")" ok
expect "deleteBookmark clears it" "$(bmk)" null
expect "Jellyfin resume point cleared" "$(jfpos | jq -c '.[1]')" 0
# One play = one play count, however many now-playing scrobbles a client sends (Tempus: one per stream/seek)
pc() { curl -s "$BASE/Users/$OWNER_ID/Items/$1" -H "$AH" | jq -r '.UserData.PlayCount // 0'; }
PC0=$(pc "$BOOK"); for _ in 1 2 3; do api scrobble "$OQ" "id=$BOOK&submission=false" >/dev/null; done
expect "audiobook: repeated now-playing counts one play" "$(( $(pc "$BOOK") - PC0 ))" 1
api deleteBookmark "$OQ" "id=$BOOK" >/dev/null
# Music: Jellyfin's own count per play differs by version (10.11 also counts the completed stop),
# but repeating now-playing within one play must not add plays
play() { local n=$1 _; for _ in $(seq 1 "$n"); do api scrobble "$OQ" "id=$SONG2&submission=false" >/dev/null; done; api scrobble "$OQ" "id=$SONG2&submission=true" >/dev/null; }
PC0=$(pc "$SONG2"); play 1; D1=$(( $(pc "$SONG2") - PC0 ))
PC0=$(pc "$SONG2"); play 3; D3=$(( $(pc "$SONG2") - PC0 ))
expect "music: repeated now-playing adds no plays" "$D3" "$D1"
expect "music: a play counts" "$([ "$D1" -ge 1 ] && echo yes || echo "$D1")" yes
expect "XML getBookmarks well-formed" "$(curl -s "$R/getBookmarks.view?${OQ/&f=json/}" | grep -c '<bookmarks')" 1

echo "== podcasts"
if [ -z "${PODCAST_LIB_ID:-}" ]; then
  expect "podcasts disabled: getPodcasts" "$(code getPodcasts "$OQ")" 0
  expect "podcasts disabled: owner podcastRole" "$(api getUser "$OQ" | jq -r '."subsonic-response".user.podcastRole')" false
else
  expect "owner: podcastRole" "$(api getUser "$OQ" | jq -r '."subsonic-response".user.podcastRole')" true
  expect "restricted: podcastRole" "$(api getUser "$RQ" | jq -r '."subsonic-response".user.podcastRole')" false
  expect "restricted: getPodcasts" "$(code getPodcasts "$RQ")" 0
  PODS=$(api getPodcasts "$OQ")
  expect "getPodcasts lists the 3 shows" "$(sr '[."subsonic-response".podcasts.channel[].title] | sort' "$PODS")" '["Broken Show","Fixture Show","Plain Show"]'
  FS=$(sr '."subsonic-response".podcasts.channel[] | select(.title=="Fixture Show")' "$PODS")
  BS=$(sr '."subsonic-response".podcasts.channel[] | select(.title=="Broken Show")' "$PODS")
  FSID=$(jq -r .id <<< "$FS"); BSID=$(jq -r .id <<< "$BS")
  [[ "$FSID" == pc-* ]] || { echo "podcast channel lookup failed: '$FSID'" >&2; exit 1; }
  expect "Fixture Show url" "$(jq -r .url <<< "$FS")" https://example.invalid/fixture-show.xml
  expect "Fixture Show status" "$(jq -r .status <<< "$FS")" completed
  expect "Fixture Show has 2 episodes" "$(jq '.episode | length' <<< "$FS")" 2
  expect "Fixture Show episodes newest first" "$(jq -c '[.episode[].title]' <<< "$FS")" '["Episode 2","Episode 1"]'
  expect "episode publishDate from state file" "$(jq -r '.episode[0].publishDate' <<< "$FS")" 2026-12-04T22:35:02.000Z
  # NOTE: Jellyfin does not populate Overview from the ffmpeg-written comment tag in this fixture, so only the type is checked
  expect "episode description is a string" "$(jq -r '.episode[0].description | type' <<< "$FS")" string
  EP2=$(jq -r '.episode[0].id' <<< "$FS"); EP2BARE=$(jq -r '.episode[0].streamId' <<< "$FS")
  [[ "$EP2" == pe-* && "$EP2BARE" =~ ^[0-9a-f]{32}$ ]] || { echo "podcast episode lookup failed: '$EP2' '$EP2BARE'" >&2; exit 1; }
  expect "episode type" "$(jq -r '.episode[0].type' <<< "$FS")" podcast
  expect "episode mediaType" "$(jq -r '.episode[0].mediaType' <<< "$FS")" song
  expect "episode channelId" "$(jq -r '.episode[0].channelId' <<< "$FS")" "$FSID"
  expect "Broken Show status" "$(jq -r .status <<< "$BS")" error
  expect "Broken Show errorMessage" "$(jq -r '(.errorMessage // "") != ""' <<< "$BS")" true
  expect "Broken Show still lists its episode" "$(jq '.episode | length' <<< "$BS")" 1
  # A show from an external downloader (no .podcast_state.json) is served normally
  PS=$(sr '."subsonic-response".podcasts.channel[] | select(.title=="Plain Show")' "$PODS"); PSID=$(jq -r .id <<< "$PS")
  expect "Plain Show (no state file) status" "$(jq -r .status <<< "$PS")" completed
  expect "Plain Show has no errorMessage" "$(jq -r 'has("errorMessage")' <<< "$PS")" false
  expect "Plain Show dates: file name, then file mtime" "$(jq -c '[.episode[] | [.title, .publishDate]]' <<< "$PS")" \
    '[["Plain A","2026-11-02T12:00:00.000Z"],["Plain B","2026-10-15T12:00:00.000Z"],["Undated Episode","2025-06-01T12:00:00.000Z"]]'
  expect "includeEpisodes=false omits episodes" "$(api getPodcasts "$OQ" "includeEpisodes=false" | jq -r '[."subsonic-response".podcasts.channel[] | has("episode")] | any')" false
  expect "getPodcasts id filter" "$(api getPodcasts "$OQ" "id=$FSID" | jq -c '[."subsonic-response".podcasts.channel[].title]')" '["Fixture Show"]'
  expect "getPodcasts unknown id" "$(code getPodcasts "$OQ" "id=pc-00000000000000000000000000000000")" 70
  expect "getNewestPodcasts count=2" "$(api getNewestPodcasts "$OQ" "count=2" | jq '."subsonic-response".newestPodcasts.episode | length')" 2
  # Broken Show has no state file, so its episode falls back to DateCreated (= newest); compare only Fixture Show's relative order
  expect "getNewestPodcasts orders Fixture Show newest first" "$(api getNewestPodcasts "$OQ" "count=10" | jq -c '[."subsonic-response".newestPodcasts.episode[].title | select(startswith("Episode"))]')" '["Episode 2","Episode 1"]'
  expect "getPodcastEpisode pe- id" "$(api getPodcastEpisode "$OQ" "id=$EP2" | jq -r '."subsonic-response".podcastEpisode.title')" "Episode 2"
  expect "getPodcastEpisode bare id" "$(api getPodcastEpisode "$OQ" "id=$EP2BARE" | jq -r '."subsonic-response".podcastEpisode.title')" "Episode 2"
  expect "getPodcastEpisode unknown id" "$(code getPodcastEpisode "$OQ" "id=pe-00000000000000000000000000000000")" 70
  PST=$(http "$R/stream.view?$OQ&id=$EP2&format=raw")
  expect "stream pe- id" "$([[ "$PST" == 200 || "$PST" == 206 ]] && echo yes || echo "$PST")" yes
  expect "download pe- id" "$(http "$R/download.view?$OQ&id=$EP2")" 200
  expect "getCoverArt pc- id (redirect, not 404)" "$(http "$R/getCoverArt.view?$OQ&id=$FSID")" 302
  # No JellyPodcast task here: refreshPodcasts rescans the podcast library, picking up new downloads
  NEWEP="$MEDIA_DIR/podcasts/Plain Show/2026-12-01 - Plain C.mp3"
  ffmpeg -v error -y -f lavfi -i "sine=frequency=620:duration=20" -c:a libmp3lame -b:a 128k -id3v2_version 3 \
    -metadata artist="Plain Host" -metadata album_artist="Plain Host" -metadata album="Plain Show" \
    -metadata title="Plain C" -metadata track=4 -metadata genre=Podcast "$NEWEP"
  expect "refreshPodcasts owner (no provider task → library scan)" "$(code refreshPodcasts "$OQ")" ok
  NEWFOUND=""
  for _ in $(seq 1 60); do
    NEWFOUND=$(api getPodcasts "$OQ" "id=$PSID" | jq -r '[."subsonic-response".podcasts.channel[0].episode[]?.title] | index("Plain C") != null')
    [ "$NEWFOUND" = true ] && break; sleep 1
  done
  expect "refreshPodcasts picks up a newly downloaded episode" "$NEWFOUND" true
  expect "refreshPodcasts again within 30 s (debounced, still ok)" "$(code refreshPodcasts "$OQ")" ok
  expect "new episode is newest in Plain Show" "$(api getPodcasts "$OQ" "id=$PSID" | jq -r '."subsonic-response".podcasts.channel[0].episode[0].title')" "Plain C"
  expect "refreshPodcasts restricted (non-admin)" "$(code refreshPodcasts "$RQ")" 50
  expect "extensions list getPodcastEpisode" \
    "$(api getOpenSubsonicExtensions "$OQ" | jq -r '[."subsonic-response".openSubsonicExtensions[].name] | index("getPodcastEpisode") != null')" true
  SH2=$(api createShare "$OQ" "id=$SONG1")
  SU2=$(sr '."subsonic-response".shares.share[0].url' "$SH2" | tr -d '"'); SID2=$(sr '."subsonic-response".shares.share[0].id' "$SH2" | tr -d '"')
  SQ2="u=share_$SID2&p=${SU2#*secret=}&v=1.16.1&c=it&f=json"
  expect "getPodcasts denied for share login" "$(code getPodcasts "$SQ2")" 50
  api deleteShare "$OQ" "id=$SID2" >/dev/null

  echo "== podcast library is hidden from music browsing"
  expect "getMusicFolders excludes podcasts" "$(api getMusicFolders "$OQ" | jq -r '[."subsonic-response".musicFolders.musicFolder[].name] | index("podcasts") == null')" true
  expect "getAlbumList2 excludes the show" "$(api getAlbumList2 "$OQ" "type=alphabeticalByName&size=500" | jq -r '[."subsonic-response".albumList2.album[]?.name] | index("Fixture Show") == null')" true
  expect "getArtists excludes podcast hosts" "$(api getArtists "$OQ" | jq -r '[."subsonic-response".artists.index[]?.artist[]?.name] | any(. == "Fixture Host")')" false
  # Excluding the podcast library makes the scope an explicit AncestorIds list, which bypasses
  # Jellyfin's own per-user library filter — it must still honour the user's library access
  expect "restricted: getAlbumList2 still hides lib2" "$(api getAlbumList2 "$RQ" "type=alphabeticalByName&size=500" | jq -r '[."subsonic-response".albumList2.album[]?.name] | index("Other Album") == null')" true
  expect "restricted: search3 still hides lib2" "$(api search3 "$RQ" "query=Other" | jq -c '."subsonic-response".searchResult3 | [(.album // [])[].name, (.song // [])[].title]')" '[]'
  expect "restricted: getRandomSongs still hides lib2" "$(api getRandomSongs "$RQ" "size=500" | jq -r '[."subsonic-response".randomSongs.song[]?.album] | index("Other Album") == null')" true
  expect "restricted: lib2 musicFolderId returns nothing" "$(api getAlbumList2 "$RQ" "type=alphabeticalByName&musicFolderId=$LIB2_ID" | jq '[."subsonic-response".albumList2.album[]?] | length')" 0
  SS=$(api search3 "$OQ" "query=Fixture%20Show")
  expect "search3 finds no podcast album/song" "$(jq -r '(."subsonic-response".searchResult3.album // []) + (."subsonic-response".searchResult3.song // []) | map(select(.album == "Fixture Show" or .name == "Fixture Show")) | length' <<< "$SS")" 0
  expect "getRandomSongs genre=Podcast empty" "$(api getRandomSongs "$OQ" "size=500&genre=Podcast" | jq '[."subsonic-response".randomSongs.song // [] | .[]] | length')" 0
  expect "getSongsByGenre Podcast empty" "$(api getSongsByGenre "$OQ" "genre=Podcast" | jq '[."subsonic-response".songsByGenre.song // [] | .[]] | length')" 0
fi

echo ""
echo "[checks] $PASS passed, $FAIL failed"
[ "$FAIL" -eq 0 ]
