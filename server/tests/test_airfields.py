"""Airfields (sp2td/civ/airfields.py): sites and levelled ground, without the model (stdlib unittest, run from server/):

    .venv\\Scripts\\python.exe -m unittest tests.test_airfields -v
"""
from __future__ import annotations

import shutil
import sys
import tempfile
import threading
import types
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import blocks, drainage as D, terrainsr  # noqa: E402
from sp2td.civ import airfields as A  # noqa: E402

S = 30.0


def field(kind="regional", x=1000.0, z=-500.0, heading=35.0, height=140.0, grade=0.01, side=1):
    k = A.KINDS[kind]
    return {"id": "0_0", "name": "Test", "town": [0, 0], "kind": k.name, "x": x, "z": z, "heading": heading, "height": height, "grade": grade, "side": side,
            "length": k.length, "width": k.width, "half": k.half, "apron": list(k.apron), "free": 3, "paved": k.paved, "cut": 0.0,
            "rects": A._rects(k, side, S)}


def hills(i, j):
    return (150.0 + 25.0 * np.sin(i / 21.0) * np.cos(j / 17.0) + 8.0 * np.sin(j / 5.0)).astype(np.float32)


def block(bi, bj):
    i0, j0 = blocks.origin(bi, bj)
    return hills(*np.meshgrid(i0 + np.arange(513.0), j0 + np.arange(513.0), indexing="ij"))


class Ground(unittest.TestCase):
    def test_runway_is_flat_between_the_samples(self):
        for kind in A.KINDS:
            for heading in (0.0, 35.0, 90.0, 160.0):
                f = field(kind, heading=heading)
                for step, i0, j0, n in ((1.0, -256, -256, 513), (0.25, -64, 0, 513)):
                    ii, jj = np.meshgrid(i0 + np.arange(n) * step, j0 + np.arange(n) * step, indexing="ij")
                    h = A.shape([f], hills(ii, jj), i0, j0, step, S)
                    u, v = np.meshgrid(np.arange(-0.5 * f["length"], 0.5 * f["length"] + 1, 5.0), np.linspace(-0.5 * f["width"], 0.5 * f["width"], 7))
                    s, c = np.sin(np.radians(heading)), np.cos(np.radians(heading))
                    x, z = f["x"] + u * s + v * c, f["z"] + u * c - v * s
                    i, j = (-z / S - i0) / step, (x / S - j0) / step
                    ok = (i >= 0) & (j >= 0) & (i < n - 1) & (j < n - 1)
                    self.assertGreater(ok.sum(), 100)
                    i, j = i[ok], j[ok]
                    a, b = i.astype(int), j.astype(int)
                    for di in (0, 1):  # every corner around lies on the plane: any triangle of them does
                        for dj in (0, 1):
                            want = A.plane(f, (j0 + (b + dj) * step) * S, -(i0 + (a + di) * step) * S)
                            self.assertLess(np.abs(h[a + di, b + dj] - want).max(), 1e-3)

    def test_neighbours_agree_and_the_rest_is_untouched(self):
        f = field(x=256 * S, z=0.0)  # on the border of blocks (0, 0) and (0, 1)
        a, b = block(0, 0), block(0, 1)
        sa, sb = A.shape([f], a, *blocks.origin(0, 0), 1.0, S), A.shape([f], b, *blocks.origin(0, 1), 1.0, S)
        self.assertGreater((sa != a).sum(), 100)
        self.assertGreater((sb != b).sum(), 100)
        np.testing.assert_array_equal(sa[:, -1], sb[:, 0])
        c = block(3, 3)
        self.assertIs(A.shape([f], c, *blocks.origin(3, 3), 1.0, S), c)
        ii, jj = np.nonzero(sa != a)
        x0, z0, x1, z1 = A.bounds(f)
        self.assertTrue(((jj - 256) * S >= x0 - 1).all() and ((256 - ii) * S >= z0 - 1).all() and ((256 - ii) * S <= z1 + 1).all())

    def test_fine_units_follow_the_block(self):
        f = field(x=900.0, z=-700.0)
        h = A.shape([f], block(0, 0), *blocks.origin(0, 0), 1.0, S)
        u, v = 2, 2
        i0, j0 = terrainsr.origin(u, v)
        ii, jj = np.meshgrid(i0 + np.arange(513) * 0.25, j0 + np.arange(513) * 0.25, indexing="ij")
        fine = A.shape([f], hills(ii, jj), i0, j0, 0.25, S)
        np.testing.assert_allclose(fine[::4, ::4], h[i0 + 256:i0 + 385, j0 + 256:j0 + 385], atol=1e-3)

    def test_banks_end(self):
        f = field(height=600.0)  # far over the ground
        h = np.zeros((513, 513), np.float32)
        s = A.shape([f], h, -256, -256, 1.0, S)
        self.assertEqual(float(np.abs(s[[0, -1]]).max()), 0.0)
        self.assertGreater(float(s.max()), 590.0)


class Files(unittest.TestCase):
    def setUp(self):
        self.folder = Path(tempfile.mkdtemp(prefix="sp2td_air_"))
        self.blocks = blocks.BlockStore(self.folder, {"seed": 1})
        self.blocks.open()
        self.f = field(x=256 * S, z=0.0)

    def tearDown(self):
        shutil.rmtree(self.folder, ignore_errors=True)

    def store(self, digest="a"):
        return A.Store(self.folder, self.blocks, S, digest, True)

    def test_blocks_made_before_after_and_given_back(self):
        a, b = block(0, 0), block(0, 1)
        self.blocks.write(0, 0, a)
        self.blocks.write(5, 5, block(5, 5))
        for k in ((2, 3), (0, 0)):  # one fine unit under the airfield, one far from it
            self.blocks.write_fine(*k, np.zeros((513, 513), "f4"), np.zeros((257, 257), "f4"), None)
        s = self.store()
        plan = {"u": 0, "v": 0, "fields": [self.f], "none": []}
        s.save(plan)
        s.plans[0, 0] = plan
        self.assertEqual(s.apply(0, 0), [(0, 0)])
        self.assertFalse(self.blocks.has_fine(2, 3))
        self.assertTrue(self.blocks.has_fine(0, 0))
        later = s.shape_block(b, 0, 1)  # the neighbour comes after the plan
        self.blocks.write_shaped(0, 1, b, later)
        np.testing.assert_array_equal(self.blocks.read(0, 0)[:, -1], self.blocks.read(0, 1)[:, 0])
        news = s.news(0)
        self.assertEqual((news["blocks"], news["fine"]), ([(0, 0)], [(2, 3)]))
        self.assertEqual(s.news(news["version"])["blocks"], [])

        again = self.store()  # the world opened again
        self.assertEqual((again.returned, again.waiting(), again.apply(0, 0)), (0, [(0, 0)], []))
        other = self.store("b")  # other options: the generated ground is back
        self.assertEqual(other.returned, 2)
        np.testing.assert_array_equal(self.blocks.read(0, 0), a)
        np.testing.assert_array_equal(self.blocks.read(0, 1), b)

    def test_a_run_that_ended_early_is_finished(self):
        self.blocks.write(0, 0, block(0, 0))
        s = self.store()
        s.save({"u": 0, "v": 0, "fields": [self.f], "none": []})
        self.assertEqual(self.store().apply(0, 0), [(0, 0)])

    def test_two_airfields_in_one_block(self):
        a, b = field("dirt", x=-3000.0, z=0.0, heading=0.0), field("dirt", x=3000.0, z=0.0, heading=0.0)
        self.blocks.write(0, 0, block(0, 0))
        under = [(u, v) for u in range(4) for v in range(4)]
        for k in under:
            self.blocks.write_fine(*k, np.zeros((513, 513), "f4"), np.zeros((257, 257), "f4"), None)
        s = self.store()
        s.plans[0, 0] = {"u": 0, "v": 0, "fields": [a, b], "none": []}
        self.assertEqual(s.apply(0, 0), [(0, 0)])
        for f in (a, b):
            u, v = int((-f["z"] / S + 256) // 128), int((f["x"] / S + 256) // 128)
            self.assertFalse(self.blocks.has_fine(u, v))
            self.assertIn((u, v), s.news(0)["fine"])
        self.assertEqual(s.apply(0, 0), [])

    def test_ended_between_the_original_and_the_block(self):
        a = block(0, 0)
        self.blocks.write(0, 0, a)
        shutil.copy(self.blocks.path(0, 0), self.blocks.original_path(0, 0))
        s = self.store()
        s.plans[0, 0] = {"u": 0, "v": 0, "fields": [self.f], "none": []}
        # keep_airfields() gave the original back when the plan is new: put it there again
        shutil.copy(self.blocks.path(0, 0), self.blocks.original_path(0, 0))
        self.assertEqual(s.apply(0, 0), [(0, 0)])
        np.testing.assert_array_equal(self.blocks.read(0, 0), s.shape_block(a, 0, 0))

    def test_damaged_files(self):
        self.blocks.write(0, 0, block(0, 0))
        s = self.store()
        for k, text in enumerate(("{}", "[]", '{"u":0,"v":0}', '{"u":0,"v":0,"fields":[{}]}', "")):
            (self.folder / f"a_{A.VERSION}_0_{k}.json").write_text(text)
        self.assertEqual(self.store().plans, {})
        self.blocks.original_path(0, 0).write_bytes(b"short")
        self.store("b")
        self.assertFalse(self.blocks.has(0, 0) or self.blocks.original_path(0, 0).exists())
        plans = D.PlanStore(self.folder / "hydro")
        plans.folder.mkdir(parents=True, exist_ok=True)
        (plans.folder / "s_0_0.npz").write_bytes(b"short")
        self.assertIsNone(plans.survey(0, 0))
        self.assertFalse(plans.has_survey(0, 0))

    def test_a_block_somebody_reads(self):
        self.blocks.write(0, 0, block(0, 0))
        s = self.store()
        s.plans[0, 0] = {"u": 0, "v": 0, "fields": [self.f], "none": []}
        held = open(self.blocks.path(0, 0), "rb")
        threading.Timer(0.1, held.close).start()
        self.assertEqual(s.apply(0, 0), [(0, 0)])


class Sites(unittest.TestCase):
    def setUp(self):
        n = D.N
        i, j = np.meshgrid(np.arange(n), np.arange(n), indexing="ij")
        self.ground = np.full((n, n), 100.0, np.float32)
        self.q = np.zeros((n, n), np.float32)
        self.q[:, 200] = 40.0  # a river
        self.ground[:, 200] = 90.0
        self.sea = i > 460
        self.ground[self.sea] = -20.0
        self.plan = {"ground": self.ground, "q": self.q, "sea": self.sea, "kind": np.zeros((n, n), int), "level": np.full((n, n), np.nan)}
        self.layout = types.SimpleNamespace(spacing=S, s=types.SimpleNamespace(vertical_exaggeration=1.0))

    def town(self, row, col, airport, tier="city", k=0):
        at = lambda c: (D.region_start(0) + c + 0.5) * D.CELL * S
        return {"x": at(col), "z": -at(row), "tier": tier, "airport": airport, "people": 1000 + k, "square": [k, 0], "name": f"T{k}"}

    def choose(self, fine, towns):
        return A.choose(fine, self.plan, {"settlements": towns}, self.layout, 0, 0, lambda z: np.radians(90.0))

    def test_flat_land(self):
        fine = np.repeat(np.repeat(self.ground, 4, 0), 4, 1)
        towns = [self.town(250, 215, "regional"), self.town(255, 230, "local", "town", 1), self.town(440, 100, "dirt", "village", 2)]
        p = self.choose(fine, towns)
        self.assertEqual([f["type"] for f in p["fields"]], ["regional", "local", "dirt"])
        for f, t in zip(p["fields"], towns):
            d = np.hypot(f["x"] - t["x"], f["z"] - t["z"])
            self.assertLessEqual(d, 15100.0)
            self.assertEqual(f["free"], 3)
            self.assertAlmostEqual(f["height"], 100.0, 1)
            river = (D.region_start(0) + 200.5) * D.CELL * S
            self.assertGreater(abs(f["x"] - river), 400.0)
            self.assertLess(-f["z"], (D.region_start(0) + 460) * D.CELL * S)
        self.assertLess(abs(np.sin(np.radians(p["fields"][0]["heading"] - 90.0))), 0.1)  # into the wind
        a, b = p["fields"][:2]
        self.assertGreater(np.hypot(a["x"] - b["x"], a["z"] - b["z"]), 3900.0)
        self.assertEqual(p, self.choose(fine, towns))

    def test_mountains_get_less_or_nothing(self):
        n = 4 * D.N
        i, j = np.meshgrid(np.arange(n), np.arange(n), indexing="ij")
        rough = (1500.0 + 400.0 * np.sin(i / 4.0) * np.sin(j / 4.0)).astype(np.float32)
        p = self.choose(rough, [self.town(250, 300, "regional")])
        self.assertEqual((p["fields"], p["none"]), ([], ["T0"]))
        # a valley floor closed at its north end
        valley = np.where((np.abs(j - 1240) < 8) & (i >= 960), 1000.0, rough + 600.0).astype(np.float32)
        p = self.choose(valley, [self.town(250, 300, "regional")])
        self.assertEqual(len(p["fields"]), 1)
        f = p["fields"][0]
        self.assertLess(min(f["heading"], 180.0 - f["heading"]), 11.0)
        self.assertLess(abs(f["height"] - 1000.0), 5.0)


if __name__ == "__main__":
    unittest.main()
