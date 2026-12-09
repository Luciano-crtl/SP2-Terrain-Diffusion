"""Hydrology checks that need no model (stdlib unittest, run from server/):

    .venv\\Scripts\\python.exe -m unittest tests.test_hydrology -v

A synthetic world: a smooth land sloping down to the east (its coarse cells are the same function at the cell centres)
with fine noise on top for the blocks, rain from noise. Coarse tiles, blocks and seams go through the real code.
"""
from __future__ import annotations

import shutil
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import blocks, hydrology as H, rivers as R  # noqa: E402
from sp2td.noise import fbm  # noqa: E402
from sp2td.pipeline import Layout  # noqa: E402
from sp2td.settings import WorldSettings  # noqa: E402

SEED = 1234


def smooth(i, j):
    """The coarse-scale land (m) at native px."""
    i = np.asarray(i, dtype=np.float64)
    j = np.asarray(j, dtype=np.float64)
    return 650.0 - 0.012 * j + 280.0 * fbm(j / 6000.0, i / 6000.0, SEED, 1, octaves=4)


def terrain(i, j):
    """The fine land (m) at native px: the smooth land plus valleys and noise."""
    return smooth(i, j) + 30.0 * fbm(np.asarray(j) / 250.0, np.asarray(i) / 250.0, SEED, 2, octaves=3)


def window(u, v, rain_mm=900.0, temp_c=14.0):
    a0, a1, b0, b1 = H.window_of(u, v)
    ci = np.arange(a0, a1, dtype=np.float64)
    cj = np.arange(b0, b1, dtype=np.float64)
    I = (ci[:, None] + 0.5) * H.CELL_PX
    J = (cj[None, :] + 0.5) * H.CELL_PX
    mean = smooth(I, J)
    p5 = mean - 25.0 - 20.0 * np.abs(fbm(J / 3000.0, I / 3000.0, SEED, 3))
    temp = temp_c - 0.0065 * np.maximum(mean, 0.0)
    tstd = np.full_like(mean, 700.0)
    rain = rain_mm * (1.0 + 0.3 * fbm(J / 8000.0, I / 8000.0, SEED, 5))
    cv = np.full_like(mean, 40.0)
    return np.stack([mean, p5, temp, tstd, rain, cv])


class World:
    """A layout, a hydrology store with tile (0, 0) and the fine land."""

    def __init__(self, **kw):
        self.layout = Layout(SEED, WorldSettings(mode="ProceduralOnly", **kw))
        self.folder = Path(tempfile.mkdtemp(prefix="sp2td_hydro_"))
        self.store = H.HydroStore(self.folder, "test")
        self.tile = H.compute_tile(self.layout, 0, 0, window(0, 0))
        self.store.put(0, 0, self.tile)

    def block(self, bi, bj, gates):
        pad = self.layout.block_pad
        i0, j0 = blocks.origin(bi, bj)
        n = blocks.SAMPLES
        ii = np.arange(i0 - pad, i0 + n + pad)
        jj = np.arange(j0 - pad, j0 + n + pad)
        elev = terrain(ii[:, None], jj[None, :]).astype(np.float32)
        cells = self.store.cells(2 * bi - 4, 2 * bi + 4, 2 * bj - 4, 2 * bj + 4)
        return self.layout.finish_block_water(elev, i0, j0, pad, cells, gates, bi, bj)

    def close(self):
        shutil.rmtree(self.folder, ignore_errors=True)


class Climate(unittest.TestCase):
    def test_pet_and_runoff(self):
        pet = H.pet_thornthwaite(np.array([27.0, 10.0, -5.0]), np.array([0.5, 7.0, 10.0]))
        self.assertTrue(1400 < pet[0] < 2000, pet)  # humid tropics
        self.assertTrue(500 < pet[1] < 800, pet)  # temperate
        self.assertTrue(pet[2] < 400, pet)  # cold
        wet = H.budyko_runoff(np.array([2000.0]), np.array([800.0]), np.array([2.6]))[0]
        dry = H.budyko_runoff(np.array([200.0]), np.array([1600.0]), np.array([2.6]))[0]
        self.assertTrue(1000 < wet < 1500, wet)
        self.assertTrue(0 <= dry < 20, dry)
        # permeable rock keeps more water for the plants (higher w, less runoff)
        a = H.budyko_runoff(np.array([800.0]), np.array([800.0]), np.array([2.2]))[0]
        b = H.budyko_runoff(np.array([800.0]), np.array([800.0]), np.array([3.0]))[0]
        self.assertGreater(a, b)


class CoarseDrainage(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.w = World()

    @classmethod
    def tearDownClass(cls):
        cls.w.close()

    def test_deterministic(self):
        again = H.compute_tile(self.w.layout, 0, 0, window(0, 0))
        for k, v in self.w.tile.items():
            if isinstance(v, np.ndarray):
                np.testing.assert_array_equal(v, again[k], err_msg=k)
        self.assertEqual(self.w.tile["lakes"], again["lakes"])

    def test_downstream(self):
        """Water levels G never rise and discharge never falls downstream (outside lakes)."""
        t = self.w.tile
        G, rcv, q, lk = t["G"], t["rcv"], t["q"], t["lkind"]
        n = H.UNIT
        links = 0
        for i in range(n):
            for j in range(n):
                if rcv[i, j] < 0 or (t["kind"][i, j] & H.SEA):
                    continue
                di, dj = H.D8[rcv[i, j]]
                a, b = i + di, j + dj
                if not (0 <= a < n and 0 <= b < n):
                    continue
                links += 1
                if lk[i, j] in (H.CLOSED, H.DRY):
                    continue
                self.assertLessEqual(G[a, b], G[i, j] + 1e-4, (i, j))
                if lk[i, j] == H.NO_LAKE and lk[a, b] == H.NO_LAKE:
                    self.assertGreaterEqual(q[a, b] + 1e-6, q[i, j], (i, j))
        self.assertGreater(links, 1000)
        self.assertGreater(int(((t["kind"] & H.RIVER) > 0).sum()), 50)

    def test_lake_balance(self):
        """The same land in a desert: depressions hold closed (salty) lakes or salt flats below their spill height."""
        lay = self.w.layout
        dry = H.compute_tile(lay, 0, 0, window(0, 0, rain_mm=120.0, temp_c=24.0))
        kinds = [lk["kind"] for lk in dry["lakes"]]
        self.assertTrue(any(k in ("closed", "playa") for k in kinds), kinds)
        for lk in dry["lakes"]:
            if lk["kind"] != "open":
                self.assertLess(lk["level"], lk["spill"])
                self.assertEqual(lk["outflow"], 0.0)
        wet = self.w.tile["lakes"]
        self.assertTrue(any(lk["kind"] == "open" for lk in wet))

    def test_neighbour_tiles_agree(self):
        """Tiles (0, 0) and (0, 1) computed on their own windows: across their seam the network rarely disagrees."""
        right = H.compute_tile(self.w.layout, 0, 1, window(0, 1))
        a, b = self.w.tile, right
        n = H.UNIT
        cross = bad = 0
        for i in range(1, n - 1):
            for side, (t, j, other) in enumerate(((a, n - 1, b), (b, 0, a))):
                if t["rcv"][i, j] < 0 or not (t["kind"][i, j] & H.RIVER):
                    continue
                di, dj = H.D8[t["rcv"][i, j]]
                jj = j + dj
                if 0 <= jj < n:
                    continue  # stays in its tile
                cross += 1
                oj = 0 if side == 0 else n - 1
                if other["G"][i + di, oj] > t["G"][i, j] + 1e-4:
                    bad += 1
        self.assertGreater(cross, 0)
        self.assertLessEqual(bad, max(1, cross // 10), (bad, cross))


class Blocks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.w = World()

    @classmethod
    def tearDownClass(cls):
        cls.w.close()

    def carve(self, order):
        gates = H.GateStore(Path(tempfile.mkdtemp(prefix="sp2td_gates_")))
        out = {}
        for k in order:
            out[k] = self.w.block(*k, gates)
        shutil.rmtree(gates.path.parent, ignore_errors=True)
        return out

    def test_seams_and_order(self):
        """Neighbouring blocks match exactly on their shared edges, whichever is made first, and give the same land."""
        keys = [(0, 0), (0, 1), (1, 0), (1, 1)]
        a = self.carve(keys)
        b = self.carve(keys[::-1])
        for k in keys:
            np.testing.assert_array_equal(a[k][0], b[k][0], err_msg=str(k))
        for x in (a, b):
            np.testing.assert_array_equal(x[(0, 0)][0][:, -1], x[(0, 1)][0][:, 0])
            np.testing.assert_array_equal(x[(1, 0)][0][:, -1], x[(1, 1)][0][:, 0])
            np.testing.assert_array_equal(x[(0, 0)][0][-1, :], x[(1, 0)][0][0, :])
            np.testing.assert_array_equal(x[(0, 1)][0][-1, :], x[(1, 1)][0][0, :])
        carved = sum(x[2].get("riverPx", 0) for x in a.values())
        self.assertGreater(carved, 100)

    def test_rivers_flow_down(self):
        """Along every river tree in a block the water level never rises downstream."""
        old = R.BlockRivers.apply
        trees = []

        def spy(self_, h):
            self_.debug = trees
            return old(self_, h)

        R.BlockRivers.apply = spy
        try:
            self.carve([(0, 0), (0, 1)])
        finally:
            R.BlockRivers.apply = old
        self.assertTrue(trees)
        for order, par, L, river in trees:
            p = order[river[order]]
            r = par[p]
            ok = r >= 0
            self.assertTrue(np.all(L[p[ok]] >= L[r[ok]] - 1e-6))

    def test_half_level(self):
        """Lake levels are rounded so Crest's half-float water level holds the exaggerated level exactly."""
        for v in (1.0, 1.37, 2.5):
            for L in (12.3, 611.7, 1500.2, 3333.3):
                q = R.half_level(L, v)
                self.assertEqual(np.float32(q * v), np.float32(np.float16(q * v)))
                self.assertLessEqual(abs(q - L) * v, 4.0)

    def test_level_map(self):
        h = np.array([[50.0, -20.0, -30.0], [10.0, 5.0, -5.0], [200.0, 300.0, 400.0]])
        water = np.full(h.shape, np.nan)
        water[1, 2] = 2.0  # a pond at +2 m where the ground is -5 m (inland)
        inland = np.zeros(h.shape, dtype=bool)
        inland[0, 2] = inland[1, 2] = True
        lv = R.level_map(h, water, inland, 1.0)
        self.assertEqual(lv[0, 1], 0.0)  # sea
        self.assertLess(lv[0, 2], h[0, 2])  # dry inland basin stays dry
        self.assertEqual(lv[1, 2], 2.0)
        dry = np.isnan(water) & ~((h < 0) & ~inland)
        self.assertTrue(np.all(lv[dry] <= h[dry] - R.LAND_MARGIN + 1e-6))
        self.assertIsNone(R.level_map(h, np.full(h.shape, np.nan), np.zeros(h.shape, dtype=bool), 1.0))


class MapWater(unittest.TestCase):
    """The map's water: coarse rivers and lakes, the blocks' own water up close, the probe, jobs for missing tiles."""

    @classmethod
    def setUpClass(cls):
        import types
        from sp2td import maptiles as M
        cls.M = M
        cls.w0 = World()
        cls.folder = Path(tempfile.mkdtemp(prefix="sp2td_map_"))
        store = blocks.BlockStore(cls.folder, {"k": 1})
        store.open()
        gates = H.GateStore(cls.folder)
        for bi, bj in [(0, 0), (0, 1), (1, 0), (1, 1)]:
            h, lv, _ = cls.w0.block(bi, bj, gates)
            store.write_water(bi, bj, lv)
            store.write(bi, bj, h)
        state = M.MapState(cls.folder, "d")
        win = window(0, 0)
        a0, _, b0, _ = H.window_of(0, 0)
        for u in (-1, 0):
            for v in (-1, 0):
                r, c = u * 48 - a0, v * 48 - b0
                sub = win[:, r:r + 48, c:c + 48]
                state.put_unit(u, v, np.stack([sub[0], sub[2], sub[4], sub[1], sub[3], sub[5]]))
        cls.jobs = []
        cls.server = types.SimpleNamespace(map_job=lambda w, kind, u, v: cls.jobs.append((kind, u, v)) or 1)
        cls.w = types.SimpleNamespace(layout=cls.w0.layout, spacing=cls.w0.layout.spacing, map=state,
                                      hydro=cls.w0.store, store=store, settings=cls.w0.layout.s, id="t")

    @classmethod
    def tearDownClass(cls):
        cls.w0.close()
        shutil.rmtree(cls.folder, ignore_errors=True)

    def image(self, layer, level, tx, ty):
        t = self.M.render(self.server, self.w, layer, level, tx, ty)
        return np.frombuffer(t["rgb"], np.uint8).reshape(256, 256, 3)[::-1], t

    @staticmethod
    def count(img, rgb):
        return int(np.sum(np.all(img == np.array(rgb, dtype=np.uint8), axis=-1)))

    def test_layers(self):
        terrain, t = self.image("terrain", 5, -1, -1)
        self.assertGreater(self.count(terrain, self.M.RIVER_RGB), 50)
        water, _ = self.image("water", 5, -1, -1)
        self.assertGreater(self.count(water, self.M.RIVER_RGB), 50)
        self.assertFalse(np.array_equal(terrain, water))  # runoff colours the ground
        close, _ = self.image("terrain", 2, 0, 0)  # the blocks' own water
        self.assertGreater(self.count(close, self.M.LAKE_RGB[H.OPEN]), 0)
        self.assertEqual(self.count(close, self.M.RIVER_RGB), 0)

    def test_missing_tiles_queue_jobs(self):
        before = len(self.jobs)
        _, t = self.image("terrain", 5, 2, 2)  # far from tile (0, 0)
        self.assertGreater(len(self.jobs), before)
        self.assertTrue(any(k == "hydro" for k, _, _ in self.jobs[before:]))  # (and the coarse map's own units)
        self.assertFalse(t["final"])

    def test_probe(self):
        q = self.M.probe(self.w, 2000.0, -3000.0)
        self.assertIn("water", q)
        self.assertGreater(q["water"]["rainMm"], 0.0)
        self.assertGreaterEqual(q["water"]["runoffMm"], 0.0)


if __name__ == "__main__":
    unittest.main()
