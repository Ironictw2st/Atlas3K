#!/bin/bash
# Startpos (+ hlp/spd) for 3k_main_campaign_map on data/${TEST512_PACK:-test512.pack} via the RPFM MCP server (sp_only_native.sh pattern).
# The pack is Movie-type during the build (the builder loads Movie packs), Mod again afterwards; loose files the
# builder leaves in data/ are moved to output/backups/.
set -e
export PYTHONIOENCODING=utf-8 PATH="$PATH:/c/Windows/System32:/c/Windows/System32/WindowsPowerShell/v1.0"
HERE="$(cd "$(dirname "$0")" && pwd)"; cd "$HERE"
MAP=3k_test512_map; DD="${TK_GAME_DIR:-/c/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS}/data"
mode() { python - "$DD/${TEST512_PACK:-test512.pack}" "$1" <<'PY'
import struct, sys
with open(sys.argv[1], "r+b") as f:
    f.seek(4); v = struct.unpack("<I", f.read(4))[0]; f.seek(4); f.write(struct.pack("<I", (v & ~15) | int(sys.argv[2]))); print("  ${TEST512_PACK:-test512.pack} type", sys.argv[2])
PY
}
powershell.exe -NoProfile -Command "if (-not (Get-NetTCPConnection -LocalPort 45127 -State Listen -ErrorAction SilentlyContinue)) { Start-Process -FilePath '$RPFM_SERVER' -WorkingDirectory (Split-Path '$RPFM_SERVER') -WindowStyle Minimized; Start-Sleep 6 }; '  rpfm server ok'"
mode 4
trap 'mode 3' EXIT
python sp_build.py open | tail -1 | cut -c1-200
python sp_build.py build | tail -1 | cut -c1-1500 | tee out/startpos_build.log
python sp_build.py post | cut -c1-800 | tee -a out/startpos_build.log
BL="$HERE/backups/test512_startpos_loose_$(date +%Y%m%d_%H%M%S)"; mkdir -p "$BL"
mv "$DD/campaigns/3k_main_campaign_map" "$BL/c" 2>/dev/null || true; [ -d "$DD/campaign_maps/$MAP" ] && mv "$DD/campaign_maps/$MAP" "$BL/m"; rmdir "$DD/campaign_maps" "$DD/campaigns" 2>/dev/null || true
"${RPFM_CLI:-rpfm_cli.exe}" --game three_kingdoms pack list -p "$(cygpath -w "$DD/${TEST512_PACK:-test512.pack}")" 2>/dev/null | grep -E "campaigns/3k_main_campaign_map/startpos|$MAP/(hlp|spd)"
