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
from unittest import mock

import numpy as np
from scipy import ndimage

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import blocks, drainage as D, hydrology as H, valleys as V  # noqa: E402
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
    """A layout, a hydrology store with the tiles (0, 0) and (0, 1), and the fine land."""

    def __init__(self, tiles=((0, 0),), **kw):
        self.layout = Layout(SEED, WorldSettings(mode="ProceduralOnly", **kw))
        self.folder = Path(tempfile.mkdtemp(prefix="sp2td_hydro_"))
        self.store = H.HydroStore(self.folder, "test")
        self.every = {}
        for u, v in tiles:
            self.store.put(u, v, H.compute_tile(self.layout, u, v, window(u, v)))
        self.tile = self.store.tile(0, 0)

    def plans(self):
        """A fresh plan store with the 240 m ground of the regions (0, 0) and (0, 1) and around them."""
        plans = D.PlanStore(Path(tempfile.mkdtemp(prefix="sp2td_plans_")))
        n = np.arange(D.GROUND)
        for a in range(-1, 5):
            for b in range(-1, 9):
                i = (D.ground_start(a) + n) * D.CELL + 3.5
                j = (D.ground_start(b) + n) * D.CELL + 3.5
                plans.put_ground(a, b, terrain(i[:, None], j[None, :]))
        return plans

    def region(self, plans, u, v):
        return plans.region(u, v) if plans.has_region(u, v) else D.make_region(plans, self.store, self.layout, u, v)

    def block(self, bi, bj, plans, gates):
        u, v = D.region_of(bi), D.region_of(bj)
        self.region(plans, u, v)
        edges = {k: plans.edge(*e) for k, e in D.region_edges(u, v).items()}
        r, c = D.block_start(bi), D.block_start(bj)
        ground = plans.ground_window(r - V.M, r + D.SIDE + V.M, c - V.M, c + D.SIDE + V.M)
        bp = V.block_plan(plans.region(u, v), edges, ground, bi, bj, self.layout.s.river_size, self.layout.spacing)
        pad = self.layout.block_pad
        i0, j0 = blocks.origin(bi, bj)
        n = blocks.SAMPLES
        ii = np.arange(i0 - pad, i0 + n + pad)
        jj = np.arange(j0 - pad, j0 + n + pad)
        elev = terrain(ii[:, None], jj[None, :]).astype(np.float32)
        h, levels, every, lines, info = self.layout.finish_block_water(elev, i0, j0, pad, bp, gates)
        self.every[bi, bj] = every  # the levels with the narrow rivers
        return h, levels, lines, info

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


class Regions(unittest.TestCase):
    """The regions' plans (drainage.py) and the blocks carved from them (valleys.py)."""

    KEYS = [(0, 2), (0, 3), (0, 4), (1, 3), (1, 4)]  # the border between regions (0, 0) and (0, 1) runs between 3 and 4

    @classmethod
    def setUpClass(cls):
        cls.w = World(tiles=((0, 0), (0, 1)))
        cls.made = [cls.carve(cls.KEYS), cls.carve(cls.KEYS[::-1])]

    @classmethod
    def tearDownClass(cls):
        cls.w.close()
        for plans, gates, _ in cls.made:
            shutil.rmtree(plans.folder, ignore_errors=True)
            shutil.rmtree(gates.path.parent, ignore_errors=True)

    @classmethod
    def carve(cls, order):
        plans = cls.w.plans()
        gates = H.GateStore(Path(tempfile.mkdtemp(prefix="sp2td_gates_")))
        return plans, gates, {k: cls.w.block(*k, plans, gates) for k in order}

    def test_plans_do_not_depend_on_order(self):
        for uv in ((0, 0), (0, 1)):
            a, b = (m[0].region(*uv) for m in self.made)
            for k in a:
                np.testing.assert_array_equal(a[k], b[k], err_msg=f"{uv} {k}")

    def test_plan_flows_down(self):
        """The water follows the receivers down to an exit, a lake or the sea; the discharge is the sum of what comes in, but for
        the rivers whose exits were told another one."""
        p = self.made[0][0].region(0, 0)
        i, j = np.nonzero((p["rcv"] >= 0) & (p["q"] >= D.Q_MIN))
        d = np.array(H.D8)[p["rcv"][i, j]]
        a, b = i + d[:, 0], j + d[:, 1]
        river = (p["kind"][i, j] == 0) & (p["kind"][a, b] == 0)
        rise = p["level"][a, b] - p["level"][i, j]
        self.assertLessEqual(float(rise[river].max()), 0.01)
        self.assertLessEqual(float(rise.max()), 2.0)  # a lake's level is rounded for Crest (half_level)
        self.assertGreater(np.mean(p["q"][a, b][river] >= p["q"][i, j][river] * 0.999), 0.95)

    def test_borders_agree(self):
        """Both regions take the same crossings of their border, as the border's own plan has them."""
        plans = self.made[0][0]
        gates = plans.edge("v", 0, 1)["gates"]
        self.assertGreater(len(gates), 3)
        west, east = plans.region(0, 0), plans.region(0, 1)
        for a, b, d, q, lo, hi in gates[:, :6]:
            self.assertLessEqual(lo, hi)
            src, dst = ((west, D.N - 1, a), (east, 0, b)) if d > 0 else ((east, 0, a), (west, D.N - 1, b))
            self.assertGreaterEqual(dst[0]["q"][int(dst[2]), dst[1]], q * 0.999)  # the water comes in
            self.assertEqual(src[0]["rcv"][int(src[2]), src[1]], -1)  # and leaves the other region there
            self.assertLess(abs(src[0]["q"][int(src[2]), src[1]] / q - 1.0), 0.01)  # as much of it

    def test_seams_and_order(self):
        """Neighbouring blocks match exactly on their shared edges, also across regions, whichever is made first."""
        a, b = (m[2] for m in self.made)
        for k in self.KEYS:
            np.testing.assert_array_equal(a[k][0], b[k][0], err_msg=str(k))
        for x in (a, b):
            for p, q in (((0, 2), (0, 3)), ((0, 3), (0, 4)), ((1, 3), (1, 4))):
                np.testing.assert_array_equal(x[p][0][:, -1], x[q][0][:, 0], err_msg=f"{p} {q}")
            for p, q in (((0, 3), (1, 3)), ((0, 4), (1, 4))):
                np.testing.assert_array_equal(x[p][0][-1, :], x[q][0][0, :], err_msg=f"{p} {q}")
        self.assertGreater(sum(x[3].get("riverPx", 0) for x in a.values()), 500)

    def test_rivers_flow_down_and_are_seen(self):
        """A river's level never rises downstream. On the ground as the game draws it (each square folded from its south-west
        to its north-east corner) the levels with every river put its middle under water and its banks above it."""
        def ground(h, r, c):
            i, j = np.minimum(np.floor(r).astype(int), 511), np.minimum(np.floor(c).astype(int), 511)
            x, z = c - j, 1.0 - (r - i)
            nw, ne, sw, se = h[i, j], h[i, j + 1], h[i + 1, j], h[i + 1, j + 1]
            return np.where(x > z, sw + (se - sw) * x + (ne - se) * z, sw + (ne - nw) * x + (nw - sw) * z)

        def level(lv, r, c):
            return ndimage.map_coordinates(lv, [r, c], order=1, mode="nearest")

        for k, (h, _, data, _) in self.made[0][2].items():
            lines = V.unpack_lines(data)
            self.assertTrue(lines)
            lv = self.w.every[k]
            self.assertIsNotNone(lv, k)
            mid, side = [], []
            for a in lines:
                self.assertTrue(np.all(np.diff(a[:, 2]) <= 2e-3), k)
                a = a[a[:, 3] < 30.0]
                d = np.diff(a[:, :2], axis=0)
                m = (a[1:, :2] + a[:-1, :2]) / 2.0
                ok = (np.abs(d).max(axis=1) == 1) & np.all((m > 4) & (m < 508), axis=1)
                d, m = d[ok], m[ok]
                mid.append(level(lv, *m.T) - ground(h, *m.T))
                n = np.stack([d[:, 1], -d[:, 0]], 1) / np.linalg.norm(d, axis=1)[:, None]
                side += [level(lv, *q.T) - ground(h, *q.T) for q in (m + 1.2 * n, m - 1.2 * n)]
            mid, side = np.concatenate(mid), np.concatenate(side)
            self.assertGreater(len(mid), 50)
            self.assertLess(np.mean(mid <= 0.05), 0.03, k)
            self.assertLess(np.mean(side > 0.0), 0.25, k)  # bends, confluences and lakes are wider

    def test_no_river_left(self):
        """Springs but no river drawn from them (all dropped in a lake): the ground stays finite."""
        real, calls = V._courses, []

        def none(*a):
            river, q, lev, root = real(*a)
            calls.append(1)
            return np.zeros_like(river), np.zeros_like(q), np.full_like(lev, np.nan), np.full_like(root, -1)

        with mock.patch.object(V, "_courses", none), mock.patch.object(self.w, "every", {}):
            plans, gates, made = self.carve([(0, 3)])
        shutil.rmtree(plans.folder, ignore_errors=True)
        shutil.rmtree(gates.path.parent, ignore_errors=True)
        self.assertTrue(calls)
        self.assertTrue(np.isfinite(made[0, 3][0]).all())
        self.assertFalse(made[0, 3][2])

    def test_no_levees(self):
        """Rivers run in the ground, not on banks raised across it: hardly any of their length has both sides lower."""
        n = over = 0
        for k, (h, _, data, _) in self.made[0][2].items():
            for a in V.unpack_lines(data):
                if len(a) < 8:
                    continue
                i = np.arange(len(a))
                t = a[np.minimum(i + 3, len(a) - 1), :2] - a[np.maximum(i - 3, 0), :2]
                t = t / np.maximum(np.hypot(*t.T), 1e-6)[:, None]
                off = np.stack([-t[:, 1], t[:, 0]], 1) * (a[:, 3:] / 60.0 + 4.0)
                p, q = a[:, :2] + off, a[:, :2] - off
                ok = np.all((p > 0) & (p < 512) & (q > 0) & (q < 512), axis=1)
                side = [ndimage.map_coordinates(h, x[ok].T, order=1) - a[ok, 2] for x in (p, q)]
                n += int(ok.sum())
                over += int((np.maximum(*side) < -1.0).sum())
        self.assertGreater(n, 500)
        self.assertLess(over / n, 0.02)

    def test_cell_floor(self):
        """A cell lies at its valley's floor; a ridge between two valleys that touch the same cell is not a way through."""
        x = np.arange(64, dtype=np.float32)
        valley = np.broadcast_to(np.abs(x - 28.0)[None, :] * 10.0 + 100.0, (64, 64))
        z = D.cell_floor(valley)
        self.assertEqual(z.shape, (8, 8))
        self.assertLess(float(z[4, 3]), 110.0)  # its mean is 122
        ridge = np.full((24, 24), 100.0, np.float32)
        ridge[9:24] = 200.0  # the middle cell only touches low ground along its north side
        self.assertGreater(float(D.cell_floor(ridge)[1, 1]), 99.0)
        ridge[:] = 200.0
        ridge[:9, 12] = ridge[:9, 11] = ridge[:9, 13] = 100.0  # a valley ending in the middle cell
        self.assertGreater(float(D.cell_floor(ridge)[1, 1]), 190.0)

    def test_lines_meet_at_the_edges(self):
        """A river leaving a block by an edge enters the next one at the same point and level."""
        ends = {}
        for k in ((0, 3), (0, 4)):
            col = 512 if k == (0, 3) else 0
            ends[k] = {(int(p[0]), round(float(p[2]), 3)) for a in V.unpack_lines(self.made[0][2][k][2]) for p in a
                       if int(p[1]) == col}
        self.assertTrue(ends[(0, 3)])
        self.assertEqual(ends[(0, 3)], ends[(0, 4)])

    def test_half_level(self):
        """Lake levels are rounded so Crest's half-float water level holds the exaggerated level exactly."""
        for v in (1.0, 1.37, 2.5):
            for L in (12.3, 611.7, 1500.2, 3333.3):
                q = float(D.half_level(L, v))
                self.assertEqual(np.float32(q * v), np.float32(np.float16(q * v)))
                self.assertLessEqual(abs(q - L) * v, 4.0)

    def test_level_map(self):
        h = np.array([[50.0, -20.0, -30.0], [10.0, 5.0, -5.0], [200.0, 300.0, 400.0]])
        water = np.full(h.shape, np.nan)
        water[1, 2] = 2.0  # a pond at +2 m where the ground is -5 m (inland)
        inland = np.zeros(h.shape, dtype=bool)
        inland[0, 2] = inland[1, 2] = True
        lv = V.level_map(h, water, inland)
        self.assertEqual(lv[0, 1], 0.0)  # sea
        self.assertLess(lv[0, 2], h[0, 2])  # dry inland basin stays dry
        self.assertEqual(lv[1, 2], 2.0)
        dry = np.isnan(water) & ~((h < 0) & ~inland)
        self.assertTrue(np.all(lv[dry] <= h[dry] - V.LAND_MARGIN + 1e-6))
        self.assertIsNone(V.level_map(h, np.full(h.shape, np.nan), np.zeros(h.shape, dtype=bool)))


class LargeRivers(unittest.TestCase):
    """The coarse map's large rivers across the regions (drainage.coarse_links, _lead) and the world's river size."""

    def test_steps_across_a_corner(self):
        """A diagonal step over the corner of four regions crosses two borders, one after the other."""
        k = H.CELL_PX // D.CELL
        n = D.N // k
        r, c = D.region_start(1) // k - 1, D.region_start(1) // k - 1  # the last cell of region (0, 0)

        class Store:
            def cells(self, a0, a1, b0, b1, names=None):
                f = {"q": np.zeros((a1 - a0, b1 - b0), np.float32), "rcv": np.full((a1 - a0, b1 - b0), -1, np.int8),
                     "kind": np.zeros((a1 - a0, b1 - b0), np.uint16)}
                for m in range(-30, 30):  # a river running south-east through the corner
                    i, j = r + m - a0, c + m - b0
                    if 0 <= i < a1 - a0 and 0 <= j < b1 - b0:
                        f["q"][i, j], f["rcv"][i, j] = 300.0 + m, 3
                return f

        s = Store()
        south = [x for x in D.coarse_crossings(s, "h", 1, 0)]
        east = [x for x in D.coarse_crossings(s, "v", 1, 1)]
        self.assertEqual([x[3:] for x in south], [(r, c, 0)])
        self.assertEqual([x[3:] for x in east], [(r, c, 1)])
        self.assertEqual((south[0][0], east[0][0]), (D.N - k // 2, k // 2))
        self.assertEqual(D.coarse_crossings(s, "h", 1, 1) + D.coarse_crossings(s, "v", 0, 1), [])
        links = D.coarse_links(s, 1, 0)
        self.assertEqual([(a, b) for a, b, _ in links], [((r, c, 0), (r, c, 1))])
        self.assertEqual(len(D.coarse_links(s, 0, 0)), 1)
        self.assertEqual(n, 16)

    def test_led_to_its_crossing(self):
        """A river goes where it is told although another way out is lower, and the way follows the low ground."""
        z = np.full((D.N, D.N), 300.0, np.float32)
        z[250:260, :] = np.linspace(100.0, 60.0, D.N)[None, :]  # a valley out to the east
        z[255:, 250:260] = 130.0  # a side valley to the south, 30 m higher at its head
        Z0 = D._noisy(z)
        sea = np.zeros(z.shape, dtype=bool)
        seed = np.zeros(z.shape, dtype=bool)
        seed[255, D.N - 1] = seed[D.N - 1, 255] = True
        gate_at = {(1, 1, 0): ((255, 0), 100.0), (2, 2, 0): ((D.N - 1, 255), 75.0)}
        Z0[D.N - 1, 255] = 75.0
        flood = lambda g: D.flood(g, seed, D.SIDE)
        self.assertEqual(D._lead(Z0, [((1, 1, 0), (2, 2, 0), 400.0)], gate_at, sea, flood), 0)
        par = flood(Z0)[1]
        p = 255 * D.N
        while par[p] >= 0:
            p = int(par[p])
        self.assertEqual(divmod(p, D.N), (D.N - 1, 255))
        self.assertLess(float((z - Z0)[:, 300:].max()), 1.0)  # nothing is dug in the other valley

    def test_wide_rivers_meet(self):
        """Rivers three times as wide still match at the blocks' edges, ground and water."""
        w = World(tiles=((0, 0), (0, 1)), river_size=3.0)
        try:
            plans, gates = w.plans(), H.GateStore(Path(tempfile.mkdtemp(prefix="sp2td_gates_")))
            made = {k: w.block(*k, plans, gates) for k in ((0, 2), (0, 3), (0, 4), (1, 3))}
            wet = odd = 0
            for p, q, e, f in (((0, 2), (0, 3), np.s_[:, -1], np.s_[:, 0]), ((0, 3), (0, 4), np.s_[:, -1], np.s_[:, 0]),
                               ((0, 3), (1, 3), np.s_[-1], np.s_[0])):
                np.testing.assert_array_equal(made[p][0][e], made[q][0][f], err_msg=f"{p} {q}")
                a, b = w.every[p][e], w.every[q][f]
                g = made[p][0][e]
                a, b = np.where(a > g, a, -999.0), np.where(b > g, b, -999.0)  # what shows
                wet += int((np.maximum(a, b) > -999.0).sum())
                odd += int((np.abs(a - b) > 0.5).sum())
            self.assertGreater(wet, 1)
            self.assertEqual(odd, 0)
            widest = max(float(a[:, 3].max()) for m in made.values() for a in V.unpack_lines(m[2]))
            self.assertGreater(widest, 12.0)
            shutil.rmtree(plans.folder, ignore_errors=True)
            shutil.rmtree(gates.path.parent, ignore_errors=True)
        finally:
            w.close()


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
        cls.plans = cls.w0.plans()
        for bi, bj in [(0, 0), (0, 1), (1, 0), (1, 1)]:
            h, lv, lines, _ = cls.w0.block(bi, bj, cls.plans, gates)
            store.write_water(bi, bj, lv)
            store.write_rivers(bi, bj, lines)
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
                                      hydro=cls.w0.store, plans=cls.plans, store=store, settings=cls.w0.layout.s, id="t")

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
        close, _ = self.image("terrain", 2, 0, 0)  # the blocks' own rivers
        self.assertGreater(self.count(close, self.M.RIVER_RGB), 50)
        plan, _ = self.image("terrain", 3, -1, -1)  # no blocks there: the region's plan
        self.assertGreater(self.count(plan, self.M.RIVER_RGB), 50)

    def test_basins(self):
        img, t = self.image("basins", 5, -1, -1)
        self.assertGreater(self.count(img, self.M.BASIN_LINE), 50)
        flat = img.reshape(-1, 3).astype(int)
        self.assertGreater(np.mean(flat.max(axis=1) - flat.min(axis=1) > 25), 0.4)  # in colour
        ends = self.M._plan_ends(self.w, 0, 0)
        plan = self.plans.region(0, 0)
        i, j = np.nonzero((plan["rcv"] >= 0) & (plan["q"] >= 1.0))
        d = np.array(H.D8)[plan["rcv"][i, j]]
        same = ends[0][i, j] == ends[0][i + d[:, 0], j + d[:, 1]]
        self.assertTrue(same.all())  # a river stays in its basin
        b = self.M.probe(self.w, 2000.0, -3000.0)["basin"]
        self.assertGreater(b["km2"], 50)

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
