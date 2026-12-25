#!/bin/bash
# Startpos + hlp/spd without RPFM (its MCP build call gives up after ~4 min; the 960-region build takes ~22 min):
# the same user.script.txt RPFM writes (game config scripts folder), the game launched directly, waited for without a
# time limit, then the outputs collected from wherever the game wrote them (data\, assembly_kit\working_data) into
# out/sp_direct/ and the user script REMOVED again (else every normal launch would rebuild a startpos).
# Usage: TEST512_PACK=test1k_10bit.pack bash startpos_direct.sh   (romance only: historical crashes the builder)
set -e
export PATH="$PATH:/c/Windows/System32:/c/Windows/System32/WindowsPowerShell/v1.0"
HERE="$(cd "$(dirname "$0")" && pwd)"; cd "$HERE"
PK=${TEST512_PACK:-test512.pack}; MAP=3k_test512_map
G="${TK_GAME_DIR:-/c/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS}"; DD="$G/data"
SC="$APPDATA/The Creative Assembly/ThreeKingdoms/scripts"; US="$SC/user.script.txt"
OUTD=out/sp_direct; rm -rf $OUTD; mkdir -p $OUTD
mode() { python - "$DD/$PK" "$1" <<'PY'
import struct, sys
with open(sys.argv[1], "r+b") as f:
    f.seek(4); v = struct.unpack("<I", f.read(4))[0]; f.seek(4); f.write(struct.pack("<I", (v & ~15) | int(sys.argv[2]))); print("  pack type ->", sys.argv[2])
PY
}
[ -f "$US" ] && { echo "user.script.txt already exists - abort"; exit 1; }
powershell.exe -NoProfile -Command "if (Get-Process Three_Kingdoms -ErrorAction SilentlyContinue) { exit 1 }" || { echo "GAME RUNNING - abort"; exit 1; }
# NO_WORKDIR=1: leave out the kit working_data overlay (the pack carries every map file; use it when the kit's
# working_data holds another build of the same map name)
WD='add_working_directory assembly_kit\working_data;'; [ -n "$NO_WORKDIR" ] && WD=''
# SP_STEPS: startpos | ai | both (default). RPFM runs them as separate game processes; in one process the ai_map_data
# step builds the full campaign model (trade init -> an AI pair check that needs a human faction) and crashes.
case "${SP_STEPS:-both}" in
  startpos) STEPS='process_campaign_startpos 3k_main_campaign_map romance;' ;;
  ai)       STEPS='process_campaign_ai_map_data;' ;;
  *)        STEPS=$'process_campaign_startpos 3k_main_campaign_map romance;\nprocess_campaign_ai_map_data;' ;;
esac
printf '%s\nmod %s;\n%s\nquit_after_campaign_processing;\n' "$WD" "$PK" "$STEPS" > "$US"
cat "$US"
mode 4
trap 'rm -f "$US"; mode 3; echo "  user.script.txt removed"' EXIT
touch /tmp/spd0; START=$(date +%s)
(cd "$G" && ./Three_Kingdoms.exe >/dev/null 2>&1 &)
sleep 20
while powershell.exe -NoProfile -Command "if (Get-Process Three_Kingdoms -ErrorAction SilentlyContinue) { exit 0 } else { exit 1 }"; do sleep 15; done
echo "game exited after $(( $(date +%s) - START )) s"
[ -n "$(find "$DD/campaigns/3k_main_campaign_map" -newer /tmp/spd0 -name 'startpos*.esf' 2>/dev/null)" ] || echo "  !! NO startpos written (the game exited without producing one)"
find "$G" "$APPDATA/The Creative Assembly/ThreeKingdoms" -newer /tmp/spd0 -type f \( -name "*.esf" -o -name "*.esf.bak" \) 2>/dev/null | while read -r f; do
  ls -la "$f"; cp -p "$f" "$OUTD/$(echo "${f#$G/}" | tr '/' '_')"; done
# loose outputs in data\ would override the grand campaign / map for every pack: move them out (RPFM's post does the same)
BL="$HERE/backups/test512_direct_loose_$(date +%Y%m%d_%H%M%S)
for d in "$DD/campaigns/3k_main_campaign_map" "$DD/campaign_maps/$MAP" "$DD/3k_main_campaign_map"; do
  [ -d "$d" ] && { mkdir -p "$BL"; mv "$d" "$BL/$(basename "$(dirname "$d")")_$(basename "$d")"; echo "  moved loose $d -> $BL"; }
done
rmdir "$DD/campaign_maps" 2>/dev/null || true
