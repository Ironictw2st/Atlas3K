#!/usr/bin/env python3
"""Pack DB / loc for the standalone test pack -> out/pack/ (db/..., text/db/...).

Game DB (additive files named test512): regions, provinces, region_to_province_junctions, campaign_map_regions,
campaign_map_settlements, settlement layouts / rotations, campaign_map_playable_areas (kit index, MAP, campaign
3k_main_campaign_map). Loc: region / province / settlement names.

Startpos (what RPFM's builder reads; every start_pos table the main190 pack ships for 3k_main_campaign_map is
overridden as data_3k_main_campaign_map so no vanilla grand-campaign row survives):
  campaigns              3k_main_campaign_map -> map MAP
  calendars              vanilla's (190, wu xing)
  factions               Cao Cao only (playable)
  regions/settlements/slot templates/religions/population   every land region; Cao Cao owns province 0
  characters             Cao Cao, on the map next to his capital; technologies: his
  world power tokens     emperor, no holder (as the user's dlc08 new-campaign pack)
  everything else        empty (TSV header only, or a zero-row binary for the tables without an RPFM schema)
Templates: tmpl/ (TSVs) and tmpl_bin/ (binaries) extracted from !!190_expanded_region_test_main190_native.pack.
"""
import json, random, shutil, struct, sys
from pathlib import Path
HERE = Path(__file__).parent
sys.path[:0] = [str(HERE)]
from config import *

T, TB, P = HERE / "tmpl" / "db", HERE / "tmpl_bin" / "db", OUT / "pack"
SP = "data_3k_main_campaign_map"


def read(table, name):
    lines = (T / f"{table}_tables" / f"{name}.tsv").read_text(encoding="utf-8").split("\n")
    cols = lines[0].split("\t")
    return cols, lines[1].split("\t")[0].split(";")[1], [dict(zip(cols, l.split("\t"))) for l in lines[2:] if l.strip()]


def write(table, name, rows, src=SP):
    cols, ver, _ = read(table, src)
    d = P / "db" / f"{table}_tables"; d.mkdir(parents=True, exist_ok=True)
    meta = [f"#{table}_tables;{ver};db/{table}_tables/{name}"] + [""] * (len(cols) - 1)
    (d / f"{name}.tsv").write_text("\n".join(["\t".join(cols), "\t".join(meta)] + ["\t".join(str(r.get(c, "")) for c in cols) for r in rows]) + "\n",
                                   encoding="utf-8", newline="")
    return len(rows)


def write_loc(name, rows):
    d = P / "text" / "db"; d.mkdir(parents=True, exist_ok=True)
    body = ["key\ttext\ttooltip", f"#Loc;1;text/db/{name}.loc\t\t"] + [f"{k}\t{v}\tfalse" for k, v in rows]
    (d / f"{name}.loc.tsv").write_text("\n".join(body) + "\n", encoding="utf-8", newline="")
    return len(rows)


def empty_binary(src, dst):
    """Same header (GUID / version markers), zero rows."""
    b = src.read_bytes(); p = 0
    if b[p:p + 4] == b"\xfd\xfe\xfc\xff": p += 6 + 2 * struct.unpack_from("<H", b, p + 4)[0]
    if b[p:p + 4] == b"\xfc\xfd\xfe\xff": p += 8
    p += 1
    dst.parent.mkdir(parents=True, exist_ok=True); dst.write_bytes(b[:p] + struct.pack("<I", 0))


def main():
    L = json.load(open(OUT / "layout.json")); regions = L["regions"]; landr = [r for r in regions if not r["sea"]]
    kit = json.load(open(OUT / "kit.json"))
    if P.exists(): shutil.rmtree(P)
    rng = random.Random(PREFIX + "pack"); used = set()
    def new_id():
        while True:
            v = rng.randrange(10**9, 2**31 - 1)
            if v not in used: used.add(v); return v
    name = lambda r: ("Sea " if r["sea"] else "Land ") + r["key"].rsplit("_", 1)[1]
    provinces = list(dict.fromkeys(r["province"] for r in landr))
    n = {}

    # ---- game DB ----
    n["regions"] = write("regions", PREFIX, [{"key": r["key"], "unnamed colour group_1": r["colour"]} for r in regions], "ironic_added_regions")
    n["provinces"] = write("provinces", PREFIX, [{"key": p} for p in provinces], "ironic_added_regions")
    n["junctions"] = write("region_to_province_junctions", PREFIX,
                           [{"province": r["province"], "region": r["key"], "is_capital": "true" if r["capital"] else "false"} for r in landr], "data__")
    n["campaign_map_regions"] = write("campaign_map_regions", PREFIX, [{"campaign_map": MAP, "region": r["key"]} for r in regions], "ironic_added_regions")
    n["settlements"] = write("campaign_map_settlements", PREFIX, [{"settlement_id": f"settlement:{r['key']}", "climate_type": "temperate",
                                                                   "citybar_height_offset": 0} for r in landr], "ironic_added_regions")
    n["layouts"] = write("campaign_settlement_display_settlement_layouts", PREFIX,
                         [{"settlement": f"settlement:{r['key']}", "layout": "settlement_land_layout_a"} for r in landr if r["capital"]], "ironic_added_regions")
    n["rotations"] = write("campaign_settlement_display_settlement_rotations", PREFIX,
                           [{"settlement": f"settlement:{r['key']}", "rotation": "0.0000"} for r in landr], "ironic_added_regions")
    _, _, pa = read("campaign_map_playable_areas", "data__")
    row = dict(next(r for r in pa if r["campaign_key"] == CAMPAIGN), index=kit["playable_index"], mapname=MAP, maxx="595.1000",
               campaign_key=CAMPAIGN)
    n["playable_areas"] = write("campaign_map_playable_areas", PREFIX, [row], "data__")

    # ---- startpos ----
    _, _, camps = read("campaigns", SP)
    n["campaigns"] = write("campaigns", SP, [dict(r, map_name=MAP, display_location=MAP) for r in camps if r["campaign_name"] == CAMPAIGN])
    n["calendars"] = write("start_pos_calendars", SP, read("start_pos_calendars", SP)[2])
    _, _, fac = read("start_pos_factions", SP)
    cao = dict(next(r for r in fac if r["faction"] == "3k_main_faction_cao_cao"), starting_order="1")
    fid = cao["ID"]
    # AI factions (the turn needs them): province -> faction; province 2 borders Cao Cao's area for contact / capture tests
    ai = {province_key(p): f"3k_main_faction_{k}" for p, k in AI_FACTIONS.items()}
    ai_rows = [dict(next(r for r in fac if r["faction"] == f), playable="false", starting_order=str(i + 2)) for i, f in enumerate(ai.values())]
    n["factions"] = write("start_pos_factions", SP, [cao] + ai_rows)
    owner_of = {province_key(0): fid} | {p: next(r["ID"] for r in ai_rows if r["faction"] == f) for p, f in ai.items()}

    owned = {r["key"]: owner_of[r["province"]] for r in landr if r["province"] in owner_of}
    spr, sps, slt, pool, rel, sloc, rloc = [], [], [], [], [], [], []
    for r in landr:
        rid, sid = new_id(), new_id(); r["sp_id"] = rid
        own = r["key"] in owned
        spr.append(dict(region=r["key"], campaign=CAMPAIGN, id=rid, owning_faction=owned.get(r["key"], ""),
                        faction_capital="true" if own and r["capital"] else "false", base_population=100000, base_max_population=500000,
                        population=100000, base_gdp=0, town_wealth=0, rebel_faction="3k_main_faction_yellow_turban_anding",
                        cultural_originator="3k_main_chinese", settler_rebellions_enabled="false", capture_prestige=0,
                        alternative_rebel_faction="3k_main_faction_rebels", development_points=5, base_fertility=0,
                        slot_cap=9 if r["capital"] else 2, initial_faction_support_value=100))
        sps.append({"settlement_id": f"settlement:{r['key']}", "region": rid, "wealth": 3, "id": sid,
                    "primary_building": ("3k_city_3" if own else "3k_city_0"), "startpos_slave_points": 0, "razed": "false"})
        slt += [dict(campaign=CAMPAIGN, id=new_id(), region=r["key"], slot_template="3k_city", slot_type="primary"),
                dict(campaign=CAMPAIGN, id=new_id(), region=r["key"], slot_template="3k_districts", slot_type="secondary")]
        pool.append({"pooled_resource": "3k_main_pooled_resource_population", "region": rid, "amount": 15 if r["capital"] else 12})
        rel.append({"region": rid, "religion": "3k_main_taoist", "percentage": "100.0000"})
        sloc.append((f"start_pos_settlements_onscreen_name_settlement:{r['key']}{rid}", name(r)))
        rloc.append((f"start_pos_regions_long_description_{r['key']}{CAMPAIGN}", "PLACEHOLDER"))
    n["sp regions"] = write("start_pos_regions", SP, spr); n["sp settlements"] = write("start_pos_settlements", SP, sps)
    n["slot templates"] = write("start_pos_region_slot_templates", SP, slt)
    n["pooled"] = write("start_pos_region_pooled_resources", SP, pool); n["religions"] = write("start_pos_region_religions", SP, rel)

    _, _, chars = read("start_pos_characters", SP)
    leaders = []
    for prov, f_id in owner_of.items():                       # each faction leader 5 hexes south of his capital, own region
        ld = dict(next(r for r in chars if r["faction"] == f_id and r["ministerial_position"] == "faction_leader"))
        cap = next(r for r in landr if r["province"] == prov and r["capital"])
        ld.update(startx="%.4f" % cap["town"][0], starty="%.4f" % (cap["town"][1] - 5), start_on_map="true")
        leaders.append(ld)
    cc = leaders[0]
    n["characters"] = write("start_pos_characters", SP, leaders)
    ids = set(owner_of.values())
    n["technologies"] = write("start_pos_technologies", SP, [r for r in read("start_pos_technologies", SP)[2] if r["faction"] in ids])
    n["tokens"] = write("start_pos_world_power_tokens", SP, [{"id": new_id(), "start_pos_faction": "", "world_power_token": "emperor", "campaign": CAMPAIGN}])
    done = {"campaigns", "start_pos_calendars", "start_pos_factions", "start_pos_regions", "start_pos_settlements",
            "start_pos_region_slot_templates", "start_pos_region_pooled_resources", "start_pos_region_religions",
            "start_pos_characters", "start_pos_technologies", "start_pos_world_power_tokens"}
    empty = 0
    for d in sorted(T.glob(f"start_pos_*_tables")):
        t = d.name[:-len("_tables")]
        if t not in done and (d / f"{SP}.tsv").exists(): write(t, SP, []); empty += 1
    for f in sorted(TB.glob(f"start_pos_*_tables/{SP}")):
        empty_binary(f, P / "db" / f.parent.name / SP); empty += 1
    n["empty start_pos tables"] = empty
    # the startpos builder requires it; generic (no faction / region keys): the user's dlc08 pack copy, as Guandu
    shutil.copy2(HERE.parent / "guandu" / "example_newcampaign" / "db" / "victory_objectives.txt", P / "db" / "victory_objectives.txt")

    # ---- loc ----
    n["regions.loc"] = write_loc(f"{PREFIX}_regions", [x for r in regions for x in (
        (f"regions_onscreen_{r['key']}", name(r)), (f"regions_battle_name_{r['key']}", name(r)),
        (f"regions_name_with_icon_path_{r['key']}", "/ui/skins/default/placeholder.png"))])
    n["provinces.loc"] = write_loc(f"{PREFIX}_provinces", [(f"provinces_onscreen_{p}", "Province " + p.rsplit("_", 1)[1]) for p in provinces])
    n["start_pos_settlements.loc"] = write_loc(f"{PREFIX}_start_pos_settlements", sloc)
    n["start_pos_regions.loc"] = write_loc(f"{PREFIX}_start_pos_regions", rloc)
    for k, v in n.items(): print(f"  {k:28s} {v}")
    print(f"Cao Cao at hex {cc['startx']},{cc['starty']}; {len(owner_of)} factions own {len(owned)} regions: " +
          ", ".join(f"{p.rsplit('_', 1)[1]}={f}" for p, f in [(province_key(0), 'cao_cao')] + [(p, f.removeprefix('3k_main_faction_')) for p, f in ai.items()]))


if __name__ == "__main__":
    main()
