"""Relief from the tectonic setting: the coarse model's second channel (mean - p5 of a cell's signed-sqrt elevation,
how far its low ground sits below its mean) scaled by what the Earth shows for the same elevation near the same kind
of plate border.

The coarse model only sees our elevation (and climate), so it gives a 500 m cell the relief of an average 500 m cell
of the Earth, whether it is a shield 2000 km from any border or the foothills of a range over a subduction zone. On
the Earth the second is ~4x as rugged and the first ~0.8x (relief_table.json, from tools/earth_calibration.py relief:
ETOPO cells by the nearest PB2002 border). The model's own relief is kept and multiplied by that factor, so its
spatial detail and its scale (the training's resolution) stay; only the setting is added.
"""
from __future__ import annotations

import json
from pathlib import Path

import numpy as np

TABLE_PATH = Path(__file__).with_name("relief_table.json")
GROUPS = ("collision", "sub_cont", "sub_ocean", "ridge", "rift", "otf", "ctf", "far")
FAR = GROUPS.index("far")


class ReliefTable:
    def __init__(self, path: Path = TABLE_PATH):
        t = json.loads(path.read_text(encoding="utf-8"))
        e = np.asarray(t["elev_edges"], dtype=np.float64)
        mid = 0.5 * (e[:-1] + e[1:])
        self.e_centres = np.sign(mid) * np.sqrt(np.abs(mid))  # bin centres, signed sqrt (the model's space)
        self.groups = []
        for name in GROUPS:
            g = t["groups"][name]
            edges = np.asarray(g["edges"], dtype=np.float64)
            self.groups.append((0.5 * (edges[:-1] + edges[1:]), np.asarray(g["log_ratio"], dtype=np.float64)))
        self.far_km = float(np.asarray(t["groups"]["far"]["edges"])[0])

    @staticmethod
    def _frac(x, centres):
        """Fractional index of x among bin centres (clamped at both ends), as (i0, i1, f)."""
        f = np.interp(x, centres, np.arange(centres.size, dtype=np.float64))
        i0 = np.floor(f).astype(np.int64)
        i1 = np.minimum(i0 + 1, centres.size - 1)
        return i0, i1, f - i0

    def log_ratio(self, group: np.ndarray, dist: np.ndarray, elev_sqrt: np.ndarray) -> np.ndarray:
        """Log factor on the model's relief per cell: bilinear in (distance bin, elevation bin) within its group."""
        out = np.zeros(np.shape(elev_sqrt), dtype=np.float64)
        e0, e1, fe = self._frac(elev_sqrt, self.e_centres)
        for gi, (d_centres, lr) in enumerate(self.groups):
            m = group == gi
            if not m.any():
                continue
            d0, d1, fd = self._frac(dist[m], d_centres)
            a0, a1, fa = e0[m], e1[m], fe[m]
            top = lr[d0, a0] * (1.0 - fa) + lr[d0, a1] * fa
            bottom = lr[d1, a0] * (1.0 - fa) + lr[d1, a1] * fa
            out[m] = top * (1.0 - fd) + bottom * fd
        return out

    def classify(self, view: dict, unit_km: float):
        """Group and distance of each point from Tectonics.plates_view, as the Earth's cells were sorted: the nearest
        border's kind, its distance in belt units (Earth km, stretched with small sub-plates: unit_km game km each),
        signed > 0 on the overriding side of convergent borders; "far" past the table's last distance."""
        d = view["border_km"] / unit_km
        conv, c1, c2, over = view["conv"], view["cont"], view["cont2"], view["over"]
        closing, opening = conv > 0.25, conv < -0.25
        land1, land2 = c1 > 0.5, c2 > 0.5
        g = np.full(np.shape(d), FAR, dtype=np.int64)
        g[closing & land1 & land2] = GROUPS.index("collision")
        g[closing & (land1 ^ land2)] = GROUPS.index("sub_cont")
        g[closing & ~land1 & ~land2] = GROUPS.index("sub_ocean")
        g[opening & ~land1 & ~land2] = GROUPS.index("ridge")
        g[opening & land1 & land2] = GROUPS.index("rift")
        g[~closing & ~opening & ~land1] = GROUPS.index("otf")
        g[~closing & ~opening & land1] = GROUPS.index("ctf")
        sign = np.ones(np.shape(d))
        sign[(g == GROUPS.index("collision")) & (over < 0.5)] = -1.0
        sign[(g == GROUPS.index("sub_cont")) & ~land1] = -1.0
        sign[(g == GROUPS.index("sub_ocean")) & (over < 0.5)] = -1.0
        g[d > self.far_km] = FAR
        return g, np.where(g == FAR, d, sign * d)


_TABLE: ReliefTable | None = None


def table() -> ReliefTable:
    global _TABLE
    if _TABLE is None:
        _TABLE = ReliefTable()
    return _TABLE
