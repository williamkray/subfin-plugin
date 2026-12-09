#!/usr/bin/env bash
# Generate a small, copyright-free music library for integration tests.
#
# Layout (under $1, default ./fixtures):
#   lib1/Fixture Artist/Single Album/0N - Track N.mp3     normal album, 3 tracks
#   lib1/Fixture Artist/Double Album/CD 1/0N - ...mp3     multi-disc album in disc subfolders
#   lib1/Fixture Artist/Double Album/CD 2/0N - ...mp3
#   lib1/Loose Track N.mp3                                 loose files (no album), embedded cover
#   lib1/Format Artist/M4A Album/01 - M4A Track 1.m4a      AAC in MP4 (Container is a format list, GH #8)
#   lib2/Other Artist/Other Album/0N - ...mp3              second library (access-restriction tests)
#   books/Fixture Book/Fixture Book.mp3                    12-min audiobook (Books library: resumable AudioBook)
#   podcasts/Fixture Show/0N - Episode N.mp3              podcast show: 2 episodes + valid .podcast_state.json
#   podcasts/Broken Show/01 - Broken Episode.mp3           podcast show: 1 episode + corrupt .podcast_state.json
#   podcasts/Plain Show/<yyyy-mm-dd> - Plain X.mp3         show from an external downloader: no state file,
#   podcasts/Plain Show/Undated Episode.mp3                 dates from file names / file mtime (2025-06-01 12:00 UTC)
#
# Requires ffmpeg. Tracks are short sine tones with ID3 tags (MP4 tags for .m4a).
set -euo pipefail

OUT="${1:-./fixtures}"
mkdir -p "$OUT"
COVER="$OUT/.cover.png"
ffmpeg -v error -y -f lavfi -i "color=c=steelblue:s=300x300" -frames:v 1 "$COVER"

# track <path> <artist> <album> <title> <track> <disc> <freq> [cover]
# EXTRA_META (array, optional) adds more "-metadata k=v" args, e.g. genre/comment for podcast episodes.
EXTRA_META=()
track() {
  local path="$1" artist="$2" album="$3" title="$4" trackno="$5" disc="$6" freq="$7" cover="${8:-}"
  mkdir -p "$(dirname "$path")"
  local args=(-v error -y -f lavfi -i "sine=frequency=${freq}:duration=20")
  if [ -n "$cover" ]; then
    args+=(-i "$cover" -map 0:a -map 1:v -c:v png -disposition:v attached_pic -metadata:s:v title="Cover")
  fi
  case "$path" in
    *.m4a) args+=(-c:a aac -b:a 128k) ;;
    *)     args+=(-c:a libmp3lame -b:a 128k -id3v2_version 3) ;;
  esac
  args+=(-metadata artist="$artist" -metadata album_artist="$artist"
         -metadata title="$title" -metadata track="$trackno")
  [ -n "$album" ] && args+=(-metadata album="$album")
  [ -n "$disc" ] && args+=(-metadata disc="$disc")
  args+=("${EXTRA_META[@]}")
  ffmpeg "${args[@]}" "$path"
}

A="Fixture Artist"
for n in 1 2 3; do
  track "$OUT/lib1/$A/Single Album/0$n - Single $n.mp3" "$A" "Single Album" "Single $n" "$n" "" $((300 + n * 20))
done
for d in 1 2; do
  for n in 1 2; do
    track "$OUT/lib1/$A/Double Album/CD $d/0$n - Disc $d Track $n.mp3" "$A" "Double Album" "Disc $d Track $n" "$n" "$d" $((400 + d * 40 + n * 10))
  done
done
for n in 1 2; do
  track "$OUT/lib1/Loose Track $n.mp3" "Loose Artist" "" "Loose Track $n" "$n" "" $((600 + n * 30)) "$COVER"
done
track "$OUT/lib1/Format Artist/M4A Album/01 - M4A Track 1.m4a" "Format Artist" "M4A Album" "M4A Track 1" 1 "" 800
for n in 1 2; do
  track "$OUT/lib2/Other Artist/Other Album/0$n - Other $n.mp3" "Other Artist" "Other Album" "Other $n" "$n" "" $((700 + n * 20))
done

# Podcast library: provider-style folders of tagged episodes plus a .podcast_state.json per show
EXTRA_META=(-metadata genre=Podcast)
EXTRA_META+=(-metadata "comment=Show notes for episode one")
track "$OUT/podcasts/Fixture Show/01 - Episode 1.mp3" "Fixture Host" "Fixture Show" "Episode 1" 1 "" 500
EXTRA_META=(-metadata genre=Podcast -metadata "comment=Show notes for episode two")
track "$OUT/podcasts/Fixture Show/02 - Episode 2.mp3" "Fixture Host" "Fixture Show" "Episode 2" 2 "" 520
cat > "$OUT/podcasts/Fixture Show/.podcast_state.json" <<'JSON'
{"FeedId":"fixture-feed","FeedUrl":"https://example.invalid/fixture-show.xml","Episodes":{
"guid-ep-1":{"Guid":"guid-ep-1","FileName":"01 - Episode 1.mp3","PubDate":"2026-11-01T10:00:00+00:00","DownloadedAtUtc":"2026-12-01T00:00:00+00:00","PlayedByUsersUtc":{}},
"guid-ep-2":{"Guid":"guid-ep-2","FileName":"02 - Episode 2.mp3","PubDate":"2026-12-04T22:35:02+00:00","DownloadedAtUtc":"2026-12-05T00:00:00+00:00","PlayedByUsersUtc":{}}},
"DismissedEpisodes":{}}
JSON
EXTRA_META=(-metadata genre=Podcast -metadata "comment=Broken notes")
track "$OUT/podcasts/Broken Show/01 - Broken Episode.mp3" "Broken Host" "Broken Show" "Broken Episode" 1 "" 540
printf '{not json' > "$OUT/podcasts/Broken Show/.podcast_state.json"
# Audiobook long enough for Jellyfin's resume rules (positions kept between 5 min in and 5 min
# before the end); 8 kbps mono silence keeps it under 1 MB
mkdir -p "$OUT/books/Fixture Book"
ffmpeg -v error -y -f lavfi -i "anullsrc=r=8000:cl=mono" -t 720 -c:a libmp3lame -b:a 8k -id3v2_version 3 \
  -metadata artist="Fixture Author" -metadata album="Fixture Book" -metadata title="Fixture Book" -metadata track=1 \
  "$OUT/books/Fixture Book/Fixture Book.mp3"
# Downloaded by something other than JellyPodcast: no .podcast_state.json
EXTRA_META=(-metadata genre=Podcast)
track "$OUT/podcasts/Plain Show/2026-11-02 - Plain A.mp3" "Plain Host" "Plain Show" "Plain A" 1 "" 560
track "$OUT/podcasts/Plain Show/2026-10-15 - Plain B.mp3" "Plain Host" "Plain Show" "Plain B" 2 "" 580
track "$OUT/podcasts/Plain Show/Undated Episode.mp3" "Plain Host" "Plain Show" "Undated Episode" 3 "" 600
touch -d "2025-06-01 12:00:00 UTC" "$OUT/podcasts/Plain Show/Undated Episode.mp3"
EXTRA_META=()
rm -f "$COVER"
echo "fixtures written to $OUT"
find "$OUT" -name '*.mp3' -o -name '*.m4a' | sort
