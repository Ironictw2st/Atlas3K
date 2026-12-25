#!/usr/bin/env python3
"""Test-map rows in the VANILLA assembly kit's raw_data/db XMLs (what CAIME and CA's map-data builder read).
Idempotent: every earlier test512 record is removed first; other bytes are kept. Backup per run under
output/backups/ak_db_before_test512_<ts>/.

  regions / campaign_map_regions        every region of out/layout.json (colour = the map.hex colour table)
  provinces / region_to_province_junctions / campaign_map_settlements   land regions (provinces of PROVINCE_SIZE)
  campaign_maps                         MAP, vanilla extents (596 x 542)
  campaign_map_playable_areas           clone of the 3k_main_campaign_map row: new index (out/kit.json), MAP
  campaigns                             KIT_CAMPAIGN on MAP (CAIME names the lookup <campaign>_lookup.bmp)
"""
import json, random, re, shutil, sys, time, uuid
from pathlib import Path
HERE = Path(__file__).parent
sys.path[:0] = [str(HERE)]
from config import *

DB = AK / "raw_data/db"
KIT_CAMPAIGN = f"3k_{PREFIX}_start_pos"
TABLES = ["regions", "provinces", "region_to_province_junctions", "campaign_map_regions", "campaign_map_settlements",
          "campaign_maps", "campaign_map_playable_areas", "campaigns"]
CR, LF = chr(13), chr(10)


def records(text, table):
    return list(re.finditer(rf'<{table} record_uuid="[^"]*"[^>]*>.*?</{table}>(?:{CR}?{LF})?', text, re.S))


def clone(rec, rkey, **tags):
    rec = re.sub(r'record_uuid="\{[^}]*\}"', f'record_uuid="{{{uuid.uuid4()}}}"', rec, count=1)
    rec = re.sub(r'record_key="[^"]*"', f'record_key="{rkey}"', rec, count=1)
    for k, v in tags.items():
        rec, n = re.subn(rf"(<{k}(?: [^>]*)?>)[^<]*(</{k}>)", lambda m: f"{m.group(1)}{v}{m.group(2)}", rec)
        assert n == 1, (rkey, k)
        rec = re.sub(rf'(<{k} [^>]*last_approved_text=")[^"]*"', lambda m: f'{m.group(1)}{v}"', rec)
    return rec


def ours(rec):
    return PREFIX in rec or MAP in rec or KIT_CAMPAIGN in rec


def main():
    L = json.load(open(OUT / "layout.json"))["regions"]
    landr = [r for r in L if not r["sea"]]
    provinces = list(dict.fromkeys(r["province"] for r in landr))
    idx = str(random.Random(MAP).randrange(10**9, 2**31))
    bk = Path(os.environ.get("TEST512_BACKUP_DIR", str(Path(__file__).parent / "backups"))) / ("ak_db_before_test512_" + time.strftime("%Y%m%d_%H%M%S"))
    bk.mkdir(parents=True)
    for t in TABLES: shutil.copy2(DB / f"{t}.xml", bk)
    print("backup:", bk)

    def rgb(r): c = r["colour"]; return dict(r=int(c[0:2], 16), g=int(c[2:4], 16), b=int(c[4:6], 16))
    def name(r): return ("Sea " if r["sea"] else "Land ") + r["key"].rsplit("_", 1)[1]
    build = {
        "regions": lambda t: [clone(t('record_key="3k_main_changan_capital"'), r["key"], key=r["key"], onscreen=name(r),
                                    battle_name=name(r), is_sea=int(r["sea"]), in_encyclopedia=0, **rgb(r)) for r in L],
        "provinces": lambda t: [clone(t('record_key="3k_main_province_changan"'), p, key=p, onscreen="Province " + p.rsplit("_", 1)[1])
                                for p in provinces],
        "region_to_province_junctions": lambda t: [clone(t('record_key="3k_main_changan_capital3k_main_province_changan"'), r["key"] + r["province"],
                                                         region=r["key"], province=r["province"], is_capital=int(r["capital"])) for r in landr],
        "campaign_map_regions": lambda t: [clone(t('record_key="3k_dlc07_main_map3k_main_changan_capital"'), MAP + r["key"],
                                                 campaign_map=MAP, region=r["key"]) for r in L],
        "campaign_map_settlements": lambda t: [clone(t('record_key="settlement:3k_main_changan_capital"'), f"settlement:{r['key']}",
                                                     settlement_id=f"settlement:{r['key']}", climate_type="temperate") for r in landr],
        "campaign_maps": lambda t: [clone(t('record_key="3k_dlc07_main_map"'), MAP, mapname=MAP, maxx=596, maxy=542)],
        "campaign_map_playable_areas": lambda t: [clone(t("<campaign_key>3k_main_campaign_map</campaign_key>"), idx, index=idx,
                                                        campaign_key=KIT_CAMPAIGN, mapname=MAP, maxx="595.1", maxy="541.786")],
        "campaigns": lambda t: [clone(t('record_key="3k_dlc07_start_pos"'), KIT_CAMPAIGN, campaign_name=KIT_CAMPAIGN, map_name=MAP,
                                      display_location=MAP)],
    }
    for table in TABLES:
        path = DB / f"{table}.xml"; text = path.read_text(encoding="utf-8")
        text = open(path, encoding="utf-8", newline="").read()
        eol = CR + LF if CR + LF in text else LF
        removed = 0
        for m in reversed(records(text, table)):
            if ours(m.group(0)): text = text[:m.start()] + text[m.end():]; removed += 1
        recs = [m.group(0) for m in records(text, table)]
        tmpl = lambda needle: next(r for r in recs if needle in r)
        new = build[table](tmpl)
        end = text.rindex("</dataroot>")
        text = text[:end] + "".join(r.rstrip(CR + LF) + eol for r in new) + text[end:]
        open(path, "w", encoding="utf-8", newline="").write(text)
        print(f"{table:32s} -{removed:4d} +{len(new)}")
    json.dump(dict(playable_index=idx, kit_campaign=KIT_CAMPAIGN), open(OUT / "kit.json", "w"))
    mirror(bk)


def mirror(bk):
    """BOB / Atlas3K read these from raw_data/EmpireDesignData, not raw_data/db (Guandu's mirror_empiredesign.py)."""
    edd = AK / "raw_data/EmpireDesignData"
    for table in ("campaign_maps", "campaign_map_playable_areas", "campaign_map_regions", "campaigns"):
        src = open(DB / f"{table}.xml", encoding="utf-8", newline="").read()
        new = [m.group(0) for m in records(src, table) if ours(m.group(0))]
        path = edd / f"{table}.xml"; (bk / "EmpireDesignData").mkdir(exist_ok=True); shutil.copy2(path, bk / "EmpireDesignData")
        text = open(path, encoding="utf-8", newline="").read(); eol = CR + LF if CR + LF in text else LF
        removed = 0
        for m in reversed(records(text, table)):
            if ours(m.group(0)): text = text[:m.start()] + text[m.end():]; removed += 1
        end = text.rindex("</dataroot>")
        open(path, "w", encoding="utf-8", newline="").write(text[:end] + "".join(r.rstrip(CR + LF) + eol for r in new) + text[end:])
        print(f"EmpireDesignData/{table:24s} -{removed:4d} +{len(new)}")


if __name__ == "__main__":
    main()
