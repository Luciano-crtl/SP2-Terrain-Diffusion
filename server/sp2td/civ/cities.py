"""The cities, from the coarse map alone. A square is a city's when its score is the best within `radius` squares; the score uses
only what the coarse map says around it, so whoever looks at the square finds the same."""
from __future__ import annotations

import numpy as np
from scipy import ndimage

from .. import biomes
from ..noise import smoothstep, u01

RADIUS = 6  # squares (46 km), at density 1
MOST_RADIUS = 10
LEAST = 0.22  # the score a city needs
PAD = MOST_RADIUS + 1  # squares around the ones asked for whose data the answer needs


def radius(density: float) -> int:
    return int(np.clip(round(RADIUS / max(density, 1e-3) ** 0.5), 4, MOST_RADIUS))


def score(coarse: np.ndarray, seed: int, si0: int, sj0: int, vertical: float, cell_m: float) -> np.ndarray:
    """How good each square is for a city, 0 to about 1. coarse: the map's units (elevation, temperature, rain, p5, seasonality x
    100, rain variability) from square (si0, sj0) on. The outermost squares are not valid."""
    mean = coarse[0].astype(np.float64)
    g = biomes.growth(coarse[1], coarse[4] / 100.0, coarse[2], coarse[5])
    land = np.maximum(mean, 0.0) * vertical
    rough = np.sqrt(np.maximum(ndimage.uniform_filter(land * land, 3) - ndimage.uniform_filter(land, 3) ** 2, 0.0))
    flat = 1.0 - smoothstep(0.012, 0.075, rough / cell_m)
    water = 1.0 - 0.85 * smoothstep(1.5, 6.0, g["dry"])
    live = smoothstep(60.0, 170.0, g["season"]) * (1.0 - g["snow"]) * water
    land_near = smoothstep(0.35, 0.7, ndimage.uniform_filter((mean > 0.0).astype(np.float64), 3))  # not on an islet
    high = 1.0 - 0.7 * smoothstep(900.0, 2800.0, land)
    coast = ndimage.minimum_filter(mean, 3) <= 0.0
    si, sj = np.meshgrid(np.arange(mean.shape[0]) + si0, np.arange(mean.shape[1]) + sj0, indexing="ij")
    return np.where(mean > 12.0, flat * live * high * land_near * np.where(coast, 1.0, 0.8) * (0.8 + 0.2 * u01(seed, 900, si, sj)), 0.0)


def find(coarse: np.ndarray, seed: int, si0: int, sj0: int, vertical: float, cell_m: float, density: float) -> list:
    """The cities (si, sj, score) of the squares at least PAD from the border of the window."""
    if density <= 0.0:
        return []
    s = score(coarse, seed, si0, sj0, vertical, cell_m)
    r = radius(density)
    y, x = np.mgrid[-r:r + 1, -r:r + 1]
    best = ndimage.maximum_filter(s, footprint=y * y + x * x <= r * r)
    i, j = np.nonzero((s >= LEAST) & (s == best))
    h, w = s.shape
    return [(int(a) + si0, int(b) + sj0, float(s[a, b])) for a, b in zip(i, j) if PAD <= a < h - PAD and PAD <= b < w - PAD]
