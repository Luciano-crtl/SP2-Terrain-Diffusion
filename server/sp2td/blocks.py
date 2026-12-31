"""Blocks: the unit the server generates, caches on disk and hands to the game.

A block is (BLOCK + 1)^2 elevation samples at the model's native spacing (30 m), centred on block coordinates
(bi, bj): rows i = bi*BLOCK - BLOCK/2 ... +BLOCK/2, columns j likewise. Neighbouring blocks share their edge row/column,
so tiles cut from them meet exactly. The spawn sits at the centre of block (0, 0).

World coordinates (Unity, metres): X = j * spacing, Z = -i * spacing (row i grows southwards).

Files, in <world folder>/blocks:
    key.json        what generated them (seed, model, decoder tiling); blocks of another key are deleted on open
    b_<bi>_<bj>.f32 raw little-endian float32, (BLOCK+1)^2 values, row-major (north row first)
    l_<bi>_<bj>.f32 the low-resolution grid (LOWRES^2, every LOW_STEP px) from the latents, for blocks not decoded yet
    v_<bi>_<bj>.f32 the water level Crest should use at each sample of the block (valleys.level_map), written before the
                    block; v_<bi>_<bj>.none instead when that is the plain sea level everywhere
    w_<bi>_<bj>.f32 the same with the rivers too narrow to be seen from afar (valleys.CREST_WIDTH); only in blocks that
                    have some, and only right over the block's ground at full detail
    f_<u>_<v>.f32   fine ground near the aircraft (terrainsr.py: 7.5 m heights of a 128 px unit), made from the blocks
    o_<bi>_<bj>.f32 the block as generated, where an airfield (civ/airfields.py) was levelled in b_; air.txt: which plan's
    r_<bi>_<bj>.bin the block's rivers as lines (valleys.pack_lines), written before the block; missing = none
and <world folder>/spawn.json, the start point picked on land.
"""
from __future__ import annotations

import json
import os
import time
from pathlib import Path

import numpy as np

BLOCK = 512
SAMPLES = BLOCK + 1
FORMAT = "raw1"  # bump when what a block contains changes
LOW_STEP = 8  # native px between the samples of a block's low-resolution grid (240 m)
LOWRES = BLOCK // LOW_STEP + 1  # 65
FINE, HALF = 513, 257  # samples of a fine unit (terrainsr.py) every 7.5 m and every 15 m
FINE_UNIT = 128  # native px a fine unit covers
FINE_BYTES = 4 * (FINE * FINE + HALF * HALF)
FINE_VERSION = "5"  # bump when units come out different: only they are made again, not the blocks


def origin(bi: int, bj: int) -> tuple[int, int]:
    """Native pixel (i, j) of a block's first sample."""
    return bi * BLOCK - BLOCK // 2, bj * BLOCK - BLOCK // 2


def name(bi: int, bj: int) -> str:
    return f"b_{bi}_{bj}.f32"


def ring_order(radius: int) -> list[tuple[int, int]]:
    """Blocks within a square radius around (0, 0), nearest first."""
    cells = [(bi, bj) for bi in range(-radius, radius + 1) for bj in range(-radius, radius + 1)]
    return sorted(cells, key=lambda c: (c[0] ** 2 + c[1] ** 2, c))


def key_for(seed: int, decoder_tile: int, decoder_stride: int) -> dict:
    return {"format": FORMAT, "seed": int(seed), "decoderTile": int(decoder_tile), "decoderStride": int(decoder_stride),
            "block": BLOCK}


class BlockStore:
    """The blocks of one world on disk."""

    def __init__(self, world_folder: str | Path, key: dict, gullies: bool = True):
        self.world_folder = Path(world_folder)
        self.folder = self.world_folder / "blocks"
        self.key = key
        self.fine_version = FINE_VERSION + ("" if gullies else " without gullies")
        self.spawn_path = self.world_folder / "spawn.json"

    def open(self) -> int:
        """Makes the folder match the key. Returns how many stale files were removed."""
        self.folder.mkdir(parents=True, exist_ok=True)
        key_path = self.folder / "key.json"
        removed = 0
        stored = None
        if key_path.exists():
            try:
                stored = json.loads(key_path.read_text(encoding="utf-8"))
            except Exception:
                stored = None
        if stored != self.key:
            for f in (list(self.folder.glob("b_*.f32")) + list(self.folder.glob("l_*.f32"))
                      + list(self.folder.glob("v_*.f32")) + list(self.folder.glob("v_*.none"))
                      + list(self.folder.glob("w_*.f32")) + list(self.folder.glob("f_*.f32"))
                      + list(self.folder.glob("g_*.f32")) + list(self.folder.glob("r_*.bin"))
                      + list(self.folder.glob("c_*.bin")) + list(self.folder.glob("o_*.f32")) + list(self.folder.glob("x_*.bin"))):
                f.unlink()
                removed += 1
            if self.spawn_path.exists():
                self.spawn_path.unlink()
                removed += 1
            _write_atomic(key_path, json.dumps(self.key, indent=2).encode("utf-8"))
        version = self.folder / "fine.txt"
        if not version.exists() or version.read_text() != self.fine_version:
            for f in list(self.folder.glob("f_*.f32")) + list(self.folder.glob("g_*.f32")) + list(self.folder.glob("c_*.bin")):
                f.unlink()
                removed += 1
            _write_atomic(version, self.fine_version.encode())
        return removed

    # --- airfields: levelled in the blocks, which keep their generated ground beside them

    def original_path(self, bi: int, bj: int) -> Path:
        return self.folder / f"o_{bi}_{bj}.f32"

    def read_original(self, bi: int, bj: int) -> np.ndarray | None:
        """The generated ground of a levelled block, None without (or with a damaged) file."""
        try:
            data = self.original_path(bi, bj).read_bytes()
        except FileNotFoundError:
            return None
        return np.frombuffer(data, dtype="<f4").reshape(SAMPLES, SAMPLES) if len(data) == SAMPLES * SAMPLES * 4 else None

    def keep_airfields(self, digest: str) -> int:
        """The levelled blocks are those of the plan `digest`, or they get their generated ground back. Returns how many did."""
        path = self.folder / "air.txt"
        try:
            if path.read_text() == digest:
                return 0
        except OSError:
            pass
        back = list(self.folder.glob("o_*.f32"))
        for f in back:
            bi, bj = (int(k) for k in f.stem.split("_")[1:])
            self.drop_fine(bi * BLOCK - BLOCK // 2, bj * BLOCK - BLOCK // 2, BLOCK, BLOCK)
            if f.stat().st_size == SAMPLES * SAMPLES * 4:
                _replace(f, self.path(bi, bj))
            else:  # damaged: the block is made again
                self.path(bi, bj).unlink(missing_ok=True)
                f.unlink()
        for f in self.folder.glob("x_*.bin"):
            bi, bj = (int(k) for k in f.stem.split("_")[1:])
            self.drop_fine(bi * BLOCK - BLOCK // 2, bj * BLOCK - BLOCK // 2, BLOCK, BLOCK)
            self._write_waters(bi, bj, *self.read_original_water(bi, bj))
            f.unlink()
        _write_atomic(path, digest.encode())
        return len(back)

    # --- reservoirs (civ/dams.py): the water of a block with one, beside what it was

    def _waters(self, bi: int, bj: int) -> list:
        return [self.water_path(bi, bj), self.folder / f"w_{bi}_{bj}.f32", self.rivers_path(bi, bj)]

    def read_original_water(self, bi: int, bj: int) -> tuple:
        """The water a block was generated with: its levels (v_), those with every river (w_) and its rivers (r_, bytes); None for each it has not."""
        def grid(data):
            return np.frombuffer(data, dtype="<f4").reshape(SAMPLES, SAMPLES) if data is not None and len(data) == SAMPLES * SAMPLES * 4 else None
        try:
            data = (self.folder / f"x_{bi}_{bj}.bin").read_bytes()
            sizes, at, parts = np.frombuffer(data, "<i4", 3), 12, []
            for n in sizes.tolist():
                parts.append(data[at:at + n] if n >= 0 else None)
                at += max(n, 0)
        except FileNotFoundError:
            parts = [p.read_bytes() if p.exists() else None for p in self._waters(bi, bj)]
        return grid(parts[0]), grid(parts[1]), parts[2]

    def _write_waters(self, bi: int, bj: int, levels, every, rivers) -> None:
        self.write_water(bi, bj, levels)
        self.write_all_water(bi, bj, every)
        self.write_rivers(bi, bj, rivers)

    def write_flooded(self, bi: int, bj: int, levels, every, rivers) -> None:
        """A block's water with a reservoir in it. What it was goes first."""
        path = self.folder / f"x_{bi}_{bj}.bin"
        if not path.exists():
            parts = [p.read_bytes() if p.exists() else None for p in self._waters(bi, bj)]
            _write_atomic(path, np.array([-1 if p is None else len(p) for p in parts], "<i4").tobytes() + b"".join(p for p in parts if p))
        self._write_waters(bi, bj, levels, every, rivers)

    def write_shaped(self, bi: int, bj: int, generated: np.ndarray, shaped: np.ndarray) -> None:
        """A block with an airfield levelled in it. The generated ground goes first: no levelled block without it."""
        if self.read_original(bi, bj) is None:
            _write_atomic(self.original_path(bi, bj), np.ascontiguousarray(generated, dtype="<f4").tobytes())
        self.write(bi, bj, shaped)

    def drop_fine(self, i0: int, j0: int, height: int, width: int) -> list:
        """Deletes the fine units over these native px; returns them."""
        gone = []
        s, h = FINE_UNIT, BLOCK // 2
        for u in range((i0 + h) // s, (i0 + height + h) // s + 1):
            for v in range((j0 + h) // s, (j0 + width + h) // s + 1):
                if self.fine_path(u, v).exists():
                    self.fine_path(u, v).unlink(missing_ok=True)
                    gone.append((u, v))
        return gone

    def path(self, bi: int, bj: int) -> Path:
        return self.folder / name(bi, bj)

    def has(self, bi: int, bj: int) -> bool:
        return self.path(bi, bj).exists()

    def read_bytes(self, bi: int, bj: int) -> bytes | None:
        try:
            return self.path(bi, bj).read_bytes()
        except FileNotFoundError:
            return None

    def read(self, bi: int, bj: int) -> np.ndarray | None:
        data = self.read_bytes(bi, bj)
        if data is None or len(data) != SAMPLES * SAMPLES * 4:
            return None
        return np.frombuffer(data, dtype="<f4").reshape(SAMPLES, SAMPLES)

    def write(self, bi: int, bj: int, elev: np.ndarray) -> None:
        if elev.shape != (SAMPLES, SAMPLES):
            raise ValueError(f"block {bi},{bj}: shape {elev.shape}, expected {(SAMPLES, SAMPLES)}")
        _write_atomic(self.path(bi, bj), np.ascontiguousarray(elev, dtype="<f4").tobytes())

    def water_path(self, bi: int, bj: int, none: bool = False) -> Path:
        return self.folder / f"v_{bi}_{bj}.{'none' if none else 'f32'}"

    def write_water(self, bi: int, bj: int, levels: np.ndarray | None) -> None:
        """The block's water levels (None: plain sea level everywhere). Written before the block itself."""
        if levels is None:
            self.water_path(bi, bj).unlink(missing_ok=True)
            _write_atomic(self.water_path(bi, bj, True), b"")
            return
        if levels.shape != (SAMPLES, SAMPLES):
            raise ValueError(f"water {bi},{bj}: shape {levels.shape}")
        self.water_path(bi, bj, True).unlink(missing_ok=True)
        _write_atomic(self.water_path(bi, bj), np.ascontiguousarray(levels, dtype="<f4").tobytes())

    def read_water_bytes(self, bi: int, bj: int) -> tuple[bytes | None, str]:
        """(data, state): state "water" with the levels, "none" (sea level everywhere) or "missing"."""
        try:
            data = self.water_path(bi, bj).read_bytes()
            if len(data) == SAMPLES * SAMPLES * 4:
                return data, "water"
        except FileNotFoundError:
            pass
        if self.water_path(bi, bj, True).exists():
            return None, "none"
        return None, "missing"

    def write_all_water(self, bi: int, bj: int, levels: np.ndarray | None) -> None:
        """The levels with every river (None: the block has no narrow ones)."""
        path = self.folder / f"w_{bi}_{bj}.f32"
        if levels is None:
            path.unlink(missing_ok=True)
        else:
            _write_atomic(path, np.ascontiguousarray(levels, dtype="<f4").tobytes())

    def rivers_path(self, bi: int, bj: int) -> Path:
        return self.folder / f"r_{bi}_{bj}.bin"

    def write_rivers(self, bi: int, bj: int, data: bytes | None) -> None:
        if data is None:
            self.rivers_path(bi, bj).unlink(missing_ok=True)
        else:
            _write_atomic(self.rivers_path(bi, bj), data)

    def read_rivers_bytes(self, bi: int, bj: int) -> bytes | None:
        try:
            return self.rivers_path(bi, bj).read_bytes()
        except FileNotFoundError:
            return None

    def read_water(self, bi: int, bj: int) -> np.ndarray | None:
        data, state = self.read_water_bytes(bi, bj)
        return None if data is None else np.frombuffer(data, dtype="<f4").reshape(SAMPLES, SAMPLES)

    def read_levels(self, bi: int, bj: int) -> np.ndarray | None:
        """The water levels of a generated block with every river (None: the sea only)."""
        try:
            data = (self.folder / f"w_{bi}_{bj}.f32").read_bytes()
            if len(data) == SAMPLES * SAMPLES * 4:
                return np.frombuffer(data, dtype="<f4").reshape(SAMPLES, SAMPLES)
        except FileNotFoundError:
            pass
        return self.read_water(bi, bj)

    def fine_path(self, u: int, v: int) -> Path:
        return self.folder / f"f_{u}_{v}.f32"

    def has_fine(self, u: int, v: int) -> bool:
        try:
            return self.fine_path(u, v).stat().st_size == FINE_BYTES  # files of older versions are made again
        except FileNotFoundError:
            return False

    def read_fine_bytes(self, u: int, v: int) -> bytes | None:
        try:
            data = self.fine_path(u, v).read_bytes()
        except FileNotFoundError:
            return None
        return data if len(data) == FINE_BYTES else None

    def read_fine(self, u: int, v: int) -> tuple[np.ndarray, np.ndarray] | None:
        """A fine unit's heights every 7.5 m and every 15 m (terrainsr.py)."""
        data = self.read_fine_bytes(u, v)
        if data is None:
            return None
        a = np.frombuffer(data, dtype="<f4")
        return a[:FINE * FINE].reshape(FINE, FINE), a[FINE * FINE:].reshape(HALF, HALF)

    def write_fine(self, u: int, v: int, h: np.ndarray, h15: np.ndarray, levels: np.ndarray | None, rivers: bytes | None = None) -> None:
        """Its ground, after its water levels every 15 m (g_; none: the plain sea level) and the rivers' curves in and around it (c_,
        valleys.pack_lines, px from the unit's first sample; none: no river), from which the game makes the current and the foam."""
        curves = self.folder / f"c_{u}_{v}.bin"
        if rivers is None:
            curves.unlink(missing_ok=True)
        else:
            _write_atomic(curves, rivers)
        path = self.folder / f"g_{u}_{v}.f32"
        if levels is None:
            path.unlink(missing_ok=True)
        else:
            _write_atomic(path, np.ascontiguousarray(levels, dtype="<f4").tobytes())
        _write_atomic(self.fine_path(u, v), b"".join(np.ascontiguousarray(a, dtype="<f4").tobytes() for a in (h, h15)))

    def read_fine_levels(self, u: int, v: int) -> np.ndarray | None:
        try:
            return np.fromfile(self.folder / f"g_{u}_{v}.f32", dtype="<f4").reshape(HALF, HALF)
        except FileNotFoundError:
            return None

    def lowres_path(self, bi: int, bj: int) -> Path:
        return self.folder / f"l_{bi}_{bj}.f32"

    def has_lowres(self, bi: int, bj: int) -> bool:
        return self.lowres_path(bi, bj).exists()

    def write_lowres(self, bi: int, bj: int, low: np.ndarray) -> None:
        if low.shape != (LOWRES, LOWRES):
            raise ValueError(f"lowres {bi},{bj}: shape {low.shape}")
        _write_atomic(self.lowres_path(bi, bj), np.ascontiguousarray(low, dtype="<f4").tobytes())

    def read_lowres_bytes(self, bi: int, bj: int) -> tuple[bytes | None, str]:
        """(data, source): from the full block when there is one (its samples every LOW_STEP px), else the latent grid."""
        full = self.read(bi, bj)
        if full is not None:
            return np.ascontiguousarray(full[::LOW_STEP, ::LOW_STEP], dtype="<f4").tobytes(), "full"
        try:
            data = self.lowres_path(bi, bj).read_bytes()
            return (data, "latent") if len(data) == LOWRES * LOWRES * 4 else (None, "")
        except FileNotFoundError:
            return None, ""

    def spawn(self) -> dict | None:
        try:
            s = json.loads(self.spawn_path.read_text(encoding="utf-8"))
            return s if s.get("seed") == self.key["seed"] else None
        except Exception:
            return None

    def write_spawn(self, spawn: dict) -> None:
        _write_atomic(self.spawn_path, json.dumps(spawn, indent=2).encode("utf-8"))


def _write_atomic(path: Path, data: bytes) -> None:
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_bytes(data)
    _replace(tmp, path)


def _replace(tmp: Path, path: Path) -> None:
    """os.replace, but Windows refuses while somebody reads the old file: that takes a moment."""
    for k in range(20):
        try:
            return os.replace(tmp, path)
        except PermissionError:
            if k == 19:
                raise
            time.sleep(0.02)


# --- spawn ----------------------------------------------------------------------------------------------------------

def find_spawn(elev: np.ndarray, bi: int, bj: int, spacing: float, land_window_px: int = 33,
               slope_window_px: int = 7, min_height: float = 10.0, max_height: float = 2500.0) -> dict | None:
    """The flattest land in a block, preferring points near the world's origin.

    The whole square of land_window_px samples around the point must be land (33 px = 1 km: not a sliver of beach);
    pass a small window for a lenient search. Returns {x, z, height, slope, heading, block} in world metres, or None.
    slope is the mean gradient (m/m) over slope_window_px samples; heading (degrees, 0 = north) runs along the
    direction where the ground is flattest, so a ground start rolls along it.
    """
    from scipy import ndimage

    land = (elev > min_height) & (elev < max_height)
    if not land.any():
        return None
    candidates = ndimage.minimum_filter(land.astype(np.uint8), size=land_window_px, mode="nearest").astype(bool)
    if not candidates.any():
        return None
    gy, gx = np.gradient(elev.astype(np.float64), spacing)
    slope = np.hypot(gx, gy)
    mean_slope = ndimage.uniform_filter(slope, size=slope_window_px, mode="nearest")

    i0, j0 = origin(bi, bj)
    rows, cols = np.indices(elev.shape)
    x = (j0 + cols) * spacing
    z = -(i0 + rows) * spacing
    dist = np.hypot(x, z)
    # A 1 % slope costs as much as 5 km of distance from the origin.
    score = np.where(candidates, mean_slope + dist / 500_000.0, np.inf)
    r, c = np.unravel_index(int(np.argmin(score)), score.shape)

    # Heading: along the smaller gradient component (east-west vs north-south), 0 = north (+Z), 90 = east (+X).
    gxw = float(ndimage.uniform_filter(np.abs(gx), size=slope_window_px, mode="nearest")[r, c])
    gyw = float(ndimage.uniform_filter(np.abs(gy), size=slope_window_px, mode="nearest")[r, c])
    heading = 90.0 if gxw < gyw else 0.0
    return {
        "x": float(x[r, c]),
        "z": float(z[r, c]),
        "height": float(elev[r, c]),
        "slope": float(mean_slope[r, c]),
        "heading": heading,
        "block": [int(bi), int(bj)],
        "distanceKm": round(float(dist[r, c]) / 1000.0, 2),
        "score": float(score[r, c]),
    }


def describe(elev: np.ndarray) -> dict:
    land = float((elev > 0).mean())
    return {"min": float(elev.min()), "max": float(elev.max()), "land": round(land, 3)}
