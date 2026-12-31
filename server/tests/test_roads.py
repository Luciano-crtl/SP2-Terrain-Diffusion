"""Roads (sp2td/civ/roads.py): the way on the ground and its bed, without the model (stdlib unittest, run from server/):

    .venv\\Scripts\\python.exe -m unittest tests.test_roads -v
"""
from __future__ import annotations

import shutil
import sys
import tempfile
import unittest
from unittest import mock
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import blocks, drainage as D  # noqa: E402
from sp2td.civ import airfields as A, roads as R  # noqa: E402
from tests.test_airfields import S, block, field  # noqa: E402
from tests.test_civ import Planned  # noqa: E402


def road(points, kind="main"):
    p = R._resample(np.array(points, dtype=np.float64)[:, :2], R.STEP)
    y = np.interp(np.linspace(0.0, 1.0, len(p)), np.linspace(0.0, 1.0, len(points)), [q[2] for q in points])
    return {"kind": R.CODE[kind], "p": np.column_stack([p, y])}


class Laid(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        lay = mock.patch.object(R.villages, "lay", lambda *a: [])  # the villages have tests of their own (test_villages.py)
        lay.start()
        cls.addClassCleanup(lay.stop)
        cls.p = Planned()
        cls.w = w = cls.p.world()
        n = D.GROUND
        i, j = np.meshgrid(np.arange(4 * n), np.arange(4 * n), indexing="ij")
        rough = (18.0 * np.sin(i / 9.0) * np.cos(j / 13.0)).astype(np.float32)

        def survey(a, b):
            g = w.plans.ground(a, b)
            return None if g is None else np.repeat(np.repeat(np.asarray(g, np.float32), 4, 0), 4, 1) + np.where(np.repeat(np.repeat(g, 4, 0), 4, 1) > 5.0, rough, 0.0)
        w.plans.survey = survey
        w.plans.has_survey = w.plans.has_ground
        cls.civil = [w.civ.make(w, 0, v) for v in (0, 1)]
        cls.fields = [[], []]
        cls.laid = [R.plan(w.layout, w.plans, c, f, 0, v) for v, (c, f) in enumerate(zip(cls.civil, cls.fields))]

    @classmethod
    def tearDownClass(cls):
        cls.p.close()

    def test_every_way_is_laid(self):
        for c, p in zip(self.civil, self.laid):
            self.assertGreater(len(p["roads"]), 5)
            self.assertGreaterEqual(len(p["roads"]), len([r for r in c["roads"] if len(r["cells"]) > 3]))
            self.assertEqual(len(p["stubs"]), len(c["gates"]))
            self.assertEqual(p["info"]["straight"], 0)
            for r in p["roads"]:
                q, k = r["p"], R.KINDS[r["kind"]]
                ds = np.hypot(*np.diff(q[:, :2], axis=0).T)
                self.assertLess(ds.max(), R.STEP * 1.6)
                self.assertTrue(np.isfinite(q).all())
                self.assertLess(np.quantile(np.abs(np.diff(q[:, 2])) / ds, 0.98), 1.3 * k.steep)

    def test_regions_meet(self):
        key = lambda p: sorted(tuple(s["p"][1]) for s in p["stubs"])
        shared = [t for t in key(self.laid[0]) if t in key(self.laid[1])]
        want = [g for g in self.civil[0]["gates"] if g in self.civil[1]["gates"]]
        self.assertTrue(want)
        self.assertEqual(len(shared), len(want))
        spacing = self.w.spacing
        for t in shared:
            # a block row on both sides of the border: the region's own roads give the shared edge the same ground
            bi, bj = (int(np.floor((k / spacing + 256) / 512)) for k in (-t[1], t[0] + 1.0))
            flat = np.full((513, 513), t[2] + 12.0, np.float32)
            none = np.zeros_like(flat)
            a = R.shape(self.laid[0]["roads"] + self.laid[0]["stubs"], flat, none, *blocks.origin(bi, bj - 1), 1.0, spacing)
            b = R.shape(self.laid[1]["roads"] + self.laid[1]["stubs"], flat, none, *blocks.origin(bi, bj), 1.0, spacing)
            self.assertGreater(np.abs(a[:, -1] - flat[:, -1]).max(), 11.0)
            np.testing.assert_allclose(a[:, -1], b[:, 0], atol=2e-3)

    def test_again_and_from_the_disk(self):
        again = R.plan(self.w.layout, self.w.plans, self.civil[0], [], 0, 0)
        self.assertEqual(R.pack(again), R.pack(self.laid[0]))
        back = R.unpack(R.pack(self.laid[0]))
        for a, b in zip(back["roads"] + back["stubs"], self.laid[0]["roads"] + self.laid[0]["stubs"]):
            self.assertEqual(a["kind"], b["kind"])
            np.testing.assert_allclose(a["p"], b["p"], atol=0.01)
        with self.assertRaises(ValueError):
            R.unpack(b"SP2R" + b"\0" * 20)

    def test_away_from_airfields(self):
        r = max(self.laid[0]["roads"], key=lambda r: len(r["p"]))
        x, z, y = r["p"][len(r["p"]) // 2]
        f = field("local", x=float(x), z=float(z), height=float(y))
        p = R.plan(self.w.layout, self.w.plans, self.civil[0], [f], 0, 0)
        if p["info"]["straight"]:
            self.skipTest("the way is closed by the airfield")
        s, c = A._frame(f)
        self.assertNotIn("cutOff", p["info"])
        last = min(range(len(p["roads"])), key=lambda k: np.hypot(*(p["roads"][k]["p"][0, :2] - (x, z))))  # the farms add roads after it
        way = p["roads"].pop(last)["p"]  # its own road: from the apron's edge, at its height, to another one's line
        a = (way[0, :2] - (x, z)) @ np.array([c, -s])
        self.assertAlmostEqual(float(a * f["side"]), f["half"] + f["apron"][1] - 1.0, 2)
        self.assertLess(np.abs(way[:3, 2] - y).max(), 0.05)
        self.assertLess(min(R._nearest(way[-1:, 0].copy(), way[-1:, 1].copy(), q["p"])[0][0] for q in p["roads"]), 0.01 if not p["info"]["interchanges"] else 2.61)  # over a highway it ends between two lanes
        for q in p["roads"]:
            u, v = (q["p"][:, 0] - x) * s + (q["p"][:, 1] - z) * c, (q["p"][:, 0] - x) * c - (q["p"][:, 1] - z) * s
            for u0, u1, v0, v1 in f["rects"]:
                self.assertGreater(np.hypot(u - np.clip(u, u0, u1), v - np.clip(v, v0, v1)).min(), 20.0)


class Bed(unittest.TestCase):
    def test_flat_under_the_pavement(self):
        r = road([(-5000.0, -4000.0, 150.0), (6000.0, 5000.0, 156.0)])
        for step, i0, j0 in ((1.0, -256, -256), (0.25, -64, 0)):
            ii, jj = np.meshgrid(i0 + np.arange(513) * step, j0 + np.arange(513) * step, indexing="ij")
            h = 156.0 + 6.0 * np.sin(ii / 21.0) * np.cos(jj / 17.0)
            s = R.shape([r], h.astype(np.float32), np.zeros((513, 513), np.float32), i0, j0, step, S)
            q = r["p"][1:-1]
            t = (r["p"][-1, :2] - r["p"][0, :2]) / np.hypot(*(r["p"][-1, :2] - r["p"][0, :2]))
            n = 0
            for off in (-4.0, 0.0, 4.0):
                i, j = (-(q[:, 1] - off * t[0]) / S - i0) / step, ((q[:, 0] + off * t[1]) / S - j0) / step
                ok = (i > 0) & (j > 0) & (i < 511) & (j < 511)
                a, b = i[ok].astype(int), j[ok].astype(int)
                n += ok.sum()
                for di in (0, 1):
                    for dj in (0, 1):  # each corner has the height the road has beside it
                        x, z = (j0 + (b + dj) * step) * S, -(i0 + (a + di) * step) * S
                        _, y = R._nearest(x, z, r["p"])
                        np.testing.assert_allclose(s[a + di, b + dj], y - R.DEEP, atol=1e-2)
            self.assertGreater(n, 100)

    def test_neighbours_agree_and_the_rest_is_untouched(self):
        r = road([(0.0, -3000.0, 160.0), (256 * S, 100.0, 170.0), (14000.0, 2000.0, 140.0)], "local")
        a, b, none = block(0, 0), block(0, 1), np.zeros((513, 513), np.float32)
        sa, sb = R.shape([r], a, none, *blocks.origin(0, 0), 1.0, S), R.shape([r], b, none, *blocks.origin(0, 1), 1.0, S)
        self.assertGreater((sa[:, -1] != a[:, -1]).sum(), 2)
        np.testing.assert_array_equal(sa[:, -1], sb[:, 0])
        self.assertIs(R.shape([r], block(3, 3), none, *blocks.origin(3, 3), 1.0, S) is None, False)
        c = block(3, 3)
        self.assertIs(R.shape([r], c, none, *blocks.origin(3, 3), 1.0, S), c)
        ii, jj = np.nonzero(sa != a)
        d, _ = R._nearest((jj - 256.0) * S, (256.0 - ii) * S, r["p"])
        self.assertLessEqual(d.max(), R.REACH)
        self.assertLessEqual(R.places([r], S), {(0, 0), (0, 1), (-1, 0), (-1, 1)})
        self.assertLessEqual({(0, 0), (0, 1)}, R.places([r], S))

    def test_water_stays(self):
        h = np.full((513, 513), 40.0, np.float32)
        level = np.zeros_like(h)
        level[:, 236:277] = 36.0  # goes on under the banks
        h[:, 250:263] = 37.0
        h[:, 254:259] = 34.0  # the bed
        for y in (47.0, 20.0):  # high over it, and dug in
            s = R.shape([road([(-7000.0, 0.0, y), (7000.0, 0.0, y)])], h, level, -256, -256, 1.0, S)
            np.testing.assert_array_equal(s[:, 254:259], h[:, 254:259])
            self.assertTrue((s[:, 250:263][h[:, 250:263] > 36.0] >= 36.9).all())
            new = R.dry_out(h, s, level)  # farther off a cut may go below the level painted there, which goes down with it
            dry = h > level
            self.assertTrue((s[dry] > new[dry]).all())
            np.testing.assert_array_equal(new[~dry], level[~dry])
            np.testing.assert_array_equal(new[:, 250:263], level[:, 250:263])
            if y < 40.0:
                self.assertAlmostEqual(float(s[256, 240]), y - R.DEEP, 3)
                self.assertLess(float(new[256, 240]), y - 2.0)
            if y > 40.0:
                np.testing.assert_array_equal(s[:, 253:260], h[:, 253:260])  # its banks; what lies farther off is filled
                self.assertGreater(float(s[256, 251]), 45.0)
            self.assertAlmostEqual(float(s[256, 100]), y - R.DEEP, 3)

    def test_deep_ground_is_bridged(self):
        jj = np.meshgrid(np.arange(513), np.arange(513), indexing="ij")[1]
        h = (90.0 - np.clip(60.0 - np.abs(jj - 256.0) * 3.0, 0.0, 60.0)).astype(np.float32)  # a valley 60 m deep
        s = R.shape([road([(-7000.0, 0.0, 90.0), (7000.0, 0.0, 90.0)])], h, np.zeros_like(h), -256, -256, 1.0, S)
        self.assertLessEqual(float((s - h).max()), R.FILL)
        np.testing.assert_array_equal(s[:, 249:264], h[:, 249:264])
        self.assertLess(np.abs(np.diff(s[256])).max(), 12.0)

    def test_two_roads_side_by_side(self):
        a, b = road([(-7000.0, 0.0, 50.0), (7000.0, 0.0, 50.0)]), road([(-7000.0, 240.0, 66.0), (7000.0, 240.0, 66.0)])
        h, none = np.full((513, 513), 60.0, np.float32), np.zeros((513, 513), np.float32)
        s, t = (R.shape(k, h, none, -256, -256, 1.0, S) for k in ([a, b], [b, a]))
        np.testing.assert_array_equal(s, t)
        self.assertAlmostEqual(float(s[256, 256]), 49.75, 3)
        self.assertAlmostEqual(float(s[248, 256]), 65.75, 3)


class Files(unittest.TestCase):
    def setUp(self):
        self.folder = Path(tempfile.mkdtemp(prefix="sp2td_road_"))
        self.blocks = blocks.BlockStore(self.folder, {"seed": 1})
        self.blocks.open()

    def tearDown(self):
        shutil.rmtree(self.folder, ignore_errors=True)

    def test_published_with_the_airfields(self):
        a = block(0, 0)
        self.blocks.write(0, 0, a)
        for k in ((2, 2), (0, 0)):
            self.blocks.write_fine(*k, np.zeros((513, 513), "f4"), np.zeros((257, 257), "f4"), None)
        s = A.Store(self.folder, self.blocks, S, "a", True)
        plan = {"u": 0, "v": 0, "fields": [], "none": []}
        r = road([(-500.0, -1000.0, 175.0), (900.0, 500.0, 175.0)])
        s.publish(plan, {"u": 0, "v": 0, "roads": [r], "villages": [], "farms": [], "stubs": []})
        self.assertEqual(s.apply(0, 0), [(0, 0)])
        self.assertFalse(self.blocks.has_fine(2, 2))
        self.assertTrue(self.blocks.has_fine(0, 0))
        news = s.news(0)
        self.assertEqual((news["blocks"], news["roads"]), ([(0, 0)], [[0, 0, f"t_{R.VERSION}_0_0.bin"]]))
        again = A.Store(self.folder, self.blocks, S, "a", True)
        self.assertEqual(again.apply(0, 0), [])  # the file gives the same ground
        (self.folder / f"t_{R.VERSION}_0_0.bin").write_bytes(b"short")
        damaged = A.Store(self.folder, self.blocks, S, "a", True)
        self.assertEqual((damaged.plans, list(damaged.sites), damaged.waiting()), ({}, [(0, 0)], [(0, 0)]))
        A.Store(self.folder, self.blocks, S, "b", True)
        np.testing.assert_array_equal(self.blocks.read(0, 0), a)


if __name__ == "__main__":
    unittest.main()
