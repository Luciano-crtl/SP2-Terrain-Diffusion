"""Gullies down the smooth valley sides of the fine ground (terrainsr.py), where the network adds next to nothing.

Phasor noise (Tricard et al. 2019; driven by the terrain as in Grenier et al. 2024): wave packets scattered over the ground, each
with its crests running down the slope, are added up as complex numbers, and the angle of the sum, put through a V-shaped
profile, is the gullies' cross-section. The directions come from the smoothed 30 m ground, not from the detailed one: gullies that
follow every bump of it look like scratches.

Everything is a function of the global position and of the ground a few hundred metres around, so units meet. Lengths are in native
px (30 m).
"""
from __future__ import annotations

import numpy as np
from numba import njit

from . import fastnoise
from .fastnoise import _u01, _word

LEVELS = ((2.0, 5.0, 0.20), (1.1, 2.0, 0.17))  # (width of a gully px, deepest m, depth per width and slope); a fine sample is 0.25 px
SMOOTH = 1.5  # px (Gaussian) of the ground the directions and slopes are read from
FLAT = 0.08  # m/m: no gullies on gentler ground
TURN = 0.45  # rad between packets, and as much again from noise over WANDER px
WANDER = 7.0
FULL, NONE = 0.35, 0.80  # m: the network's relief (rms within 30 m cells) up to which gullies are whole / from which there are none
SALT = 7100


@njit(cache=True, nogil=True)
def _at(a, y, x):
    n, m = a.shape
    y = min(max(y, 0.0), n - 1.001)
    x = min(max(x, 0.0), m - 1.001)
    i, j = int(y), int(x)
    t, u = y - i, x - j
    return (a[i, j] * (1 - u) + a[i, j + 1] * u) * (1 - t) + (a[i + 1, j] * (1 - u) + a[i + 1, j + 1] * u) * t


@njit(cache=True, nogil=True)
def _packets(i0, j0, sub, lam, gy, gx, turn, edge, words, weight, re, im):
    """Adds the packets of gullies lam px wide. (i0, j0): global px of the first sample, sub samples per px. gy, gx, turn: the 30 m
    ground's slope and the noise turning it, from edge px before."""
    n = weight.shape[0]
    size = (n - 1) / sub
    cell, s = lam * 1.1, 0.8 * lam
    most = 2.2 * s * 2.8
    for a in range(int(np.floor((i0 - most) / cell)), int(np.floor((i0 + size + most) / cell)) + 1):
        for b in range(int(np.floor((j0 - most) / cell)), int(np.floor((j0 + size + most) / cell)) + 1):
            py = (a + _u01(words[0], a, b)) * cell - i0
            px = (b + _u01(words[1], a, b)) * cell - j0
            dy, dx = _at(gy, py + edge, px + edge), _at(gx, py + edge, px + edge)
            if dy * dy + dx * dx < 1e-8:
                continue
            t = np.arctan2(dy, dx) + np.pi / 2 + (_u01(words[2], a, b) - 0.5 + _at(turn, py + edge, px + edge)) * TURN
            f = 2 * np.pi / (lam * (0.8 + 0.45 * _u01(words[3], a, b)))
            phase = 2 * np.pi * _u01(words[4], a, b)
            w = 0.2 + 0.8 * _u01(words[5], a, b)
            long = 1.2 + 1.6 * _u01(words[6], a, b)  # times longer down the slope than across it
            u, v = np.sin(t), np.cos(t)
            r = 2.2 * s * long
            for i in range(max(int(np.ceil((py - r) * sub)), 0), min(int(np.floor((py + r) * sub)) + 1, n)):
                oy = i / sub - py
                for j in range(max(int(np.ceil((px - r) * sub)), 0), min(int(np.floor((px + r) * sub)) + 1, n)):
                    if weight[i, j] <= 0.0:
                        continue
                    ox = j / sub - px
                    q = u * oy + v * ox
                    e = (v * oy - u * ox) / long
                    d = (q * q + e * e) / (s * s)
                    if d < 4.84:
                        g = w * (np.exp(-1.5 * d) - 7.0e-4)
                        re[i, j] += g * np.cos(q * f + phase)
                        im[i, j] += g * np.sin(q * f + phase)


def smooth_sides(relief: np.ndarray, factor: int) -> np.ndarray:
    """1 in the 30 m cells where the network adds next to nothing, 0 where it has its own relief (relief: factor^2 samples a cell)."""
    from scipy import ndimage

    n = relief.shape[0] // factor
    rms = np.sqrt(ndimage.gaussian_filter((relief.reshape(n, factor, n, factor) ** 2).mean((1, 3)), 1.5, mode="nearest"))
    x = np.clip((NONE - rms) / (NONE - FULL), 0.0, 1.0)
    return x * x * (3 - 2 * x)


def carve(ground: np.ndarray, weight: np.ndarray, i0: int, j0: int, edge: int, sub: int, spacing: float, seed: int,
          vertical: float = 1.0) -> list[np.ndarray]:
    """Heights to add at the unit's fine samples, one array per level. ground: the 30 m samples from edge px before the unit's first
    one, global px (i0, j0); weight: 0..1 at the fine samples, none of it on water or beside it."""
    from scipy import ndimage

    out = [np.zeros(weight.shape) for _ in LEVELS]
    if not (weight > 0).any():
        return out
    g = ndimage.gaussian_filter(ground.astype(np.float64), SMOOTH, mode="nearest") / spacing
    gy, gx = np.gradient(g)
    slope = np.hypot(gy, gx)
    # Hollows gather water: deeper there than on spurs.
    hollow = np.clip(0.5 + (ndimage.gaussian_filter(g, 3.0, mode="nearest") - g) / np.maximum(slope, FLAT), 0.0, 1.0)
    k = np.arange(len(ground)) - edge
    y, x = (i0 + k)[:, None] / WANDER, (j0 + k)[None, :] / WANDER
    turn = fastnoise.value_noise(y, x, seed, SALT)
    uneven = 0.5 + 0.5 * fastnoise.value_noise(y * 1.7, x * 1.7, seed, SALT + 1)
    at = edge + np.arange(len(weight)) / sub
    at = np.meshgrid(at, at, indexing="ij")
    slope, depth = (ndimage.map_coordinates(a, at, order=1, mode="nearest") for a in (slope, (0.4 + 0.6 * hollow) * (0.45 + 0.75 * uneven)))
    steep = np.clip(slope - FLAT, 0.0, None) / (1 + 0.6 * slope)
    weight = np.where(steep > 0, weight, 0.0)
    for n, (lam, most, deep) in enumerate(LEVELS):
        re, im = np.zeros(weight.shape), np.zeros(weight.shape)
        words = np.array([_word(seed, SALT + 10 * (n + 1) + q) for q in range(7)], np.uint64)
        _packets(float(i0), float(j0), float(sub), lam, gy, gx, turn, float(edge), words, weight, re, im)
        # Where the packets cancel out the angle jumps: the gully fades there.
        x = np.clip(np.hypot(re, im) / 0.5, 0.0, 1.0)
        v = np.sqrt((np.arctan2(im, re) / np.pi) ** 2 + 0.02)
        out[n] = weight * depth * np.minimum(most * vertical, deep * lam * spacing * steep) * x * x * (3 - 2 * x) * (v - 0.5207) * 2
    return out
