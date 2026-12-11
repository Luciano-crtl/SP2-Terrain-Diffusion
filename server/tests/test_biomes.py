"""Biomes (biomes.py): known places of the Earth, and the values the plugin's copy of the rules (Ground/Biomes.cs) must give too."""

import json
import sys
import types
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import biomes as B  # noqa: E402
from sp2td import maptiles as M  # noqa: E402

# yearly mean (C), standard deviation of the months (C), rain (mm), its variability (%)
EARTH = {
    "Manaus": ((27, 0.6, 2300, 45), {B.TROPICAL}), "Berlin": ((9.5, 7, 580, 20), {B.TEMPERATE}), "Barrow": ((-11, 13, 115, 50), {B.TUNDRA}),
    "Cairo": ((22, 5.5, 25, 90), {B.DESERT}), "Alice Springs": ((21, 6.2, 280, 45), {B.SEMIDESERT}), "Nairobi": ((19, 1.2, 800, 60), {B.SAVANNA}),
    "Yakutsk": ((-8.8, 21, 240, 70), {B.BOREAL, B.WOODLAND}), "Vostok": ((-55, 13, 20, 50), {B.ICE}), "Jungfraujoch": ((-7.2, 5, 2500, 20), {B.ICE}),
    "Madrid": ((15, 7.2, 420, 40), {B.WOODLAND, B.GRASSLAND}), "Dakar": ((24.5, 2.5, 450, 160), {B.SAVANNA, B.SEMIDESERT}),
}


class Biomes(unittest.TestCase):
    def test_places_of_the_earth(self):
        for name, (c, want) in EARTH.items():
            g = B.growth(*map(np.array, c))
            self.assertIn(int(B.classes(np.array(c[0]), g)), want, name)

    def test_tree_line_of_the_alps(self):
        """Zermatt: 4.2 C at 1600 m. Its woods thin out at 2200 to 2300 m; the rule is for the whole Earth."""
        h = np.arange(1600, 3300, 50.0)
        trees = B.growth(4.2 - B.LAPSE * (h - 1600), np.full(h.shape, 5.7), np.full(h.shape, 900.0), np.full(h.shape, 20.0))["trees"]
        self.assertTrue((np.diff(trees) <= 0.02).all())
        self.assertTrue(2050 <= h[np.argmax(trees < 0.2)] <= 2500, h[np.argmax(trees < 0.2)])

    def test_same_values_as_the_plugin(self):
        rows = np.array(json.loads((Path(__file__).parent / "biome_cases.json").read_text()))
        g = B.growth(rows[:, 0] - B.LAPSE * np.maximum(rows[:, 4], 0.0), rows[:, 1], rows[:, 2], rows[:, 3])
        np.testing.assert_allclose(np.column_stack([g["trees"], g["grass"], g["snow"]]), rows[:, 5:], atol=2e-5)

    def test_map_layer(self):
        unit = np.zeros((6, M.UNIT, M.UNIT), np.float32)
        unit[0], unit[1], unit[2], unit[4], unit[5] = 500.0, 20.0, np.linspace(50, 3000, M.UNIT)[None, :], 300.0, 40.0
        w = types.SimpleNamespace(map=types.SimpleNamespace(unit=lambda u, v: unit if (u, v) == (0, 0) else None), spacing=30.0)
        i, j = np.meshgrid(np.linspace(5, 40, 64) * 256, np.linspace(2, 45, 64) * 256, indexing="ij")
        elev = np.full(i.shape, 500.0)
        elev[:8] = -50.0
        blue = np.full(i.shape + (3,), (10, 20, 200), np.uint8)
        img = M.biomes_image(w, i, j, elev, blue, 7680.0, 8)
        self.assertTrue((img[:8] == blue[:8]).all())
        self.assertGreater(int(img[40, 0, 0]), int(img[40, -1, 0]) + 80)  # desert in the dry west, forest in the wet east
        sea = M.climate_at(w, np.array([[20.0]]), np.array([[20.0]]))[0]
        self.assertAlmostEqual(float(sea[0, 0]), 20.0 + 500.0 * B.LAPSE, places=3)
        self.assertTrue(np.isnan(M.climate_at(w, np.array([[60.0]]), np.array([[20.0]]))).all())


if __name__ == "__main__":
    unittest.main()
