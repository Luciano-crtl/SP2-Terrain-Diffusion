"""Deterministic, vectorised noise for the world layout (tectonics, lake shore).

Everything here is a pure function of (seed, coordinates): any block, low grid or coarse cell asks for the same point and
gets the same value, whatever order they are generated in. Coordinates are float64 arrays of any shape.
"""
from __future__ import annotations

import numpy as np

_M32 = np.uint64(0xFFFFFFFF)


def _mix(h: np.ndarray) -> np.ndarray:
    """32-bit avalanche (lowbias32) on uint64 holding 32-bit values."""
    h = h & _M32
    h ^= h >> np.uint64(16)
    h = (h * np.uint64(0x7FEB352D)) & _M32
    h ^= h >> np.uint64(15)
    h = (h * np.uint64(0x846CA68B)) & _M32
    h ^= h >> np.uint64(16)
    return h


def hash2(seed: int, salt: int, ix: np.ndarray, iy: np.ndarray) -> np.ndarray:
    """uint64 array with 32 random bits per integer lattice point."""
    s = np.uint64((int(seed) * 0x9E3779B1 + int(salt) * 0x85EBCA77) & 0xFFFFFFFF)
    a = np.asarray(ix, dtype=np.int64).astype(np.uint64) & _M32
    b = np.asarray(iy, dtype=np.int64).astype(np.uint64) & _M32
    h = _mix(a ^ s)
    h = _mix(h ^ ((b * np.uint64(0x27D4EB2F)) & _M32))
    return _mix(h + s)


def u01(seed: int, salt: int, ix, iy) -> np.ndarray:
    """Uniform [0, 1) per lattice point."""
    return hash2(seed, salt, ix, iy).astype(np.float64) / 4294967296.0


def value_noise(x: np.ndarray, y: np.ndarray, seed: int, salt: int) -> np.ndarray:
    """Smooth value noise in [-1, 1], one feature per unit."""
    x = np.asarray(x, dtype=np.float64)
    y = np.asarray(y, dtype=np.float64)
    xf = np.floor(x)
    yf = np.floor(y)
    fx = x - xf
    fy = y - yf
    xi = xf.astype(np.int64)
    yi = yf.astype(np.int64)
    sx = fx * fx * fx * (fx * (fx * 6 - 15) + 10)
    sy = fy * fy * fy * (fy * (fy * 6 - 15) + 10)
    v00 = u01(seed, salt, xi, yi)
    v10 = u01(seed, salt, xi + 1, yi)
    v01 = u01(seed, salt, xi, yi + 1)
    v11 = u01(seed, salt, xi + 1, yi + 1)
    a = v00 + (v10 - v00) * sx
    b = v01 + (v11 - v01) * sx
    return (a + (b - a) * sy) * 2.0 - 1.0


def fbm(x, y, seed: int, salt: int, octaves: int = 4, lacunarity: float = 2.0, gain: float = 0.5) -> np.ndarray:
    """Fractal sum of value noise, roughly in [-1, 1] (std ~0.35). Feature size of the first octave = 1 unit."""
    x = np.asarray(x, dtype=np.float64)
    y = np.asarray(y, dtype=np.float64)
    total = np.zeros(np.broadcast(x, y).shape, dtype=np.float64)
    amp, freq, norm = 1.0, 1.0, 0.0
    for o in range(octaves):
        # A per-octave offset hides the lattice alignment between octaves.
        total += amp * value_noise(x * freq + 17.31 * o, y * freq - 9.73 * o, seed, salt * 31 + o)
        norm += amp
        amp *= gain
        freq *= lacunarity
    return total / norm


def smoothstep(e0: float, e1: float, x):
    t = np.clip((np.asarray(x, dtype=np.float64) - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)
