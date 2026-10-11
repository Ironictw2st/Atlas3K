#!/bin/bash
# Test-map build (512-region limit test, 2026-10-10). Stages (default: all): gen install caime native pack startpos
#   gen      gen_hex.py, gen_terrain.py, kit_db.py, pack_db.py      (TEST512_LAND / TEST512_SEA override 448 / 64)
#   install  out/map.hex + out/project -> vanilla assembly_kit (EmpireDesignData + raw_data/terrain/campaigns/<map>)
#   caime    validate, map-data, pathfinding, trade-routes, lookup, borders (CAIME pointed at the vanilla kit, then back)
#   native   Atlas3K build-campaign: terrain steps + lookup conversion, into the kit's working_data
#   pack     stage campaign_maps/<map> + terrain/campaigns/<map> + db/text into data/test512.pack (Mod)
#   startpos RPFM build_starpos (+ hlp/spd) for 3k_main_campaign_map on the test pack
set -e
export PYTHONIOENCODING=utf-8 PATH="$PATH:/c/Windows/System32:/c/Windows/System32/WindowsPowerShell/v1.0"
HERE=/z/Claude/TerryClone/research/test512; cd $HERE
MAP=3k_test512_map
G="/c/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS"; DD="$G/data"
K="$G/assembly_kit"; AK="$(cygpath -w "$K")"; KW="$(cygpath -w "$K/working_data")"
WC="$K/working_data/campaign_maps/$MAP"; WT="$K/working_data/terrain/campaigns/$MAP"
MAPF="$K/raw_data/EmpireDesignData/campaign_maps/$MAP/map.hex"; MAPW="$(cygpath -w "$MAPF")"
PACK=test512.pack
EXE='Z:\Claude\TerryClone\output\caime_upscaler\CAIME\bin\CAIME.exe'; CDIR='Z:\Claude\TerryClone\output\caime_upscaler\CAIME\bin'
L=/z/Claude/TerryClone/output/caime_upscaler/CAIME/bin/tool.log
CLI=/z/Claude/TerryClone/src/Atlas3K.Cli/bin/Release/net9.0/Atlas3K.Cli.exe
S="$(cygpath -w "$APPDATA")\\FrodoWazEre\\rpfm\\config\\schemas\\schema_3k.ron"
STAGES="${*:-gen install caime native pack startpos}"
has() { [[ " $STAGES " == *" $1 "* ]]; }

caime_kit() { python - "$1" <<'PY'
import json, os, sys
P = os.path.join(os.environ["APPDATA"], "CampaignMapToolkit", "Caime", "preferences.json")
d = json.load(open(P, encoding="utf-8-sig")); d["AssemblyKitPaths"]["Three_Kingdoms_AssKitPath"] = sys.argv[1]
json.dump(d, open(P, "w", encoding="utf-8"), indent=2); print("  CAIME 3K kit:", sys.argv[1])
PY
}
caime() {
  rm -f $L
  powershell.exe -NoProfile -Command "\$p = Start-Process -FilePath '$EXE' -ArgumentList @('process','--map','\"$MAPW\"','$1') -WorkingDirectory '$CDIR' -PassThru -Wait; '  $1 exit ' + \$p.ExitCode; while (Get-Process CAIME -ErrorAction SilentlyContinue) { Start-Sleep 2 }"
  cp $L out/caime_${1#--}.log 2>/dev/null || true
  grep -E "^Error" $L | head -5 || true
}

if powershell.exe -NoProfile -Command "if (Get-Process Three_Kingdoms -ErrorAction SilentlyContinue) { exit 1 }"; then :; else echo "GAME RUNNING - abort"; exit 1; fi
[ -f /z/Claude/Headless/HOLD ] && { echo "HOLD present (another session) - abort"; exit 1; }
touch /z/Claude/Headless/HOLD; trap 'rm -f /z/Claude/Headless/HOLD' EXIT

if has gen; then
  echo "=== gen $(date +%T)"
  python gen_hex.py; python gen_terrain.py; python kit_db.py
  [ -f pack_db.py ] && python pack_db.py
fi

if has install; then
  echo "=== install $(date +%T)"
  mkdir -p "$(dirname "$MAPF")"; cp out/map.hex "$MAPF"
  rm -rf "$K/raw_data/terrain/campaigns/$MAP"; cp -r out/project "$K/raw_data/terrain/campaigns/$MAP"
  echo "  map.hex + project installed"
fi

if has caime; then
  echo "=== CAIME $(date +%T)"
  caime_kit "$AK"
  rm -f $L
  powershell.exe -NoProfile -Command "Start-Process -FilePath '$EXE' -ArgumentList @('validate','--map','\"$MAPW\"','--all') -WorkingDirectory '$CDIR'; Start-Sleep 10; \$last=0; \$st=0; while ((Get-Process CAIME -ErrorAction SilentlyContinue) -and \$st -lt 25) { Start-Sleep 2; \$s=(Get-Item '$(cygpath -w $L)' -ErrorAction SilentlyContinue).Length; if (\$s -eq \$last) { \$st+=2 } else { \$st=0; \$last=\$s } }; Stop-Process -Name CAIME -Force -ErrorAction SilentlyContinue; exit 0"
  cp $L out/caime_validate.log 2>/dev/null || : > out/caime_validate.log   # CAIME writes no log when it has nothing to report
  echo "  validate errors: $(grep -c "^Error" out/caime_validate.log || true)"; grep '^Error' $L | head -10 || true
  if [ "${VALIDATE_ONLY:-0}" = 1 ]; then caime_kit 'C:\Program Files (x86)\Steam\steamapps\common\Total War THREE KINGDOMS\assembly_kit_190E'; exit 0; fi
  mkdir -p "$WC"; touch /tmp/t512_0
  if [ -n "$MAPDATA_SHADOW" ]; then
    # >511 regions: CA's builder from a shadow kit whose DLL copy has the Script Extender 10-bit patch (patch_10bit_v2.txt)
    rm -f "$WC/map_data.esf"
    powershell.exe -NoProfile -Command "\$p = Start-Process -FilePath 'Z:\Claude\TerryClone\output\caime_upscaler\CAIME\Tools\Release\MapDataBuilder.x64.exe' -ArgumentList @('game=three_kingdoms','akit_path=$MAPDATA_SHADOW','campaign_map=$MAP','process=map_data') -PassThru -Wait; '  shadow map-data exit ' + \$p.ExitCode"
    for t in --pathfinding --trade-routes --lookup; do caime $t; done
  else
    for t in --map-data --pathfinding --trade-routes --lookup; do caime $t; done
  fi
  (cd /z/Claude/TerryClone/output/caime_upscaler && BORDERS_SRC="$MAPW" BORDERS_OUT="$(cygpath -w "$WC")\\" dotnet test CAIME.Tests/CAIME.Tests.csproj --no-build -c Release --filter "FullyQualifiedName~ZzBordersExport" --logger "console;verbosity=detailed" 2>&1 | grep -E "borders exported|Failed") || true
  caime_kit 'C:\Program Files (x86)\Steam\steamapps\common\Total War THREE KINGDOMS\assembly_kit_190E'
  echo "  fresh: $(find "$WC" -type f -newer /tmp/t512_0 | sed "s#$WC/##" | tr '\n' ' ')"
  for f in map_data.esf pathfinding.ppd; do [ "$WC/$f" -nt /tmp/t512_0 ] || { echo "  NOT REGENERATED: $f - abort"; exit 1; }; done
fi

if has native; then
  echo "=== Atlas3K build-campaign $(date +%T)"
  mkdir -p "$WT/global_map"; cp "$K/working_data/terrain/campaigns/3k_dlc07_main_map/global_map/texture_arrays.xml" "$WT/global_map/"   # global_map step input
  "$CLI" build-campaign --ak "$AK" --map $MAP --out "$KW" ${NATIVE_STEPS:+--steps $NATIVE_STEPS} > out/native_build.log 2>&1 || { grep -v "^\[" out/native_build.log | tail -40; exit 1; }
  grep -v "^\[" out/native_build.log | tail -30
  if [ -n "$REGION_BITS" ]; then   # hlp keys are area indices: rebuild hlp/spd with the map's region bits
    "$CLI" --ak "$AK" --map $MAP hlp-spd --in "$(cygpath -w "$WC")" --out "$(cygpath -w "$WC")" --region-bits $REGION_BITS | tail -2
  fi
fi

if has pack; then
  echo "=== pack $(date +%T)"; bash pack.sh
fi

if has startpos; then
  echo "=== startpos $(date +%T)"; bash startpos.sh
fi
echo "=== done $(date +%T)"
