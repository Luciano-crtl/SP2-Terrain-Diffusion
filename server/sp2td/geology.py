"""Geology: the rock under the ground, and the relief it carves into the 30 m blocks.

Rock classes are GLiM's first level (Hartmann & Moosdorf 2012), minus water, ice and "no data". Where each one is likely
comes from the Earth (geology_table.json, made by tools/earth_calibration.py geology from the GLiM polygons): its share
by the nearest plate border's kind and distance and by elevation (the same groups as relief.py), corrected by the annual
rain. A world's shares are computed per coarse cell (7.68 km) from the tectonics, the conditioning elevation and the
climate's rain, cached in chunks and interpolated between cell centres.

The rock itself comes in nested map units: big units (hundreds of km) draw a class from the shares at each point, and
each smaller level of units keeps its parent's class or draws its own (Gumbel-max on the shares, so every level keeps
the right proportions). Unit borders are warped Voronoi cells, so contacts are irregular at every scale. Sizes and the
chances to keep the parent's class make two points d km apart share a class as often as on GLiM (93 % at 1 km, 76 % at
8 km, 53 % at 64 km). A point's class is a pure function of the world and the point: the map at any zoom, the coarse
model's relief factor and the blocks agree (a map pixel only skips the units smaller than itself).

Unconsolidated sediments are a cover: where the ground is steep (blocks, and the two finest map levels) the bedrock
under them shows, the class the same units draw without them.

Rock relief (blocks only, zero mean over a few hundred metres, scaled by the slope so plains stay as the model drew
them; risers fade where layers would be thinner than ~2 samples):
- layered rocks (sedimentary, lava flows): cliff-and-bench ledges where the strata cut the slope. The strata follow a
  folded surface: folds parallel to the nearest plate border, steep near collisions and subduction margins, nearly flat
  in plate interiors; two interleaved layer systems with random hardness per layer;
- massive rocks (granite and other plutonic, volcanic): jointed blocks, grooves along joints and rounded domes;
- metamorphic: foliation ribs parallel to the fold axes;
- soft rocks (pyroclastics, evaporites, mudstones): badland gullies running down the slope.

For the hydrology to come (P7): rough permeability and solubility per class (LOG_PERMEABILITY, SOLUBLE).
"""
from __future__ import annotations

import json
import math
import threading
from collections import OrderedDict
from pathlib import Path

import numpy as np
from scipy import ndimage

from . import relief
from .fastnoise import fbm, u01, units, value_noise, worley
from .noise import smoothstep

TABLE_PATH = Path(__file__).with_name("geology_table.json")
CLASSES = ("su", "ss", "sm", "sc", "ev", "py", "va", "vi", "vb", "pa", "pi", "pb", "mt")
NAMES = ("Unconsolidated sediments", "Siliciclastic sedimentary", "Mixed sedimentary", "Carbonate", "Evaporites",
         "Pyroclastics", "Acid volcanic", "Intermediate volcanic", "Basic volcanic", "Acid plutonic",
         "Intermediate plutonic", "Basic plutonic", "Metamorphic")
NK = len(CLASSES)
COVER = CLASSES.index("su")  # unconsolidated sediments: a cover, not kept on steep ground
COVER_SLOPE = math.tan(math.radians(18.0))  # steeper than this, the bedrock shows
# Map colours (the plugin's legend lists the same).
COLOURS = np.array([
    (246, 238, 160), (232, 190, 112), (196, 160, 104), (118, 186, 230), (236, 150, 212), (250, 172, 120),
    (232, 84, 76), (196, 72, 120), (130, 56, 56), (240, 96, 160), (176, 112, 204), (112, 76, 156),
    (116, 168, 108)], dtype=np.uint8)

# Hydrology (P7), approximate: log10 permeability (m^2) of each class near the surface (after Gleeson et al. 2011,
# GLHYMPS), and whether it dissolves (karst, salt).
LOG_PERMEABILITY = (-13.0, -14.0, -15.0, -11.8, -13.0, -13.0, -12.5, -12.5, -12.0, -14.1, -14.1, -14.1, -14.1)
SOLUBLE = (False, False, False, True, True, False, False, False, False, False, False, False, False)

# Nested units: sizes (Earth km; game km = x Tectonics.k) and the chance a unit keeps its parent's class.
LEVEL_KM = (480.0, 120.0, 30.0, 7.5, 1.9, 0.5)
KEEP = (0.94, 0.92, 0.92, 0.975, 0.985)
WARP = 0.5  # unit border warp, in unit sizes (x fbm, std ~0.35)
WARP_OCTAVES, WARP_GAIN = 5, 0.6  # contacts wiggle down to a tenth of a unit

# Rock relief styles per class:  su   ss   sm   sc   ev   py   va   vi   vb   pa   pi   pb   mt
W_LAYER = np.array((0.0, 1.0, 0.8, 1.0, 0.3, 0.4, 0.5, 0.5, 0.9, 0.0, 0.0, 0.0, 0.0))
W_JOINT = np.array((0.0, 0.2, 0.1, 0.3, 0.0, 0.0, 0.6, 0.6, 0.3, 1.0, 1.0, 0.8, 0.4))
W_FOLIATION = np.array((0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0))
W_GULLY = np.array((0.0, 0.15, 0.3, 0.0, 0.4, 1.0, 0.2, 0.2, 0.0, 0.0, 0.0, 0.1, 0.0))
LAYER_T = np.array(((30, 60), (25, 90), (15, 50), (40, 110), (10, 30), (10, 30), (20, 60), (20, 60), (15, 45),
                    (30, 60), (30, 60), (30, 60), (30, 60)), dtype=np.float64)  # layer thickness range (m)
CONTRAST = np.array((0.0, 0.85, 0.7, 0.95, 0.5, 0.5, 0.7, 0.7, 0.9, 0.0, 0.0, 0.0, 0.0))  # hard/soft layer contrast
DIP_SCALE = np.array((1.0, 1.0, 1.0, 1.0, 1.0, 0.3, 0.3, 0.3, 0.15, 1.0, 1.0, 1.0, 1.0))  # lava flows lie flat
RISER = 0.3  # fraction of a layer's cycle spent in its cliff
FOLD_M = 4000.0  # fold wavelength (m)
JOINT_M = 260.0  # joint spacing (m)
RIB_M = 260.0  # foliation rib spacing (m)
AMP_JOINT, AMP_RIB, AMP_GULLY = 16.0, 12.0, 14.0  # m
PAD = 8  # samples of padding the block needs around it (slopes and smoothing see the neighbours)
CLASS_STRIDE = 2  # rock classes are drawn every this many samples in blocks (on the global grid) and repeated


class GeologyTable:
    def __init__(self, path: Path = TABLE_PATH):
        t = json.loads(path.read_text(encoding="utf-8"))
        if tuple(t["classes"]) != CLASSES:
            raise ValueError(f"{path.name}: classes {t['classes']} are not {CLASSES}")
        e = np.asarray(t["elev_edges"], dtype=np.float64)
        self.e_centres = 0.5 * (e[:-1] + e[1:])
        self.groups = []
        for name in relief.GROUPS:
            g = t["groups"][name]
            edges = np.asarray(g["edges"], dtype=np.float64)
            self.groups.append((0.5 * (edges[:-1] + edges[1:]), np.asarray(g["share"], dtype=np.float64)))
        r = np.asarray(t["rain_edges"], dtype=np.float64)
        self.r_centres = np.log(np.sqrt(np.maximum(r[:-1], 50.0) * r[1:]))
        self.rain_lr = np.asarray(t["rain_log_ratio"], dtype=np.float64)
        self.relief_lr = np.asarray(t["relief_log_ratio"], dtype=np.float64)
        self.land_share = np.asarray(t["land_share"], dtype=np.float64)
        self.pairs_km = np.asarray(t["pairs_km"], dtype=np.float64)
        self.same_class = np.asarray(t["same_class"], dtype=np.float64)

    def shares(self, group: np.ndarray, dist: np.ndarray, elev: np.ndarray, rain: np.ndarray | None) -> np.ndarray:
        """(N, NK) class shares: bilinear in (distance, elevation) within the border group, times the rain
        correction, normalised."""
        group = np.asarray(group).ravel()
        dist = np.asarray(dist, dtype=np.float64).ravel()
        elev = np.asarray(elev, dtype=np.float64).ravel()
        out = np.empty((elev.size, NK))
        e0, e1, fe = relief.ReliefTable._frac(elev, self.e_centres)
        for gi, (dc, tab) in enumerate(self.groups):
            m = group == gi
            if not m.any():
                continue
            d0, d1, fd = relief.ReliefTable._frac(dist[m], dc)
            a0, a1, fa = e0[m], e1[m], fe[m][:, None]
            fd = fd[:, None]
            top = tab[d0, a0] * (1.0 - fa) + tab[d0, a1] * fa
            bottom = tab[d1, a0] * (1.0 - fa) + tab[d1, a1] * fa
            out[m] = top * (1.0 - fd) + bottom * fd
        if rain is not None:
            r0, r1, fr = relief.ReliefTable._frac(np.log(np.maximum(np.asarray(rain, dtype=np.float64).ravel(), 1.0)),
                                                  self.r_centres)
            fr = fr[:, None]
            out = out * np.exp(self.rain_lr[r0] * (1.0 - fr) + self.rain_lr[r1] * fr)
        out = np.maximum(out, 1e-6)
        return out / out.sum(axis=1, keepdims=True)

    def relief_log_ratio(self, cls: np.ndarray, elev: np.ndarray) -> np.ndarray:
        """Log factor a rock class puts on the coarse relief (beyond the border and elevation), by elevation (m)."""
        e0, e1, fe = relief.ReliefTable._frac(np.asarray(elev, dtype=np.float64), self.e_centres)
        return self.relief_lr[cls, e0] * (1.0 - fe) + self.relief_lr[cls, e1] * fe


_TABLE: GeologyTable | None = None
_TABLE_LOCK = threading.Lock()


def table() -> GeologyTable:
    global _TABLE
    with _TABLE_LOCK:
        if _TABLE is None:
            _TABLE = GeologyTable()
        return _TABLE


def dip_tangent(group: np.ndarray, dist: np.ndarray) -> np.ndarray:
    """Typical dip (tangent) of the strata: steep folds near convergent borders, tilted blocks at rifts, nearly flat
    in plate interiors. dist in Earth km (belt units, as relief.ReliefTable.classify gives them)."""
    a = np.abs(np.asarray(dist, dtype=np.float64))
    g = np.asarray(group)
    conv = np.isin(g, [relief.GROUPS.index(n) for n in ("collision", "sub_cont", "sub_ocean")])
    rift = g == relief.GROUPS.index("rift")
    shear = np.isin(g, [relief.GROUPS.index(n) for n in ("otf", "ctf")])
    deg = np.full(a.shape, 2.0)
    deg = np.where(conv, 2.0 + 36.0 * (1.0 - smoothstep(80.0, 600.0, a)), deg)
    deg = np.where(rift, 2.0 + 18.0 * (1.0 - smoothstep(30.0, 250.0, a)), deg)
    deg = np.where(shear, 2.0 + 14.0 * (1.0 - smoothstep(20.0, 200.0, a)), deg)
    return np.tan(np.radians(deg))


class Geology:
    """A world's geology (one per Layout)."""

    CHUNK = 16  # coarse cells per side of a cached chunk of cell fields
    MAX_CHUNKS = 600
    F_BORDER = NK  # field index: border distance (game km)
    F_DIP = NK + 1  # field index: strata dip (tangent)

    def __init__(self, layout):
        self.layout = layout
        s = layout.s
        self.seed = layout.seed
        self.cs = 256 * s.spacing / 1000.0  # game km per coarse cell
        self.k = float(layout.tect.k)  # game km per Earth km
        self.unit_km = float(layout.tect.k * layout.tect.g)
        self.strength = float(getattr(s, "rock_relief", 1.0))
        self.tab = table()
        self._chunks: OrderedDict = OrderedDict()
        self._lock = threading.Lock()

    # --- cell fields ----------------------------------------------------------------------------------------------

    def _cell_fields(self, ci: np.ndarray, cj: np.ndarray, block: bool = False) -> np.ndarray:
        """(..., NK + 2) at coarse cells (2-D, regularly spaced): log shares, border distance (game km) and dip.
        block: the cells are one solid rectangle, whose elevation and borders the layout caches."""
        xk = (cj + 0.5) * self.cs
        zk = -(ci + 0.5) * self.cs
        lay = self.layout
        if block:
            win = (ci[0, 0], ci[-1, 0] + 1, cj[0, 0], cj[0, -1] + 1)
            elev = lay.cell_elevation(*win)
            group, dist, border_km = lay.cell_borders(*win)
        else:
            elev = lay.conditioning_elevation(ci, cj)
            view = lay.tect.plates_view(xk, zk)
            group, dist = relief.table().classify(view, self.unit_km)
            border_km = view["border_km"]
        # Rain: the model's own comes from noise inside the pipeline, out of reach here (the map draws geology without
        # it), so a stand-in with the Earth's spread on land (median ~700 mm, p10 ~200, p90 ~2500), shaped by the
        # climate's zones and geography like the map's outline.
        rain = 700.0 * np.exp(0.9 * np.clip(fbm(xk / 900.0, zk / 900.0, self.seed, 730, 3) / 0.35, -2.5, 2.5))
        clim = lay.climate
        if clim.active:
            rain = clim.outline(ci + 0.5, cj + 0.5, zk, 15.0 * np.ones_like(xk), rain * (900.0 / 700.0))[1]
        rain = rain * lay.s.humidity
        shares = self.tab.shares(group, dist, elev, rain).reshape(ci.shape + (NK,))
        return np.concatenate([np.log(shares), border_km[..., None], dip_tangent(group, dist)[..., None]],
                              axis=-1)

    def _chunk(self, A: int, B: int) -> np.ndarray:
        """Cell fields of cells [A*CHUNK, +CHUNK) x [B*CHUNK, +CHUNK), cached."""
        key = (A, B)
        with self._lock:
            got = self._chunks.get(key)
            if got is not None:
                self._chunks.move_to_end(key)
                return got
        n = self.CHUNK
        ci = (A * n + np.arange(n, dtype=np.int64))[:, None] * np.ones((1, n), dtype=np.int64)
        cj = (B * n + np.arange(n, dtype=np.int64))[None, :] * np.ones((n, 1), dtype=np.int64)
        out = self._cell_fields(ci, cj, block=True)
        with self._lock:
            self._chunks[key] = out
            while len(self._chunks) > self.MAX_CHUNKS:
                self._chunks.popitem(last=False)
        return out

    def fields_on_grid(self, xk: np.ndarray, zk: np.ndarray) -> np.ndarray:
        """Cell fields of the cells under a regular 2-D grid of points spaced a whole number of cells apart (zoomed-out
        map tiles), not cached and not interpolated."""
        ci = np.floor(-np.asarray(zk, dtype=np.float64) / self.cs).astype(np.int64)
        cj = np.floor(np.asarray(xk, dtype=np.float64) / self.cs).astype(np.int64)
        return self._cell_fields(ci, cj)

    def _window(self, i0: int, i1: int, j0: int, j1: int) -> np.ndarray:
        n = self.CHUNK
        out = np.empty((i1 - i0, j1 - j0, NK + 2))
        for A in range(i0 // n, (i1 - 1) // n + 1):
            for B in range(j0 // n, (j1 - 1) // n + 1):
                c = self._chunk(A, B)
                a0, a1 = max(i0, A * n), min(i1, A * n + n)
                b0, b1 = max(j0, B * n), min(j1, B * n + n)
                out[a0 - i0:a1 - i0, b0 - j0:b1 - j0] = c[a0 - A * n:a1 - A * n, b0 - B * n:b1 - B * n]
        return out

    def fields_at(self, xk: np.ndarray, zk: np.ndarray, which=None) -> np.ndarray:
        """Cell fields at points (game km), bilinear between cell centres: (..., F) (or the fields listed)."""
        xk = np.asarray(xk, dtype=np.float64)
        zk = np.asarray(zk, dtype=np.float64)
        fi = -zk / self.cs - 0.5
        fj = xk / self.cs - 0.5
        a = np.floor(fi).astype(np.int64)
        b = np.floor(fj).astype(np.int64)
        i0, i1 = int(a.min()), int(a.max()) + 2
        j0, j1 = int(b.min()), int(b.max()) + 2
        win = self._window(i0, i1, j0, j1)
        if which is not None:
            win = win[..., which]
        ta = (fi - a)[..., None]
        tb = (fj - b)[..., None]
        a = a - i0
        b = b - j0
        return ((win[a, b] * (1 - tb) + win[a, b + 1] * tb) * (1 - ta)
                + (win[a + 1, b] * (1 - tb) + win[a + 1, b + 1] * tb) * ta)

    # --- rock classes ---------------------------------------------------------------------------------------------

    def _units(self, xk: np.ndarray, zk: np.ndarray, size_km: float, level: int):
        """Unit ids (lattice cell of the nearest jittered site) of the level, in warped coordinates."""
        return units(xk, zk, size_km, WARP, self.seed, 700 + 2 * level, WARP_OCTAVES, WARP_GAIN)

    def classes(self, xk, zk, min_km: float = 0.0, logp: np.ndarray | None = None, bedrock: bool = False):
        """Rock class index (into CLASSES) at points (game km). Levels of units smaller than min_km game km are skipped
        (the first level is always drawn). With bedrock=True, also the class under the cover (never COVER): returns
        (class, bedrock)."""
        xk = np.asarray(xk, dtype=np.float64)
        zk = np.asarray(zk, dtype=np.float64)
        shape = np.broadcast(xk, zk).shape
        xk = np.broadcast_to(xk, shape).ravel()
        zk = np.broadcast_to(zk, shape).ravel()
        if logp is None:
            logp = self.fields_at(xk, zk, slice(0, NK))
        logp = logp.reshape(-1, NK)
        out = bed = None
        for level, size in enumerate(LEVEL_KM):
            size_km = size * self.k
            if out is not None and size_km < min_km:
                break
            ux, uz = self._units(xk, zk, size_km, level)
            key = (ux << np.int64(32)) ^ (uz & np.int64(0xFFFFFFFF))
            uniq, first, inv = np.unique(key, return_index=True, return_inverse=True)
            fx, fz = ux[first], uz[first]
            g = np.empty((uniq.size, NK))
            for c in range(NK):
                u = np.clip(u01(self.seed, 800 + 16 * level + c, fx, fz), 1e-12, 1.0 - 1e-12)
                g[:, c] = -np.log(-np.log(u))
            score = logp + g[inv.ravel()]
            pick = np.argmax(score, axis=1)
            pick_bed = None
            if bedrock:
                score[:, COVER] = -np.inf
                pick_bed = np.argmax(score, axis=1)
            if out is None:
                out, bed = pick, pick_bed
            else:
                keep = u01(self.seed, 790 + level, fx, fz)[inv.ravel()] < KEEP[level - 1]
                out = np.where(keep, out, pick)
                if bedrock:
                    bed = np.where(keep, bed, pick_bed)
        if bedrock:
            return out.reshape(shape), bed.reshape(shape)
        return out.reshape(shape)

    def surface_classes(self, xk, zk, slope: np.ndarray, min_km: float = 0.0) -> np.ndarray:
        """Classes with the cover taken off where the slope (tangent, same shape) is steeper than COVER_SLOPE."""
        cls, bed = self.classes(xk, zk, min_km=min_km, bedrock=True)
        return np.where((cls == COVER) & (slope > COVER_SLOPE), bed, cls)

    def coarse_classes(self, ci0: int, ci1: int, cj0: int, cj1: int) -> np.ndarray:
        """Class at each coarse cell centre, from the units at least a cell wide."""
        xk = (cj0 + np.arange(cj1 - cj0, dtype=np.float64) + 0.5)[None, :] * self.cs
        zk = -(ci0 + np.arange(ci1 - ci0, dtype=np.float64) + 0.5)[:, None] * self.cs
        return self.classes(xk, zk, min_km=self.cs)

    # --- rock relief ----------------------------------------------------------------------------------------------

    def rock_relief(self, h: np.ndarray, i0: int, j0: int, spacing: float) -> np.ndarray:
        """Relief (m) to add to the inner samples of a padded block: h is (n, n) heights (m, before the vertical
        exaggeration) starting at native pixel (i0, j0) with PAD samples of the neighbours on each side; returns
        (n - 2 PAD, n - 2 PAD)."""
        n = h.shape[0]
        inner = slice(PAD, n - PAD)
        if self.strength <= 0.0:
            return np.zeros((n - 2 * PAD, n - 2 * PAD), dtype=np.float32)
        h = h.astype(np.float64)
        s = float(spacing)
        X = ((j0 + np.arange(n, dtype=np.float64)) * s)[None, :] * np.ones((n, 1))
        Z = (-(i0 + np.arange(n, dtype=np.float64)) * s)[:, None] * np.ones((1, n))

        # Where rock shows: steep land.
        gz, gx = np.gradient(h, s)
        slope = ndimage.uniform_filter(np.hypot(gx, gz), 5, mode="nearest")
        expo = smoothstep(math.tan(math.radians(13.0)), math.tan(math.radians(33.0)), slope)
        expo *= smoothstep(0.0, 25.0, h)
        if not (expo[inner, inner] > 1e-3).any():
            return np.zeros((n - 2 * PAD, n - 2 * PAD), dtype=np.float32)

        # Rock classes on the global stride grid, repeated, then blended weights.
        st = CLASS_STRIDE
        o = (-i0) % st  # first row on the global grid
        p = (-j0) % st
        sub_i = (i0 + o + np.arange(0, n - o, st, dtype=np.float64))
        sub_j = (j0 + p + np.arange(0, n - p, st, dtype=np.float64))
        si = (o + np.arange(sub_i.size) * st)[:, None]
        sj = (p + np.arange(sub_j.size) * st)[None, :]
        cls_s = self.surface_classes((sub_j * s / 1000.0)[None, :], (-sub_i * s / 1000.0)[:, None], slope[si, sj])
        cls = np.repeat(np.repeat(cls_s, st, axis=0), st, axis=1)
        cls = np.pad(cls, ((o, 0), (p, 0)), mode="edge")[:n, :n]
        if cls.shape != (n, n):
            cls = np.pad(cls, ((0, n - cls.shape[0]), (0, n - cls.shape[1])), mode="edge")

        def blend(values):
            return ndimage.uniform_filter(values[cls], 3, mode="nearest")

        w_layer, w_joint, w_fol, w_gully = (blend(v) for v in (W_LAYER, W_JOINT, W_FOLIATION, W_GULLY))
        flds = self.fields_at(X / 1000.0, Z / 1000.0, [self.F_BORDER, self.F_DIP])
        border_m = flds[..., 0] * 1000.0
        dip = flds[..., 1] * blend(DIP_SCALE)

        total = np.zeros((n, n))
        if (w_layer > 1e-3).any():
            total += w_layer * self._layered(h, X, Z, s, cls, border_m, dip, blend)
        if (w_joint > 1e-3).any():
            total += w_joint * AMP_JOINT * self._jointed(X, Z)
        if (w_fol > 1e-3).any():
            total += w_fol * AMP_RIB * self._ribs(X, Z, border_m)
        if (w_gully > 1e-3).any():
            total += w_gully * AMP_GULLY * self._gullies(X, Z, gx, gz)
        return (self.strength * expo * total)[inner, inner].astype(np.float32)

    def _layered(self, h, X, Z, s, cls, border_m, dip, blend):
        u = 0.5 + 0.5 * np.clip(fbm(X / 30000.0, Z / 30000.0, self.seed, 740, 2) / 0.35, -1.0, 1.0)
        thick = blend(LAYER_T[:, 0]) + (blend(LAYER_T[:, 1]) - blend(LAYER_T[:, 0])) * u
        contrast = blend(CONTRAST)
        phase = border_m / FOLD_M + 0.8 * fbm(X / 12000.0, Z / 12000.0, self.seed, 741, 3)
        surface = dip * FOLD_M / (2.0 * math.pi) * np.cos(2.0 * math.pi * phase)
        surface += 700.0 * blend(DIP_SCALE) * fbm(X / 25000.0, Z / 25000.0, self.seed, 742, 3)
        rel = h - surface
        gz, gx = np.gradient(rel, s)
        per_px = np.hypot(gx, gz) * s  # metres of the structure crossed per sample
        # Beds thin and thicken sideways (ledges leave the contour lines), and come and go along the slope.
        drift = 0.7 * fbm(X / 2500.0, Z / 2500.0, self.seed, 744, 3)
        along = 0.45 + 0.55 * smoothstep(-0.25, 0.2, fbm(X / 1800.0, Z / 1800.0, self.seed, 745, 3))
        out = np.zeros_like(h)
        for k, (scale, shift, weight) in enumerate(((1.0, 0.0, 1.0), (1.618, 0.37, 0.4))):
            t = thick * scale
            sl = rel / t + shift + drift
            # A layer's index changes where its profile is 0, so the per-layer hardness never makes a step. Few beds
            # are hard: most of the slope is soft rock between a few ledges.
            idx = np.floor(sl - (1.0 - RISER) / 2.0).astype(np.int64)
            hard = 0.25 + 0.75 * u01(self.seed, 743 + k, idx, np.zeros_like(idx)) ** 1.5
            f = sl - np.floor(sl)
            prof = smoothstep(1.0 - RISER, 1.0, f) - f + (1.0 - RISER) / 2.0
            dens = per_px / t  # layers per sample
            fade = 1.0 - smoothstep(0.3, 0.7, dens)
            out += weight * t * contrast * hard * prof * fade
        return out * along

    def _jointed(self, X, Z):
        """Joint grooves and rounded domes of two joint sets (fixed orientations, blended by a slow noise), zero mean."""
        mix = smoothstep(-0.25, 0.25, fbm(X / 20000.0, Z / 20000.0, self.seed, 750, 2))
        out = np.zeros_like(X)
        for k, ang in enumerate((0.35, 1.2)):
            c, sn = math.cos(ang), math.sin(ang)
            a = (X * c + Z * sn) / JOINT_M
            b = (-X * sn + Z * c) / (0.65 * JOINT_M)
            f1, f2 = worley(a, b, self.seed, 751 + 2 * k)
            groove = 1.0 - smoothstep(0.0, 0.22, f2 - f1)
            dome = 0.5 - np.minimum(f1, 1.0) ** 2
            v = (dome - 0.8 * groove) - _JOINT_MEAN
            out += (mix if k else 1.0 - mix) * v
        return out

    def _ribs(self, X, Z, border_m):
        phase = border_m / RIB_M + 1.5 * fbm(X / 1500.0, Z / 1500.0, self.seed, 760, 3)
        rib = (1.0 - np.abs(np.sin(math.pi * phase))) - (1.0 - 2.0 / math.pi)
        along = 0.6 + 0.4 * np.clip(fbm(X / 700.0, Z / 700.0, self.seed, 761, 2) / 0.35, -1.0, 1.0)
        return rib * along

    def _gullies(self, X, Z, gx, gz):
        """Ridged noise stretched down the slope: four fixed orientations, weighted by the local downslope direction."""
        sgx = ndimage.uniform_filter(gx, 9, mode="nearest")
        sgz = ndimage.uniform_filter(gz, 9, mode="nearest")
        theta = np.arctan2(sgz, sgx)
        out = np.zeros_like(X)
        wsum = np.zeros_like(X)
        for k in range(4):
            ang = k * math.pi / 4.0
            w = np.cos(theta - ang) ** 4  # cos^4 of the angle (period pi: a gully runs both ways)
            c, sn = math.cos(ang), math.sin(ang)
            along = (X * c + Z * sn) / 450.0
            across = (-X * sn + Z * c) / 120.0
            v = 1.0 - np.abs(value_noise(across, along, self.seed, 770 + k))
            v = v + 0.5 * (1.0 - np.abs(value_noise(2.1 * across + 5.3, 2.1 * along - 1.7, self.seed, 774 + k)))
            out += w * (v - _GULLY_MEAN)
            wsum += w
        return out / np.maximum(wsum, 1e-6)


def _pattern_means():
    """Means of the joint and gully patterns over a large area (they are subtracted: the relief has zero mean)."""
    rng = np.random.default_rng(1)
    a = rng.uniform(-5000.0, 5000.0, 200000)
    b = rng.uniform(-5000.0, 5000.0, 200000)
    f1, f2 = worley(a, b, 99, 1)
    joint = float(np.mean((0.5 - np.minimum(f1, 1.0) ** 2) - 0.8 * (1.0 - smoothstep(0.0, 0.22, f2 - f1))))
    v = 1.0 - np.abs(value_noise(a, b, 99, 3)) + 0.5 * (1.0 - np.abs(value_noise(2.1 * a, 2.1 * b, 99, 4)))
    return joint, float(np.mean(v))


_JOINT_MEAN, _GULLY_MEAN = _pattern_means()
