"""Airfields (stage C3): where each airport a region asked for is built, and the ground levelled for it.

The sites are chosen on the survey of drainage.PlanStore: the model's 30 m ground, two samples at a time (60 m at scale 1), of the whole
region. An airfield is a plane, tilted along the runway only: the strip (runway, shoulders, overruns) and an apron beside its middle. shape()
puts heights on it: exactly the plane inside, and outside no further from it than a bank of 1:4, which steepens so that it always ends.
shape() depends on the place alone, so blocks, fine units and their neighbours agree.
"""
from __future__ import annotations

import json
import struct
import threading
import uuid
from collections import namedtuple
from pathlib import Path

import numpy as np
from scipy import ndimage

from .. import drainage as D, valleys
from ..blocks import BLOCK as SIDE
from ..fastnoise import njit
from . import dams, farms as farms_, roads as roads_, villages as villages_

VERSION = 1  # goes up when a rule changes: the airfields are chosen again and only their blocks change

# length, width: the runway, m; half: of the level strip; over: past each end; apron: along the runway, and away from the strip;
# grade: of the runway at most; cut: m, at most; clear: metres out per metre up that the approach needs free; near: km from the
# settlement, at least
Kind = namedtuple("Kind", "name length width half over apron grade cut clear near paved")
KINDS = {
    "regional": Kind("regional", 1500.0, 30.0, 40.0, 60.0, (300.0, 160.0), 0.015, 20.0, 30.0, 2.5, True),
    "regional short": Kind("regional", 1200.0, 30.0, 40.0, 60.0, (300.0, 160.0), 0.015, 20.0, 30.0, 2.5, True),
    "local": Kind("local", 900.0, 23.0, 30.0, 45.0, (160.0, 100.0), 0.02, 10.0, 25.0, 1.5, True),
    "dirt": Kind("dirt", 600.0, 18.0, 20.0, 30.0, (80.0, 60.0), 0.04, 6.0, 20.0, 0.8, False),
    "mountain": Kind("mountain", 450.0, 15.0, 18.0, 20.0, (60.0, 50.0), 0.10, 6.0, 20.0, 0.8, False),
}
# What is tried for each request, the best first.
TRIES = {"regional": ("regional", "regional short", "local", "dirt"), "local": ("local", "dirt", "mountain"),
         "dirt": ("dirt", "mountain"), "mountain": ("dirt", "mountain")}
FARTHEST = 15.0  # km from the settlement
BORDER = 3900.0  # m from the region's border to the middle of the runway: its approaches end within the surveyed ground
APART = 4000.0  # m between two airfields
RIVER_M, SEA_M = 400.0, 350.0  # from the level ground to the middle of the nearest river or lake cell, at least; to the sea
PLAIN_KM, PLAIN_M = 1.5, 3.0  # this near a river or lake, the ground is this much above it at least: no flood plain
LOWEST = 3.0  # m over the sea
APPROACH = 3000.0  # m of clear approach
ONE_WAY = 0.06  # grade from which a runway is landed on uphill and left downhill only
RESERVED = {"city": 1200.0, "town": 600.0, "village": 250.0}  # m around a settlement kept for its houses
GROW = 1.5  # native samples around the strip and the apron that are level too: the ground between samples is flat to their edges
BANK = 4.0  # 1:4 ...
STEEPER = (80.0, 220.0)  # ... until 80 m out, then steeper; whatever is left ends 220 m further
REACH = 300.0
CHUNK = 32  # native px: what is looked at together for the fine units over changed ground


@njit(cache=True, nogil=True)
def _at(g, i, j):
    h, w = g.shape
    i = min(max(i, 0.0), h - 1.001)
    j = min(max(j, 0.0), w - 1.001)
    a, b = int(i), int(j)
    y, x = i - a, j - b
    return (g[a, b] * (1 - x) + g[a, b + 1] * x) * (1 - y) + (g[a + 1, b] * (1 - x) + g[a + 1, b + 1] * x) * y


@njit(cache=True, nogil=True)
def _clear(g, m, i, j, di, dj, end, z, grade, slope):
    """Whether the approach over one end is free. (di, dj): outwards along the runway; end: m from the middle to the strip's end; z: the height
    there; grade: of the runway's plane, up outwards."""
    d = 60.0
    while d < APPROACH + 90.0:
        wide = 60.0 + 0.1 * d
        lines = int(np.ceil(wide / 90.0))  # to each side
        for k in range(-lines, lines + 1):
            s = k * wide / lines
            y = i + ((end + d) * di - s * dj) / m
            x = j + ((end + d) * dj + s * di) / m
            if _at(g, y, x) > z + d / slope:
                return False
        d += 90.0
    return True


@njit(cache=True, nogil=True)
def scan(g, ok, m, centres, headings, half_len, half, a_along, a_out, grade_most, cut_most, slope, landing_up, out):
    """The airfield at each centre (rows, columns of g) for each heading (radians, 0 = north, clockwise) and apron side.
    out[c]: (cost of the earthworks, heading index, side, height of the middle, grade, largest cut, free ends as bits) of the best, cost inf: none."""
    nu = max(int(np.ceil(half_len / 45.0)), 2)
    nv = 2
    na = max(int(np.ceil(a_along / 45.0)), 1)
    nb = max(int(np.ceil(a_out / 45.0)), 1)
    us = np.empty((2 * nu + 1) * (2 * nv + 1) + (2 * na + 1) * nb)
    zs = np.empty_like(us)
    for c in range(len(centres)):
        ci, cj = centres[c, 0], centres[c, 1]
        out[c, 0] = np.inf
        for k in range(len(headings)):
            # the unit steps along the runway and to its right, in rows (south) and columns (east)
            ui, uj = -np.cos(headings[k]), np.sin(headings[k])
            vi, vj = uj, -ui
            n0 = 0
            lo, hi = np.inf, -np.inf
            most = 2.0 * cut_most + 2.0 * half_len * grade_most
            good = True
            for a in range(-nu, nu + 1):
                u = a * half_len / nu
                for b in range(-nv, nv + 1):
                    v = b * half / nv
                    i, j = ci + (u * ui + v * vi) / m, cj + (u * uj + v * vj) / m
                    if i < 0 or j < 0 or i >= g.shape[0] or j >= g.shape[1] or not ok[int(i), int(j)]:
                        good = False
                        break
                    z = _at(g, i, j)
                    lo, hi = min(lo, z), max(hi, z)
                    us[n0], zs[n0] = u, z
                    n0 += 1
                if not good or hi - lo > most:
                    good = False
                    break
            if not good:
                continue
            for side in (-1.0, 1.0):
                n = n0
                good = True
                for a in range(-na, na + 1):
                    u = a * a_along / na
                    for b in range(1, nb + 1):
                        v = side * (half + b * a_out / nb)
                        i, j = ci + (u * ui + v * vi) / m, cj + (u * uj + v * vj) / m
                        if i < 0 or j < 0 or i >= g.shape[0] or j >= g.shape[1] or not ok[int(i), int(j)]:
                            good = False
                            break
                        us[n], zs[n] = u, _at(g, i, j)
                        n += 1
                    if not good:
                        break
                if not good:
                    continue
                mu, mz = us[:n].mean(), zs[:n].mean()
                up = ((us[:n] - mu) * (zs[:n] - mz)).sum() / ((us[:n] - mu) ** 2).sum()
                up = min(max(up, -grade_most), grade_most)
                rest = zs[:n] - up * us[:n]
                lo, hi = rest.min(), rest.max()
                cut = 0.5 * (hi - lo)
                if cut > cut_most:
                    continue
                z = 0.5 * (hi + lo)
                if z - abs(up) * half_len < LOWEST:
                    continue
                cost = cut / cut_most + np.abs(rest - z).mean() / cut_most
                if cost >= out[c, 0]:
                    continue
                free = 0  # 1: free beyond the end the heading points to; 2: beyond the other
                if _clear(g, m, ci, cj, ui, uj, half_len, z + up * half_len, up, slope):
                    free |= 1
                if _clear(g, m, ci, cj, -ui, -uj, half_len, z - up * half_len, -up, slope):
                    free |= 2
                if abs(up) > landing_up:
                    free &= 2 if up > 0 else 1  # only over the low end
                if free == 0:
                    continue
                if free != 3:
                    cost += 0.8
                if cost < out[c, 0]:
                    out[c, 0], out[c, 1], out[c, 2], out[c, 3], out[c, 4], out[c, 5], out[c, 6] = cost, k, side, z, up, cut, free


def survey(plans, u: int, v: int, vertical: float) -> np.ndarray | None:
    """The region's ground two samples at a time (final metres), None while a tile of it is missing."""
    rows = []
    for a in tiles(u):
        row = [plans.survey(a, b) for b in tiles(v)]
        if any(t is None for t in row):
            return None
        rows.append(np.concatenate(row, axis=1))
    return np.concatenate(rows) * np.float32(vertical)


def tiles(u: int) -> range:
    n = D.N // D.GROUND
    return range(n * u, n * (u + 1))


def missing(plans, u: int, v: int) -> list:
    return [(a, b) for a in tiles(u) for b in tiles(v) if not plans.has_survey(a, b)]


def _rects(kind: Kind, side: float, spacing: float) -> list:
    """The level ground: (u0, u1, v0, v1) in m along the runway and to its right."""
    grow = GROW * spacing
    e = 0.5 * kind.length + kind.over
    al, ao = kind.apron
    v = sorted((side * kind.half, side * (kind.half + ao)))
    return [[-e - grow, e + grow, -kind.half - grow, kind.half + grow],
            [-0.5 * al - grow, 0.5 * al + grow, v[0] - grow, v[1] + grow]]


def choose(ground: np.ndarray, plan: dict, civil: dict, layout, u: int, v: int, wind_at) -> dict:
    """The airfields of region (u, v). ground: survey(); plan: its rivers; civil: settle's plan; wind_at(z km): the direction the wind
    comes from there (radians, 0 = north, clockwise)."""
    spacing = layout.spacing
    m = 2.0 * spacing
    n = len(ground)
    i0, j0 = (D.region_start(k) * D.CELL + 0.5 for k in (u, v))  # native px of ground[0, 0]
    cell = D.CELL * spacing
    ok = np.ones((D.N, D.N), dtype=bool)
    if plan["sea"].any():
        ok &= ndimage.distance_transform_edt(~plan["sea"]) * cell > SEA_M
    wet = ~plan["sea"] & ((plan["q"] >= D.Q_MIN) | (np.isfinite(plan["level"]) & (plan["kind"] > 0)))
    if wet.any():
        far, (a, b) = ndimage.distance_transform_edt(~wet, return_indices=True)
        floor = plan["ground"].astype(np.float64)
        level = np.fmax(floor, np.where(plan["kind"] > 0, plan["level"], np.nan))[a, b]
        ok &= (far - 0.71) * cell > RIVER_M  # from the cell's far corner
        ok &= (far * cell > PLAIN_KM * 1000.0) | ((floor - level) * layout.s.vertical_exaggeration > PLAIN_M)
    r = n // D.N
    ok = np.repeat(np.repeat(ok, r, 0), r, 1)
    towns = [((-p["z"] / spacing - i0) / 2.0, (p["x"] / spacing - j0) / 2.0, RESERVED[p["tier"]]) for p in civil["settlements"]]
    for ti, tj, radius in towns:
        k = int(radius / m) + 2
        a, b = max(int(ti) - k, 0), max(int(tj) - k, 0)
        y, x = np.ogrid[a:int(ti) + k + 1, b:int(tj) + k + 1]
        part = ok[a:int(ti) + k + 1, b:int(tj) + k + 1]
        part &= ((y - ti) ** 2 + (x - tj) ** 2 > (radius / m) ** 2)[:part.shape[0], :part.shape[1]]
    ground = np.ascontiguousarray(ground, dtype=np.float32)
    ok = np.ascontiguousarray(ok)
    rank = list(TRIES)
    asked = sorted((p for p in civil["settlements"] if p["airport"]), key=lambda p: (rank.index(p["airport"]), -p["people"], p["square"]))
    fields, none = [], []
    border = BORDER / m

    def allowed(c, ti, tj, kind):
        d = np.hypot(c[:, 0] - ti, c[:, 1] - tj) * m
        keep = (d <= FARTHEST * 1000.0) & (d >= kind.near * 1000.0) & (c >= border).all(axis=1) & (c <= n - 1 - border).all(axis=1)
        for f in fields:
            keep &= np.hypot(c[:, 0] - f["at"][0], c[:, 1] - f["at"][1]) * m >= APART
        i, j = np.clip(c.astype(int), 0, n - 1).T
        return keep & ok[i, j]

    for p in asked:
        ti, tj = (-p["z"] / spacing - i0) / 2.0, (p["x"] / spacing - j0) / 2.0
        best = None
        for t in TRIES[p["airport"]]:
            kind = KINDS[t]
            most = FARTHEST * 1000.0 / m
            step = max(int(round(240.0 / m)), 1)
            a = np.arange(np.floor(max(ti - most, border)), min(ti + most, n - 1 - border), step)
            b = np.arange(np.floor(max(tj - most, border)), min(tj + most, n - 1 - border), step)
            if not len(a) or not len(b):
                continue
            c = np.stack([k.ravel() for k in np.meshgrid(a, b, indexing="ij")], 1).astype(np.float64)
            c = c[allowed(c, ti, tj, kind)]
            wind = wind_at(p["z"] / 1000.0)
            for headings, shift in ((np.radians(np.arange(0.0, 180.0, 10.0)), None), (None, 1.0)):
                if shift is not None:
                    if best is None:
                        break
                    # finer around the best: 5 degrees, one sample
                    h = best[1]["heading"]
                    headings = np.radians([(h + x) % 180.0 for x in (-5.0, 0.0, 5.0)])
                    y, x = np.meshgrid(np.arange(-2.0, 3.0), np.arange(-2.0, 3.0), indexing="ij")
                    c = best[1]["at"] + np.stack([y.ravel(), x.ravel()], 1)
                    c = c[allowed(c, ti, tj, kind)]
                if not len(c):
                    break
                out = np.empty((len(c), 7))
                grow = GROW * spacing
                scan(ground, ok, m, c, headings, 0.5 * kind.length + kind.over + grow, kind.half + grow, 0.5 * kind.apron[0] + grow,
                     kind.apron[1], kind.grade, kind.cut, kind.clear, ONE_WAY, out)
                h = headings[np.where(np.isfinite(out[:, 0]), out[:, 1], 0).astype(int)]
                dy, dx = (c[:, 0] - ti) * m, (c[:, 1] - tj) * m
                d = np.hypot(dy, dx)
                past = np.abs(dy * np.sin(h) + dx * np.cos(h))  # from the settlement to the runway's line
                cost = (out[:, 0] + d / (FARTHEST * 1000.0) + 0.4 * (1.0 - np.abs(np.cos(h - wind)))
                        + 0.5 * ((past < 800.0) & (d < 6000.0)))
                k = int(np.argmin(cost))
                if np.isfinite(cost[k]) and (best is None or cost[k] < best[0]):
                    _, hk, side, z, up, cut, free = out[k]
                    best = (cost[k], {"at": c[k].copy(), "type": t, "heading": round(float(np.degrees(h[k])), 1), "side": int(side), "height": float(z),
                                      "grade": float(up), "cut": float(cut), "free": int(free), "km": float(d[k]) / 1000.0})
            if best is not None:
                break
        if best is None:
            none.append(p["name"])
            continue
        f = best[1]
        kind = KINDS[f["type"]]
        x, z = (j0 + 2.0 * f["at"][1]) * spacing, -(i0 + 2.0 * f["at"][0]) * spacing
        f.update(kind=kind.name, name=p["name"], town=p["square"], x=round(x, 2), z=round(z, 2), height=round(f["height"], 2), grade=round(f["grade"], 5),
                 cut=round(f["cut"], 1), km=round(f["km"], 1), length=kind.length, width=kind.width, half=kind.half, apron=list(kind.apron),
                 paved=kind.paved, id="{}_{}".format(*p["square"]), rects=_rects(kind, f["side"], spacing))
        fields.append(f)
    for f in fields:
        del f["at"]
    return {"u": u, "v": v, "fields": fields, "none": none}


# --- the ground ----------------------------------------------------------------------------------------------------------------------------

def _frame(f):
    h = np.radians(f["heading"])
    return np.sin(h), np.cos(h)


def bounds(f: dict) -> tuple:
    """(x0, z0, x1, z1), m: where shape() may change the ground."""
    s, c = _frame(f)
    x, z = [], []
    for u0, u1, v0, v1 in f["rects"]:
        for a in (u0, u1):
            for b in (v0, v1):
                x.append(f["x"] + a * s + b * c)
                z.append(f["z"] + a * c - b * s)
    return min(x) - REACH, min(z) - REACH, max(x) + REACH, max(z) + REACH


def touches(f: dict, i0: float, j0: float, size: float, spacing: float) -> bool:
    """Whether f changes ground within the native px [i0, i0 + size] x [j0, j0 + size]."""
    x0, z0, x1, z1 = bounds(f)
    return x1 >= j0 * spacing and x0 <= (j0 + size) * spacing and -z0 >= i0 * spacing and -z1 <= (i0 + size) * spacing


def plane(f: dict, x, z):
    """The height of the airfield's plane at world metres."""
    s, c = _frame(f)
    return f["height"] + f["grade"] * ((x - f["x"]) * s + (z - f["z"]) * c)


def shape(fields: list, h: np.ndarray, i0: float, j0: float, step: float, spacing: float) -> np.ndarray:
    """h with the airfields' ground: h[a, b] is the height (final m) at native px (i0 + a * step, j0 + b * step). h itself when nothing changes."""
    n = h.shape[0]
    out = h
    for f in fields:
        if not touches(f, i0, j0, (n - 1) * step, spacing):
            continue
        x0, z0, x1, z1 = bounds(f)
        k = lambda t, o: int(np.floor((t / spacing - o) / step))
        a, b = max(k(-z1, i0), 0), min(k(-z0, i0) + 2, n)
        c, d = max(k(x0, j0), 0), min(k(x1, j0) + 2, n)
        if a >= b or c >= d:
            continue
        # double precision from whole px: the same sample gets the same height from every block or unit that has it
        z = -(i0 + np.arange(a, b) * step)[:, None] * spacing
        x = (j0 + np.arange(c, d) * step)[None, :] * spacing
        sn, cs = _frame(f)
        dx, dz = x - f["x"], z - f["z"]
        u, v = dx * sn + dz * cs, dx * cs - dz * sn
        far, at = np.full(u.shape, np.inf), np.zeros(u.shape)
        for u0, u1, v0, v1 in f["rects"]:
            near = np.clip(u, u0, u1)
            r = np.hypot(u - near, v - np.clip(v, v0, v1))
            at = np.where(r < far, near, at)
            far = np.minimum(far, r)
        over = np.clip((far - STEEPER[0]) / STEEPER[1], 0.0, 1.0)
        with np.errstate(divide="ignore"):
            most = np.where(over < 1.0, far / BANK / (1.0 - over), np.inf)
        level = f["height"] + f["grade"] * at
        part = out[a:b, c:d]
        new = np.clip(part.astype(np.float64), level - most, level + most).astype(np.float32)
        if not np.array_equal(new, part):
            if out is h:
                out = h.copy()
            out[a:b, c:d] = new
    return out


def keep(fields: list, h: np.ndarray, new: np.ndarray, i0: float, j0: float, step: float, spacing: float) -> np.ndarray:
    """new, but on the airfields' level ground h: the road that ends there changes nothing on it."""
    n = h.shape[0]
    for f in fields:
        if new is h or not touches(f, i0, j0, (n - 1) * step, spacing):
            continue
        dz = -(i0 + np.arange(n) * step)[:, None] * spacing - f["z"]
        dx = (j0 + np.arange(n) * step)[None, :] * spacing - f["x"]
        sn, cs = _frame(f)
        u, v = dx * sn + dz * cs, dx * cs - dz * sn
        for u0, u1, v0, v1 in f["rects"]:
            new = np.where((u >= u0) & (u <= u1) & (v >= v0) & (v <= v1), h, new)
    return new


# --- a world's airfields and roads -----------------------------------------------------------------------------------------------------------

class Store:
    """The airfields and roads of a world's regions: a_<VERSION>_<u>_<v>.json and t_<roads.VERSION>_<u>_<v>.bin beside the civil plans, and what
    they changed since the world was opened. A region's come together: from publish() on, new blocks and fine units get them when they are
    written, and apply() levels those that are there already."""

    def __init__(self, folder, blocks, spacing: float, digest: str, on: bool):
        self.folder, self.blocks, self.spacing, self.on = Path(folder), blocks, spacing, on
        self.lock = threading.Lock()
        self.plans: dict = {}  # region -> choose()'s result
        self.roads: dict = {}  # region -> its roads and the stubs at its borders; before plans has the region
        self.villages: dict = {}  # region -> its villages; before plans has the region
        self.farms: dict = {}  # region -> its estates; before plans has the region. They change no ground, only their roads do
        self.sites: dict = {}  # region -> choose()'s result, without roads yet
        self.wanted: set = set()  # regions the airfields' thread still has work in
        self.failed: dict = {}
        self.trouble: dict = {}  # region -> steps that met a locked file
        self.lost: dict = {}  # ground tile -> surveys that failed
        self.changes: list = []  # ("block" or "fine", a, b), in order
        self.run = uuid.uuid4().hex[:8]  # versions count from the opening of the world
        self.returned = blocks.keep_airfields(f"{digest}|{VERSION}|{roads_.VERSION}|{villages_.VERSION}|{farms_.VERSION}" if on else "none")
        if on:
            for p in self.folder.glob(f"a_{VERSION}_*.json"):
                try:
                    q = json.loads(p.read_text(encoding="utf-8"))
                    for f in q["fields"]:
                        bounds(f), f["height"], f["grade"]
                    k = q["u"], q["v"]
                except (OSError, ValueError, KeyError, TypeError):
                    continue  # damaged: chosen again
                try:
                    laid = roads_.unpack(self.roads_path(*k).read_bytes())
                    self.villages[k] = villages_.unpack(self.villages_path(*k).read_bytes())
                    self.farms[k] = farms_.unpack(self.farms_path(*k).read_bytes())
                    self.roads[k] = laid["roads"] + laid["stubs"]
                    self.plans[k] = q
                except (OSError, ValueError, struct.error):
                    self.sites[k] = q
                self.wanted.add(k)  # the last run may have ended before all its blocks were levelled

    def want(self, u: int, v: int) -> None:
        if self.on and (u, v) not in self.plans and (u, v) not in self.failed:
            with self.lock:
                self.wanted.add((u, v))

    def done(self, u: int, v: int) -> None:
        with self.lock:
            self.wanted.discard((u, v))

    def waiting(self) -> list:
        with self.lock:
            return sorted(self.wanted)

    def roads_path(self, u: int, v: int) -> Path:
        return self.folder / f"t_{roads_.VERSION}_{u}_{v}.bin"

    def villages_path(self, u: int, v: int) -> Path:
        return self.folder / f"v_{villages_.VERSION}_{u}_{v}.bin"

    def farms_path(self, u: int, v: int) -> Path:
        return self.folder / f"f_{farms_.VERSION}_{u}_{v}.bin"

    def known(self, bi: int, bj: int) -> tuple[list, list, list]:
        """The airfields, the villages and the roads of the region block (bi, bj) is in: no other's touch it, but where a road crosses its border, and there
        both regions have the same stub."""
        k = D.region_of(bi), D.region_of(bj)
        p = self.plans.get(k)
        return (p["fields"], self.villages.get(k, []), self.roads.get(k, [])) if p else ([], [], [])

    def save(self, plan: dict, laid: dict | None = None) -> None:
        """laid: roads.plan()'s result (None: no roads)."""
        def write(path, data):
            tmp = path.with_suffix(".tmp")
            tmp.write_bytes(data)
            tmp.replace(path)
        write(self.roads_path(plan["u"], plan["v"]), roads_.pack(laid or {"u": plan["u"], "v": plan["v"], "roads": [], "stubs": []}))
        write(self.villages_path(plan["u"], plan["v"]), villages_.pack(plan["u"], plan["v"], laid["villages"] if laid else []))
        write(self.farms_path(plan["u"], plan["v"]), farms_.pack(plan["u"], plan["v"], laid["farms"] if laid else []))
        write(self.folder / f"a_{VERSION}_{plan['u']}_{plan['v']}.json", json.dumps(plan, separators=(",", ":"), ensure_ascii=False).encode("utf-8"))

    def publish(self, plan: dict, laid: dict | None = None) -> None:
        """Saved, and followed by everything written from now on."""
        self.save(plan, laid)
        k = plan["u"], plan["v"]
        self.roads[k] = roads_.unpack(self.roads_path(*k).read_bytes()) if laid else []  # as the file has them: whoever reads it agrees
        if laid:
            self.roads[k] = self.roads[k]["roads"] + self.roads[k]["stubs"]
        self.villages[k] = villages_.unpack(self.villages_path(*k).read_bytes())
        self.farms[k] = farms_.unpack(self.farms_path(*k).read_bytes())
        self.plans[k] = plan
        self.sites.pop(k, None)

    def shape_block(self, h: np.ndarray, bi: int, bj: int, levels: np.ndarray | None = None) -> np.ndarray:
        """levels: of the block's water, with every river (None: the sea only)."""
        fields, villages, roads = self.known(bi, bj)
        i0, j0 = bi * SIDE - SIDE // 2, bj * SIDE - SIDE // 2
        h = shape(fields, h, i0, j0, 1.0, self.spacing)
        if not roads and not villages:
            return h
        h = dams.ground(villages, h, i0, j0, 1.0, self.spacing)
        levels = dams.flood(villages, h, levels, i0, j0, 1.0, self.spacing)
        return self._civil(fields, villages, roads, h, np.zeros_like(h) if levels is None else levels, i0, j0, 1.0)

    def flood_block(self, h: np.ndarray, bi: int, bj: int, levels, every, rivers, generated: np.ndarray) -> tuple | None:
        """The water of a block whose ground is h (shape_block's of `generated`) with the reservoirs of its region, and under its cuts: (levels, those with
        every river, rivers) in place of the generated ones, or None when they stay as they are."""
        villages = dams.of(self.known(bi, bj)[1])
        i0, j0 = bi * SIDE - SIDE // 2, bj * SIDE - SIDE // 2
        v, w = (dams.flood(villages, h, roads_.dry_out(generated, h, a), i0, j0, 1.0, self.spacing) if n == 0 or a is not None else None for n, a in enumerate((levels, every)))
        lines = None if rivers is None or not villages else dams.lines(villages, valleys.unpack_lines(rivers), i0, j0, self.spacing)
        if v is levels and w is every and lines is None:
            return None
        return v, w, rivers if lines is None else valleys.pack_lines(lines, 1.0) if lines else None

    def _civil(self, fields, villages, roads, h, levels, i0, j0, step):
        s = villages_.shape(villages, h, levels, i0, j0, step, self.spacing)
        return keep(fields, h, roads_.shape(roads, s, levels, i0, j0, step, self.spacing), i0, j0, step, self.spacing)

    def behind_dams(self, levels: np.ndarray | None, i0: int, j0: int, step: float) -> np.ndarray | None:
        return levels if levels is None else dams.behind(self.known((i0 + SIDE // 2) // SIDE, (j0 + SIDE // 2) // SIDE)[1], levels, i0, j0, step, self.spacing)

    def shape_fine(self, h: np.ndarray, u: int, v: int, i0: int, j0: int, step: float, levels: np.ndarray | None = None) -> np.ndarray:
        """levels: the unit's water levels every half px."""
        fields, villages, roads = self.known((i0 + SIDE // 2) // SIDE, (j0 + SIDE // 2) // SIDE)
        h = shape(fields, h, i0, j0, step, self.spacing)
        if not roads and not villages:
            return h
        h = dams.ground(villages, h, i0, j0, step, self.spacing)
        if levels is None:
            levels = np.zeros_like(h)
        elif len(levels) != len(h):  # between two samples: the higher one
            full = np.repeat(np.repeat(levels, 2, 0), 2, 1)[:-1, :-1]
            full[1:-1:2] = np.maximum(full[:-2:2], full[2::2])
            full[:, 1:-1:2] = np.maximum(full[:, :-2:2], full[:, 2::2])
            levels = full
        return self._civil(fields, villages, roads, h, levels, i0, j0, step)

    def places(self, u: int, v: int) -> list:
        """The blocks of region (u, v) its airfields and roads lie in."""
        out = {(bi, bj) for f in self.plans[u, v]["fields"] for x0, z0, x1, z1 in [[k / self.spacing for k in bounds(f)]]
               for bi in range(int((-z1 + SIDE // 2) // SIDE), int((-z0 + SIDE // 2) // SIDE) + 1)
               for bj in range(int((x0 + SIDE // 2) // SIDE), int((x1 + SIDE // 2) // SIDE) + 1)}
        out |= roads_.places(self.roads.get((u, v), []), self.spacing) | villages_.places(self.villages.get((u, v), []))
        return sorted(k for k in out if (D.region_of(k[0]), D.region_of(k[1])) == (u, v))

    def apply(self, u: int, v: int) -> list:
        """Levels the blocks that were there before the plan; returns them. The caller keeps others from writing blocks and fine units."""
        return [k for k in self.places(u, v) if self.apply_block(*k)]

    def apply_block(self, bi: int, bj: int) -> bool:
        h = self.blocks.read(bi, bj)
        if h is None:
            return False
        o = self.blocks.read_original(bi, bj)  # there already, but the block not levelled: the last run ended between the two
        v, w, r = self.blocks.read_original_water(bi, bj)
        s = self.shape_block(h if o is None else o, bi, bj, v if w is None else w)
        wet, had = self.flood_block(s, bi, bj, v, w, r, h if o is None else o), self.blocks.read_levels(bi, bj)
        if wet is not None:
            now, had = wet[0] if wet[1] is None else wet[1], np.zeros_like(h) if had is None else had
            changed = np.zeros(h.shape, bool) if now is None else now != had
            if not changed.any() and wet[2] == self.blocks.read_rivers_bytes(bi, bj):
                wet = None
        if np.array_equal(s, h) and wet is None:
            return False
        # the fine units first: a run that ends here leaves the block to the next one
        i0, j0 = bi * SIDE - SIDE // 2, bj * SIDE - SIDE // 2
        gone = []
        for f in self.known(bi, bj)[0]:
            if touches(f, i0, j0, SIDE, self.spacing):
                x0, z0, x1, z1 = (k / self.spacing for k in bounds(f))
                i, j = int(-z1) - 1, int(x0) - 1
                gone += self.blocks.drop_fine(i, j, int(-z0) + 1 - i, int(x1) + 1 - j)
        i, j = np.nonzero(s != h if wet is None else (s != h) | changed)
        for a, b in sorted(set(zip((i // CHUNK).tolist(), (j // CHUNK).tolist()))):
            gone += self.blocks.drop_fine(i0 + a * CHUNK, j0 + b * CHUNK, CHUNK, CHUNK)
        self.changes += [("fine", *k) for k in gone]
        if wet is not None:
            self.blocks.write_flooded(bi, bj, *wet)
            self.changes.append(("water", bi, bj))
        self.blocks.write_shaped(bi, bj, h if o is None else o, s)
        self.changes.append(("block", bi, bj))
        return True

    def news(self, since: int) -> dict:
        n = len(self.changes)
        new = self.changes[max(min(since, n), 0):n]
        plans = sorted(list(self.plans.items()))  # copied: the airfields' thread adds to it
        return {"run": self.run, "version": n, "regions": len(plans), "blocks": sorted({k[1:] for k in new if k[0] == "block"}),
                "fine": sorted({k[1:] for k in new if k[0] == "fine"}), "water": sorted({k[1:] for k in new if k[0] == "water"}), "fields": [f for _, p in plans for f in p["fields"]],
                "folder": self.folder.name, "roads": [[*k, self.roads_path(*k).name] for k, _ in plans if self.roads.get(k)],
                "villages": [[*k, self.villages_path(*k).name] for k, _ in plans if self.villages.get(k)],
                "farms": [[*k, self.farms_path(*k).name] for k, _ in plans if self.farms.get(k)]}
