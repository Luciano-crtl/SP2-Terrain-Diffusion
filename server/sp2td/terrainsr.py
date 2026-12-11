"""World option "Fine ground near the aircraft": 7.5 m ground from the 30 m blocks with TerrainSR.

TerrainSR (https://huggingface.co/joe-gibbs/terrainsr, Apache 2.0, (c) 2026 TerrainSR contributors; its LICENSE and NOTICE are
kept in server/.cache/models/terrainsr) turns 100 m heights into 10 m ones: two diffusion steps on a latent grid, then a small
decoder. Here our 30 m samples stand for its 100 m cells with the heights scaled alike (x 10/3), so slopes are what it learned and
the result, scaled back, is 3 m ground. `features`, `hash_noise` and the order of the steps follow its code.

A unit (u, v) is UNIT x UNIT native px (3.84 km at scale 1), SUB fine samples per native px, (UNIT*SUB + 1)^2 heights, row 0 =
north, starting at native pixel (u*UNIT - 256, v*UNIT - 256): a quarter of a quarter of a block, four to a 30 m tile. Units share
their edge lines. Files, little-endian float32: blocks/f_<u>_<v>.f32, the heights and then those for 15 m tiles (every other
sample, river beds wide enough for them); blocks/g_<u>_<v>.f32, the water levels every 15 m (no file: the plain sea).

What the network adds is tied to the block it came from:
- every 30 m cell keeps its mean height (the network moves it by ~2 m);
- the network prints nearly the same relief into every cell, stronger on slopes: a grid of 30 m (`without_grid`). What its
  terrainsr_grid.json (tools/terrainsr_grid.py) expects for the slope goes first, then what neighbouring cells still have in common;
- where that leaves a valley side smooth, gullies run down it (gullies.py);
- beside lakes and the sea the ground is the smooth surface through the 30 m samples; the detail grows from NEAR to FAR px away;
- the rivers' 30 m beds are taken out before the network sees the ground, and drawn again afterwards as curves with beds and
  water levels of their own (fineriver.py);
- the first unit written decides a shared edge, the next one leans onto it (millimetres: the windows overlap by ~1.6 km).
"""
from __future__ import annotations

import functools
import json
import time
from pathlib import Path

import numpy as np

from . import SERVER_ROOT, blocks, fineriver, gullies, models, valleys

UNIT = 128  # native px along a unit
SUB = 4  # fine samples per native px
SAMPLES = UNIT * SUB + 1  # 513
PER_BLOCK = blocks.BLOCK // UNIT  # 4

CELLS = 240  # 30 m cells of a denoiser window (step-tile.onnx: 480 latents)
DECODE = 145  # cells of a decoder window
HALO = (DECODE - UNIT - 1) // 2  # 8 cells around the unit's 129 samples in the decoder's window
EDGE = 56  # cells around the unit in the denoiser's window (even: its pooling levels keep their place on the global grid)
CELL_M = 100.0  # what TerrainSR takes a cell for
FACTOR = 10  # its samples per cell
NEAR, FAR = 2.0, 7.0  # px from water: no detail / all of it
GULLY_END = 0.8  # px from the water over which the gullies fade
SPIKE = 3.0  # m the detail may leave the range of the 30 m samples around it
GRID_SLOPE = 0.8  # m/m: the steepest ground terrainsr_grid.json was measured on
GRID_NEAR = 3.0  # cells (Gaussian) over which the rest of the network's grid is looked for
LEAN = 16  # fine samples over which a unit leans onto a neighbour's edge


def origin(u: int, v: int) -> tuple[int, int]:
    """Native pixel of a unit's first sample."""
    return u * UNIT - blocks.BLOCK // 2, v * UNIT - blocks.BLOCK // 2


def blocks_needed(u: int, v: int) -> list[tuple[int, int]]:
    """The blocks under the unit's denoiser window."""
    i0, j0 = origin(u, v)
    h = blocks.BLOCK // 2
    lo, hi = -EDGE, CELLS - EDGE - 1

    def span(a):
        return range((a + lo + h) // blocks.BLOCK, (a + hi + h) // blocks.BLOCK + 1)

    return [(bi, bj) for bi in span(i0) for bj in span(j0)]


def window(read, u: int, v: int) -> np.ndarray | None:
    """CELLS^2 samples around a unit; read(bi, bj) gives a block's (SAMPLES, SAMPLES) array or None."""
    i0, j0 = origin(u, v)
    i0, j0 = i0 - EDGE, j0 - EDGE
    out = np.empty((CELLS, CELLS), dtype=np.float32)
    for bi, bj in blocks_needed(u, v):
        b = read(bi, bj)
        if b is None:
            return None
        oi, oj = blocks.origin(bi, bj)
        r0, r1 = max(i0, oi), min(i0 + CELLS, oi + blocks.BLOCK)
        c0, c1 = max(j0, oj), min(j0 + CELLS, oj + blocks.BLOCK)
        out[r0 - i0:r1 - i0, c0 - j0:c1 - j0] = b[r0 - oi:r1 - oi, c0 - oj:c1 - oj]
    return out


# --- the network ----------------------------------------------------------------------------------------------------

def features(coarse):
    """The 3 features TerrainSR sees of its 100 m cells (tensor [1, 1, h, w]): height over the 900 m mean, slopes."""
    import torch
    from torch.nn import functional as F

    local = F.avg_pool2d(F.pad(coarse, (4,) * 4, mode="replicate"), 9, stride=1)
    q = F.pad(coarse, (1,) * 4, mode="replicate")
    gx = (q[..., 1:-1, 2:] - q[..., 1:-1, :-2]) / 200
    gy = (q[..., 2:, 1:-1] - q[..., :-2, 1:-1]) / 200
    return torch.cat([(coarse - local) / 50, gx * 5, gy * 5], 1)


def hash_noise(y0: int, x0: int, h: int, w: int, seed: int, ch: int = 8) -> np.ndarray:
    """N(0, 1) noise of a global grid (TerrainSR's hash_noise): the same at the same place whatever the window."""
    if _noise is None:
        return hash_noise_np(y0, x0, h, w, seed, ch)
    out = np.empty((1, ch, h, w), dtype=np.float32)
    _noise(y0, x0, seed, out)
    return out


try:
    from numba import njit
except Exception:  # pragma: no cover - numba ships with the pipeline's dependencies
    _noise = None
else:
    @njit(cache=True, nogil=True, inline="always")
    def _mix(v):
        v = v & np.uint64(0xFFFFFFFF)
        v = ((v ^ (v >> np.uint64(16))) * np.uint64(0x45D9F3B)) & np.uint64(0xFFFFFFFF)
        v = ((v ^ (v >> np.uint64(16))) * np.uint64(0x45D9F3B)) & np.uint64(0xFFFFFFFF)
        return v ^ (v >> np.uint64(16))

    @njit(cache=True, nogil=True)
    def _noise(y0, x0, seed, out):
        low = np.uint64(0xFFFFFF)
        for c in range(out.shape[1]):
            word = np.uint64(np.int64(seed) * np.int64(0x85EBCA6B) + np.int64(c) * np.int64(0xC2B2AE35))
            for x in range(out.shape[3]):
                kx = _mix(np.uint64(np.int64(x0 + x)) * np.uint64(0x9E3779B1) + word)
                for y in range(out.shape[2]):
                    k = _mix(kx ^ (np.uint64(np.int64(y0 + y)) & np.uint64(0xFFFFFFFF)))
                    u1 = (np.float64(_mix(k) & low) + 1.0) / 16777217.0
                    u2 = np.float64(_mix(k ^ np.uint64(0x68E31DA4)) & low) / 16777216.0
                    out[0, c, y, x] = np.sqrt(-2.0 * np.log(u1)) * np.cos(2.0 * np.pi * u2)


def hash_noise_np(y0: int, x0: int, h: int, w: int, seed: int, ch: int = 8) -> np.ndarray:
    """hash_noise without numba: the same numbers, slower."""
    m = np.uint64(0xFFFFFFFF)
    mul = np.uint64(0x45D9F3B)
    s16 = np.uint64(16)

    def mix(v):
        v = v & m
        v = ((v ^ (v >> s16)) * mul) & m
        v = ((v ^ (v >> s16)) * mul) & m
        return v ^ (v >> s16)

    ys = np.arange(y0, y0 + h, dtype=np.int64).astype(np.uint64)[:, None] & m
    xs = np.arange(x0, x0 + w, dtype=np.int64).astype(np.uint64)[None, :]
    out = np.empty((ch, h, w), dtype=np.float32)
    with np.errstate(over="ignore"):
        for c in range(ch):
            k = mix(mix(xs * np.uint64(0x9E3779B1) + np.uint64((seed * 0x85EBCA6B + c * 0xC2B2AE35) & 0xFFFFFFFFFFFFFFFF)) ^ ys)
            u1 = ((mix(k) & np.uint64(0xFFFFFF)).astype(np.float64) + 1) / (2 ** 24 + 1)
            u2 = (mix(k ^ np.uint64(0x68E31DA4)) & np.uint64(0xFFFFFF)).astype(np.float64) / 2 ** 24
            out[c] = np.sqrt(-2 * np.log(u1)) * np.cos(2 * np.pi * u2)
    return out[None]


class Net:
    """TerrainSR's denoiser and decoder in ONNX Runtime."""

    def __init__(self, provider: str):
        from . import backend_onnx

        t = time.perf_counter()
        src = models.extra_dir("terrainsr")
        OrtNet = backend_onnx._ort_net_class()
        self.step = OrtNet("terrainsr_step", backend_onnx.make_session(src / "onnx/step-tile.onnx", provider))
        self.decoder = OrtNet("terrainsr_decoder", backend_onnx.make_session(_decoder(src), provider))
        self.coef = json.loads((src / "onnx/schedule.json").read_text())["coef"]
        stats = json.loads((src / "weights/latent_stats.json").read_text())["f5c8"]
        self.mean = np.array(stats["mean"], np.float32).reshape(1, -1, 1, 1)
        self.std = np.array(stats["std"], np.float32).reshape(1, -1, 1, 1)
        self.seconds = time.perf_counter() - t

    @staticmethod
    def _run(net, **feeds):
        return net._run([feeds[name] for name, _ in net.inputs])

    def __call__(self, ground: np.ndarray, u: int, v: int, seed: int, spacing: float) -> np.ndarray:
        """3 m heights (m) of the unit's decoder window, (DECODE * FACTOR)^2, from its window of 30 m ground."""
        import torch
        from torch.nn import functional as F

        k = CELL_M / spacing  # heights scaled as the cells are: the slopes stay
        base = float(ground.mean())
        c = torch.from_numpy((ground - base) * np.float32(k))[None, None]
        i0, j0 = origin(u, v)
        f = F.interpolate(features(c), scale_factor=2, mode="bilinear", align_corners=False)
        cond = torch.cat([f, torch.full((1, 25, 2 * CELLS, 2 * CELLS), -1.0)], 1).numpy()  # 25 water sub-cells: dry
        x = hash_noise(2 * (i0 - EDGE), 2 * (j0 - EDGE), 2 * CELLS, 2 * CELLS, seed)
        for coef in self.coef:
            x = self._run(self.step, x=x, cond=cond, coef=np.array(coef, np.float32))
        a = EDGE - HALO
        z = x[..., 2 * a:2 * (a + DECODE), 2 * a:2 * (a + DECODE)].astype(np.float32) * self.std + self.mean
        c = c[..., a:a + DECODE, a:a + DECODE].contiguous()
        side = DECODE * FACTOR
        add = self._run(self.decoder, latent=z, coarse=c.numpy(), water=np.zeros((1, 1, side, side), np.float32))
        up = F.interpolate(c, scale_factor=FACTOR, mode="bicubic", align_corners=False).numpy()
        return (add.astype(np.float32) + up)[0, 0] / np.float32(k) + np.float32(base)


def _decoder(src):
    """decoder.onnx without its last step, the cubic enlargement of the input added to the output: DirectML has none, so it ran
    on the CPU between two copies (0.8 s); Net does it instead (0.03 s)."""
    folder = SERVER_ROOT / ".cache" / "onnx" / ("terrainsr-" + models.EXTRAS["terrainsr"][1]["onnx/decoder.onnx"][1][:8])
    path = folder / "decoder.nocubic.onnx"
    if path.exists():
        return path
    import onnx
    from onnx import helper

    m = onnx.load(str(src / "onnx/decoder.onnx"))
    g = m.graph
    cubic = [n for n in g.node if n.op_type == "Resize" and any(a.name == "mode" and a.s == b"cubic" for a in n.attribute)]
    users = [n for n in g.node if cubic and cubic[0].output[0] in n.input]
    if len(cubic) != 1 or len(users) != 1 or users[0].op_type != "Add":
        raise RuntimeError("terrainsr decoder.onnx is not the expected network")
    add = users[0]
    rest = [i for i in add.input if i != cubic[0].output[0]][0]
    g.node.remove(add)
    g.node.remove(cubic[0])
    g.node.append(helper.make_node("Identity", [rest], [add.output[0]]))
    onnx.checker.check_model(m)
    folder.mkdir(parents=True, exist_ok=True)
    onnx.save(m, str(path.with_suffix(".tmp")))
    path.with_suffix(".tmp").replace(path)
    return path


# --- the unit's heights ---------------------------------------------------------------------------------------------

def mesh(ground: np.ndarray) -> np.ndarray:
    """The surface the game draws from 30 m samples, at the fine samples: each cell is two triangles split from its south-west
    to its north-east corner. ground (n + 1)^2, rows north to south -> (n * SUB + 1)^2."""
    n = ground.shape[0] - 1
    k = np.arange(n * SUB + 1)
    c = np.minimum(k // SUB, n - 1)
    t = (k - c * SUB) / SUB
    r, v = c[:, None], t[:, None]
    q, w = c[None, :], t[None, :]
    g = ground.astype(np.float64)
    nw, ne, sw, se = g[r, q], g[r, q + 1], g[r + 1, q], g[r + 1, q + 1]
    return np.where(v + w <= 1, nw + w * (ne - nw) + v * (sw - nw), se + (1 - w) * (sw - se) + (1 - v) * (ne - se))


def _sample_axis() -> tuple[np.ndarray, np.ndarray]:
    """Index and fraction of the fine samples along the decoder window's 3 m samples (centred in their tenths of a cell)."""
    p = (HALO + np.arange(SAMPLES) / SUB + 0.5) * FACTOR - 0.5
    k = np.floor(p).astype(int)
    return k, p - k


class Unit:
    """The 30 m ground of a unit's window and the water on it, as the fine ground needs them. levels: the water levels over the window
    (0 = the sea); rivers: {block: (its rivers, valleys.unpack_lines; its heights)}."""

    def __init__(self, ground: np.ndarray, levels: np.ndarray, rivers: dict, u: int, v: int, spacing: float, seed: int = 0,
                 vertical: float = 1.0):
        self.u, self.v, self.spacing, self.vertical = u, v, spacing, vertical
        i0, j0 = origin(u, v)
        self.levels = levels
        self.seed = seed
        curves, straight = [], []
        for (bi, bj), (a, h) in sorted(rivers.items()):
            o = blocks.origin(bi, bj)
            curves.append(fineriver.courses(a, h, *o, spacing, seed, vertical))
            straight.append(fineriver.straight(a, *o))
        none = [np.zeros((0, fineriver.COLUMNS))]
        self.curves = np.concatenate(curves + none)
        old = fineriver.Field(np.concatenate(straight + none), i0 - EDGE, j0 - EDGE, 1, CELLS, spacing, vertical)
        self.lake = fineriver.lakes(ground, levels, old)
        new = fineriver.Field(self.curves, i0 - EDGE, j0 - EDGE, 1, CELLS, spacing, vertical)
        self.ground = fineriver.without_rivers(ground, old, new, self.lake)  # what the network enlarges

    def river_bytes(self) -> bytes | None:
        """The rivers' curves in and near the unit, for the game (blocks.write_fine)."""
        lines = fineriver.lines_near(self.curves, *origin(self.u, self.v), UNIT)
        return valleys.pack_lines(lines, 1.0) if lines else None  # their levels are exaggerated already

    def field(self, sub: int) -> "fineriver.Field":
        return fineriver.Field(self.curves, *origin(self.u, self.v), sub, UNIT * sub + 1, self.spacing, self.vertical)


def _spline(cells: int, at: np.ndarray) -> np.ndarray:
    """The matrix that takes `cells` samples to the cubic spline through them at the places `at`."""
    from scipy import ndimage

    eye = np.eye(cells)
    return np.stack([ndimage.map_coordinates(row, [at], order=3, mode="nearest") for row in eye], 1).astype(np.float32)


@functools.lru_cache(maxsize=1)
def _enlarge():
    """(the window's 30 m samples, the decoder window's) -> the decoder window's 3 m samples along an axis; the grid's table."""
    at = (np.arange(DECODE * FACTOR) + 0.5) / FACTOR - 0.5
    table = json.loads((Path(__file__).parent / "terrainsr_grid.json").read_text())
    return _spline(CELLS, at + EDGE - HALO), _spline(DECODE, at), np.array([table["rows"], table["columns"]], np.float32)


def relief(ground: np.ndarray, fine: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """The smooth surface through the 30 m samples at the decoder window's 3 m samples, and what the network adds to it, without a
    mean in any cell."""
    big, small, _ = _enlarge()
    smooth = big @ (ground - ground.mean()) @ big.T + ground.mean()
    r = fine - smooth
    return smooth, r - small @ r.reshape(DECODE, FACTOR, DECODE, FACTOR).mean((1, 3)) @ small.T


def slopes(ground: np.ndarray, spacing: float) -> np.ndarray:
    """The decoder window's cells: m per cell southwards and eastwards, at most GRID_SLOPE."""
    a = slice(EDGE - HALO, EDGE - HALO + DECODE)
    g = np.stack([d[a, a] for d in np.gradient(ground)])
    return g * np.minimum(1.0, GRID_SLOPE * spacing / np.maximum(np.hypot(*g), 1e-6))


def without_grid(r: np.ndarray, slope: np.ndarray) -> np.ndarray:
    """The network's relief r without the pattern that repeats from cell to cell."""
    from scipy import ndimage

    c = r.reshape(DECODE, FACTOR, DECODE, FACTOR).transpose(1, 3, 0, 2)  # one picture of the window per place in a cell
    c = c - np.tensordot(_enlarge()[2], slope, (0, 0))
    c = c - ndimage.gaussian_filter(c, (0, 0, GRID_NEAR, GRID_NEAR), mode="nearest")
    return c.transpose(2, 0, 3, 1).reshape(r.shape)


def finish(unit: Unit, fine: np.ndarray | None, gully: bool = True):
    """A unit's ground from the network's 3 m heights (None: water everywhere, nothing to add): heights every 7.5 m and every 15 m, and
    the water levels every 15 m (None: the plain sea level). gully: with gullies down the smooth valley sides (gullies.py)."""
    from scipy import ndimage

    ground = unit.ground
    s = ndimage.map_coordinates(ground, np.meshgrid(*[EDGE + np.arange(SAMPLES) / SUB] * 2, indexing="ij"), order=3, mode="nearest")
    if fine is not None:
        smooth, r = relief(ground, fine)
        r = without_grid(r, slopes(ground, unit.spacing))
        fine = smooth + r
        fine = ndimage.gaussian_filter(fine, 1.3, mode="nearest")  # 3 m samples read every 7.5 m
        k, t = _sample_axis()
        rows = fine[k] * (1 - t)[:, None] + fine[k + 1] * t[:, None]
        detail = rows[:, k] * (1 - t)[None, :] + rows[:, k + 1] * t[None, :]
        weight = detail_weight(unit.lake)
        s = s + weight * (detail - s)
    # No spikes: within the heights of the 30 m samples around.
    a = slice(EDGE, EDGE + UNIT + 1)
    lo, hi = (mesh(f(ground, 3, mode="nearest")[a, a]) for f in (ndimage.minimum_filter, ndimage.maximum_filter))
    s = np.clip(s, lo - SPIKE, hi + SPIKE)

    at = [np.rint(EDGE + np.arange(SAMPLES) / SUB).astype(int)] * 2
    beside = ndimage.binary_dilation(unit.lake, np.ones((3, 3)))[np.ix_(*at)]
    half = slice(None, None, 2)
    rivers, wide = unit.field(SUB), unit.field(SUB // 2)
    s15 = s[half, half]
    if gully and fine is not None:
        far = np.where(np.isfinite(rivers.dist), np.clip(rivers.dist / (GULLY_END * unit.spacing), 0.0, 1.0), 1.0)
        c = HALO + np.arange(SAMPLES) / SUB  # cells are centred on the 30 m samples
        sides = ndimage.map_coordinates(gullies.smooth_sides(r, FACTOR), np.meshgrid(c, c, indexing="ij"), order=1, mode="nearest")
        cut = gullies.carve(ground, weight * far * sides, *origin(unit.u, unit.v), EDGE, SUB, unit.spacing, unit.seed, unit.vertical)
        s = s + cut[0] + cut[1]
        s15 = s15 + cut[0][half, half]  # the narrow ones are too fine for 15 m
    h = rivers.carve(s, beside)
    h15 = wide.carve(s15, beside[half, half])
    return h.astype(np.float32), h15.astype(np.float32), _levels(unit, h, h15, wide, at[0][half])


def _levels(unit: Unit, fine: np.ndarray, h: np.ndarray, wide, at: np.ndarray) -> np.ndarray | None:
    from scipy import ndimage

    lv = np.where(unit.lake & (unit.levels != 0.0), unit.levels, -np.inf)
    lake = ndimage.grey_dilation(lv, size=3)[np.ix_(at, at)]
    sea = ndimage.binary_dilation(unit.lake & (unit.levels == 0.0), np.ones((3, 3)))[np.ix_(at, at)]
    inland = (h < 0.0) & ~sea  # detail may dip below 0 in low land too
    around = np.minimum(ndimage.grey_erosion(fine, size=5)[::2, ::2], ndimage.grey_erosion(h, size=3))
    return fineriver.levels(np.stack([around, h]), wide, np.where(np.isfinite(lake), lake, np.nan), inland)


def detail_weight(w: np.ndarray) -> np.ndarray:
    """0 within NEAR px of a lake or the sea (w: their samples in the window), 1 from FAR px on, at the unit's fine samples."""
    from scipy import ndimage

    if not w.any():
        return np.ones((SAMPLES, SAMPLES))
    d = ndimage.distance_transform_edt(~w)
    k = np.arange(SAMPLES) / SUB + EDGE
    i = np.floor(k).astype(int)
    t = k - i
    rows = d[i] * (1 - t)[:, None] + d[i + 1] * t[:, None]
    d = rows[:, i] * (1 - t)[None, :] + rows[:, i + 1] * t[None, :]
    x = np.clip((d - NEAR) / (FAR - NEAR), 0.0, 1.0)
    return x * x * (3 - 2 * x)


def needs_net(unit: Unit) -> bool:
    return bool((detail_weight(unit.lake) > 0).any())


def lean(h: np.ndarray, read, u: int, v: int) -> float:
    """Makes the unit's edges those of the neighbours that are written already (read(u, v) -> heights or None). Changes h in
    place; returns the largest difference there was (m)."""
    n = len(h) - 1
    ramp = np.clip(1.0 - np.arange(n + 1) / (LEAN * n / (SAMPLES - 1)), 0.0, 1.0)
    worst = 0.0
    # Corners first (a diagonal neighbour may be the only one there); then an edge's difference is 0 at both its ends.
    for du, dv in ((-1, -1), (-1, 1), (1, -1), (1, 1)):
        o = read(u + du, v + dv)
        if o is None:
            continue
        r, c = (0 if du < 0 else n), (0 if dv < 0 else n)
        d = float(o[n - r, n - c]) - float(h[r, c])
        worst = max(worst, abs(d))
        h += (d * (ramp if du < 0 else ramp[::-1])[:, None] * (ramp if dv < 0 else ramp[::-1])[None, :]).astype(np.float32)
        h[r, c] = o[n - r, n - c]
    edges = []
    for du, dv in ((-1, 0), (1, 0), (0, -1), (0, 1)):
        o = read(u + du, v + dv)
        if o is None:
            continue
        e = (o[n] if du < 0 else o[0]) if du else (o[:, n] if dv < 0 else o[:, 0])
        edges.append((du, dv, e))
        # A corner only this neighbour knows: carried along the crossing edge, as above.
        for end in (0, n):
            at = ((0 if du < 0 else n), end) if du else (end, (0 if dv < 0 else n))
            d = float(e[end]) - float(h[at])
            if d != 0.0:
                worst = max(worst, abs(d))
                rr = ramp if at[0] == 0 else ramp[::-1]
                cc = ramp if at[1] == 0 else ramp[::-1]
                h += (d * rr[:, None] * cc[None, :]).astype(np.float32)
                h[at] = e[end]
    for du, dv, e in edges:
        r = (ramp if (du or dv) < 0 else ramp[::-1])
        line = (h[0] if du < 0 else h[n]) if du else (h[:, 0] if dv < 0 else h[:, n])
        d = e - line
        worst = max(worst, float(np.abs(d).max()))
        h += (r[:, None] * d[None, :] if du else d[:, None] * r[None, :]).astype(np.float32)
    for du, dv, e in edges:
        if du:
            h[0 if du < 0 else n] = e
        else:
            h[:, 0 if dv < 0 else n] = e
    return worst


def near_tiles(x: float, z: float, radius: float, spacing: float) -> list[tuple[int, int]]:
    """The units of the 30 m tiles (2 x 2 units) within radius (m) of a world point, nearest tile first."""
    return [(2 * i + a, 2 * j + b) for i, j in near(x, z, radius, spacing, 2 * UNIT) for a in (0, 1) for b in (0, 1)]


def near(x: float, z: float, radius: float, spacing: float, px: int = UNIT) -> list[tuple[int, int]]:
    """Units (or squares of px native px) within radius (m) of a world point, nearest first."""
    size = px * spacing
    half = blocks.BLOCK // 2 * spacing
    out = []
    n = int(radius // size) + 1
    cu, cv = int((-z + half) // size), int((x + half) // size)
    for u in range(cu - n, cu + n + 1):
        for v in range(cv - n, cv + n + 1):
            z1, x0 = half - u * size, v * size - half
            dx = max(0.0, x0 - x, x - (x0 + size))
            dz = max(0.0, (z1 - size) - z, z - z1)
            d = (dx * dx + dz * dz) ** 0.5
            if d <= radius:
                out.append((d, u, v))
    return [(u, v) for _, u, v in sorted(out)]
