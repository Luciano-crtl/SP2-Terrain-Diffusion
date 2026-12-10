"""Measures the relief TerrainSR prints into every 30 m cell and writes sp2td/terrainsr_grid.json (see terrainsr.without_grid).

    .venv\\Scripts\\python.exe -I tools\\terrainsr_grid.py WORLD_FOLDER [--units 20] [--provider cpu] [--seed 1]

WORLD_FOLDER: a world with generated blocks. The table is the least-squares fit of the network's relief (3 m samples, 10 x 10 in a
cell, without the cell's mean) on the ground's difference per cell southwards and eastwards: m per m.
"""
import argparse
import json
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from sp2td import blocks, terrainsr as T, valleys  # noqa: E402


def main():
    p = argparse.ArgumentParser()
    p.add_argument("world")
    p.add_argument("--units", type=int, default=20)
    p.add_argument("--provider", default="cpu")
    p.add_argument("--seed", type=int, default=1)
    a = p.parse_args()
    store = blocks.BlockStore(a.world, {})
    have = [tuple(map(int, f.stem.split("_")[1:])) for f in store.folder.glob("b_*.f32")]
    units = [(4 * i + x, 4 * j + y) for i, j in have for x in range(4) for y in range(4)]
    units = [k for k in sorted(units) if all(store.has(*b) for b in T.blocks_needed(*k))]
    rng = np.random.default_rng(a.seed)
    units = [units[k] for k in rng.permutation(len(units))[:a.units]]
    net = T.Net(a.provider)
    sea = np.zeros((blocks.SAMPLES, blocks.SAMPLES), np.float32)
    xx, xy = np.zeros((2, 2)), np.zeros((2, 100))
    cells = 0
    for u, v in units:
        rivers = {b: (valleys.unpack_lines(d), store.read(*b)) for b in T.blocks_needed(u, v) if (d := store.read_rivers_bytes(*b))}
        levels = T.window(lambda i, j: store.read_levels(i, j) if store.read_levels(i, j) is not None else sea, u, v)
        unit = T.Unit(T.window(store.read, u, v), levels, rivers, u, v, 30.0)
        g = np.gradient(unit.ground)
        e = slice(T.EDGE - T.HALO, T.EDGE - T.HALO + T.DECODE)
        ok = (np.hypot(*g)[e, e] < T.GRID_SLOPE * 30.0) & ~unit.lake[e, e]
        r = T.relief(unit.ground, net(unit.ground, u, v, int(rng.integers(1 << 30)), 30.0))[1]
        y = r.reshape(T.DECODE, T.FACTOR, T.DECODE, T.FACTOR).transpose(1, 3, 0, 2).reshape(100, -1)[:, ok.ravel()]
        x = np.stack([d[e, e][ok] for d in g])
        xx += x @ x.T
        xy += x @ y.T
        cells += x.shape[1]
        print((u, v), "cells", cells, flush=True)
    t = np.linalg.solve(xx, xy).reshape(2, 10, 10)
    t -= t.mean((1, 2), keepdims=True)
    out = Path(T.__file__).parent / "terrainsr_grid.json"
    out.write_text(json.dumps({"cells": cells, "rows": t[0].round(5).tolist(), "columns": t[1].round(5).tolist()}))
    print("wrote", out, "largest", np.abs(t).max((1, 2)).round(4))


if __name__ == "__main__":
    main()
