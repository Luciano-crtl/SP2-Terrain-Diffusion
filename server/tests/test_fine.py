"""The two optional networks: the autoencoder decoder and the fine ground (terrainsr.py), without running either."""
from __future__ import annotations

import itertools
import math
import sys
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from sp2td import autoencoder, blocks, terrainsr as T  # noqa: E402
from sp2td.settings import WorldSettings  # noqa: E402


def hills(i, j):
    return 300 + 120 * np.sin(i / 37.0) * np.cos(j / 29.0) + 25 * np.sin(i / 5.0 + j / 7.0)


def block(bi, bj):
    i0, j0 = blocks.origin(bi, bj)
    k = np.arange(blocks.SAMPLES)
    return hills((i0 + k)[:, None], (j0 + k)[None, :]).astype(np.float32)


class FineGround(unittest.TestCase):
    def test_window_crosses_blocks(self):
        for u, v in ((0, 0), (3, -1), (-5, 7)):
            i0, j0 = T.origin(u, v)
            k = np.arange(T.CELLS) - T.EDGE
            got = T.window(block, u, v)
            np.testing.assert_allclose(got, hills((i0 + k)[:, None], (j0 + k)[None, :]), atol=1e-3)
        self.assertEqual(T.blocks_needed(1, 1), [(0, 0)])
        self.assertEqual(len(T.blocks_needed(0, 0)), 4)
        self.assertIsNone(T.window(lambda a, b: None, 0, 0))

    def test_mesh_is_what_the_game_draws(self):
        g = np.array([[0.0, 10.0], [20.0, 100.0]])  # NW NE / SW SE
        m = T.mesh(g)
        self.assertEqual((m[0, 0], m[0, -1], m[-1, 0], m[-1, -1]), (0, 10, 20, 100))
        self.assertAlmostEqual(m[2, 2], 15.0)  # halfway along the south-west to north-east edge
        self.assertAlmostEqual(m[1, 1], 0.25 * 10 + 0.25 * 20)
        self.assertAlmostEqual(m[3, 3], 100 + 0.25 * (20 - 100) + 0.25 * (10 - 100))

    def test_beside_water_the_ground_is_the_blocks(self):
        g = T.window(block, 0, 0)
        levels = np.zeros_like(g)
        levels[:, T.EDGE + 60] = 1000.0  # a river of one sample
        rng = np.random.default_rng(1)
        fine = np.repeat(np.repeat(g[48:193, 48:193], 10, 0), 10, 1) + rng.normal(0, 5, (1450, 1450))
        h = T.finish(g, levels, fine)
        a = slice(T.EDGE, T.EDGE + T.UNIT + 1)
        m = T.mesh(g[a, a]).astype(np.float32)
        near = slice((60 - 2) * T.SUB, (60 + 2) * T.SUB + 1)
        np.testing.assert_array_equal(h[:, near], m[:, near])
        self.assertGreater(np.abs(h[:, :100] - m[:, :100]).max(), 0.5)
        self.assertFalse(T.needs_net(g, np.full_like(g, 5000.0)))
        np.testing.assert_array_equal(T.finish(g, levels, None), m)

    def test_cells_keep_their_mean(self):
        g = T.window(block, 2, 1)
        fine = np.repeat(np.repeat(g[48:193, 48:193], 10, 0), 10, 1) + 7.0  # 7 m too high everywhere
        h = T.finish(g, np.zeros_like(g), fine)
        a = slice(T.EDGE, T.EDGE + T.UNIT + 1)
        self.assertLess(np.abs(h[::T.SUB, ::T.SUB] - g[a, a]).mean(), 2.0)
        self.assertLess(abs(float((h[::T.SUB, ::T.SUB] - g[a, a]).mean())), 0.1)

    def test_edges_meet_in_any_order(self):
        rng = np.random.default_rng(3)
        n = T.SAMPLES - 1
        cells = list(itertools.product((0, 1), (0, 1)))
        for order in itertools.permutations(cells):
            made = {}
            for u, v in order:
                h = (block(0, 0) + rng.normal(0, 0.05, (T.SAMPLES, T.SAMPLES))).astype(np.float32)
                base = np.arange(T.SAMPLES, dtype=np.float32)
                h = h * 0 + (u * n + base)[:, None] * 0.1 + (v * n + base)[None, :] * 0.2 + rng.normal(0, 0.05, h.shape).astype(np.float32)
                before = h.copy()
                worst = T.lean(h, lambda a, b: made.get((a, b)), u, v)
                self.assertLess(worst, 0.8)
                self.assertLess(np.abs(h - before).max(), 1.5)
                made[u, v] = h
            np.testing.assert_array_equal(made[0, 0][n], made[1, 0][0])
            np.testing.assert_array_equal(made[0, 1][n], made[1, 1][0])
            np.testing.assert_array_equal(made[0, 0][:, n], made[0, 1][:, 0])
            np.testing.assert_array_equal(made[1, 0][:, n], made[1, 1][:, 0])

    def test_noise_is_global(self):
        a = T.hash_noise(-6, 10, 20, 24, 5)
        b = T.hash_noise(-2, 14, 8, 8, 5)
        np.testing.assert_array_equal(a[..., 4:12, 4:12], b)
        np.testing.assert_allclose(T.hash_noise_np(-6, 10, 20, 24, 2**31 - 1), T.hash_noise(-6, 10, 20, 24, 2**31 - 1), atol=1e-6)
        big = T.hash_noise(-100, -100, 200, 200, 9)
        self.assertLess(abs(float(big.mean())), 0.02)
        self.assertLess(abs(float(big.std()) - 1), 0.02)

    def test_units_near_a_point(self):
        s = 30.0
        got = T.near(0.0, 0.0, 10.0, s)  # the middle of block (0, 0) is a corner of 4 units
        self.assertEqual(sorted(got), [(1, 1), (1, 2), (2, 1), (2, 2)])
        self.assertEqual(sorted(T.near_tiles(100.0, -100.0, 10.0, s)), [(2, 2), (2, 3), (3, 2), (3, 3)])
        u, v = T.near(5000.0, -9000.0, 1.0, s)[0]
        i0, j0 = T.origin(u, v)
        self.assertTrue(i0 <= 9000 / s <= i0 + T.UNIT and j0 <= 5000 / s <= j0 + T.UNIT)


class Autoencoder(unittest.TestCase):
    def test_option_key(self):
        a, b = WorldSettings.from_json({}), WorldSettings.from_json({"decoder": "autoencoder"})
        self.assertNotIn("decoder", a.to_json())  # the keys of the worlds made before the option stay
        self.assertNotEqual(a.digest(), b.digest())
        self.assertEqual(WorldSettings.from_json({"decoder": "?"}).digest(), a.digest())

    def test_step_ends_on_the_autoencoder(self):
        import torch

        class Net:
            def _run(self, arrays):
                self.got = arrays[0]
                return np.full((1, 1, 64, 64), 0.3, np.float32)

        net = Net()
        x = torch.randn(2, 5, 64, 64)
        d = autoencoder.make_decoder(net)(x, None)
        self.assertEqual(net.got.shape, (1, 4, 8, 8))
        t = math.atan(80 / 0.5)
        np.testing.assert_allclose((math.cos(t) * x[:, :1] + math.sin(t) * d).numpy(), 0.3, atol=1e-5)


if __name__ == "__main__":
    unittest.main()
