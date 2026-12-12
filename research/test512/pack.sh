#!/bin/bash
# Build data/${TEST512_PACK:-test512.pack} from scratch: db + loc TSVs (out/pack, converted with the schema), campaign_maps/<map>
# (gen_extras.py stage) and terrain/campaigns/<map> (kit working_data). An existing pack is backed up first.
set -e
export PYTHONIOENCODING=utf-8
HERE="$(cd "$(dirname "$0")" && pwd)"; cd "$HERE"
MAP=3k_test512_map
G="${TK_GAME_DIR:-/c/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS}"; DD="$G/data"
WT="$G/assembly_kit/working_data/terrain/campaigns/$MAP"
S="$(cygpath -w "$APPDATA")\\FrodoWazEre\\rpfm\\config\\schemas\\schema_3k.ron"
RPFM="${RPFM_CLI:-rpfm_cli.exe}"; PK="$DD/${TEST512_PACK:-test512.pack}"; TMP="$DD/${TEST512_PACK:-test512.pack}.building"; P="$(cygpath -w "$TMP")"

python gen_extras.py
[ -f "$PK" ] && { B="$HERE/backups/test512_$(date +%Y%m%d_%H%M%S)"; mkdir -p "$B"; cp -p "$PK" "$B/"; echo "  backup $B"; }
rm -f "$TMP"; $RPFM --game three_kingdoms pack create -p "$P" >/dev/null 2>&1
n=0; bad=0
while IFS= read -r -d '' f; do
  f=${f#./}; dest=${f%.tsv}
  out=$(cd out/pack && $RPFM --game three_kingdoms pack add -p "$P" -t "$S" -f "$(cygpath -w "$PWD/$f");$dest" 2>&1)
  if echo "$out" | grep -qi "error"; then bad=$((bad+1)); echo "  FAIL $f: $(echo "$out" | grep -i error | head -1)"; else n=$((n+1)); fi
done < <(cd out/pack && find . -type f -print0)
echo "  db/loc: added $n failed $bad"; [ $bad = 0 ] || exit 1
$RPFM --game three_kingdoms pack add -p "$P" -F "$(cygpath -w "$HERE/out/stage/campaign_maps/$MAP");campaign_maps/$MAP" >/dev/null 2>&1
$RPFM --game three_kingdoms pack add -p "$P" -F "$(cygpath -w "$WT");terrain/campaigns/$MAP" >/dev/null 2>&1
python - "$TMP" <<'PY'
import struct, sys
with open(sys.argv[1], "r+b") as f:
    f.seek(4); v = struct.unpack("<I", f.read(4))[0]; f.seek(4); f.write(struct.pack("<I", (v & ~15) | 3)); print("  pack type Mod (3), was", v & 15)
PY
mv -f "$TMP" "$PK"
$RPFM --game three_kingdoms pack list -p "$(cygpath -w "$PK")" 2>/dev/null | awk -F/ '{print $1"/"$2}' | sort | uniq -c | sort -rn | head -12
ls -la "$PK"
