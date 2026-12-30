"""Settlements, roads and airport requests (sp2td/civ), without the model (stdlib unittest, run from server/):

    .venv\\Scripts\\python.exe -m unittest tests.test_civ -v

The synthetic world of test_hydrology: its coarse map, its rivers and its 240 m ground go through the real code.
"""
from __future__ import annotations

import json
import queue
import shutil
import sys
import tempfile
import threading
import time
import types
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import civ, drainage as D, hydrology as H, maptiles  # noqa: E402
from sp2td.civ import draw, links, names, settle, store  # noqa: E402
from tests.test_activity import bare_server  # noqa: E402
from tests.test_hydrology import World, smooth, SEED  # noqa: E402
from sp2td.noise import fbm  # noqa: E402


def unit(u, v):
    """A unit of the coarse map over the same land as test_hydrology.window."""
    n = store.UNIT
    I = ((np.arange(u * n, (u + 1) * n) + 0.5) * H.CELL_PX)[:, None] * np.ones((1, n))
    J = ((np.arange(v * n, (v + 1) * n) + 0.5) * H.CELL_PX)[None, :] * np.ones((n, 1))
    mean = smooth(I, J)
    rain = 900.0 * (1.0 + 0.3 * fbm(J / 8000.0, I / 8000.0, SEED, 5))
    return np.stack([mean, 14.0 - 0.0065 * np.maximum(mean, 0.0), rain, mean - 30.0, np.full_like(mean, 700.0), np.full_like(mean, 40.0)])


class Planned:
    def __init__(self):
        self.base = World(tiles=((-1, -1), (-1, 0), (0, -1), (0, 0), (0, 1), (-1, 1)))
        self.plans = self.base.plans()
        for v in (0, 1):
            self.base.region(self.plans, 0, v)
        self.folders = []
        self.map = self.make_map()

    def make_map(self):
        m = maptiles.MapState(self.folder(), "t")
        for u in range(-3, 3):
            for v in range(-3, 4):
                m.put_unit(u, v, unit(u, v))
        return m

    def folder(self):
        f = Path(tempfile.mkdtemp(prefix="sp2td_civ_")) / "worlds" / "w"
        f.mkdir(parents=True)
        self.folders.append(f.parent.parent)
        return f

    def world(self, options=civ.Options()):
        s = self.base.layout.s
        return types.SimpleNamespace(id="w", layout=self.base.layout, settings=s, spacing=s.spacing, map=self.map, hydro=self.base.store,
                                     plans=self.plans, civ=civ.Store(self.folder(), "t", options))

    def close(self):
        self.base.close()
        for f in self.folders:
            shutil.rmtree(f, ignore_errors=True)


def bare(p):
    q = json.loads(json.dumps(p))
    q["info"].pop("seconds")
    return q


class Civ(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.p = Planned()
        cls.w = cls.p.world()
        cls.a, cls.b = cls.w.civ.make(cls.w, 0, 0), cls.w.civ.make(cls.w, 0, 1)

    @classmethod
    def tearDownClass(cls):
        cls.p.close()

    def test_order_and_disk(self):
        w = self.p.world()
        b, a = w.civ.make(w, 0, 1), w.civ.make(w, 0, 0)
        self.assertEqual(bare(a), bare(self.a))
        self.assertEqual(bare(b), bare(self.b))
        w.civ.plans.clear()
        self.assertEqual(bare(w.civ.region(0, 0)), bare(self.a))

    def test_neighbours_meet(self):
        shared = lambda p: [g for g in p["gates"] if g[:3] == ["v", 0, 1]]
        self.assertTrue(shared(self.a))
        self.assertEqual(shared(json.loads(json.dumps(self.a))), shared(json.loads(json.dumps(self.b))))
        r0, c1 = D.region_start(0), D.region_start(1)
        for g in shared(json.loads(json.dumps(self.a))):
            for p, col in ((self.a, c1 - 1), (self.b, c1)):  # a road of each region comes to its side of the border
                self.assertTrue(any([g[4] + r0, col] in [list(c) for c in r["cells"]] for r in p["roads"]), (g, col))

    def test_places(self):
        every = self.a["settlements"] + self.b["settlements"]
        self.assertGreater(len(every), 20)
        self.assertEqual(len({s["name"] for s in every}), len(every))
        self.assertGreaterEqual(len({s["function"] for s in every}), 3)  # this land has no slopes for mines and quarries
        for v, p in enumerate((self.a, self.b)):
            plan = self.plans(v)
            for s in p["settlements"]:
                i, j = s["row"] - D.region_start(0), s["col"] - D.region_start(v)
                self.assertFalse(plan["sea"][i, j] or plan["kind"][i, j] > 0, s)
                self.assertGreaterEqual(min(i % 32, j % 32, 31 - i % 32, 31 - j % 32), settle.INSIDE)
        x = np.array([[s["x"], s["z"]] for s in every])
        d = np.hypot(*(x[:, None] - x[None]).transpose(2, 0, 1)) + np.eye(len(x)) * 1e9
        self.assertGreaterEqual(d.min(), 2000.0)

    def plans(self, v):
        return self.w.plans.region(0, v)

    def test_roads(self):
        for v, p in enumerate((self.a, self.b)):
            plan = self.plans(v)
            for r in p["roads"]:
                c = np.array(r["cells"]) - (D.region_start(0), D.region_start(v))
                self.assertEqual(np.abs(np.diff(c, axis=0)).max(), 1)
                self.assertFalse((plan["sea"] | (plan["kind"] > 0))[c[:, 0], c[:, 1]].any())

    def test_cities_alike(self):
        """The map from afar and the regions have the same cities."""
        far = {(c[0], c[1]) for u in (-1, 0) for v in (-1, 0) for c in self.w.civ.unit(self.w, u, v)["cities"]}
        for v, p in enumerate((self.a, self.b)):
            for s in p["settlements"]:
                if s["tier"] == settle.CITY and s["square"][1] < store.UNIT:
                    self.assertIn(tuple(s["square"]), far)

    def test_options(self):
        w = self.p.world(civ.Options(0.0, 0.0, 0.0))
        p = w.civ.make(w, 0, 0)
        self.assertEqual((p["settlements"], p["roads"], p["gates"]), ([], [], []))
        w = self.p.world(civ.Options(1.0, 0.0, 1.0))
        p = w.civ.make(w, 0, 0)
        self.assertEqual(p["roads"], [])
        self.assertFalse(any(s["road"] for s in p["settlements"]))
        self.assertEqual(civ.Options.from_json({"airports": "x", "roads": 9, "villages": float("nan")}), civ.Options(1.0, 2.0, 1.0))
        self.assertEqual(civ.Options.from_json(None), civ.Options())

    def test_probe(self):
        s = self.a["settlements"][0]
        self.assertEqual(draw.probe(self.w, s["x"] + 300.0, s["z"], 1200.0)["name"], s["name"])
        self.assertIsNone(draw.probe(self.w, 9e6, 9e6, 1200.0))


    def test_map_tile_waits_for_the_plans(self):
        """A tile drawn before its regions are planned is not final; the plans are made off the GPU's queue."""
        w = self.p.world()
        srv = bare_server()
        srv.world, srv.civ_queue = w, queue.LifoQueue()
        srv.map_job = lambda *a: 1
        img = np.zeros((256, 256, 3), dtype=np.uint8)
        px = D.region_start(0) * D.CELL + D.N * D.CELL // 2  # the middle of region (0, 0)
        ask = lambda: draw.layer(srv, w, 4, px // 4096, px // 4096, img)
        first, queued, done = ask()
        self.assertGreater(queued, 0)
        self.assertFalse(done)
        ask()
        self.assertEqual(srv.civ_queue.qsize(), 2)  # each region once
        threading.Thread(target=srv._civ_worker, daemon=True).start()
        end = time.time() + 60
        while w.civ.waiting and time.time() < end:
            time.sleep(0.05)
        self.assertEqual(w.civ.failed, {})
        then, queued, _ = ask()
        self.assertEqual(queued, 0)
        self.assertFalse(np.array_equal(first, then))


class Names(unittest.TestCase):
    def test_no_two_alike(self):
        for accent in range(4):
            self.assertEqual(len(set(names._list(accent))), names.PRIME)
        i, j = np.meshgrid(np.arange(-20, 20), np.arange(100, 140))
        got = [names.name(5, int(a), int(b)) for a, b in zip(i.ravel(), j.ravel())]
        self.assertGreater(len(set(got)), 0.995 * len(got))  # only two accents may share one


class Links(unittest.TestCase):
    def test_pairs(self):
        c = [(0, 0, 1.0), (0, 6, 1.0), (0, 12, 1.0), (40, 0, 1.0)]
        self.assertEqual(links.pairs(c), [((0, 0), (0, 6)), ((0, 6), (0, 12))])

    def test_route_keeps_to_land(self):
        z = np.full((40, 40), 100.0)
        z[:, 20] = -50.0
        self.assertIsNone(links.route(z, 0, 0, (20, 15), (20, 25), 1.0))
        z[23, 20] = 50.0
        way = links.route(z, 0, 0, (20, 15), (20, 25), 1.0)
        self.assertIn((23, 20), way)
        self.assertTrue(all(abs(a[0] - b[0]) + abs(a[1] - b[1]) == 1 for a, b in zip(way, way[1:])))


if __name__ == "__main__":
    unittest.main()
