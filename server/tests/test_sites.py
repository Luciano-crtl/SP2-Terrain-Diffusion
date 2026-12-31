"""The places outside the towns (sp2td/civ/sites.py) on plain ground with a coast and a cliff, without the model."""
import sys
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from sp2td import drainage as D  # noqa: E402
from sp2td.civ import roads as R, sites, villages as V, yards as Y  # noqa: E402
from tests.test_villages import S, region  # noqa: E402

R0 = D.region_start(0)
WANTED = {"port": (156, 130), "refinery": (120, 60), "coal": (128, 180), "solar": (170, 70), "oil": (220, 60), "wind": (60, 270), "lighthouse": (156, 160), "lookout": (110, 270), "mast": (30, 160),
          "dish": (130, 255)}
FLAT = (*Y.COVERS, Y.QUAY)  # others stand on them


def laid():
    layout, plan, civil, g = region(S, False)
    plan["sea"][158:, 105:240] = True  # a bay south of the town
    a, b = np.arange(4 * D.N)[:, None], np.arange(4 * D.N)[None]
    inner = g[64:-64, 64:-64]
    land = 4.0 + 0.055 * 60.0 * np.maximum(4 * 158 - a, 0)  # a slope of 3 degrees down to the shore
    land = np.where((b >= 4 * 150) & (b < 4 * 170), land + 24.0, land)  # and a cliff
    bay = (b >= 4 * 105) & (b < 4 * 240)
    inner[:] = np.where(bay & (a >= 4 * 158), -20.0, np.where(bay, np.minimum(inner, land), inner))
    civil["sites"] = [{"function": f, "at": [[R0 + i, R0 + j]], "name": [f.title()], "want": 1, "temp": [12.0], "dry": [0.8]} for f, (i, j) in WANTED.items()]
    civil["railways"] = 0.0
    L = R.Laying(layout, 0, 0, plan, civil, [], g, 64)
    return L, L.lay()


class Places(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.L, cls.out = laid()
        cls.sites = {v["function"]: v for v in cls.out["villages"] if v["tier"] == sites.SITE and v["function"] in WANTED}

    def test_all_are_there(self):
        self.assertEqual(set(self.sites), set(WANTED), self.out["info"]["siteless"])

    def test_nothing_stands_in_another(self):
        for f, v in self.sites.items():
            h = v["houses"][~np.isin(v["houses"][:, 8], FLAT)].astype(float)
            self.assertGreater(len(h), 0, f)
            c = [V._corners(q[0], q[1], np.sin(q[2]), np.cos(q[2]), q[3] - 0.4, q[4] - 0.4) for q in h]
            for i in range(len(h)):
                for j in range(i):
                    if np.hypot(*(h[i, :2] - h[j, :2])) < 0.5 * np.hypot(*(h[i, 3:5] + h[j, 3:5])):
                        self.assertTrue(V._apart(c[i], c[j]), (f, h[i, 8], h[j, 8], h[i, :2], h[j, :2]))

    def test_the_port_is_on_its_quay(self):
        h = self.sites["port"]["houses"].astype(float)
        quay = h[h[:, 8] == Y.QUAY]
        self.assertEqual(len(quay), 1)
        q = quay[0]
        look = np.array([np.sin(q[2]), np.cos(q[2])])
        kinds = set(h[:, 8].astype(int))
        self.assertIn(Y.STACKS, kinds)
        self.assertIn(Y.THING + Y.NAMES.index("Port crane"), kinds)
        for r in h:
            if r[8] == Y.THING + Y.NAMES.index("Port crane"):
                continue  # their arms reach over the ship
            c = V._corners(r[0], r[1], np.sin(r[2]), np.cos(r[2]), r[3], r[4]) - q[:2]
            self.assertLess(np.abs(c @ look).max(), 0.5 * q[4] + 0.1, r[8])
            self.assertLess(np.abs(c @ (look[1], -look[0])).max(), 0.5 * q[3] + 0.1, r[8])
        self.assertAlmostEqual(q[6], sites.DECK, places=2)

    def test_the_lighthouse_is_near_the_sea_and_not_on_the_edge(self):
        v = self.sites["lighthouse"]
        t = np.arange(-240.0, 241.0, 30.0)
        x, z = np.meshgrid(v["x"] + t, v["z"] + t)
        y = self.L.height(np.column_stack([x.ravel(), z.ravel()])).reshape(x.shape)
        self.assertLess(y.min(), 0.0)
        self.assertGreater(y[6:11, 6:11].min(), 0.4 * y[8, 8])

    def test_dry_and_never_far_from_their_place(self):
        """The plugin takes a row farther than 10 km from its place for a damaged file."""
        for f, v in self.sites.items():
            h = v["houses"].astype(float)
            self.assertTrue(np.isfinite(h).all())
            self.assertLess(np.abs(h[:, :2]).max(), 9000.0)
            if f != "port":
                self.assertGreater(h[:, 6].min(), 0.0, f)

    def test_packed(self):
        again = V.unpack(V.pack(0, 0, self.out["villages"]))
        for a, b in zip(self.out["villages"], again):
            self.assertEqual((a["name"], a["function"]), (b["name"], b["function"]))
            np.testing.assert_array_equal(a["houses"], b["houses"])


if __name__ == "__main__":
    unittest.main()
