"""Villages (sp2td/civ/villages.py): streets, houses and the ground under them, without the model (stdlib unittest, run from server/):

    .venv\\Scripts\\python.exe -m unittest tests.test_villages -v
"""
from __future__ import annotations

import shutil
import struct
import sys
import tempfile
import types
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import blocks, drainage as D  # noqa: E402
from sp2td.civ import airfields as A, cityplan, draw, roads as R, settle, villages as V, yards as Y  # noqa: E402
from tests.test_airfields import S, field  # noqa: E402

N0 = D.region_start(0) * D.CELL + 0.5  # native px of the survey's first sample


def ground(i, j):
    """Final m at native px: gentle hills, a steep ridge in the east."""
    return 60.0 + 4.0 * np.sin(i / 40.0) * np.cos(j / 33.0) + 1.5 * np.sin(j / 11.0) + 90.0 * np.exp(-((j - 1500.0) / 60.0) ** 2)


def region(spacing=S, city=True):
    """A region whose river runs along column 100, with places on a road and off it."""
    n = 2 * D.N * D.CELL // 4
    i, j = np.meshgrid(N0 + 2.0 * np.arange(-64, n + 64), N0 + 2.0 * np.arange(-64, n + 64), indexing="ij")
    shape = (D.N, D.N)
    q, level, kind = np.zeros(shape), np.full(shape, np.nan), np.zeros(shape, int)
    q[:, 100] = 30.0
    level[:, 100] = 55.0
    level[200:210, 300:310], kind[200:210, 300:310] = 57.0, D.OPEN
    plan = {"sea": np.zeros(shape, bool), "level": level, "kind": kind, "q": q, "ground": np.full(shape, 60.0)}
    m = D.CELL * spacing
    places = []

    def place(row, col, function, people, tier=settle.VILLAGE):
        places.append({"square": [row // 32, col // 32], "tier": tier, "function": function, "people": people, "name": f"Place {len(places)}", "airport": None, "road": True,
                       "temp": 9.0, "dry": 0.8, "row": row, "col": col, "x": (col + 0.5) * m, "z": -(row + 0.5) * m})
    r0 = D.region_start(0)
    cells = [[r0 + 150, r0 + k] for k in range(20, 280)]
    for col, function, people, tier in ((40, "farming", 900, settle.VILLAGE), (103, "fishing", 700, settle.VILLAGE), (140, "trade", 6000, settle.TOWN), (180, "mining", 500, settle.VILLAGE),
                                        (240, "roadside", 200, settle.VILLAGE)):
        place(r0 + 151, r0 + col, function, people, tier)
    place(r0 + 136, r0 + 220, "logging", 400)
    if city:
        place(r0 + 151, r0 + 208, "trade", 80000, settle.CITY)
    layout = types.SimpleNamespace(seed=7, spacing=spacing, s=types.SimpleNamespace(vertical_exaggeration=1.0, river_size=1.0))
    civil = {"settlements": places, "gates": [], "roads": [{"kind": "main", "cells": cells}]}
    return layout, plan, civil, ground(i, j).astype(np.float32)


def lay(fields=(), spacing=S, city=True):
    layout, plan, civil, g = region(spacing, city)
    return civil, R.Laying(layout, 0, 0, plan, civil, list(fields), g, 64).lay()


class Layout(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.civil, cls.laid = lay()
        cls.villages = cls.laid["villages"]

    @staticmethod
    def solid(q):
        """All but the covers other things stand on, and what stands in the water."""
        return q["houses"][~np.isin(q["houses"][:, 8], (*Y.COVERS, Y.PIER))].astype(float)

    def corners(self, q):
        return [V._corners(h[0] + q["x"], h[1] + q["z"], np.sin(h[2]), np.cos(h[2]), h[3], h[4]) for h in self.solid(q)]

    def test_every_place_has_its_village(self):
        lived = [q for q in self.villages if q["tier"] != "site"]
        self.assertEqual({q["name"] for q in lived}, {p["name"] for p in self.civil["settlements"]})
        for q in lived:
            want = V.houses(q["people"], q["tier"])
            self.assertGreaterEqual(int((q["houses"][:, 8] == V.HOUSE).sum()), 0.6 * want, q["name"])
            self.assertEqual(int((q["houses"][:, 8] == V.HALL).sum()), int(want >= 14), q["name"]) if q["tier"] != settle.CITY else None
        self.assertEqual(self.laid["info"]["noRoom"], [])

    def test_city(self):
        q = next(q for q in self.villages if q["tier"] == settle.CITY)
        built = q["houses"][q["houses"][:, 8] <= V.DEPOT]
        r = np.hypot(built[:, 0], built[:, 1])
        kind, floors = built[:, 8], built[:, 7]
        self.assertGreater(len(r), 400)
        self.assertGreater(floors[r < 200.0].mean(), 4.0)
        self.assertLess(floors[r > 700.0].mean(), 2.0)
        self.assertLess(np.median(r[kind == V.BLOCK]), np.median(r[kind == V.HOUSE]))
        self.assertGreater((kind == V.DEPOT).sum(), 0)
        self.assertGreater(sum(k["kind"] == R.CODE["avenue"] for k in self.laid["roads"]), 25)

    def test_towers_are_few_and_apart(self):
        for q in self.villages:
            h = q["houses"][q["houses"][:, 8] == V.BLOCK]
            t = h[h[:, 7] >= 15]
            if q["tier"] != settle.CITY or q["people"] < cityplan.TOWERS_FROM:
                self.assertEqual(len(t), 0, q["name"])
                continue
            self.assertTrue(1 <= len(t) <= 14, len(t))
            self.assertLessEqual(t[:, 7].max(), 26)
            self.assertLess(np.hypot(t[:, 0], t[:, 1]).max(), cityplan.CORE * cityplan.radius(q["people"]) + 30.0)
            apart = np.hypot(*(t[:, None, :2] - t[None, :, :2]).transpose(2, 0, 1)) + 1e9 * np.eye(len(t))
            self.assertGreaterEqual(apart.min(), cityplan.TOWERS_APART - 1.0)

    def test_towers_leave_the_air_open(self):
        class Flat:
            fields = [{"x": 0.0, "z": 0.0, "heading": 0.0, "length": 1500.0, "height": 100.0, "grade": 0.0}]
            height = staticmethod(lambda p: np.full(len(p), 100.0))

        city = cityplan.City.__new__(cityplan.City)
        city.L = Flat
        self.assertAlmostEqual(city._sky(np.array([0.0, 810.0 + 3400.0])), 100.0, delta=0.1)  # 1:34 out of the runway's end
        self.assertAlmostEqual(city._sky(np.array([76.0 + 700.0, 0.0])), 100.0, delta=0.1)  # 1:7 beside it
        self.assertGreater(city._sky(np.array([9000.0, 9000.0])), 1e6)

    def test_houses_keep_apart_and_off_the_roads(self):
        for q in self.villages:
            c = self.corners(q)
            for k, a in enumerate(c):
                for b in c[:k]:
                    self.assertTrue(V._apart(a, b), q["name"])
                o = V._outline(a)
                for r in self.laid["roads"]:
                    if np.hypot(r["p"][:, 0] - q["x"], r["p"][:, 1] - q["z"]).min() < 1500.0:
                        d, _ = R._nearest(o[:, 0].copy(), o[:, 1].copy(), r["p"])
                        self.assertGreater(d.min() - R.KINDS[r["kind"]].half, 1.5, q["name"])

    def test_every_house_faces_a_road(self):
        for q in self.villages:
            for h in q["houses"].astype(float):
                if int(h[8]) == V.BARN or h[8] >= Y.LOGS:
                    continue
                front = np.array([[h[0] + q["x"] + np.sin(h[2]) * (0.5 * h[4] + 25.0 * t), h[1] + q["z"] + np.cos(h[2]) * (0.5 * h[4] + 25.0 * t)] for t in np.linspace(0.0, 1.0, 14)])
                d = min(R._nearest(front[:, 0].copy(), front[:, 1].copy(), r["p"])[0].min() for r in self.laid["roads"])
                self.assertLess(d, 4.0, q["name"])

    def test_each_has_what_it_lives_on(self):
        has = lambda q: {Y.NAMES[int(k) - Y.THING] if k >= Y.THING else int(k) for k in q["houses"][:, 8]}
        want = {"farming": {"Grain silo", Y.BALES}, "logging": {Y.LOGS, "Fire lookout, tall"}, "mining": {Y.HEAP, "Mine headframe"}, "roadside": {"Petrol station"},
                "trade": {"Shipping container", "Petrol station"}, "city": {Y.PAVED, Y.PARK, Y.PLAY, Y.PITCH, Y.GRAVES, Y.MARKET, Y.TOWER, "Statue", "Petrol station", "Tower crane", "Parking garage"}}
        for q in self.villages:
            key = "city" if q["tier"] == settle.CITY else q["function"]
            if key in want:
                self.assertLessEqual(want[key], has(q), q["name"])
        city = next(q for q in self.villages if q["tier"] == settle.CITY)
        self.assertGreater(len(has(city) & set(Y.FACTORIES)), 2)

    def test_covers_are_only_under_their_own(self):
        for q in self.villages:
            for y in q["houses"][np.isin(q["houses"][:, 8], Y.COVERS)].astype(float):
                a = V._corners(y[0], y[1], np.sin(y[2]), np.cos(y[2]), y[3], y[4])
                for h in self.solid(q):
                    c = V._corners(h[0], h[1], np.sin(h[2]), np.cos(h[2]), h[3], h[4])
                    if not V._apart(a, c):
                        w = np.array([np.sin(y[2]), np.cos(y[2])])
                        o = c - (y[0], y[1])
                        self.assertLess(np.abs(o @ w).max(), 0.5 * y[4] + 1.6)
                        self.assertLess(np.abs(o @ (w[1], -w[0])).max(), 0.5 * y[3] + 1.1)

    def test_the_plugin_has_the_same_pieces(self):
        text = (Path(__file__).resolve().parents[2] / "plugin/SP2TerrainDiffusion/Civil/Things.cs").read_text("utf-8")
        import re
        self.assertEqual(re.findall(r'new Kind\("([^"]+)"', text), Y.NAMES)
        text = (Path(__file__).resolve().parents[2] / "plugin/SP2TerrainDiffusion/Civil/Villages.cs").read_text("utf-8")
        kinds = re.search(r"enum What\s*\{(.*?)Thing = (\d+)", text, re.S)
        names = [n.strip().upper() for n in re.sub(r"//.*", "", kinds[1]).split(",") if n.strip()]
        self.assertEqual([getattr(Y, n) for n in names[6:]], list(range(6, len(names))))
        self.assertEqual(int(kinds[2]), Y.THING)
        self.assertEqual(set(Y.FALL), set(range(6, len(names))))

    def test_stacks_fill_their_strip(self):
        for first, last in ((-202.0, 75.0), (50.0, 88.0)):
            lot = {"in": np.array([0.0, 1.0]), "at": np.zeros(2), "w": 420.0, "d": 190.0}
            Y.stacks(type("V", (), {"more": np.random.default_rng(1)}), lot, first, last, 5, 58.0, 4)
            across = np.array([h["at"] @ (-1.0, 0.0) for h in lot["houses"]])
            half = np.array([0.5 * h["w"] for h in lot["houses"]])
            self.assertAlmostEqual((across - half).min(), first)
            self.assertAlmostEqual((across + half).max(), last)
            self.assertTrue((np.diff(across) > half[1:] + half[:-1] + 7.9).all())

    def test_streets_start_on_a_road_and_have_houses(self):
        streets = [r["p"] for r in self.laid["roads"] if r["kind"] == R.CODE["street"]]
        self.assertGreater(len(streets), 5)
        for s in streets:
            self.assertGreater(V._along(s)[-1], 40.0)
            near = min(np.hypot(h[0] + q["x"] - s[:, 0], h[1] + q["z"] - s[:, 1]).min() for q in self.villages for h in q["houses"])
            self.assertLess(near, 40.0)

    def test_away_from_water_and_steep_ground(self):
        for q in self.villages:
            x, z = self.solid(q)[:, 0] + q["x"], self.solid(q)[:, 1] + q["z"]
            col = np.floor(x / 240.0).astype(int) - D.region_start(0)
            self.assertGreater(np.abs(col - 100).min(), 1, q["name"])
            i, j = -z / S, x / S
            slope = np.hypot(ground(i + 1, j) - ground(i - 1, j), ground(i, j + 1) - ground(i, j - 1)) / (2 * S)
            self.assertLess(slope.max(), 0.25)

    def test_away_from_an_airfield(self):
        q = next(q for q in self.villages if q["function"] == "farming")
        f = field("local", x=q["x"] + 900.0, z=q["z"] + 200.0, height=60.0)
        _, p = lay([f], city=False)
        s, c = A._frame(f)
        for q in p["villages"]:
            for a in self.corners(q):
                u, v = (a[:, 0] - f["x"]) * s + (a[:, 1] - f["z"]) * c, (a[:, 0] - f["x"]) * c - (a[:, 1] - f["z"]) * s
                for u0, u1, v0, v1 in f["rects"]:
                    self.assertGreater(np.hypot(u - np.clip(u, u0, u1), v - np.clip(v, v0, v1)).min(), 70.0)

    def test_again_and_from_the_file(self):
        _, again = lay()
        data = V.pack(0, 0, self.villages)
        self.assertEqual(V.pack(0, 0, again["villages"]), data)
        for a, b in zip(V.unpack(data), self.villages):
            self.assertEqual({k: a[k] for k in ("name", "function", "tier", "people", "i0", "j0", "square")}, {k: b[k] for k in ("name", "function", "tier", "people", "i0", "j0", "square")})
            for k in ("houses", "level", "far"):
                np.testing.assert_array_equal(a[k], b[k])
        with self.assertRaises(ValueError):
            V.unpack(b"SP2V" + b"\0" * 20)
        rng = np.random.default_rng(3)
        for _ in range(60):  # damaged at the start of the first village: an error the store knows, or a clean result
            bad = bytearray(data)
            bad[20 + int(rng.integers(0, 64))] = int(rng.integers(0, 256))
            try:
                V.unpack(bytes(bad))
            except (ValueError, struct.error):
                pass

    def test_every_village_is_on_the_road_net(self):
        """Also the one whose place lies far from the road (it gets a road of its own)."""
        roads = [np.ascontiguousarray(r["p"]) for r in self.laid["roads"]]
        ends = np.array([q[e, :2] for q in roads for e in (0, -1)])
        meets = [set() for _ in roads]
        for k, q in enumerate(roads):
            for e in np.nonzero(R._nearest(ends[:, 0].copy(), ends[:, 1].copy(), q)[0] < 4.0)[0] // 2:
                meets[k].add(int(e))
                meets[int(e)].add(k)
        net, new = {0}, {0}
        while new:
            new = {o for k in new for o in meets[k]} - net
            net |= new
        self.assertEqual(self.laid["info"]["alone"], 0)
        for q in self.villages:
            h = q["houses"][:, :2].astype(float) + (q["x"], q["z"])
            self.assertLess(min(R._nearest(h[:, 0].copy(), h[:, 1].copy(), roads[k])[0].min() for k in net), 30.0, q["name"])

    def shaped(self, bi, bj, step=1.0, i0=None, j0=None):
        if i0 is None:
            i0, j0 = blocks.origin(bi, bj)
        i, j = np.meshgrid(i0 + np.arange(513) * step, j0 + np.arange(513) * step, indexing="ij")
        h = ground(i, j).astype(np.float32)
        s = V.shape(self.villages, h, np.zeros_like(h), i0, j0, step, S)
        return h, R.shape(self.laid["roads"], s, np.zeros_like(h), i0, j0, step, S)

    def test_houses_stand_on_the_ground(self):
        checked = 0
        for bi, bj in sorted(V.places(self.villages)):
            i0, j0 = blocks.origin(bi, bj)
            _, s = self.shaped(bi, bj)
            for q in self.villages:
                for h in self.solid(q):
                    c = V._outline(V._corners(h[0] + q["x"], h[1] + q["z"], np.sin(h[2]), np.cos(h[2]), h[3], h[4]))
                    i, j = -c[:, 1] / S - i0, c[:, 0] / S - j0
                    if i.min() < 0 or j.min() < 0 or i.max() > 512 or j.max() > 512:
                        continue
                    y = V.surface(s, i, j)
                    checked += 1
                    self.assertLess(y.max(), h[5] + 0.05)
                    self.assertGreater(y.min(), h[6] - 0.3)
                    self.assertLess(h[5] - h[6], max(V.DROP * 1.4, Y.fall(int(h[8])) if h[8] >= Y.LOGS else 3.0 if h[8] >= V.BLOCK else 0.0) + 0.3)
        self.assertGreater(checked, 150)

    def test_neighbours_agree_and_the_rest_is_untouched(self):
        made = {k: self.shaped(*k) for k in {(a + i, b + j) for a, b in V.places(self.villages) for i in (0, 1) for j in (0, 1)}}
        for (a, b), (h, s) in made.items():
            if (a + 1, b) in made:
                np.testing.assert_allclose(s[-1], made[a + 1, b][1][0], atol=2e-3)
            if (a, b + 1) in made:
                np.testing.assert_allclose(s[:, -1], made[a, b + 1][1][:, 0], atol=2e-3)
        q = self.villages[0]
        far = np.full((513, 513), 50.0, np.float32)
        i0, j0 = int(q["i0"]) + 600, int(q["j0"]) + 600
        self.assertIs(V.shape([q], far, np.zeros_like(far), i0, j0, 1.0, S), far)

    def test_fine_ground_follows(self):
        q = max(self.villages, key=lambda q: len(q["houses"]))
        i0, j0 = q["i0"] + 5, q["j0"] + 5
        _, fine = self.shaped(0, 0, 0.25, i0, j0)
        n = min(len(q["level"]) - 6, 128)
        on = q["far"][5:5 + n, 5:5 + n] <= 0.0
        self.assertGreater(on.sum(), 30)
        self.assertLess(np.quantile(np.abs(fine[:4 * n:4, :4 * n:4] - q["level"][5:5 + n, 5:5 + n])[on], 0.98), 0.4)

    def test_water_is_not_filled(self):
        q = self.villages[0]
        n = len(q["level"]) - 1
        h = np.asarray(q["level"], np.float32) - 1.0
        level = np.zeros_like(h)
        level[:, n // 2 - 1:n // 2 + 2] = h[:, n // 2 - 1:n // 2 + 2] + 0.5
        s = V.shape([q], h, level, q["i0"], q["j0"], 1.0, S)
        np.testing.assert_array_equal(s[level > h], h[level > h])


class Scales(unittest.TestCase):
    def test_other_scales(self):
        for spacing in (15.0, 60.0):
            _, p = lay(spacing=spacing, city=spacing < S)
            self.assertGreaterEqual(len(p["villages"]), 4)
            for q in p["villages"]:
                self.assertTrue(np.isfinite(q["level"]).all() and np.isfinite(q["houses"]).all())


class Files(unittest.TestCase):
    def test_published_and_levelled(self):
        folder = Path(tempfile.mkdtemp(prefix="sp2td_village_"))
        try:
            _, laid = lay(city=False)
            store = blocks.BlockStore(folder, {"seed": 1})
            store.open()
            k = sorted(V.places(laid["villages"]))[0]
            i0, j0 = blocks.origin(*k)
            h = ground(*np.meshgrid(i0 + np.arange(513), j0 + np.arange(513), indexing="ij")).astype(np.float32)
            store.write(*k, h)
            s = A.Store(folder, store, S, "a", True)
            s.publish({"u": 0, "v": 0, "fields": [], "none": []}, laid)
            self.assertIn(k, s.places(0, 0))
            self.assertTrue(s.apply_block(*k))
            np.testing.assert_array_equal(store.read(*k), s.shape_block(h, *k))
            self.assertEqual(s.news(0)["villages"], [[0, 0, f"v_{V.VERSION}_0_0.bin"]])
            again = A.Store(folder, store, S, "a", True)
            self.assertEqual(len(again.villages[0, 0]), len(laid["villages"]))
            self.assertFalse(again.apply_block(*k))
            s.villages_path(0, 0).write_bytes(b"short")
            self.assertEqual(A.Store(folder, store, S, "a", True).plans, {})  # laid again
        finally:
            shutil.rmtree(folder, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
