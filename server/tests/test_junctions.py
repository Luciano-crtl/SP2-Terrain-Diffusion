"""Interchanges, roundabouts and tunnels (civ/junctions.py, civ/roads.py) on plain ground."""
import sys
import types
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from sp2td.civ import junctions as J, roads as R, settle  # noqa: E402

M, N = 60.0, 256


def line(kind, points, **more):
    p = R._resample(np.array([q[:2] for q in points], dtype=np.float64), R.STEP)
    s, t = J._along(p), J._along(np.array(points, dtype=np.float64))
    return {"kind": R.CODE[kind], "p": np.ascontiguousarray(np.column_stack([p, np.interp(s, t * s[-1] / t[-1], [q[2] for q in points])])), **more}


def country(roads, height=50.0):
    """A square of level ground, 15 km wide around (0, 0), as roads.Laying has it."""
    half = N * M / 2
    L = types.SimpleNamespace(roads=roads, tubes=[], pads=[], info={}, big=1.0, m=M, n=N, mult=np.ones((N, N)), floor=np.full((N // 4, N // 4), -np.inf))
    L.sample = lambda x, z: ((half - np.asarray(z)) / M, (np.asarray(x) + half) / M)
    L.height = lambda p: np.full(len(p), height)
    return L


class Interchange(unittest.TestCase):
    def setUp(self):
        self.L = country([line("motorway", [(-4000, 0, 50), (4000, 0, 50)]), line("main", [(0, 0, 50), (300, 1500, 50), (300, 4000, 50)])])
        J.build(self.L, [])

    def test_one_road_over_the_other(self):
        L = self.L
        self.assertEqual(L.info["interchanges"], 1)
        self.assertEqual(len(L.pads), 1)
        self.assertEqual(sum(r["kind"] == R.CODE["ramp"] for r in L.roads), 4)
        over = L.roads[1]["p"]
        at = int(np.argmin(np.abs(over[:, 1])))
        self.assertGreater(over[at, 2] - 50.0, 5.5)

    def test_lanes(self):
        """They start on the crossing road and end on the highway, and where two pavements overlap they are at one height."""
        wide, over = self.L.roads[0], self.L.roads[1]
        for r in (r for r in self.L.roads if r["kind"] == R.CODE["ramp"]):
            p = r["p"]
            grade = np.abs(np.diff(p[:, 2])) / np.hypot(*np.diff(p[:, :2], axis=0).T)
            self.assertLess(grade.max(), R.KINDS[r["kind"]].steep)
            self.assertGreater(J._radius(p), 30.0)
            for o in (wide, over):
                d, y = R._nearest(p[:, 0].copy(), p[:, 1].copy(), o["p"])
                on = d < R.KINDS[o["kind"]].half + R.KINDS[r["kind"]].half - 0.1
                off = np.abs(y - p[:, 2])[on]
                self.assertLess(off[off < 4.5].max(initial=0.0), 0.3)
            d, _ = R._nearest(p[-1:, 0].copy(), p[-1:, 1].copy(), wide["p"])
            self.assertLess(d[0], R.KINDS[wide["kind"]].half)


class Roundabout(unittest.TestCase):
    def test_every_road_ends_on_it(self):
        L = country([line("main", [(-2000, 0, 50), (0, 0, 51)]), line("main", [(0, 0, 51), (2000, 200, 50)]), line("avenue", [(0, 0, 51), (0, 1500, 50)])])
        self.assertTrue(J.ring(L, (0.0, 0.0), 17.5, 4.5, []))
        ring = [r for r in L.roads if r["kind"] == R.CODE["ring"]]
        self.assertEqual(len(ring), 1)
        q = ring[0]["p"]
        np.testing.assert_array_equal(q[0], q[-1])
        for r in L.roads:
            if r is not ring[0]:
                e = min((r["p"][0], r["p"][-1]), key=lambda e: np.hypot(*e[:2]))
                self.assertAlmostEqual(float(np.hypot(*e[:2])), 17.5, 3)
                self.assertLess(abs(e[2] - q[int(np.argmin(np.hypot(*(q[:, :2] - e[:2]).T))), 2]), 0.15)

    def test_none_where_a_road_only_passes(self):
        L = country([line("main", [(-2000, 10, 50), (2000, 10, 50)]), line("main", [(0, 0, 50), (0, -1500, 50)])])
        self.assertFalse(J.ring(L, (0.0, 0.0), 17.5, 4.5, []))


class Widen(unittest.TestCase):
    def test_not_beside_houses(self):
        L = country([line("main", [(-6000, 0, 50), (6000, 0, 50)], big=True), line("main", [(-6000, 3000, 50), (6000, 3000, 50)])])
        J.widen(L, [{"x": 0.0, "z": 0.0, "houses": np.array([[-150.0, 30.0], [150.0, 30.0]]), "tier": settle.CITY}])
        wide = [r for r in L.roads if r["kind"] == R.CODE["motorway"]]
        self.assertEqual(len(wide), 2)
        for r in wide:
            self.assertGreater(np.abs(r["p"][:, 0]).min(), 200.0)
            self.assertEqual(float(np.abs(r["p"][:, 1]).max()), 0.0)


class Tunnel(unittest.TestCase):
    def test_all_under_cover(self):
        x = np.arange(0.0, 2000.0, 20.0)
        p = np.column_stack([x, 0.0 * x])
        hill = 60.0 * np.exp(-((x - 1000.0) / 300.0) ** 2)
        a, b, ya, yb = R._under(p, hill, 10, 90, 2.0, 4.0)
        self.assertTrue((hill[a:b + 1] - np.linspace(ya, yb, b - a + 1) >= R.COVER - 0.01).all())
        gorge = np.where(np.abs(x - 1000.0) < 50.0, 0.0, hill)
        self.assertIsNone(R._under(p, gorge, 10, 90, 2.0, 4.0))

    def test_ground_opens_at_the_mouths_only(self):
        tube = {**line("main", [(-600, 0, 50), (600, 0, 50)]), "tube": True}
        h = np.full((513, 513), 90.0, np.float32)
        s = R.shape([tube], h, np.zeros_like(h), -256, -256, 1.0, 30.0)
        self.assertAlmostEqual(float(s[256, 256 + 20]), 50.0 - R.DEEP, 2)
        np.testing.assert_array_equal(s[:, 252:261], h[:, 252:261])


if __name__ == "__main__":
    unittest.main()
