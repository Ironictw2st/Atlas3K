#!/bin/bash
# data/test511_10bit.pack: test512.pack (same 511 regions, factions, startpos) with the area indices re-encoded as
# region | area << 10 for a game patched to read 10 region bits (Script Extender cfg map_region_bits = 10):
#   map_data.esf  Atlas3K map-data-reencode (MASKED_REGIONS_DATA runs + REGION_AREA_DATA links; NOT the 0x4f string-index arrays)
#   hlp_data.esf  Atlas3K hlp-spd --region-bits 10 (hlp keys are area indices; spd holds none, so it is kept)
# The startpos comes from the 9-bit build (the unpatched builder cannot read 10-bit map_data). Never enable both packs.
set -e
HERE="$(cd "$(dirname "$0")" && pwd)"; cd "$HERE"
MAP=3k_test512_map; DD="${TK_GAME_DIR:-/c/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS}/data"
AK="$(cygpath -w "${TK_GAME_DIR:-/c/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS}/assembly_kit")"
WCM="${TK_GAME_DIR:-/c/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS}/assembly_kit/working_data/campaign_maps/$MAP"
CLI="${ATLAS3K_CLI:?set ATLAS3K_CLI to Atlas3K.Cli.exe}"; V=out/v10
rm -rf $V; mkdir -p $V; cp "$WCM/pathfinding.ppd" $V/
$CLI map-data-reencode "$WCM/map_data.esf" $V/map_data.esf --bits 10
$CLI --ak "$AK" --map $MAP hlp-spd --in $V --out $V --region-bits 10 --only hlp | tail -1
PK="$DD/test511_10bit.pack"; cp "$DD/test512.pack" "$PK"; P="$(cygpath -w "$PK")"
for f in map_data.esf hlp_data.esf; do
  "${RPFM_CLI:-rpfm_cli.exe}" --game three_kingdoms pack add -p "$P" -f "$(cygpath -w "$PWD/$V/$f");campaign_maps/$MAP/$f" >/dev/null 2>&1
done
X=$(mktemp -d); "${RPFM_CLI:-rpfm_cli.exe}" --game three_kingdoms pack extract -p "$P" -f "campaign_maps/$MAP/map_data.esf;$(cygpath -w $X)" -f "campaign_maps/$MAP/hlp_data.esf;$(cygpath -w $X)" >/dev/null 2>&1
for f in map_data.esf hlp_data.esf; do cmp "$X/campaign_maps/$MAP/$f" "$V/$f" && echo "  $f in pack = 10-bit build"; done
rm -rf "$X"; ls -la "$PK"
