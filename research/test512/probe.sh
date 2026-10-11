#!/bin/bash
# probe.sh <land> <sea>: regenerate the test map with that many regions and run ONLY CAIME --map-data (CA's builder).
# Reports OK (map_data.esf written, region slot count) or OOM (builder passed 3 GB and was killed).
set -e
export PYTHONIOENCODING=utf-8 PATH="$PATH:/c/Windows/System32:/c/Windows/System32/WindowsPowerShell/v1.0"
cd /z/Claude/TerryClone/research/test512
MAP=3k_test512_map; G="/c/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS"; K="$G/assembly_kit"
MAPF="$K/raw_data/EmpireDesignData/campaign_maps/$MAP/map.hex"; MAPW="$(cygpath -w "$MAPF")"; WC="$K/working_data/campaign_maps/$MAP"
EXE='Z:\Claude\TerryClone\output\caime_upscaler\CAIME\bin\CAIME.exe'; CDIR='Z:\Claude\TerryClone\output\caime_upscaler\CAIME\bin'
TEST512_LAND=$1 TEST512_SEA=$2 python gen_hex.py >/dev/null
python kit_db.py >/dev/null
cp out/map.hex "$MAPF"; mkdir -p "$WC"; rm -f "$WC/map_data.esf"
python - "$(cygpath -w "$K")" <<'PY'
import json, os, sys
P = os.path.join(os.environ["APPDATA"], "CampaignMapToolkit", "Caime", "preferences.json")
d = json.load(open(P, encoding="utf-8-sig")); d["AssemblyKitPaths"]["Three_Kingdoms_AssKitPath"] = sys.argv[1]
json.dump(d, open(P, "w", encoding="utf-8"), indent=2)
PY
R=$(powershell.exe -NoProfile -Command "\$p = Start-Process -FilePath '$EXE' -ArgumentList @('process','--map','\"$MAPW\"','--map-data') -WorkingDirectory '$CDIR' -PassThru; \$peak=0; \$oom=0; while (-not \$p.HasExited) { Start-Sleep 1; \$b = Get-Process MapDataBuilder.x64 -ErrorAction SilentlyContinue; if (\$b) { \$m=[int](\$b.WorkingSet64/1MB); if (\$m -gt \$peak) { \$peak=\$m }; if (\$m -gt 3000) { \$oom=1; Stop-Process -Name MapDataBuilder.x64,CAIME -Force -ErrorAction SilentlyContinue } } }; Get-Process MapDataBuilder.x64,CAIME -ErrorAction SilentlyContinue | Stop-Process -Force; 'peak ' + \$peak + ' MB oom ' + \$oom")
if [ -f "$WC/map_data.esf" ]; then
  n=$(python -c "
import sys; sys.path.insert(0,'/z/Claude/TerryClone/research/test512')
import re; d=open(r'$(cygpath -w "$WC/map_data.esf")','rb').read(); print(len(d))")
  echo "land=$1 sea=$2 total=$(($1+$2)): OK map_data.esf $n bytes; $R"
else
  echo "land=$1 sea=$2 total=$(($1+$2)): NO map_data.esf; $R"
fi
