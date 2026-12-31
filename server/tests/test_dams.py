"""Reservoirs (sp2td/civ/dams.py) in a plain valley: the ground closed, the water behind the wall and none below it."""
import sys
import unittest
from pathlib import Path

import numpy as np
from scipy import ndimage

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from sp2td.civ import dams, yards  # noqa: E402

S, LEVEL, N = 30.0, 140.0, 256
SOUTH = 20.0  # m the dam stands south of a sample: the worst place for the water between that one and the next


def across(i, j, turn=np.pi):
    """(m down the river from the wall's face, m to the side) at native px; the river runs towards `turn` (from north to east), past x = 0, z = -SOUTH."""
    x, z = j * S, SOUTH - i * S
    return x * np.sin(turn) + z * np.cos(turn) + 15.0, x * np.cos(turn) - z * np.sin(turn)


def valley(i, j, turn=np.pi):
    """m: the river falls 2 m in 100."""
    s, t = across(i, j, turn)
    return 100.0 - 0.02 * s + 0.4 * np.abs(t)


def grid(i0, j0, n, step):
    return np.meshgrid(i0 + np.arange(n) * step, j0 + np.arange(n) * step, indexing="ij")


def dam(turn=np.pi):
    i, j = grid(-128.0, -128.0, N + 1, 1.0)
    lake = (valley(i, j, turn) < LEVEL) & (across(i, j, turn)[0] < 0.0)
    row = (0.0, 0.0, turn, 230.0, 30.0, LEVEL + dams.OVER, 100.0, 0.0, yards.DAM, 0.5, 230.0, 20.0, 0.0)
    return {"name": "Dam", "function": dams.FUNCTION, "x": 0.0, "z": -SOUTH, "i0": -128, "j0": -128, "level": np.full((N + 1, N + 1), LEVEL, np.float32),
            "far": (ndimage.distance_transform_edt(~lake) * S).astype(np.float32), "houses": np.array([row], np.float32)}


def filled(v, i0, j0, n, step, turn=np.pi):
    """(generated ground, with the dam, the river's levels, with the lake)"""
    i, j = grid(i0, j0, n, step)
    h = valley(i, j, turn).astype(np.float32)
    river = np.where(np.abs(across(i, j, turn)[1]) < 20.0, h + 1.0, 0.0).astype(np.float32)
    g = dams.ground([v], h, i0, j0, step, S)
    return h, g, river, dams.flood([v], g, river, i0, j0, step, S)


class Reservoir(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.v = dam()

    def test_the_wall_closes_the_valley(self):
        h, g, _, _ = filled(self.v, -32.0, -32.0, 257, 0.25)
        self.assertTrue((g >= h).all())
        label, _ = ndimage.label(g < LEVEL, np.ones((3, 3)))
        up, down = label[128 - 40, 128], label[128 + 56, 128]
        self.assertTrue(up and down)
        self.assertNotEqual(up, down)

    def test_water_behind_the_wall_only(self):
        for step, n in ((1.0, 129), (0.25, 257)):
            i0 = -0.5 * (n - 1) * step
            h, g, river, w = filled(self.v, i0, i0, n, step)
            i, j = grid(i0, i0, n, step)
            lake = (h < LEVEL - 1.0) & (i * S < -60.0)
            np.testing.assert_allclose(w[lake], LEVEL)
            seen = (across(i, j)[0] > dams.CORE[0]) & (w > g)
            self.assertTrue(seen.any())
            np.testing.assert_array_equal(w[seen], river[seen])

    def test_no_wedge_below_the_wall(self):
        """The fine units take their levels from the block's, between its samples: the lake's go on past the wall."""
        i, j = grid(-32.0, -32.0, 257, 0.25)
        for turn in np.radians((180.0, 200.0, 225.0, 250.0)):
            s, t = across(i, j, turn)
            fine = np.where(s < 30.0, LEVEL, 100.0).astype(np.float32)
            out = dams.behind([dam(turn)], fine, -32.0, -32.0, 0.25, S)
            foot = (s > dams.CORE[0]) & (np.abs(t) < 115.0)
            self.assertTrue((out[foot] == 100.0).all())
            np.testing.assert_array_equal(out[s < dams.CORE[0]], LEVEL)
            np.testing.assert_array_equal(out[np.abs(t) > 165.0], fine[np.abs(t) > 165.0])

    def test_neighbours_agree(self):
        a, b = (filled(self.v, -32.0, j0, 129, 0.25)[1::2] for j0 in (-32.0, 0.0))
        for p, q in zip(a, b):
            np.testing.assert_array_equal(p[:, -1], q[:, 0])

    def test_river_lines_end_at_the_lake(self):
        i = np.arange(0.0, 257.0)
        p = np.column_stack([i, np.full(257, 128.0), valley(i - 128.0, 0.0) + 1.0, np.full(257, 20.0)])
        out = dams.lines([self.v], [p], -128.0, -128.0, S)
        self.assertEqual(len(out), 2)
        self.assertLess(out[0][-1, 0], 128.0 - 40.0 / 0.6 + 10.0)  # the lake is 2 km long
        self.assertGreater(out[1][0, 0], 128.0)
        far = p + (0.0, 90.0, 60.0, 0.0)
        self.assertIsNone(dams.lines([self.v], [far], -128.0, -128.0, S))

    def test_away_from_it_nothing_changes(self):
        h = np.full((65, 65), 120.0, np.float32)
        self.assertIs(dams.ground([self.v], h, 500.0, 500.0, 1.0, S), h)
        self.assertIsNone(dams.flood([self.v], h, None, 500.0, 500.0, 1.0, S))


if __name__ == "__main__":
    unittest.main()
