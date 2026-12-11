"""The two optional networks: the autoencoder decoder and the fine ground (terrainsr.py), without running either."""
from __future__ import annotations

import itertools
import math
import sys
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from sp2td import valleys as V  # noqa: E402
from sp2td import autoencoder, blocks, fineriver, terrainsr as T  # noqa: E402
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

    def test_no_detail_beside_lakes(self):
        g = T.window(block, 0, 0)
        levels = np.zeros_like(g)
        levels[:, T.EDGE + 60] = 1000.0
        rng = np.random.default_rng(1)
        fine = np.repeat(np.repeat(g[48:193, 48:193], 10, 0), 10, 1) + rng.normal(0, 5, (1450, 1450))
        unit = T.Unit(g, levels, {}, 0, 0, 30.0)
        h, h15, water = T.finish(unit, fine)
        smooth = T.finish(unit, None)[0]
        near = slice((60 - 2) * T.SUB, (60 + 2) * T.SUB + 1)
        np.testing.assert_array_equal(h[:, near], smooth[:, near])
        a = slice(T.EDGE, T.EDGE + T.UNIT + 1)
        np.testing.assert_allclose(smooth[::T.SUB, ::T.SUB], g[a, a], atol=0.01)  # through the 30 m samples
        self.assertGreater(np.abs(h[:, :100] - smooth[:, :100]).max(), 0.5)
        np.testing.assert_array_equal(h[::2, ::2], h15)
        self.assertEqual(float(water[10, 120]), 1000.0)
        self.assertFalse(T.needs_net(T.Unit(g, np.full_like(g, 5000.0), {}, 0, 0, 30.0)))

    def test_cells_keep_their_mean(self):
        g = T.window(block, 2, 1)
        fine = np.repeat(np.repeat(g[48:193, 48:193], 10, 0), 10, 1) + 7.0  # 7 m too high everywhere
        h, _, water = T.finish(T.Unit(g, np.zeros_like(g), {}, 2, 1, 30.0), fine)
        self.assertIsNone(water)
        a = slice(T.EDGE, T.EDGE + T.UNIT + 1)
        self.assertLess(np.abs(h[::T.SUB, ::T.SUB] - g[a, a]).mean(), 2.0)
        self.assertLess(abs(float((h[::T.SUB, ::T.SUB] - g[a, a]).mean())), 0.1)

    def test_grid_goes_detail_stays(self):
        """The relief that repeats from cell to cell is taken out, also where the slope changes; other relief stays."""
        rng = np.random.default_rng(5)
        n = T.DECODE
        table = T._enlarge()[2]
        self.assertGreater(float(np.abs(table).max()), 0.02)
        k = np.arange(n) / n
        slope = np.stack([12.0 * np.sin(4 * k)[:, None] * np.ones(n), 12.0 * np.ones(n)[:, None] * np.cos(3 * k)])
        printed = np.tensordot(table, slope, (0, 0)) + rng.normal(0, 0.1, (10, 10))[..., None, None]
        printed = printed.transpose(2, 0, 3, 1).reshape(n * 10, n * 10)
        rocks = rng.normal(0, 0.5, printed.shape)
        left = T.without_grid(printed + rocks, slope) - rocks
        self.assertLess(left.std(), 0.12 * 0.5)  # the rocks' own share of the mean over the cells around
        self.assertLess(np.abs(T.without_grid(printed, slope)).max(), 1e-3)

    def test_gullies(self):
        """Down smooth slopes only, the same in two units that overlap, and as deep up as down."""
        from sp2td import gullies as G

        n = T.UNIT * T.SUB + 1
        i = np.arange(T.CELLS)[:, None] - T.EDGE
        j = np.arange(T.CELLS)[None, :] - T.EDGE

        def ground(i, j):
            return 400 + 12.0 * i + 60 * np.sin(j / 25.0) + 40 * np.sin(i / 31.0)

        w = np.ones((n, n))
        a = G.carve(ground(i + 5 * 128, j - 3 * 128), w, 5 * 128, -3 * 128, T.EDGE, T.SUB, 30.0, 77)
        b = G.carve(ground(i + 5 * 128, j - 2 * 128), w, 5 * 128, -2 * 128, T.EDGE, T.SUB, 30.0, 77)
        for x, y in zip(a, b):
            np.testing.assert_allclose(x[:, -1], y[:, 0], atol=1e-6)
            self.assertGreater(x.std(), 0.1)
            self.assertLess(abs(x.mean()), 0.15 * x.std())
            # Across the slope (columns) the ground changes faster than down it (rows).
            self.assertGreater(np.abs(np.diff(x, axis=1)).mean(), 1.5 * np.abs(np.diff(x, axis=0)).mean())
        self.assertEqual(max(np.abs(x).max() for x in G.carve(np.full((T.CELLS, T.CELLS), 9.0), w, 0, 0, T.EDGE, T.SUB, 30.0, 1)), 0.0)
        half = w.copy()
        half[:, :200] = 0.0
        c = G.carve(ground(i + 5 * 128, j - 3 * 128), half, 5 * 128, -3 * 128, T.EDGE, T.SUB, 30.0, 77)
        self.assertEqual(np.abs(c[0][:, :200]).max(), 0.0)
        np.testing.assert_allclose(c[0][:, 200:], a[0][:, 200:], atol=1e-9)
        rough = np.random.default_rng(1).normal(0, 1.5, (200, 200))
        self.assertEqual(G.smooth_sides(rough, 10).max(), 0.0)
        self.assertEqual(G.smooth_sides(0.1 * rough, 10).min(), 1.0)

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


def stairs(n, di, dj, start):
    """A river's line as the 30 m ground has it: one sample at a time towards (di, dj)."""
    t = np.arange(n)
    p = np.rint(np.array(start) + t[:, None] * np.array([di, dj]) / max(abs(di), abs(dj)))
    return p


class FineRivers(unittest.TestCase):
    """Rivers drawn again on the fine ground (fineriver.py)."""

    @classmethod
    def setUpClass(cls):
        # A plain that falls to the east, and a river of 20 m with a smaller one joining it, crossing blocks (0, 0) and (0, 1).
        k = np.arange(blocks.SAMPLES)
        cls.ground, cls.lines = {}, {}
        for bj in (0, 1):
            a = stairs(513, 0.35, 1.0, (100.0, 0.0)) if bj == 0 else stairs(513, -0.2, 1.0, (279.0, 0.0))
            col = blocks.origin(0, bj)[1] + a[:, 1]
            main = np.column_stack([a, 60.0 - 0.02 * (col + 256), np.full(len(a), 20.0)]).astype(np.float32)
            lines = [main]
            if bj == 0:
                end = main[400]
                b = stairs(200, 1.0, 0.0, (end[0] - 199, end[1]))
                lines.append(np.column_stack([b, np.linspace(end[2] + 3, end[2], 200), np.full(200, 6.0)]).astype(np.float32))
            g = np.repeat((62.0 - 0.02 * (blocks.origin(0, bj)[1] + k + 256))[None, :], len(k), 0)
            for a in lines:
                g[a[:, 0].astype(int), a[:, 1].astype(int)] = a[:, 2] - 1.0
            cls.ground[0, bj], cls.lines[0, bj] = g.astype(np.float32), lines
        cls.units = {k: cls.make(*k) for k in ((1, 2), (1, 3), (2, 3), (2, 4), (1, 4), (0, 3))}

    @classmethod
    def make(cls, u, v):
        def ground(bi, bj):
            return cls.ground[0, min(max(bj, 0), 1)]

        g = T.window(ground, u, v)
        near = {k: (cls.lines[k], cls.ground[k]) for k in T.blocks_needed(u, v) if k in cls.lines}
        unit = T.Unit(g, np.where(g < 20, 100.0, 0.0), near, u, v, 30.0, 7)
        return unit, T.finish(unit, None)

    def test_curves(self):
        c = fineriver.courses(self.lines[0, 0], self.ground[0, 0], 0, 0, 30.0, 7)
        n = int(np.argmin(c[:, 7])) + 1
        main = c[:n]
        np.testing.assert_allclose(main[[0, -1], :2], self.lines[0, 0][0][[0, -1], :2], atol=1e-6)  # the block's edges
        self.assertLessEqual(float(np.diff(main[:, 2]).max()), 0.0)  # never uphill
        d = np.diff(main[:, :2], axis=0)
        turn = np.abs(np.diff(np.unwrap(np.arctan2(d[:, 0], d[:, 1]))))
        self.assertLess(float(np.degrees(turn).max()), 30.0)  # the line turns by 45 degrees at once
        length = float(np.hypot(*d.T).sum())
        self.assertGreater(length / float(np.hypot(*(main[-1, :2] - main[0, :2]))), 1.05)  # it winds
        end = c[-1, :2]  # the smaller one ends on the larger one's new course
        self.assertLess(float(np.hypot(*(main[:, :2] - end).T).min()), 0.3)

    def test_water_ends_at_the_banks(self):
        from scipy import ndimage

        for k, (unit, (h, h15, level)) in self.units.items():
            for ground, sub in ((h, T.SUB), (h15, T.SUB // 2)):
                n = len(ground)
                up = ndimage.map_coordinates(level, np.meshgrid(*[np.arange(n) * 2 / sub] * 2, indexing="ij"), order=1, mode="nearest")
                f = unit.field(sub)
                self.assertTrue(np.all(up[f.dist <= 0] > ground[f.dist <= 0]), k)
                self.assertTrue(np.all(up[f.dist > 1] < ground[f.dist > 1]), k)
            self.assertTrue((unit.field(T.SUB).dist <= 0).any(), k)

    def test_units_meet(self):
        for a, b, axis in (((1, 2), (1, 3), 1), ((1, 3), (2, 3), 0), ((1, 3), (1, 4), 1), ((1, 4), (2, 4), 0), ((2, 3), (2, 4), 1), ((0, 3), (1, 3), 0)):
            for x, y in zip(self.units[a][1][:2], self.units[b][1][:2]):
                np.testing.assert_allclose(np.take(x, -1, axis), np.take(y, 0, axis), atol=2e-3, err_msg=f"{a} {b}")

    def test_pools_and_islands(self):
        """A wide river parts around islands, is deep in its bends and shallow between them, and its water stays in its beds."""
        from scipy import ndimage

        wide = [np.column_stack([self.lines[0, 0][0][:, :3], np.full(513, 150.0)]).astype(np.float32)]
        c = fineriver.courses(wide[0:1], self.ground[0, 0], 0, 0, 30.0, 7)
        self.assertLessEqual(float(np.diff(c[:, 2]).max()), 0.0)
        np.testing.assert_allclose(c[[0, -1], 3], 75.0, rtol=1e-6)  # its own width on the block's edges
        self.assertGreater(float(c[:, 4].max() / c[:, 4].min()), 2.0)
        self.assertGreater(float(c[:, 8].max()), fineriver.ISLE_LEAST)
        islands = 0
        for u, v in ((0, 0), (1, 0), (1, 1), (1, 2), (1, 3), (2, 3)):
            g = T.window(lambda bi, bj: self.ground[0, 0], u, v)
            unit = T.Unit(g, np.zeros_like(g), {(0, 0): (wide, self.ground[0, 0])}, u, v, 30.0, 7)
            h, _, level = T.finish(unit, None)
            if level is None:
                continue
            f = unit.field(T.SUB)
            up = ndimage.map_coordinates(level, np.meshgrid(*[np.arange(len(h)) / 2] * 2, indexing="ij"), order=1, mode="nearest")
            isle = (f.shore < -8) & (f.dist > 2)
            islands += int(isle.sum())
            self.assertTrue(np.all(h[isle] > up[isle]))
            self.assertLess(np.mean(up[f.dist < -4] <= h[f.dist < -4]), 0.002)
        self.assertGreater(islands, 200)

    def test_curves_for_the_game(self):
        """The curves in a unit's file go on past its edges and tell the same as the unit's own."""
        unit = self.units[1, 3][0]
        lines = V.unpack_lines(unit.river_bytes())
        self.assertTrue(lines)
        a = np.concatenate(lines)
        self.assertTrue((a[:, 1] < -10).any() and (a[:, 0] > T.UNIT + 10).any())
        o = T.origin(1, 3)
        mine = {(round(float(p[0] - o[0]), 2), round(float(p[1] - o[1]), 2)) for p in unit.curves}
        self.assertTrue(all((round(float(p[0]), 2), round(float(p[1]), 2)) in mine for p in a[::7]))
        for line in lines:
            self.assertLessEqual(float(np.diff(line[:, 2]).max()), 1e-4)  # downstream

    def test_files(self):
        import tempfile

        with tempfile.TemporaryDirectory() as d:
            store = blocks.BlockStore(Path(d), {"a": 1})
            store.open()
            h, h15, level = self.units[1, 3][1]
            store.write_fine(1, 3, h, h15, level, b"rivers")
            self.assertEqual((store.folder / "c_1_3.bin").read_bytes(), b"rivers")
            store.write_fine(1, 3, h, h15, level)
            self.assertFalse((store.folder / "c_1_3.bin").exists())
            self.assertTrue(store.has_fine(1, 3))
            for x, y in zip(store.read_fine(1, 3), (h, h15)):
                np.testing.assert_array_equal(x, y)
            np.testing.assert_array_equal(store.read_fine_levels(1, 3), level)
            store.fine_path(1, 3).write_bytes(b"0" * 4 * 513 * 513)  # an older version's
            self.assertFalse(store.has_fine(1, 3))
            self.assertIsNone(store.read_fine(1, 3))
            store.write_fine(1, 3, h, h15, level)
            self.assertEqual(store.open(), 0)
            (store.folder / "fine.txt").write_text("another")
            self.assertEqual(store.open(), 2)  # the unit's two files, no block
            self.assertFalse(store.has_fine(1, 3))
            store.write_fine(1, 3, h, h15, level)
            off = blocks.BlockStore(Path(d), {"a": 1}, gullies=False)
            self.assertEqual((off.open(), off.open()), (2, 0))  # switched: the fine ground is made again, once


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
