"""What stands in the game's prefabs (Unity 6): every object Resources.Load can bring, down its children, with its size, triangles and scripts, and pictures of them.

    server\\.venv\\Scripts\\python.exe -I server\\tools\\game_prefabs.py list  [--game "C:\\Geral\\SP2_ALT"] [--under flight/] > list.txt
    server\\.venv\\Scripts\\python.exe -I server\\tools\\game_prefabs.py draw names.txt out_folder

names.txt: a line for each picture, "path" or "path|child/child". Nothing is changed in the game; the pictures stay on this computer.
"""
from __future__ import annotations

import argparse
import collections
import re
import struct
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parent))
from game_catalog import GO, MATERIAL, MESH, MESHFILTER, RENDERER, SKINNED, TEXTURE, TRANSFORM, RECT, Assets, geometry, picture, resource_paths, text  # noqa: E402

SCRIPT, LODGROUP, COLLIDERS = 114, 205, (64, 65, 135, 136)


def matrix(b: bytes) -> np.ndarray:
    x, y, z, w = struct.unpack_from("<4f", b, 12)
    p, s = struct.unpack_from("<3f", b, 28), struct.unpack_from("<3f", b, 40)
    r = np.array([[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)], [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
                  [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])
    m = np.eye(4)
    m[:3, :3], m[:3, 3] = r * s, p
    return m


class Prefabs:
    def __init__(self, game: Path):
        self.folder = next(game.glob("*_Data"))
        self.files = {}
        a = self.a = self.file("resources.assets")
        self.name, self.active, self.parts, self.of, self.local, self.kids, self.father = {}, {}, collections.defaultdict(list), {}, {}, collections.defaultdict(list), {}
        for pid, (c, _, _) in a.objects.items():
            if c == GO:
                b = a.read(pid)
                n, = struct.unpack_from("<i", b, 0)
                self.name[pid], _ = text(b, 4 + 12 * n + 4)
                k, = struct.unpack_from("<i", b, 4 + 12 * n + 4)
                e = 4 + 12 * n + 8 + k
                self.active[pid] = bool(b[((e + 3) & ~3) + 2])
                self.parts[pid] = [struct.unpack_from("<iq", b, 4 + 12 * k) for k in range(n)]
            elif c in (TRANSFORM, RECT):
                b = a.read(pid)
                go, = struct.unpack_from("<q", b, 4)
                n, = struct.unpack_from("<i", b, 52)
                self.of[pid] = go
                self.local[go] = matrix(b)
                self.father[pid] = struct.unpack_from("<q", b, 56 + 12 * n + 4)[0]
        for t, f in self.father.items():
            if f in self.of:
                self.kids[self.of[f]].append(self.of[t])
        self.roots = {}
        for (f, pid), paths in resource_paths(self.folder).items():
            if f == "resources.assets" and a.kind(pid) == GO:
                self.roots[paths[0]] = pid
        self.meshes, self.sizes, self.colours = {}, {}, {}

    def file(self, name: str) -> Assets | None:
        if name not in self.files:
            try:
                self.files[name] = Assets(self.folder, name)
            except (OSError, SystemExit):
                self.files[name] = None
        return self.files[name]

    def to(self, f: int, pid: int):
        a = self.a if f == 0 else self.file(self.a.externals[f - 1]) if 0 < f <= len(self.a.externals) else None
        return a, pid

    def shown(self, go: int):
        """(mesh, its materials) of one object, or None."""
        mesh, mats = None, []
        for f, c in self.parts[go]:
            k = self.a.kind(c) if f == 0 else 0
            if k in (MESHFILTER, SKINNED, RENDERER):
                b = self.a.read(c)
                if k == MESHFILTER:
                    mesh = struct.unpack_from("<iq", b, 12)
                else:
                    if not b[12]:  # switched off
                        return None
                    mats = self.a.pointers(b, (MATERIAL,))
                    if k == SKINNED:
                        m = self.a.pointers(b, (MESH,))
                        mesh = (0, m[0]) if m else None
        return (mesh, mats) if mesh and mesh[1] and mats else None

    def mesh(self, ref):
        if ref not in self.meshes:
            a, pid = self.to(*ref)
            self.meshes[ref] = None
            if a is not None and a.kind(pid) == MESH:
                b = a.read(pid)
                try:
                    self.meshes[ref] = geometry(a, b, text(b)[1])
                except (struct.error, ValueError, IndexError, OSError):
                    pass
        return self.meshes[ref]

    def size(self, ref):
        if ref not in self.sizes:
            g = self.mesh(ref)
            self.sizes[ref] = None if g is None else (g[0].min(0), g[0].max(0), sum(len(t) for t in g[1]))
            self.meshes.pop(ref, None)
        return self.sizes[ref]

    def walk(self, go: int, m: np.ndarray, off=False):
        """Every object that is drawn below: (object, matrix, mesh, materials); of the levels of detail only the finest."""
        s = self.shown(go)
        if s:
            yield go, m, s[0], s[1]
        kids = [k for k in self.kids[go] if off or self.active.get(k)]
        if any(re.search(r"lod_?0", self.name[k], re.I) for k in kids):
            kids = [k for k in kids if not re.search(r"lod_?[1-9]", self.name[k], re.I)]
        for k in kids:
            yield from self.walk(k, m @ self.local[k])

    def extent(self, go: int, m=np.eye(4)):
        lo, hi, tris, n = np.full(3, np.inf), np.full(3, -np.inf), 0, 0
        for _, w, ref, _ in self.walk(go, m):
            s = self.size(ref)
            if s is None:
                continue
            box = np.array([[s[i & 1][0], s[i >> 1 & 1][1], s[i >> 2][2], 1.0] for i in range(8)]) @ w.T
            lo, hi, tris, n = np.minimum(lo, box[:, :3].min(0)), np.maximum(hi, box[:, :3].max(0)), tris + s[2], n + 1
        return lo, hi, tris, n

    def find(self, path: str, child: str = "") -> tuple:
        go = self.roots[path]
        m = self.local[go].copy()
        m[:3, 3] = 0.0
        for step in [s for s in child.split("/") if s]:
            go = next(k for k in self.kids[go] if self.name[k] == step)
            m = m @ self.local[go]
        return go, m

    def colour(self, mats: list, k: int) -> np.ndarray:
        m = mats[min(k, len(mats) - 1)]
        if m not in self.colours:
            self.colours[m] = np.array([170.0, 170.0, 170.0])
            b = self.a.read(m)
            for t in self.a.pointers(b, (TEXTURE,))[:1]:
                try:
                    tb = self.a.read(t)
                    im = picture(self.a, tb, text(tb)[1])
                    im = im[0] if isinstance(im, tuple) else im
                    self.colours[m] = np.asarray(im.convert("RGB").resize((8, 8), Image.BOX), float).mean((0, 1))
                except Exception:  # crunched
                    pass
        return self.colours[m]

    def draw(self, go: int, m: np.ndarray, px: int = 420) -> Image.Image:
        lo, hi, _, _ = self.extent(go, m)
        mid, big = (lo + hi) / 2, np.linalg.norm(hi - lo)
        ax, up = np.radians(35.0), np.radians(28.0)
        right = np.array([np.cos(ax), 0, -np.sin(ax)])
        fwd = np.array([np.sin(ax) * np.cos(up), -np.sin(up), np.cos(ax) * np.cos(up)])
        top = np.cross(fwd, right)
        tri, col = [], []
        for _, w, ref, mats in self.walk(go, m):
            g = self.mesh(ref)
            if g is None:
                continue
            p = g[0] @ w[:3, :3].T + w[:3, 3] - mid
            for k, t in enumerate(g[1]):
                tri.append(p[t])
                col.append(np.tile(self.colour(mats, k), (len(t), 1)))
        im = Image.new("RGB", (px, px), (236, 240, 244))
        if not tri:
            return im
        tri, col = np.concatenate(tri), np.concatenate(col)
        n = np.cross(tri[:, 1] - tri[:, 0], tri[:, 2] - tri[:, 0])
        n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-9)
        light = 0.62 + 0.38 * np.abs(n @ np.array([0.35, 0.85, -0.4]))
        s = px * 0.95 / big
        u, v, d = tri @ right * s + px / 2, px / 2 - tri @ top * s, (tri @ fwd).mean(1)
        area = np.abs((u[:, 1] - u[:, 0]) * (v[:, 2] - v[:, 0]) - (u[:, 2] - u[:, 0]) * (v[:, 1] - v[:, 0]))
        dr = ImageDraw.Draw(im)
        order = [i for i in np.argsort(-d) if area[i] > 0.15]
        c = (col * light[:, None]).clip(0, 255).astype(int)
        for i in order:
            dr.polygon(list(zip(u[i].tolist(), v[i].tolist())), fill=tuple(c[i].tolist()))
        return im


def listing(p: Prefabs, under: str, deep: int) -> None:
    for path in sorted(p.roots):
        if not path.startswith(under):
            continue
        go = p.roots[path]
        m = p.local[go].copy()
        m[:3, 3] = 0.0

        def show(go, m, level, name):
            lo, hi, tris, n = p.extent(go, m)
            if n == 0:
                return
            w = hi - lo
            print(f"{'  ' * level}{name}  {w[0]:.0f}x{w[2]:.0f}x{w[1]:.0f} m  {tris} tri  {n} obj")
            if level >= deep:
                return
            seen = collections.Counter()
            for k in p.kids[go]:
                if not p.active.get(k):
                    continue
                base = re.sub(r" \(\d+\)$", "", p.name[k])
                seen[base] += 1
                if seen[base] == 1:
                    show(k, m @ p.local[k], level + 1, p.name[k])
            more = {b: c for b, c in seen.items() if c > 1}
            if more:
                print("  " * (level + 1) + "(more: " + ", ".join(f"{b} x{c}" for b, c in more.items()) + ")")

        show(go, m, 0, path)


def main() -> None:
    q = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    q.add_argument("what", choices=("list", "draw"))
    q.add_argument("names", nargs="?")
    q.add_argument("out", nargs="?")
    q.add_argument("--game", default=r"C:\Geral\SP2_ALT")
    q.add_argument("--under", default="flight/")
    q.add_argument("--deep", type=int, default=3)
    o = q.parse_args()
    p = Prefabs(Path(o.game))
    if o.what == "list":
        listing(p, o.under, o.deep)
        return
    out = Path(o.out)
    out.mkdir(parents=True, exist_ok=True)
    pictures = []
    for line in Path(o.names).read_text(encoding="utf-8").splitlines():
        if not line.strip():
            continue
        path, _, child = line.partition("|")
        try:
            go, m = p.find(path.lower(), child)
        except (KeyError, StopIteration):
            print("NOT FOUND", line)
            continue
        lo, hi, tris, _ = p.extent(go, m)
        im = p.draw(go, m)
        w = hi - lo
        ImageDraw.Draw(im).text((5, 4), f"{len(pictures) + 1}. {path.split('/')[-1]}|{child}\n{w[0]:.0f}x{w[2]:.0f}x{w[1]:.0f} m, {tris} tri", fill=(160, 0, 0))
        pictures.append(im)
    for s in range(0, len(pictures), 20):
        g = pictures[s:s + 20]
        sheet = Image.new("RGB", (4 * 420, 420 * ((len(g) + 3) // 4)), (255, 255, 255))
        for k, im in enumerate(g):
            sheet.paste(im, (k % 4 * 420, k // 4 * 420))
        sheet.save(out / f"sheet_{s // 20}.jpg", quality=85)
        print(out / f"sheet_{s // 20}.jpg", len(g))


if __name__ == "__main__":
    main()
