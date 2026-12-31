"""Railways (sp2td/civ/rails.py): a line from a village to the quay of a town over plain ground, without the model."""
import sys
import types
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from sp2td import drainage as D  # noqa: E402
from sp2td.civ import links, rails as T, roads as R, yards  # noqa: E402
from tests.test_villages import S, region  # noqa: E402

RAIL = R.CODE["rail"]
RIVER = (D.region_start(0) + 100.5) * D.CELL * S  # m east


def laid(density=1.0):
    layout, plan, civil, g = region(S, False)
    plan["rcv"] = np.full(plan["sea"].shape, 4)  # all water runs south
    plan["sea"][158:, 120:165] = True  # a bay south of the town
    g[64 + 4 * 158:, 64 + 4 * 120:64 + 4 * 165] = -20.0
    r0 = D.region_start(0)
    civil["roads"].append({"kind": "local", "cells": [[r0 + k, r0 + 190] for k in range(100, 200)]})  # one to cross
    civil["railways"] = density
    return R.Laying(layout, 0, 0, plan, civil, [], g, 64).lay()


def grades(p):
    return np.abs(np.diff(p[:, 2])) / np.hypot(*np.diff(p[:, :2], axis=0).T)


class Net(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.out = laid()
        cls.rails = [r for r in cls.out["roads"] if r["kind"] == RAIL]

    def test_the_village_reaches_the_harbour(self):
        info = self.out["info"]["rails"]
        self.assertGreaterEqual(info["yards"], 1)
        self.assertGreater(sum(T._along(r["p"])[-1] for r in self.rails), 20e3)
        yards_ = [v for v in self.out["villages"] if v["function"] == "freight"]
        self.assertGreaterEqual(len(yards_), 2)

    def test_yards_stay_off_the_river(self):
        """The river of the test world is one column of cells."""
        for v in self.out["villages"]:
            if v["function"] == "freight":
                x = v["houses"][:, 0] + v["x"]
                self.assertGreater(np.abs(x - RIVER).min(), 120.0, v["name"])

    def test_what_a_train_can_climb(self):
        for r in self.rails:
            self.assertTrue(np.isfinite(r["p"]).all())
            self.assertLess(grades(r["p"]).max(), T.STEEPEST + 0.001)  # 2 degrees
            self.assertGreater(T._tightest(r["p"][:, :2]), T.TIGHTEST)

    def test_roads_cross_at_the_rails_height_or_clear_of_them(self):
        count = 0
        for r in self.rails:
            for o in self.out["roads"]:
                if o["kind"] in (RAIL, R.CODE["pad"]) or r.get("tube") or o.get("tube"):
                    continue
                for k, t, e, u in T._cross(r["p"], o["p"]):
                    count += 1
                    p, q = r["p"], o["p"]
                    off = abs(p[k, 2] + t * (p[k + 1, 2] - p[k, 2]) - q[e, 2] - u * (q[e + 1, 2] - q[e, 2]))
                    self.assertTrue(off < 0.1 or off > 5.0, off)
                    if off < 0.1:
                        self.assertLess(o["kind"], R.CODE["motorway"])
        self.assertGreater(count, 0)

    def test_lines_leave_each_other_along_the_rails(self):
        for r in self.rails:
            for end, next_ in ((0, 2), (-1, -3)):
                for o in self.rails:
                    if o is r or min(np.hypot(*(o["p"][e, :2] - r["p"][end, :2])) for e in (0, -1)) < 1.0:
                        continue
                    d = np.hypot(*(o["p"][:, :2] - r["p"][end, :2]).T)
                    k = int(d.argmin())
                    a = r["p"][next_, :2] - r["p"][end, :2]
                    b = o["p"][min(k + 1, len(o["p"]) - 1), :2] - o["p"][max(k - 1, 0), :2]
                    if d[k] < 8.0:
                        self.assertLess(abs(a[0] * b[1] - a[1] * b[0]) / (np.hypot(*a) * np.hypot(*b)), 0.1)

    def test_signals_and_buffers_are_near_their_place(self):
        """The plugin takes a row farther than 10 km from its place for a damaged file."""
        kinds = set()
        for v in self.out["villages"]:
            if v["function"] in ("rail", "freight"):
                self.assertLess(np.abs(v["houses"][:, :2]).max(), 9000.0)
                kinds |= set(v["houses"][:, 8].astype(int).tolist())
        self.assertIn(yards.THING + yards.NAMES.index("Buffer stop"), kinds)

    def test_again_and_off(self):
        again = [r["p"] for r in laid()["roads"] if r["kind"] == RAIL]
        self.assertEqual(len(again), len(self.rails))
        for a, b in zip(again, self.rails):
            np.testing.assert_array_equal(a, b["p"])
        self.assertFalse([r for r in laid(0.0)["roads"] if r["kind"] == RAIL])


class Borders(unittest.TestCase):
    def test_both_sides_agree(self):
        P = links.PER_REGION
        first = 3
        count = 0
        for seed in range(12):
            rng = np.random.default_rng(seed)
            low = rng.normal(150.0, 260.0, (9, 9))
            mean = np.repeat(np.repeat(low, P, 0), P, 1) + rng.normal(0.0, 40.0, (9 * P, 9 * P))
            of = lambda u, v: T.borders(seed, u, v, mean, first - 4 * P, first - 4 * P, first, 1.0)
            known = {(u, v): of(u, v) for u in (-1, 0, 1) for v in (-1, 0, 1)}
            for (u, v), found in known.items():
                count += len(found)
                for axis, a, b in found:
                    self.assertIn((a, b), ((u, v), (u + 1, v), (u, v + 1)))
                    other = (a - 1, b) if axis == "h" else (a, b - 1)
                    other = other if (a, b) == (u, v) else (a, b)
                    if other in known:
                        self.assertIn((axis, a, b), known[other])
            self.assertEqual(T.borders(seed, 0, 0, mean, first - 4 * P, first - 4 * P, first, 0.0), set())
        self.assertGreater(count, 20)


class Pieces(unittest.TestCase):
    def test_turnout(self):
        x = np.arange(-1500.0, 1500.1, 20.0)
        main = np.column_stack([x, 0.0 * x, 100.0 + 0.01 * x])
        t = np.arange(0.0, 900.0, 20.0)
        p = np.column_stack([0.96 * t, 0.28 * t, 100.0 + 0.0 * t])
        q = T._turnout(p, main, 230.0)
        self.assertLess(abs(q[0, 1]), 0.01)
        self.assertAlmostEqual(q[0, 2], 100.0 + 0.01 * q[0, 0], 2)
        self.assertLess(abs((q[1, 1] - q[0, 1]) / (q[1, 0] - q[0, 0])), 0.04)
        np.testing.assert_array_equal(q[-1], p[-1])
        self.assertLess(grades(q).max(), 0.035)

    def test_bores(self):
        ds = 20.0
        deep = np.zeros(200)
        deep[80:120] = 60.0
        deep[150:155] = 10.0  # only a cut
        found = T.bores(deep, np.linspace(10.0, 20.0, 200), ds, 1.0)
        self.assertEqual(len(found), 1)
        a, b, ya, yb = found[0]
        self.assertTrue(80 <= a < b <= 119)
        self.assertLess(ya, yb)
        # A road over its mouth: the tube begins before that road, unless it would hang in the air there.
        under = T.bores(deep, np.linspace(10.0, 20.0, 200), ds, 1.0, [(a - 2, 16.0), (b + 1, 5.0)])
        self.assertEqual(under[0][:2], (a - 5, b))
        deep[:80] = -12.0
        self.assertEqual(T.bores(deep, np.linspace(10.0, 20.0, 200), ds, 1.0, [(a - 2, 16.0)])[0][0], a)

    def test_small_roads_cross_at_one_height(self):
        x = np.arange(-1000.0, 1000.1, 12.0)
        a = {"kind": R.CODE["main"], "p": np.column_stack([x, 0.0 * x + 0.5, 0.0 * x + 50.0])}
        b = {"kind": R.CODE["track"], "p": np.column_stack([0.0 * x + 3.0, x, 0.0 * x + 53.0])}
        c = {"kind": R.CODE["farm"], "p": np.column_stack([0.0 * x + 600.0, x, 0.0 * x + 70.0])}  # a bridge
        L = R.Laying.__new__(R.Laying)
        L.big, L.roads = 1.0, [b, a, c]
        before = c["p"].copy()
        L._even()
        self.assertTrue((a["p"][:, 2] == 50.0).all())
        self.assertLess(abs(np.interp(0.5, x, L.roads[0]["p"][:, 2]) - 50.0), 0.05)
        self.assertEqual((L.roads[0]["p"][0, 2], L.roads[0]["p"][-1, 2]), (53.0, 53.0))
        np.testing.assert_array_equal(L.roads[2]["p"], before)


if __name__ == "__main__":
    unittest.main()
