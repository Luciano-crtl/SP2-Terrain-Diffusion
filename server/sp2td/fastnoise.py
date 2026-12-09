"""Numba versions of noise.py's lattice hash, value noise and fBm (the same numbers, element by element), plus the
cell-noise (Worley) and warped nearest-site lookups the geology runs on every sample of a block.

The NumPy versions spend most of their time in temporary arrays of the 32-bit hash; here each point is one loop
iteration. Functions take arrays of any (broadcastable) shape and return float64 / int64 arrays of that shape. Without
numba the NumPy code from noise.py is used (same results, slower).
"""
from __future__ import annotations

import numpy as np

from . import noise as _np_noise


def _word(seed: int, salt: int) -> int:
    """The per-(seed, salt) word noise.hash2 mixes in."""
    return (int(seed) * 0x9E3779B1 + int(salt) * 0x85EBCA77) & 0xFFFFFFFF


try:
    from numba import njit
except Exception:  # pragma: no cover - numba ships with the pipeline's dependencies
    njit = None

if njit is not None:
    _M32 = np.uint64(0xFFFFFFFF)

    @njit(cache=True, nogil=True, inline="always")
    def _mix(h):
        h = h & _M32
        h ^= h >> np.uint64(16)
        h = (h * np.uint64(0x7FEB352D)) & _M32
        h ^= h >> np.uint64(15)
        h = (h * np.uint64(0x846CA68B)) & _M32
        h ^= h >> np.uint64(16)
        return h

    @njit(cache=True, nogil=True, inline="always")
    def _u01(s, ix, iy):
        a = np.uint64(ix) & _M32
        b = np.uint64(iy) & _M32
        h = _mix(a ^ s)
        h = _mix(h ^ ((b * np.uint64(0x27D4EB2F)) & _M32))
        h = _mix(h + s)
        return np.float64(h) / 4294967296.0

    @njit(cache=True, nogil=True, inline="always")
    def _value(x, y, s):
        xf = np.floor(x)
        yf = np.floor(y)
        fx = x - xf
        fy = y - yf
        xi = np.int64(xf)
        yi = np.int64(yf)
        sx = fx * fx * fx * (fx * (fx * 6 - 15) + 10)
        sy = fy * fy * fy * (fy * (fy * 6 - 15) + 10)
        v00 = _u01(s, xi, yi)
        v10 = _u01(s, xi + 1, yi)
        v01 = _u01(s, xi, yi + 1)
        v11 = _u01(s, xi + 1, yi + 1)
        a = v00 + (v10 - v00) * sx
        b = v01 + (v11 - v01) * sx
        return (a + (b - a) * sy) * 2.0 - 1.0

    @njit(cache=True, nogil=True, inline="always")
    def _fbm1(x, y, words, lac, gain):
        tot = 0.0
        amp = 1.0
        freq = 1.0
        norm = 0.0
        for o in range(words.size):
            tot += amp * _value(x * freq + 17.31 * o, y * freq - 9.73 * o, words[o])
            norm += amp
            amp *= gain
            freq *= lac
        return tot / norm

    @njit(cache=True, nogil=True)
    def _u01_flat(ix, iy, s, out):
        for i in range(ix.size):
            out[i] = _u01(s, ix[i], iy[i])

    @njit(cache=True, nogil=True)
    def _value_flat(x, y, s, out):
        for i in range(x.size):
            out[i] = _value(x[i], y[i], s)

    @njit(cache=True, nogil=True)
    def _fbm_flat(x, y, words, lac, gain, out):
        for i in range(x.size):
            out[i] = _fbm1(x[i], y[i], words, lac, gain)

    @njit(cache=True, nogil=True)
    def _worley_flat(a, b, sa_word, sb_word, f1o, f2o):
        for i in range(a.size):
            ba = np.int64(np.floor(a[i]))
            bb = np.int64(np.floor(b[i]))
            f1 = np.inf
            f2 = np.inf
            for da in range(-1, 2):
                for db in range(-1, 2):
                    ca = ba + da
                    cb = bb + db
                    pa = ca + _u01(sa_word, ca, cb)
                    pb = cb + _u01(sb_word, ca, cb)
                    d = np.sqrt((a[i] - pa) ** 2 + (b[i] - pb) ** 2)
                    if d < f1:
                        f2 = f1
                        f1 = d
                    elif d < f2:
                        f2 = d
            f1o[i] = f1
            f2o[i] = f2

    @njit(cache=True, nogil=True)
    def _units_flat(xk, zk, size, warp, wl, gain, wx_words, wz_words, sx_word, sz_word, ux, uz):
        for i in range(xk.size):
            x = xk[i]
            z = zk[i]
            wx = x + warp * size * _fbm1(x / wl, z / wl, wx_words, 2.0, gain)
            wz = z + warp * size * _fbm1(x / wl + 31.7, z / wl - 12.3, wz_words, 2.0, gain)
            gx = wx / size
            gz = wz / size
            bx = np.int64(np.floor(gx))
            bz = np.int64(np.floor(gz))
            best = np.inf
            bux = bx
            buz = bz
            for dx in range(-1, 2):
                for dz in range(-1, 2):
                    cx = bx + dx
                    cz = bz + dz
                    sx = cx + 0.1 + 0.8 * _u01(sx_word, cx, cz)
                    sz = cz + 0.1 + 0.8 * _u01(sz_word, cx, cz)
                    d2 = (gx - sx) ** 2 + (gz - sz) ** 2
                    if d2 < best:
                        best = d2
                        bux = cx
                        buz = cz
            ux[i] = bux
            uz[i] = buz


def _flat(*arrays, dtype=np.float64):
    b = np.broadcast_arrays(*[np.asarray(a, dtype=dtype) for a in arrays])
    return b[0].shape, [np.ascontiguousarray(a).ravel() for a in b]


def u01(seed: int, salt: int, ix, iy) -> np.ndarray:
    """noise.u01."""
    if njit is None:
        return _np_noise.u01(seed, salt, ix, iy)
    shape, (a, b) = _flat(ix, iy, dtype=np.int64)
    out = np.empty(a.size)
    _u01_flat(a, b, np.uint64(_word(seed, salt)), out)
    return out.reshape(shape)


def value_noise(x, y, seed: int, salt: int) -> np.ndarray:
    """noise.value_noise."""
    if njit is None:
        return _np_noise.value_noise(x, y, seed, salt)
    shape, (a, b) = _flat(x, y)
    out = np.empty(a.size)
    _value_flat(a, b, np.uint64(_word(seed, salt)), out)
    return out.reshape(shape)


def fbm(x, y, seed: int, salt: int, octaves: int = 4, lacunarity: float = 2.0, gain: float = 0.5) -> np.ndarray:
    """noise.fbm."""
    if njit is None:
        return _np_noise.fbm(x, y, seed, salt, octaves, lacunarity, gain)
    shape, (a, b) = _flat(x, y)
    words = np.array([_word(seed, salt * 31 + o) for o in range(octaves)], dtype=np.uint64)
    out = np.empty(a.size)
    _fbm_flat(a, b, words, float(lacunarity), float(gain), out)
    return out.reshape(shape)


def worley(a, b, seed: int, salt: int):
    """Distances to the nearest and second nearest site of a unit lattice jittered by u01(seed, salt / salt + 1)."""
    shape, (fa, fb) = _flat(a, b)
    if njit is None:
        ba = np.floor(fa).astype(np.int64)
        bb = np.floor(fb).astype(np.int64)
        f1 = np.full(fa.shape, np.inf)
        f2 = np.full(fa.shape, np.inf)
        for da in (-1, 0, 1):
            for db in (-1, 0, 1):
                ca, cb = ba + da, bb + db
                d = np.sqrt((fa - ca - _np_noise.u01(seed, salt, ca, cb)) ** 2
                            + (fb - cb - _np_noise.u01(seed, salt + 1, ca, cb)) ** 2)
                f2 = np.where(d < f1, f1, np.minimum(f2, d))
                f1 = np.minimum(f1, d)
        return f1.reshape(shape), f2.reshape(shape)
    f1 = np.empty(fa.size)
    f2 = np.empty(fa.size)
    _worley_flat(fa, fb, np.uint64(_word(seed, salt)), np.uint64(_word(seed, salt + 1)), f1, f2)
    return f1.reshape(shape), f2.reshape(shape)


def units(xk, zk, size: float, warp: float, seed: int, salt: int, octaves: int = 3, gain: float = 0.5):
    """Lattice cell (ux, uz) of the nearest jittered site (jitter 0.1..0.9 of a cell of `size`) after warping the
    points by warp * size * fBm (first feature 1.7 sizes). Salts: salt, salt + 1 for the warp, salt + 20, salt + 21
    for the sites."""
    shape, (x, z) = _flat(xk, zk)
    wl = 1.7 * size
    if njit is None:
        wx = x + warp * size * _np_noise.fbm(x / wl, z / wl, seed, salt, octaves, 2.0, gain)
        wz = z + warp * size * _np_noise.fbm(x / wl + 31.7, z / wl - 12.3, seed, salt + 1, octaves, 2.0, gain)
        gx, gz = wx / size, wz / size
        bx, bz = np.floor(gx).astype(np.int64), np.floor(gz).astype(np.int64)
        best = np.full(gx.shape, np.inf)
        ux, uz = bx.copy(), bz.copy()
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                cx, cz = bx + dx, bz + dz
                sx = cx + 0.1 + 0.8 * _np_noise.u01(seed, salt + 20, cx, cz)
                sz = cz + 0.1 + 0.8 * _np_noise.u01(seed, salt + 21, cx, cz)
                d2 = (gx - sx) ** 2 + (gz - sz) ** 2
                closer = d2 < best
                best = np.where(closer, d2, best)
                ux = np.where(closer, cx, ux)
                uz = np.where(closer, cz, uz)
        return ux.reshape(shape), uz.reshape(shape)
    wxw = np.array([_word(seed, salt * 31 + o) for o in range(octaves)], dtype=np.uint64)
    wzw = np.array([_word(seed, (salt + 1) * 31 + o) for o in range(octaves)], dtype=np.uint64)
    ux = np.empty(x.size, dtype=np.int64)
    uz = np.empty(x.size, dtype=np.int64)
    _units_flat(x, z, float(size), float(warp), float(wl), float(gain), wxw, wzw, np.uint64(_word(seed, salt + 20)),
                np.uint64(_word(seed, salt + 21)), ux, uz)
    return ux.reshape(shape), uz.reshape(shape)
