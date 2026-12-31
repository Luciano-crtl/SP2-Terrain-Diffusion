"""Farmland (sp2td/civ/farms.py): where it goes, its fields and their files, without the model (stdlib unittest, run from server/):

    .venv\\Scripts\\python.exe -m unittest tests.test_farms -v
"""
from __future__ import annotations

import shutil
import sys
import tempfile
import types
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import blocks, civ, drainage as D  # noqa: E402
from sp2td.civ import airfields as A, draw, farms as F, roads as R  # noqa: E402
from tests.test_airfields import S, field  # noqa: E402
from tests.test_civ import Planned  # noqa: E402
from tests.test_villages import region  # noqa: E402

M = D.CELL * S
R0 = D.region_start(0)


def estate(row, col, crops, km2=2.0, giant=False, side=1, front=1100, arid=0.8, ruled=False, k=0):
    return {"row": R0 + row, "col": R0 + col, "x": (R0 + col + 0.5) * M, "z": -(R0 + row + 0.5) * M, "side": side, "front": front, "km2": km2, "giant": giant, "good": 0.9, "block": [k, 3],
            "temp": 11.0, "season": 200, "dry": 0.8, "arid": arid, "wet": True, "ranch": False, "ruled": ruled, "crops": crops}


BRANCH = [[R0 + r, R0 + 70] for r in range(90, 151)]  # down to the road


def lay(fields=(), farms=True):
    layout, plan, civil, g = region(city=False)
    line = np.floor(R0 * M / 800.0) * 800.0 + 800.0 * np.ceil(200 * M / 800.0)
    top, foot = -(R0 + 100) * M, -(R0 + 150.5) * M
    civil["branches"] = [{"kind": "farm", "cells": BRANCH}, {"kind": "farm", "cells": [[R0 + r, int(line // M)] for r in range(100, 150)], "line": [line, foot - 60.0, line, top]}]
    civil["farms"] = [
        estate(125, 70, [[F.WHEAT, 0.5], [F.MAIZE, 0.3], [F.PASTURE, 0.2]], k=0),
        estate(110, 70, [[F.WHEAT, 1.0]], 9.0, True, 0, 2000, k=1),
        estate(120, int(line // M) - R0, [[F.COTTON, 1.0]], 7.0, True, 1, 1900, 2.6, True, k=2),
        estate(150, 262, [[F.PASTURE, 1.0]], 8.0, True, 0, 2200, k=3),
        estate(115, 70, [[F.SOY, 1.0]], 9.0, True, 0, 2000, k=4),  # beside the wheat: they meet
    ] if farms else []
    p = R.Laying(layout, 0, 0, plan, civil, list(fields), g, 64)
    return p, p.lay()


def polygon(e, r, n=24):
    if r[1] == 1.0:
        t = np.arange(n) * 2.0 * np.pi / n
        return np.column_stack([e["x"] + r[4] + r[6] * np.sin(t), e["z"] + r[5] + r[6] * np.cos(t)])
    return r[4:4 + 2 * int(r[1])].reshape(-1, 2).astype(float) + [e["x"], e["z"]]


def inside(p, q):
    """How far points q lie within a convex polygon p (m, negative outside)."""
    s = np.roll(p, -1, 0) - p
    s /= np.hypot(*s.T)[:, None]
    turn = np.sign(s[0, 0] * s[1, 1] - s[0, 1] * s[1, 0])
    return np.min([turn * (a[0] * (q[:, 1] - c[1]) - a[1] * (q[:, 0] - c[0])) for a, c in zip(s, p)], axis=0)


class Laid(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.L, cls.laid = lay()
        cls.farms = cls.laid["farms"]

    def test_estates(self):
        self.assertEqual(len(self.farms), 5)
        small, wheat, cotton, cattle, soy = self.farms
        for e in self.farms:
            self.assertGreaterEqual(len(e["houses"]), 2)
            self.assertEqual(int(e["houses"][0, 8]), 0)
            near = min(float(np.hypot(r["p"][:, 0] - e["x"], r["p"][:, 1] - e["z"]).min()) for r in self.laid["roads"])
            self.assertLess(near, 30.0, "its front is not on a road")
            reach = min(np.hypot(*(polygon(e, r) - [e["x"], e["z"]]).T).min() for r in e["fields"])
            self.assertLess(reach, 700.0, "its land does not start there")
        self.assertGreater(wheat["km2"] + soy["km2"], 7.0)
        self.assertLess(small["km2"], 3.0)
        self.assertGreater(len(set(small["fields"][:, 0])), 2)
        self.assertLessEqual(set(wheat["fields"][:, 0]), {float(F.WHEAT), float(F.PLOUGHED)})  # a giant grows one thing
        self.assertEqual(set(cattle["fields"][:, 0]), {float(F.PASTURE)})
        self.assertTrue((cotton["fields"][:, 1] == 1.0).any())  # dry land: sprinklers

    def test_divided_by_the_ruler(self):
        e = self.farms[2]
        for r in e["fields"]:
            if r[1] == 1.0:
                continue
            p = polygon(e, r)
            s = np.roll(p, -1, 0) - p
            long = s[np.hypot(*s.T) > 200.0]
            self.assertGreater(np.abs(long / np.hypot(*long.T)[:, None]).max(1).mean(), 0.97)  # north and south, east and west

    def test_fields(self):
        shapes = [polygon(e, r) for e in self.farms for r in e["fields"]]
        a = self.L.around
        houses = np.concatenate([v["houses"][:, :2] + [v["x"], v["z"]] for v in self.laid["villages"]] + [e["houses"][:, :2] + [e["x"], e["z"]] for e in self.farms])
        for n, p in enumerate(shapes):
            s = np.roll(p, -1, 0) - p
            turn = s[:, 0] * np.roll(s[:, 1], -1) - s[:, 1] * np.roll(s[:, 0], -1)
            self.assertTrue((turn > 0).all() or (turn < 0).all(), "not convex")
            self.assertLess(inside(p, houses).max(), 0.0, "a house in a field")
            mid = p.mean(0)
            for q in shapes[:n]:
                if np.hypot(*(q.mean(0) - mid)) < 1500.0:
                    self.assertLess(inside(q, np.concatenate([p, mid[None]])).max(), 0.5, "fields lie over one another")
            i, j = (np.rint(k).astype(int) + a for k in self.L.sample(p[:, 0], p[:, 1]))
            self.assertTrue(((i >= a) & (j >= a) & (i < a + self.L.n) & (j < a + self.L.n)).all())
        fields = np.concatenate([e["fields"] for e in self.farms])
        self.assertTrue(((fields[:, 2] >= 0.0) & (fields[:, 2] <= np.pi) & (fields[:, 3] < 1.0)).all())

    def test_farmsteads_beside_roads(self):
        for e in self.farms:
            for h in e["houses"]:
                x, z = h[0] + e["x"], h[1] + e["z"]
                for r in self.laid["roads"]:
                    t = np.arange(0.0, len(r["p"]) - 0.99, 0.1)
                    q = np.column_stack([np.interp(t, np.arange(len(r["p"])), r["p"][:, k]) for k in (0, 1)]) - (x, z)
                    s, c = np.sin(h[2]), np.cos(h[2])
                    far = np.hypot((np.abs(q[:, 0] * c - q[:, 1] * s) - 0.5 * h[3]).clip(0.0), (np.abs(q[:, 0] * s + q[:, 1] * c) - 0.5 * h[4]).clip(0.0)).min()
                    self.assertGreater(far, R.KINDS[r["kind"]].half + 1.0, "a farm building on a road")

    def test_branches(self):
        own = [r for r in self.laid["roads"] if r["kind"] == R.CODE["farm"]]
        self.assertGreaterEqual(len(own), 2)
        ruled = [r["p"] for r in own if r.get("ruled")]
        self.assertGreaterEqual(len(ruled), 1)
        for p in ruled:
            self.assertLess(np.ptp(p[:, 0]), 1e-6)  # exactly north and south
        every = [r["p"] for r in self.laid["roads"]]
        for r in own:  # each hangs on the others
            p = r["p"]
            ends = p[[0, -1]]
            self.assertLess(min(R._nearest(ends[:, 0].copy(), ends[:, 1].copy(), q)[0].min() for q in every if q is not p), 0.05)

    def test_again_and_from_the_disk(self):
        data = F.pack(0, 0, self.farms)
        self.assertEqual(data, F.pack(0, 0, lay()[1]["farms"]))
        for a, b in zip(self.farms, F.unpack(data)):
            np.testing.assert_array_equal(a["fields"], b["fields"])
            np.testing.assert_array_equal(a["houses"], b["houses"])
            self.assertEqual((a["x"], a["z"], a["giant"]), (b["x"], b["z"], b["giant"]))
        for bad in (b"SP2F" + b"\0" * 16, data[:-5], b"short"):
            with self.assertRaises(Exception):
                F.unpack(bad)

    def test_the_rest_stays_as_it_was(self):
        without = lay(farms=False)[1]
        kept = self.laid["roads"]
        self.assertEqual(len(kept), len(without["roads"]))
        for a, b in zip(kept, without["roads"]):
            np.testing.assert_array_equal(a["p"], b["p"])

    def test_away_from_an_airfield(self):
        e = self.farms[0]
        f = field("local", x=e["x"], z=e["z"] + 300.0, height=60.0)
        s, c = A._frame(f)
        for q in lay([f])[1]["farms"]:
            for r in q["fields"]:
                p = polygon(q, r)
                u, v = (p[:, 0] - f["x"]) * s + (p[:, 1] - f["z"]) * c, (p[:, 0] - f["x"]) * c - (p[:, 1] - f["z"]) * s
                for u0, u1, v0, v1 in f["rects"]:
                    self.assertGreater(np.hypot(u - np.clip(u, u0, u1), v - np.clip(v, v0, v1)).min(), 0.0)

    def test_under_the_pointer(self):
        e = self.farms[1]
        r = max(e["fields"], key=lambda r: r[4])
        mid = polygon(e, r).mean(0)
        air = types.SimpleNamespace(farms={(0, 0): F.unpack(F.pack(0, 0, self.farms))})
        got = draw._crop_at(air, mid[0], mid[1], lambda k: True)
        self.assertEqual((got["crop"], got["giant"]), (F.NAMES[int(r[0])], True))
        self.assertIsNone(draw._crop_at(air, 0.0, 9e5, lambda k: True))

    def test_published(self):
        folder = Path(tempfile.mkdtemp(prefix="sp2td_farms_"))
        try:
            store = blocks.BlockStore(folder, {"seed": 1})
            store.open()
            s = A.Store(folder, store, S, "a", True)
            s.publish({"u": 0, "v": 0, "fields": [], "none": []}, self.laid)
            self.assertEqual(s.news(0)["farms"], [[0, 0, f"f_{F.VERSION}_0_0.bin"]])
            self.assertEqual(len(A.Store(folder, store, S, "a", True).farms[0, 0]), 5)
            s.farms_path(0, 0).write_bytes(b"short")
            self.assertEqual(A.Store(folder, store, S, "a", True).plans, {})  # laid again
        finally:
            shutil.rmtree(folder, ignore_errors=True)


class Chosen(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.p = Planned()
        cls.w = cls.p.world()
        cls.civil = cls.w.civ.make(cls.w, 0, 0)

    @classmethod
    def tearDownClass(cls):
        cls.p.close()

    def test_on_good_land_and_by_a_road(self):
        farms = self.civil["farms"]
        self.assertGreater(len(farms), 5)
        plan = self.w.plans.region(0, 0)
        for e in farms:
            i, j = e["row"] - R0, e["col"] - R0
            self.assertFalse(plan["sea"][i, j])
            self.assertAlmostEqual(sum(s for _, s in e["crops"]), 1.0, 2)
            for k, _ in e["crops"]:
                self.assertGreater(float(F.suits(F.CROPS[k], e["temp"], e["arid" if e["ranch"] else "dry"], e["season"])), 0.0, F.NAMES[k])
            if e["giant"]:
                self.assertEqual(len(e["crops"]), 1)
        roads = {tuple(c) for r in self.civil["roads"] + self.civil["branches"] for c in r["cells"]}
        self.assertTrue(all((e["row"], e["col"]) in roads for e in farms))
        land = sum(e["km2"] for e in farms)
        self.assertGreater(sum(e["km2"] for e in farms if e["giant"]), 0.6 * land)

    def test_smaller_roads(self):
        first = {tuple(c) for r in self.civil["roads"] for c in r["cells"]}
        self.assertGreater(len(self.civil["branches"]), 5)
        for r in self.civil["branches"]:
            self.assertIn(r["kind"], ("farm", "track"))
        w = self.p.world(civ.Options(roads=0.0))
        self.assertEqual(w.civ.make(w, 0, 0)["branches"], [])

    def test_changes_nothing_else(self):
        w = self.p.world(civ.Options(farms=0.0))
        other = w.civ.make(w, 0, 0)
        self.assertEqual(other["farms"], [])
        for k in ("settlements", "roads", "gates", "branches"):
            self.assertEqual(other[k], self.civil[k])


if __name__ == "__main__":
    unittest.main()
