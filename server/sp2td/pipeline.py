"""The world layout on top of terrain-diffusion: tectonics and climate as conditioning, lakes kept under water, and the
shape sliders.

- TdWorldPipeline (a WorldPipeline) replaces the Perlin conditioning map with Tectonics + climate, scales the coarse
  map's relief channel by the tectonic setting (relief.py) and the rock (geology.py), and pulls the coarse map toward
  water inside the lakes, so the model draws real lake beds and shores.
- Layout.finish_block / finish_grid apply what is left on the final heights: the rock relief (blocks only), vertical
  exaggeration, then the lake cap (which guarantees no land in the reserved zones whatever the model did).

Coordinates: native pixel (i, j) is at game X = j * spacing, Z = -i * spacing (spacing = 30 m * horizontal scale);
a coarse cell is CELL_PX native pixels.
"""
from __future__ import annotations

import functools
import threading
from collections import OrderedDict

import numpy as np

from .climate import Climate
from .geology import PAD as ROCK_PAD, Geology
from .lake import LakeField
from . import blocks, drainage, relief, valleys
from .fastnoise import fbm
from .noise import smoothstep
from .settings import WorldSettings
from .tectonics import Tectonics

CELL_CHUNK = 32  # coarse cells per side of a cached chunk of a per-cell field
CELL_CHUNKS = 1500  # chunks kept (an elevation chunk is 8 KB)
CELL_PX = 256  # native pixels per coarse cell (latent compression 8 x 32)


class Layout:
    """Everything a world's settings decide outside the neural networks."""

    def __init__(self, seed: int, settings: WorldSettings):
        self.seed = int(seed) & 0x7FFFFFFF
        self.s = settings
        self.tect = Tectonics(seed, settings)
        self.lake = LakeField(seed, settings, self.tect)
        self.spacing = settings.spacing
        self._cells = OrderedDict()  # (kind, A, B) -> CELL_CHUNK^2 cells of a field, see _cell_window
        self._cells_lock = threading.Lock()
        self.climate = Climate(self)
        self.geology = Geology(self)

    # --- conditioning --------------------------------------------------------------------------------------------

    def cell_centres_km(self, ci0: int, ci1: int, cj0: int, cj1: int):
        cs = CELL_PX * self.spacing / 1000.0
        xk = (cj0 + np.arange(cj1 - cj0, dtype=np.float64) + 0.5)[None, :] * cs
        zk = -(ci0 + np.arange(ci1 - ci0, dtype=np.float64) + 0.5)[:, None] * cs
        return np.broadcast_arrays(xk, zk)

    def conditioning(self, raw: np.ndarray, ci0: int, ci1: int, cj0: int, cj1: int, finalize) -> np.ndarray:
        """The coarse model's conditioning stack (5, h, w), before the signed square root of the elevation: the raw
        Perlin stack with the tectonic elevation and the world's climate, through terrain-diffusion's finalize."""
        raw, state = self._conditioning_raw(raw, ci0, ci1, cj0, cj1)
        cond = np.asarray(finalize(raw), dtype=np.float32)
        return self.climate.adjust_final(cond, raw, state)

    def conditioning_raw(self, raw: np.ndarray, ci0: int, ci1: int, cj0: int, cj1: int) -> np.ndarray:
        return self._conditioning_raw(raw, ci0, ci1, cj0, cj1)[0]

    def _conditioning_raw(self, raw: np.ndarray, ci0: int, ci1: int, cj0: int, cj1: int):
        """Replaces the Perlin elevation of a raw conditioning stack (5, h, w) by the tectonic one and adjusts the
        climate: the geography and the latitude zones (climate.py), temperature offset, humidity, orographic rain from
        the prevailing wind."""
        xk, zk = self.cell_centres_km(ci0, ci1, cj0, cj1)
        ci = (ci0 + np.arange(ci1 - ci0))[:, None] * np.ones((1, cj1 - cj0), dtype=np.int64)
        cj = (cj0 + np.arange(cj1 - cj0))[None, :] * np.ones((ci1 - ci0, 1), dtype=np.int64)
        elev = self.cell_elevation(ci0, ci1, cj0, cj1)

        P = self.s.plate_size_km
        dtype = raw.dtype
        raw = raw.astype(np.float64, copy=True)
        raw[0] = elev
        state = self.climate.adjust_raw(raw, ci, cj, zk)
        raw[1] = raw[1] + self.s.temperature_offset_c + 4.0 * fbm(xk / P, zk / P, self.seed, 60, 3)

        # Orographic rain: wind going up a slope rains, the lee of high ground is dry (each wind by its weight).
        here = np.maximum(elev, 0.0)
        wet = np.zeros_like(here)
        for ux, uz, weight in self.climate.winds(zk):
            weight = np.broadcast_to(np.asarray(weight, dtype=np.float64), here.shape)
            sel = weight > 1e-3
            if not sel.any():
                continue
            ri, rj, h0 = ci[sel], cj[sel], here[sel]
            upwind30 = np.maximum(self._elevation_off(ri, rj, 30.0 * ux, 30.0 * uz), 0.0)
            rise = np.clip((h0 - upwind30) / 1500.0, -1.0, 1.0)
            shadow = np.zeros_like(h0)
            for dist in (50.0, 100.0, 170.0, 260.0):
                up = self._elevation_off(ri, rj, dist * ux, dist * uz)
                shadow = np.maximum(shadow, up - h0 - 300.0)
            wet[sel] += weight[sel] * np.clip(1.0 + 0.6 * rise, 0.4, 1.8) * np.exp(-np.maximum(shadow, 0.0) / 1800.0)
        raw[3] = np.clip(raw[3] * self.s.humidity * wet, 0.0, 9000.0)
        return raw.astype(dtype, copy=False), state

    # The conditioning asks for the same cells many times (overlapping coarse tiles, the rain's upwind samples, the
    # geology and the relief of the same cells) and one tectonic evaluation costs ~10-30 us, so per-cell fields are
    # cached in aligned chunks. A chunk is a function of the world, so nothing depends on what was asked before.

    def _cell_window(self, kind: str, i0: int, i1: int, j0: int, j1: int) -> np.ndarray:
        n = CELL_CHUNK
        out = None
        for A in range(i0 // n, (i1 - 1) // n + 1):
            for B in range(j0 // n, (j1 - 1) // n + 1):
                c = self._cell_chunk(kind, A, B)
                if out is None:
                    out = np.empty((i1 - i0, j1 - j0) + c.shape[2:], dtype=c.dtype)
                a0, a1 = max(i0, A * n), min(i1, A * n + n)
                b0, b1 = max(j0, B * n), min(j1, B * n + n)
                out[a0 - i0:a1 - i0, b0 - j0:b1 - j0] = c[a0 - A * n:a1 - A * n, b0 - B * n:b1 - B * n]
        return out

    def _cell_chunk(self, kind: str, A: int, B: int) -> np.ndarray:
        key = (kind, A, B)
        with self._cells_lock:
            got = self._cells.get(key)
            if got is not None:
                self._cells.move_to_end(key)
                return got
        n = CELL_CHUNK
        if kind == "elev":
            r = np.arange(n, dtype=np.int64)
            ci, cj = np.broadcast_arrays((A * n + r)[:, None], (B * n + r)[None, :])
            out = self.conditioning_elevation(ci, cj)
        else:  # the border each cell belongs to: relief.classify's group and distance, and the distance in game km
            xk, zk = self.cell_centres_km(A * n, A * n + n, B * n, B * n + n)
            view = self.tect.plates_view(xk, zk)
            group, dist = relief.table().classify(view, self.tect.k * self.tect.g)
            out = np.stack([np.asarray(group, dtype=np.float64), dist, view["border_km"]], axis=-1)
        with self._cells_lock:
            self._cells[key] = out
            while len(self._cells) > CELL_CHUNKS:
                self._cells.popitem(last=False)
        return out

    def cell_elevation(self, ci0: int, ci1: int, cj0: int, cj1: int) -> np.ndarray:
        """conditioning_elevation of the cells [ci0, ci1) x [cj0, cj1), cached."""
        return self._cell_window("elev", int(ci0), int(ci1), int(cj0), int(cj1))

    def cell_borders(self, ci0: int, ci1: int, cj0: int, cj1: int):
        """(group, distance, border_km) of the cells [ci0, ci1) x [cj0, cj1): relief.classify's two, and the distance
        to the nearest plate border in game km. Cached."""
        w = self._cell_window("border", int(ci0), int(ci1), int(cj0), int(cj1))
        return w[..., 0].astype(np.int64), w[..., 1], w[..., 2]

    def _elevation_off(self, ci: np.ndarray, cj: np.ndarray, dx_km: float, dz_km: float) -> np.ndarray:
        """The elevation dx_km east and dz_km north of cells (ci, cj), bilinear between cell centres."""
        cs = CELL_PX * self.spacing / 1000.0
        fi, fj = -dz_km / cs, dx_km / cs
        a, b = int(np.floor(fi)), int(np.floor(fj))
        ta, tb = fi - a, fj - b
        i0, j0 = int(ci.min()) + a, int(cj.min()) + b
        e = self.cell_elevation(i0, int(ci.max()) + a + 2, j0, int(cj.max()) + b + 2)
        r, c = ci + a - i0, cj + b - j0
        return ((e[r, c] * (1 - tb) + e[r, c + 1] * tb) * (1 - ta)
                + (e[r + 1, c] * (1 - tb) + e[r + 1, c + 1] * tb) * ta)

    def conditioning_elevation(self, ci: np.ndarray, cj: np.ndarray) -> np.ndarray:
        """Elevation channel the coarse model is conditioned on (m, before the signed square root and before the
        vertical exaggeration), at coarse cells (ci, cj): the tectonic map, pulled under water inside the lakes.
        The in-game map shows exactly this ("Model input" layer)."""
        ci = np.asarray(ci, dtype=np.int64)
        cj = np.asarray(cj, dtype=np.int64)
        cs = CELL_PX * self.spacing / 1000.0
        elev = self.tect.elevation((cj + 0.5) * cs, -(ci + 0.5) * cs)
        frac, inside = self.lake.water_fraction_cells(ci, cj, CELL_PX)
        if frac.any():
            target = -(300.0 + np.minimum(1200.0, 0.05 * inside))
            elev = elev + (np.minimum(elev, target) - elev) * smoothstep(0.15, 0.6, frac)
        return elev

    def relief_coarse(self, sample: np.ndarray, ci0: int, cj0: int) -> np.ndarray | None:
        """The coarse output's p5 channel (channel 1, signed sqrt) with the relief (channel 0 - channel 1) scaled by the
        tectonic setting and the rock of each cell, or None when the world turns that off."""
        s = float(self.s.relief_strength)
        if s <= 0.0:
            return None
        h, w = sample.shape[-2:]
        tab = relief.table()
        group, dist, _ = self.cell_borders(ci0, ci0 + h, cj0, cj0 + w)
        lr = tab.log_ratio(group, dist, sample[0])
        rock = self.geology.coarse_classes(ci0, ci0 + h, cj0, cj0 + w)
        lr = lr + self.geology.tab.relief_log_ratio(rock, np.sign(sample[0]) * sample[0] ** 2)
        lr = np.clip(lr, -1.6, 1.6)  # border x rock: x0.2 .. x5
        r = np.maximum(sample[0] - sample[1], 0.0)
        return sample[0] - r * np.exp(s * lr)

    def pull_coarse(self, sample: np.ndarray, ci0: int, cj0: int) -> np.ndarray | None:
        """Coarse output (channels 0 and 1 in sqrt-elevation space) pulled under water inside the lakes. Returns the
        delta to add to both channels, or None when the tile is far from every lake."""
        h, w = sample.shape[-2:]
        frac, inside = self.lake.water_fraction(ci0, ci0 + h, cj0, cj0 + w, CELL_PX)
        if not frac.any():
            return None
        depth = 150.0 + np.minimum(1200.0, 0.03 * inside)
        target = -np.sqrt(depth)
        s0 = sample[0]
        pulled = s0 + (np.minimum(s0, target) - s0) * smoothstep(0.2, 0.7, frac)
        return pulled - s0

    # --- final heights -------------------------------------------------------------------------------------------

    @property
    def block_pad(self) -> int:
        """Samples of the neighbours finish_block needs around a block (the rock relief sees slopes across edges)."""
        return ROCK_PAD if self.geology.strength > 0.0 else 0

    def finish_block(self, elev: np.ndarray, i0: int, j0: int, pad: int = 0) -> np.ndarray:
        """Rock relief, vertical exaggeration and the lake cap on a block of native samples starting at native pixel
        (i0, j0); elev may carry `pad` samples of the neighbours on each side (block_pad), which are cut off."""
        if pad:
            inner = elev[pad:-pad, pad:-pad]
            if pad == ROCK_PAD:
                inner = inner + self.geology.rock_relief(elev, i0 - pad, j0 - pad, self.spacing)
            elev = inner
        out = elev.astype(np.float32, copy=True)
        if self.s.vertical_exaggeration != 1.0:
            out *= np.float32(self.s.vertical_exaggeration)
        if not self.lake.empty:
            out = self.lake.apply_block(out, i0, j0)
        return out

    def finish_grid(self, elev: np.ndarray, i0: int, j0: int, step: int, bp: dict | None = None) -> np.ndarray:
        """Same for a grid of samples every `step` native px (the low-resolution grids); bp: the region's plan around the
        block (valleys.block_plan), whose lakes get their beds (rivers are not carved here)."""
        out = elev.astype(np.float32, copy=True)
        if bp is not None:
            valleys.lakes_on_grid(out, bp, step)
        if self.s.vertical_exaggeration != 1.0:
            out *= np.float32(self.s.vertical_exaggeration)
        if not self.lake.empty:
            out = self.lake.apply_grid(out, i0, j0, step)
        return out

    def plan_ground(self, elev: np.ndarray, i0: int, j0: int) -> np.ndarray:
        """The 240 m ground the rivers are planned on (drainage.py), before the vertical exaggeration: elev = the model's
        30 m heights from native pixel (i0, j0) on, capped by the reserved lakes."""
        return drainage.cell_floor(self.plain_ground(elev, i0, j0))

    def plain_ground(self, elev: np.ndarray, i0: int, j0: int) -> np.ndarray:
        """The model's 30 m heights capped by the reserved lakes, before the vertical exaggeration."""
        out = elev.astype(np.float32, copy=True)
        if not self.lake.empty:
            v = np.float32(self.s.vertical_exaggeration)
            out = self.lake.apply_block(out * v, i0, j0) / v
        return out

    def finish_block_water(self, elev: np.ndarray, i0: int, j0: int, pad: int, bp: dict, gates):
        """finish_block with the rivers and lakes of the region's plan (bp: valleys.block_plan) carved in after the rock
        relief. Returns (heights, Crest water levels or None, rivers as bytes or None, carving info)."""
        if pad:
            inner = elev[pad:-pad, pad:-pad]
            if pad == ROCK_PAD:
                inner = inner + self.geology.rock_relief(elev, i0 - pad, j0 - pad, self.spacing)
            elev = inner
        v = np.float32(self.s.vertical_exaggeration)
        h = elev.astype(np.float32, copy=True)
        if not self.lake.empty:  # before the carving, as the plan's ground
            h = (self.lake.apply_block(h * v, i0, j0) / v).astype(np.float32)
        c = valleys.carve(h, bp, gates, self.spacing, self.seed)
        out = c["height"] * v
        if not self.lake.empty:
            out = self.lake.apply_block(out, i0, j0)
        out = out.astype(np.float32)
        water = np.where(np.isfinite(c["lakes"]), c["lakes"], c["river"]) * v
        levels = valleys.level_map(out, water, c["inland"])
        every = None
        if np.isfinite(c["rivers"]).any() and not np.array_equal(np.isfinite(c["rivers"]), np.isfinite(c["river"])):
            water = np.where(np.isfinite(c["lakes"]), c["lakes"], c["rivers"]) * v
            every = valleys.level_map(out, water, c["inland"])
        lines = valleys.pack_lines(c["lines"], float(v)) if c["lines"] else None
        return out, levels, every, lines, c["info"]


@functools.lru_cache(maxsize=None)
def make_pipeline_class():
    """TdWorldPipeline, built on first use (terrain_diffusion is imported lazily, after backend_torch set sys.path)."""
    import torch
    from terrain_diffusion.inference.world_pipeline import WorldPipeline

    class TdWorldPipeline(WorldPipeline):
        layout: Layout | None = None

        def _conditioning_model_input(self, ci0, ci1, cj0, cj1):
            if self.layout is None or self._has_custom_conditioning_imports():
                return super()._conditioning_model_input(ci0, ci1, cj0, cj1)
            raw = self._sample_raw_conditioning(ci0, ci1, cj0, cj1)
            cond = self.layout.conditioning(raw, ci0, ci1, cj0, cj1, self.synthetic_map_factory.finalize)
            cond[0] = np.sign(cond[0]) * np.sqrt(np.abs(cond[0]))
            return torch.from_numpy(cond).float()

        def _coarse_inference(self, ctx, scheduler, weight_window, t_cond, cond_inputs, pool_size=1):
            out = super()._coarse_inference(ctx, scheduler, weight_window, t_cond, cond_inputs, pool_size)
            if self.layout is None:
                return out
            tile_stride = 64 - 16
            _, i, j = ctx
            ci0 = i * (tile_stride // pool_size)
            cj0 = j * (tile_stride // pool_size)
            weight = out[-1].numpy().astype(np.float64)
            sample = out[:-1].numpy().astype(np.float64) / np.maximum(weight, 1e-6)[None]
            p5 = self.layout.relief_coarse(sample, ci0, cj0)
            delta = None if self.layout.lake.empty else self.layout.pull_coarse(sample, ci0, cj0)
            if p5 is None and delta is None:
                return out
            if p5 is not None:
                sample[1] = p5
            if delta is not None:  # the lakes move both channels: their relief stays the model's
                sample[0] += delta
                sample[1] += delta
            out = out.clone()
            out[:2] = torch.from_numpy((sample[:2] * weight[None]).astype(np.float32))
            return out

    return TdWorldPipeline
