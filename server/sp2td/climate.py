"""Climate from the geography, for the coarse model's climate channels.

The model is conditioned on four climate channels besides the elevation: sea-level temperature, temperature seasonality,
annual rain and rain variability (WorldClim 2.1 bio1/bio4/bio12/bio15). terrain-diffusion makes them from Perlin noise
with the Earth's distribution, everywhere alike. Here they follow the land the tectonics drew:

- the distance to the coast and the land the prevailing wind crossed (its fetch) change them as they do on the Earth
  (climate_table.json, made by tools/earth_calibration.py climate: on land within 60 degrees, the median departure from
  the latitude band's median, by coast distance and fetch): wet, mild coasts facing the wind, dry interiors with hot
  summers and cold winters far downwind of the sea;
- optional latitude zones: a virtual latitude going from 0 to 60 degrees and back along north-south, with the Earth's
  medians and spreads per 5-degree band (the noise then varies around the band's median instead of the whole Earth's)
  and its winds (from the east below 30 degrees, from the west above).

The geography is computed on a grid every GRID coarse cells (about 31 km at scale 1), from the conditioning elevation
(tectonics + lakes, land above 0), cached in chunks, and interpolated to the cells. Every grid point's value depends
only on the world, never on the window it was computed in (margins cover the largest distance used), so neighbouring
tiles agree.
"""
from __future__ import annotations

import json
import math
import threading
from collections import OrderedDict
from pathlib import Path

import numpy as np

from .noise import smoothstep

TABLE_PATH = Path(__file__).with_name("climate_table.json")
GRID = 4      # coarse cells between the grid points of the geography
CHUNK = 32    # grid points per side of a cached elevation chunk
MAX_CHUNKS = 800
TEMP_RANGE = (-10.0, 40.0)        # the model's clip
SEASONALITY_RANGE = (20.0, 2600.0)
RAIN_RANGE = (0.0, 9000.0)
RAIN_CV_RANGE = (5.0, 260.0)


class ClimateTable:
    def __init__(self, path: Path = TABLE_PATH):
        d = json.loads(path.read_text(encoding="utf-8"))
        self.coast_nodes = np.asarray(d["coast_nodes"], dtype=np.float64)
        self.fetch_nodes = np.asarray(d["fetch_nodes"], dtype=np.float64)
        self.geo = {k: np.asarray(v["coast_fetch"], dtype=np.float64) for k, v in d["vars"].items()}
        rt = d["rain_by_temp"]
        self.rain_temps = np.array(rt["temp"], dtype=np.float64)
        self.rain_ours = np.log(np.array(rt["ours"], dtype=np.float64))
        self.rain_earth = np.log(np.array(rt["earth"], dtype=np.float64))
        self.band_median = {k: np.asarray(v["band_median"], dtype=np.float64) for k, v in d["vars"].items()}
        self.band_iqr = {k: np.asarray(v["band_iqr"], dtype=np.float64) for k, v in d["vars"].items()}
        self.raw = d["raw"]
        self.band_deg = float(d["bands_deg"])

    def departure(self, name: str, coast_km: np.ndarray, fetch_km: np.ndarray) -> np.ndarray:
        """Earth's median departure (temp: degrees C; others: log ratio) at these distances (Earth km), bilinear between
        the bins' median distances, held past the first and last."""
        tab = self.geo[name]
        a = _node_index(self.coast_nodes, coast_km)
        b = _node_index(self.fetch_nodes, fetch_km)
        a0 = np.floor(a).astype(np.int64)
        b0 = np.floor(b).astype(np.int64)
        a1 = np.minimum(a0 + 1, tab.shape[0] - 1)
        b1 = np.minimum(b0 + 1, tab.shape[1] - 1)
        fa = a - a0
        fb = b - b0
        return ((tab[a0, b0] * (1 - fb) + tab[a0, b1] * fb) * (1 - fa)
                + (tab[a1, b0] * (1 - fb) + tab[a1, b1] * fb) * fa)

    def band(self, name: str, lat: np.ndarray):
        """Median and interquartile range of the variable at these latitudes (linear between the bands' centres)."""
        centres = (np.arange(self.band_median[name].size) + 0.5) * self.band_deg
        return (np.interp(lat, centres, self.band_median[name]), np.interp(lat, centres, self.band_iqr[name]))

    def rain_on_earth(self, temp: np.ndarray, rain: np.ndarray) -> np.ndarray:
        """Rain (mm) moved to the amount as rare on the Earth at that mean annual temperature as it is in our own
        conditioning ("rain_by_temp": the noise knows nothing of temperature, so cold places got tropical rain)."""
        r = np.log(np.maximum(np.asarray(rain, dtype=np.float64), 0.1))
        t = np.clip(np.interp(np.asarray(temp, dtype=np.float64), self.rain_temps, np.arange(self.rain_temps.size)),
                    0, self.rain_temps.size - 1)
        k0 = np.minimum(np.floor(t).astype(np.int64), self.rain_temps.size - 2)
        out = np.zeros_like(r)
        for k in range(self.rain_temps.size):
            w = np.where(k0 == k, 1.0 - (t - k0), np.where(k0 + 1 == k, t - k0, 0.0))
            if not (w > 0.0).any():
                continue
            a, b = self.rain_ours[k], self.rain_earth[k]
            v = np.interp(r, a, b) + 0.3 * np.maximum(r - a[-1], 0.0) + np.minimum(r - a[0], 0.0)
            out += w * v
        return np.exp(out)


def _node_index(nodes: np.ndarray, x: np.ndarray) -> np.ndarray:
    return np.interp(np.asarray(x, dtype=np.float64), nodes, np.arange(nodes.size, dtype=np.float64))


_TABLE: ClimateTable | None = None
_TABLE_LOCK = threading.Lock()


def table() -> ClimateTable:
    global _TABLE
    with _TABLE_LOCK:
        if _TABLE is None:
            _TABLE = ClimateTable()
        return _TABLE


class Climate:
    """A world's climate rules (one per Layout)."""

    def __init__(self, layout):
        self.layout = layout
        s = layout.s
        self.strength = float(s.climate_geography)
        self.zones_km = float(s.climate_zones_km)
        self.start_lat = float(s.start_latitude_deg)
        self.k = float(layout.tect.k)  # game km per Earth km
        self.cs = 256 * s.spacing / 1000.0  # game km per coarse cell
        self.tab = table()
        self.coast_max = float(self.tab.coast_nodes[-1])
        self.fetch_max = float(self.tab.fetch_nodes[-1])
        self._chunks: OrderedDict = OrderedDict()
        self._lock = threading.Lock()

    @property
    def zones(self) -> bool:
        return self.zones_km > 0.0

    @property
    def active(self) -> bool:
        return self.zones or self.strength > 0.0

    # --- latitude and wind --------------------------------------------------------------------------------------

    def latitude(self, zk: np.ndarray) -> np.ndarray:
        """Virtual latitude (degrees, 0..60) at game Z (km, north positive): a triangle wave, start_lat at Z = 0,
        going up northward."""
        p = np.mod(np.asarray(zk, dtype=np.float64) / self.zones_km + self.start_lat / 60.0, 2.0)
        return 60.0 * (1.0 - np.abs(p - 1.0))

    def winds(self, zk: np.ndarray):
        """[(ux, uz, weight)]: unit vectors toward where the wind comes from (x east, z north), weights summing to 1.
        Without zones, the world's prevailing wind; with them, from the east below 30 degrees and from the west above
        (blended from 25 to 35)."""
        if not self.zones:
            th = math.radians(self.layout.s.prevailing_wind_deg)
            return [(math.sin(th), math.cos(th), np.ones_like(np.asarray(zk, dtype=np.float64)))]
        w = smoothstep(25.0, 35.0, self.latitude(zk))
        return [(1.0, 0.0, 1.0 - w), (-1.0, 0.0, w)]

    # --- geography on the grid ----------------------------------------------------------------------------------

    def _elevation_chunk(self, m: int, off: int, A: int, B: int) -> np.ndarray:
        key = (m, off, A, B)
        with self._lock:
            got = self._chunks.get(key)
            if got is not None:
                self._chunks.move_to_end(key)
                return got
        a = A * CHUNK + np.arange(CHUNK)
        b = B * CHUNK + np.arange(CHUNK)
        ci = (a * m + off)[:, None] * np.ones((1, CHUNK), dtype=np.int64)
        cj = (b * m + off)[None, :] * np.ones((CHUNK, 1), dtype=np.int64)
        e = self.layout.conditioning_elevation(ci, cj).astype(np.float32)
        with self._lock:
            self._chunks[key] = e
            while len(self._chunks) > MAX_CHUNKS:
                self._chunks.popitem(last=False)
        return e

    def _elevation_window(self, m: int, off: int, a0: int, a1: int, b0: int, b1: int) -> np.ndarray:
        out = np.empty((a1 - a0, b1 - b0), dtype=np.float32)
        for A in range(a0 // CHUNK, (a1 - 1) // CHUNK + 1):
            for B in range(b0 // CHUNK, (b1 - 1) // CHUNK + 1):
                e = self._elevation_chunk(m, off, A, B)
                ra0, ra1 = max(a0, A * CHUNK), min(a1, A * CHUNK + CHUNK)
                rb0, rb1 = max(b0, B * CHUNK), min(b1, B * CHUNK + CHUNK)
                out[ra0 - a0:ra1 - a0, rb0 - b0:rb1 - b0] = e[ra0 - A * CHUNK:ra1 - A * CHUNK,
                                                              rb0 - B * CHUNK:rb1 - B * CHUNK]
        return out

    def geography(self, m: int, off: int, a0: int, a1: int, b0: int, b1: int):
        """Signed coast distance (Earth km, positive inland, negative at sea) and the land fetch of each wind (Earth km;
        0 at sea), at grid points a in [a0, a1) x b in [b0, b1); grid point (a, b) is coarse cell (a*m + off, b*m + off),
        a growing south, b east. Returns (coast, [fetch per wind of self.winds], z of the rows in game km)."""
        step = m * self.cs / self.k  # Earth km between grid points
        mc = int(math.ceil(self.coast_max / step)) + 2
        mf = int(math.ceil(self.fetch_max / step)) + 1
        zrow = -((np.arange(a0, a1) * m + off) + 0.5) * self.cs
        winds = self.winds(zrow)
        # Margins: the coast distance all around, the fetch on the side the wind comes from.
        top = bottom = left = right = mc
        for ux, uz, _ in winds:
            if uz > 1e-9:
                top = max(top, int(math.ceil(mf * uz)) + 1)
            if uz < -1e-9:
                bottom = max(bottom, int(math.ceil(-mf * uz)) + 1)
            if ux > 1e-9:
                right = max(right, int(math.ceil(mf * ux)) + 1)
            if ux < -1e-9:
                left = max(left, int(math.ceil(-mf * ux)) + 1)
        e = self._elevation_window(m, off, a0 - top, a1 + bottom, b0 - left, b1 + right)
        land = e > 0.0
        inner = (slice(top, top + a1 - a0), slice(left, left + b1 - b0))

        from scipy.ndimage import distance_transform_edt
        if land.all():
            coast = np.full((a1 - a0, b1 - b0), self.coast_max * 2.0)
        elif not land.any():
            coast = np.full((a1 - a0, b1 - b0), -self.coast_max * 2.0)
        else:
            dl = distance_transform_edt(land)[inner]
            dw = distance_transform_edt(~land)[inner]
            coast = np.where(land[inner], dl - 0.5, -(dw - 0.5)) * step

        fetches = []
        h, w = a1 - a0, b1 - b0
        water = ~land
        for ux, uz, _ in winds:
            fetch = np.where(water[inner], 0.0, mf * step)
            found = water[inner].copy()
            for n in range(1, mf + 1):
                da = -int(round(n * uz))
                db = int(round(n * ux))
                sh = water[top + da:top + da + h, left + db:left + db + w]
                hit = sh & ~found
                if hit.any():
                    fetch[hit] = (n - 0.5) * step
                    found |= hit
                if found.all():
                    break
            fetches.append(fetch)
        return coast, fetches, zrow

    def geography_at_cells(self, ci: np.ndarray, cj: np.ndarray, m: int = GRID, off: int = GRID // 2):
        """Coast distance (Earth km, >= 0) and the wind-weighted fetch (Earth km) at coarse cells (2-D arrays of one
        rectangle; fractional cells allowed), interpolated from the grid of every m cells."""
        fa = (np.asarray(ci, dtype=np.float64) - off) / m
        fb = (np.asarray(cj, dtype=np.float64) - off) / m
        a0 = int(np.floor(fa.min()))
        a1 = int(np.floor(fa.max())) + 2
        b0 = int(np.floor(fb.min()))
        b1 = int(np.floor(fb.max())) + 2
        coast, fetches, zrow = self.geography(m, off, a0, a1, b0, b1)
        fetch = np.zeros_like(coast)
        for (_, _, wt), f in zip(self.winds(zrow), fetches):
            fetch += np.asarray(wt, dtype=np.float64)[:, None] * f if np.ndim(wt) else wt * f
        return np.maximum(_bilinear(coast, fa - a0, fb - b0), 0.0), _bilinear(fetch, fa - a0, fb - b0)

    # --- the channels -------------------------------------------------------------------------------------------

    def adjust_raw(self, raw: np.ndarray, ci: np.ndarray, cj: np.ndarray, zk: np.ndarray):
        """Sea-level temperature (raw[1]) and rain (raw[3]) of a raw conditioning stack, in place, before the world's
        offsets and the orographic rain. Returns what adjust_final needs."""
        if not self.active:
            return None
        t = self.tab
        lat = self.latitude(zk) if self.zones else None
        if self.zones:
            r = t.raw["temp"]
            med, iqr = t.band("temp", lat)
            raw[1] = med + (raw[1] - r["median"]) / r["iqr"] * iqr
            r = t.raw["rain"]
            med, iqr = t.band("rain", lat)
            raw[3] = np.exp(med + (np.log(np.maximum(raw[3], 1.0)) - r["median"]) / r["iqr"] * iqr)
        geo = None
        if self.strength > 0.0:
            coast, fetch = self.geography_at_cells(ci, cj)
            s = self.strength
            raw[1] = raw[1] + s * t.departure("temp", coast, fetch)
            raw[3] = raw[3] * np.exp(s * t.departure("rain", coast, fetch))
            geo = (coast, fetch)
        return lat, geo

    def adjust_final(self, cond: np.ndarray, raw: np.ndarray, state) -> np.ndarray:
        """Seasonality (cond[2]) and rain variability (cond[4]) of a finalized stack, in place; raw = the raw stack
        (its channels 2 and 4 are the untouched noise)."""
        if state is None:
            return cond
        lat, geo = state
        t = self.tab
        if lat is not None:
            r = t.raw["seasonality_residual"]
            med, iqr = t.band("seasonality", lat)
            cond[2] = np.exp(med + (raw[2] - r["median"]) / r["iqr"] * iqr)
            r = t.raw["rain_cv"]
            med, iqr = t.band("rain_cv", lat)
            cond[4] = np.exp(med + (np.log(np.maximum(raw[4], 1.0)) - r["median"]) / r["iqr"] * iqr)
        if geo is not None:
            coast, fetch = geo
            s = self.strength
            cond[2] = cond[2] * np.exp(s * t.departure("seasonality", coast, fetch))
            cond[4] = cond[4] * np.exp(s * t.departure("rain_cv", coast, fetch))
            if lat is None:  # the zones' own rain already goes with the temperature
                cond[3] = cond[3] * (self.tab.rain_on_earth(cond[1], cond[3]) / np.maximum(cond[3], 0.1)) ** min(s, 1.0)
        cond[1] = np.clip(cond[1], *TEMP_RANGE)
        cond[2] = np.clip(cond[2], *SEASONALITY_RANGE)
        cond[3] = np.clip(cond[3], *RAIN_RANGE)
        cond[4] = np.clip(cond[4], *RAIN_CV_RANGE)
        return cond

    # --- the map's outline (no noise) ---------------------------------------------------------------------------

    def outline(self, ci: np.ndarray, cj: np.ndarray, zk: np.ndarray, base_temp: np.ndarray, base_rain: np.ndarray):
        """Sea-level temperature and rain for the map where no coarse map exists yet, at regularly spaced (fractional)
        coarse cells: the zones' medians when on (else the given base), with the geography on a grid as coarse as the
        samples (every GRID cells at least)."""
        temp, rain = base_temp, base_rain
        if self.zones:
            lat = self.latitude(zk)
            temp = self.tab.band("temp", lat)[0] + (base_temp - 15.0)
            rain = np.exp(self.tab.band("rain", lat)[0]) * (base_rain / 900.0)
        if self.strength > 0.0:
            spacing = float(abs(ci[1, 0] - ci[0, 0])) if ci.shape[0] > 1 else 1.0
            m = GRID if spacing < 2 * GRID else 2 ** int(math.floor(math.log2(spacing)))
            coast, fetch = self.geography_at_cells(ci, cj, m, GRID // 2 if m == GRID else 0)
            temp = temp + self.strength * self.tab.departure("temp", coast, fetch)
            rain = rain * np.exp(self.strength * self.tab.departure("rain", coast, fetch))
            if not self.zones:
                rain = rain * (self.tab.rain_on_earth(temp, rain) / np.maximum(rain, 0.1)) ** min(self.strength, 1.0)
        return temp, rain


def _bilinear(g: np.ndarray, fa: np.ndarray, fb: np.ndarray) -> np.ndarray:
    a0 = np.clip(np.floor(fa).astype(np.int64), 0, g.shape[0] - 2)
    b0 = np.clip(np.floor(fb).astype(np.int64), 0, g.shape[1] - 2)
    ta = fa - a0
    tb = fb - b0
    return ((g[a0, b0] * (1 - tb) + g[a0, b0 + 1] * tb) * (1 - ta)
            + (g[a0 + 1, b0] * (1 - tb) + g[a0 + 1, b0 + 1] * tb) * ta)
