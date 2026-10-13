"""Compile one campaign Terry tile project with BOB's TerryTile processor (headless, nothing else selected).

usage: bob_tile_build.py <set>/<tile> [--ak <kit root>]   (default: the Steam assembly_kit, as the bob MCP)

The project must be at <kit>/raw_data/terrain/tiles/campaign/<set>/<tile>/<tile>.terry with its tile database entry in
<kit>/working_data/terrain/tiles/campaign/_tile_database/tiles/ (and _settings.bin next to tiles/), as
`Atlas3K.Cli tile-decompile` writes them. Outputs go to <kit>/working_data/terrain/tiles/campaign/<set>/<tile>/.
Prints bob.log (and bob_error.log when it has new lines).
"""
import argparse, os, sys, time

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "..", "tools", "bob_mcp"))
ap = argparse.ArgumentParser()
ap.add_argument("tile")
ap.add_argument("--ak")
a = ap.parse_args()
if a.ak:
    os.environ["BOB_AK"] = a.ak
import bobgui as g  # noqa: E402  (reads BOB_AK)

set_, name = a.tile.strip("/").split("/")
T = f"terrain/tiles/campaign/{set_}/{name}"
# BOB hangs at start-up (no log, no window) when a configured directory does not exist.
os.makedirs(os.path.join(g.AK, "working_data", *T.split("/")), exist_ok=True)
g.write_config("a3k_tile_build", directories=[f"<raw>/{T}", f"<working>/{T}", "<raw>/art/prefabs/campaign/", "<working>/"],
               processors=["TerryTile"], consumers=[f"<raw>/{T}/{name}.terry"], silent=True)
log = os.path.join(g.BIN, "bob.log")
before = os.path.getmtime(log) if os.path.exists(log) else 0
proc = g.launch("a3k_tile_build")
t0 = time.time()
while proc.poll() is None and time.time() - t0 < 900:
    time.sleep(0.5)
print("exit", proc.poll(), "after", round(time.time() - t0, 1), "s")
if os.path.exists(log) and os.path.getmtime(log) > before:
    print(open(log, encoding="utf-8", errors="replace").read()[-6000:])
    err = os.path.join(g.BIN, "bob_error.log")
    if os.path.exists(err) and os.path.getmtime(err) > before and os.path.getsize(err) > 0:
        print("bob_error.log:", open(err, encoding="utf-8", errors="replace").read()[-3000:])
else:
    print("bob.log not rewritten: no action matched")
