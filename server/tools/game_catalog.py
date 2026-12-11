"""A page to look through every picture and mesh in the game's files (Unity 6), with folders, a search box, details and a 3D view.

    server\\.venv\\Scripts\\python.exe -I server\\tools\\game_catalog.py --game "C:\\Geral\\SP2_ALT" --out server\\data\\catalog

Open index.html in the browser (it works from the disk, without a server or the internet). Nothing is changed in the game. The page holds
pictures and meshes of the game's content: it stays on this computer (server/data is not in the repository).

Folders: an asset Resources.Load finds by itself sits in the folder of its path; the others sit where the game uses them, under the prefab (by
its path) or the scene that holds the object, down its children (at most INNER levels deep).
"""
from __future__ import annotations

import argparse
import base64
import collections
import io
import json
import re
import shutil
import struct
import time
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

THUMB = 150          # px of the pictures in the grid
LARGE = 512          # px of the pictures in the details
INNER = 3            # levels of a prefab's children kept as folders
MOST_TRIANGLES = 2_000_000   # larger meshes get no 3D view
GO, TRANSFORM, RECT, MESHFILTER, RENDERER, SKINNED, MATERIAL, TEXTURE, MESH, TERRAIN, TERRAINDATA, LAYER = (
    1, 4, 224, 33, 23, 137, 21, 28, 43, 218, 156, 1953259897)
FORMATS = {1: "Alpha8", 3: "RGB24", 4: "RGBA32", 5: "ARGB32", 10: "DXT1", 12: "DXT5", 24: "BC6H", 25: "BC7", 26: "BC4", 27: "BC5", 28: "DXT1 crunched",
           29: "DXT5 crunched", 63: "R8"}


def align(p: int) -> int:
    return (p + 3) & ~3


def text(b: bytes, a: int = 0):
    n, = struct.unpack_from("<i", b, a)
    return b[a + 4:a + 4 + n].decode("utf8", "replace"), align(a + 4 + n)


class Assets:
    """The objects of one serialized file (version 22, no type trees, little-endian) and the files its references point into."""

    def __init__(self, data_folder: Path, name: str):
        self.name = name
        self.folder = data_folder
        self.f = open(data_folder / name, "rb")
        head = self.f.read(48)
        version, = struct.unpack(">I", head[8:12])
        if version != 22 or head[16] != 0:
            raise SystemExit(f"{name}: serialized file version {version}, this tool reads 22 little-endian")
        size, = struct.unpack(">I", head[20:24])
        self.start, = struct.unpack(">Q", head[32:40])
        d = self.f.read(size + 64)
        p = d.index(b"\0") + 1 + 4  # Unity's version, the platform
        if d[p]:
            raise SystemExit(f"{name}: has type trees; not supported")
        p += 1
        n, = struct.unpack_from("<i", d, p)
        p += 4
        classes = []
        for _ in range(n):
            c, _, _ = struct.unpack_from("<iBh", d, p)
            p += 7 + (16 if c == 114 else 0) + 16
            classes.append(c)
        n, = struct.unpack_from("<i", d, p)
        p += 4
        self.objects = {}
        for _ in range(n):
            p = align(p + 48) - 48
            pid, off, length, t = struct.unpack_from("<qqII", d, p)
            p += 24
            self.objects[pid] = (classes[t], off + self.start, length)
        n, = struct.unpack_from("<i", d, p)  # script types
        p += 4
        for _ in range(n):
            p = align(p + 48) - 48 + 12
        n, = struct.unpack_from("<i", d, p)
        p += 4
        self.externals = []
        for _ in range(n):
            p = d.index(b"\0", p) + 1 + 20
            e = d.index(b"\0", p)
            self.externals.append(d[p:e].decode().split("/")[-1])
            p = e + 1
        self.res = {}

    def kind(self, pid: int) -> int:
        o = self.objects.get(pid)
        return o[0] if o else 0

    def read(self, pid: int) -> bytes:
        _, off, length = self.objects[pid]
        self.f.seek(off)
        return self.f.read(length)

    def streamed(self, b: bytes) -> bytes | None:
        """Data kept in the .resS file beside (offset, size and name at the object's end)."""
        m = list(re.finditer(rb"[\w.]+\.resS", b[-200:]))
        if not m:
            return None
        name = m[-1][0].decode()
        i = len(b) - min(200, len(b)) + m[-1].start()
        off, size = struct.unpack_from("<QI", b, i - 16)
        if size == 0:
            return None
        f = self.res.setdefault(name, open(self.folder / name, "rb"))
        f.seek(off)
        return f.read(size)

    def pointers(self, b: bytes, kinds) -> list:
        """The objects of these classes the data points at (references inside this file)."""
        out = []
        for q in range(0, len(b) - 11, 4):
            f, t = struct.unpack_from("<iq", b, q)
            if f == 0 and self.kind(t) in kinds and t not in out:
                out.append(t)
        return out


def picture(a: Assets, b: bytes, p: int):
    """(width, height, format name, image or None) of a Texture2D whose fields start at p."""
    v = struct.unpack_from("<6i", b, p)
    w, h, size, fmt = v[1], v[2], v[3], v[5]
    name = FORMATS.get(fmt, f"format {fmt}")
    data = a.streamed(b)
    if data is None:
        i = b.rfind(struct.pack("<i", size))
        data = b[i + 4:] if i > 0 else b""
    img = None
    if fmt in (1, 3, 4, 5, 63):
        mode = {1: "L", 63: "L", 3: "RGB", 4: "RGBA", 5: "RGBA"}[fmt]
        raw = data[:w * h * len(mode)]
        if len(raw) == w * h * len(mode):
            if fmt == 5:
                raw = np.frombuffer(raw, "u1").reshape(-1, 4)[:, [1, 2, 3, 0]].tobytes()
            img = Image.frombytes(mode, (w, h), raw)
    elif fmt in (10, 12, 24, 25, 26, 27) and w >= 4 and h >= 4:
        block = 8 if fmt in (10, 26) else 16
        top = (w + 3) // 4 * ((h + 3) // 4) * block
        four = {10: b"DXT1", 12: b"DXT5"}.get(fmt, b"DX10")
        head = (b"DDS " + struct.pack("<7I", 124, 0x1007, h, w, top, 0, 0) + b"\0" * 44 + struct.pack("<2I4s5I", 32, 4, four, 0, 0, 0, 0, 0)
                + struct.pack("<5I", 0x1000, 0, 0, 0, 0))
        if four == b"DX10":
            head += struct.pack("<5I", {24: 95, 25: 98, 26: 80, 27: 83}[fmt], 3, 0, 1, 0)
        if len(data) >= top:
            img = Image.open(io.BytesIO(head + data[:top]))
            img.load()
    return w, h, name, None if img is None else img.convert("RGBA").transpose(Image.FLIP_TOP_BOTTOM)


def geometry(a: Assets, b: bytes, p: int):
    """(points n x 3, triangles of each part) of a Mesh whose fields start at p; None when its data can't be read here."""
    n, = struct.unpack_from("<i", b, p)
    if not 0 < n < 500:
        return None
    subs = [struct.unpack_from("<IIiIII6f", b, p + 4 + 48 * k) for k in range(n)]
    i, vc = p + 4 + 48 * n, 0
    for j in range(i, len(b) - 64, 4):
        vc, channels = struct.unpack_from("<ii", b, j)
        if channels == 14 and 3 <= vc < 5_000_000:
            break
    else:
        return None
    ch = [tuple(b[j + 8 + 4 * k:j + 12 + 4 * k]) for k in range(14)]
    size, = struct.unpack_from("<i", b, j + 64)
    data = b[j + 68:j + 68 + size] if size else a.streamed(b)
    count = sum(s[1] for s in subs)
    index = None
    for q in range(i, j, 4):
        length, = struct.unpack_from("<i", b, q)
        if length in (count * 2, count * 4) and q + 4 + length <= j:
            index = np.frombuffer(b, "<u2" if length == count * 2 else "<u4", count, q + 4).astype(np.int64)
            wide = 2 if length == count * 2 else 4
            break
    if data is None or index is None or ch[0][2] not in (0, 1):
        return None
    sizes = {0: 4, 1: 2, 2: 1, 3: 1, 4: 2, 5: 2, 6: 1, 7: 1, 8: 2, 9: 2, 10: 4, 11: 4}
    stride = sum(sizes.get(c[2], 4) * (c[3] & 15) for c in ch if c[0] == ch[0][0] and c[3] & 15)
    if stride * vc > len(data):
        return None
    raw = np.frombuffer(data, "u1", vc * stride).reshape(vc, stride)
    one = sizes[ch[0][2]]
    pts = np.frombuffer(raw[:, ch[0][1]:ch[0][1] + 3 * one].tobytes(), "<f4" if one == 4 else "<f2").reshape(vc, 3).astype(np.float64)
    parts = []
    for s in subs:
        if s[3] != 0:  # not triangles
            continue
        t = index[s[0] // wide:s[0] // wide + s[1]] + s[2]
        parts.append(t[:len(t) // 3 * 3].reshape(-1, 3))
    if not parts or not np.isfinite(pts).all() or max((t.max() for t in parts if len(t)), default=0) >= vc:
        return None
    return pts, parts


# Colours of a mesh's parts (the same in the page's 3D view).
PART_COLOURS = np.array([(196, 176, 146), (140, 172, 120), (128, 156, 196), (200, 140, 120), (176, 150, 196), (196, 190, 120), (120, 180, 176)], float)


def drawing(pts: np.ndarray, parts: list) -> Image.Image:
    """The mesh seen from a corner above, lit, its triangles drawn far to near at twice the size and then made smaller."""
    s = 2 * THUMB
    yaw, pitch = 0.65, 0.4
    cy, sy, cp, sp = np.cos(yaw), np.sin(yaw), np.cos(pitch), np.sin(pitch)
    x = pts[:, 0] * cy + pts[:, 2] * sy
    z = -pts[:, 0] * sy + pts[:, 2] * cy
    y = pts[:, 1] * cp - z * sp
    depth = pts[:, 1] * sp + z * cp
    used = np.unique(np.concatenate([t.ravel() for t in parts]))
    span = max(np.ptp(x[used]), np.ptp(y[used]), 1e-6) * 1.08
    u = (x - (x[used].min() + x[used].max()) / 2) / span * s + s / 2
    v = s / 2 - (y - (y[used].min() + y[used].max()) / 2) / span * s
    tri = np.concatenate(parts)
    colour = np.concatenate([np.repeat(PART_COLOURS[k % len(PART_COLOURS)][None], len(t), 0) for k, t in enumerate(parts)])
    p = pts[tri]
    normal = np.cross(p[:, 1] - p[:, 0], p[:, 2] - p[:, 0])
    normal /= np.maximum(np.linalg.norm(normal, axis=1), 1e-12)[:, None]
    light = 0.32 + 0.68 * np.abs(normal @ np.array([0.45, 0.75, 0.48]))
    area = np.abs((u[tri[:, 1]] - u[tri[:, 0]]) * (v[tri[:, 2]] - v[tri[:, 0]]) - (u[tri[:, 2]] - u[tri[:, 0]]) * (v[tri[:, 1]] - v[tri[:, 0]]))
    keep = np.nonzero(area > 0.02)[0]
    keep = keep[np.argsort(depth[tri[keep]].mean(1))]
    img = Image.new("RGB", (s, s), (226, 230, 236))
    draw = ImageDraw.Draw(img)
    rgb = (colour * light[:, None]).astype(int)
    for k in keep:
        a, b, c = tri[k]
        draw.polygon([(u[a], v[a]), (u[b], v[b]), (u[c], v[c])], fill=tuple(rgb[k]))
    return img.resize((THUMB, THUMB), Image.LANCZOS)


def resource_paths(folder: Path) -> dict:
    """(file, object id) -> the paths Resources.Load takes, from the resource manager in globalgamemanagers."""
    b = (folder / "globalgamemanagers").read_bytes()
    try:
        files = ["globalgamemanagers"] + Assets(folder, "globalgamemanagers").externals
    except SystemExit:
        files = []
    out = collections.defaultdict(list)
    for m in re.finditer(rb"[a-z0-9_\-. /()\[\]&+',#]{3,200}", b):
        a = m.start()
        for k in range(0, min(8, len(m[0]))):  # the length before the text can look like a letter
            n, = struct.unpack_from("<i", b, a + k - 4) if a + k >= 4 else (0,)
            if 3 <= n <= len(m[0]) - k:
                s = m[0][k:k + n]
                q = align(a + k + n)
                if q + 12 <= len(b):
                    f, pid = struct.unpack_from("<iq", b, q)
                    if 0 <= f < len(files) and 0 < pid < 10_000_000:
                        out[(files[f], pid)].append(s.decode())
                break
    return out


class Scene:
    """How one file's objects hang together: names, parents, what shows what."""

    def __init__(self, a: Assets, paths: dict):
        self.a = a
        self.paths = paths
        self.names, self.parent, self.go_of, self.shown_by = {}, {}, {}, collections.defaultdict(list)
        self.materials_of_go = collections.defaultdict(list)   # game object -> materials of its renderer
        self.material_names, self.textures_of = {}, collections.defaultdict(list)   # material or layer -> textures
        self.used_in = collections.defaultdict(list)            # texture -> materials, layers, terrain data
        self.terrain_go = {}                                     # terrain data -> game object
        transforms = {}
        for pid, (c, _, _) in a.objects.items():
            if c == GO:
                b = a.read(pid)
                n, = struct.unpack_from("<i", b, 0)
                self.names[pid] = text(b, 4 + 12 * n + 4)[0]
            elif c in (TRANSFORM, RECT):
                b = a.read(pid)
                go, = struct.unpack_from("<q", b, 4)
                n, = struct.unpack_from("<i", b, 52)
                father, = struct.unpack_from("<q", b, 56 + 12 * n + 4)
                transforms[pid] = (go, father)
        for t, (go, father) in transforms.items():
            if father in transforms:
                self.parent[go] = transforms[father][0]
        for pid, (c, _, _) in a.objects.items():
            if c in (MESHFILTER, RENDERER, SKINNED, TERRAIN):
                b = a.read(pid)
                go, = struct.unpack_from("<q", b, 4)
                if c == MESHFILTER:
                    mesh, = struct.unpack_from("<q", b, 16)
                    self.shown_by[mesh].append(go)
                elif c == TERRAIN:
                    for d in a.pointers(b, (TERRAINDATA,)):
                        self.terrain_go[d] = go
                else:
                    self.materials_of_go[go] += a.pointers(b, (MATERIAL,))
                    if c == SKINNED:
                        for m in a.pointers(b, (MESH,)):
                            self.shown_by[m].append(go)
            elif c in (MATERIAL, LAYER, TERRAINDATA):
                b = a.read(pid)
                self.material_names[pid] = text(b)[0]
                for t in a.pointers(b, (TEXTURE,)):
                    self.textures_of[pid].append(t)
                    self.used_in[t].append(pid)
        self.gos_of_material = collections.defaultdict(list)
        for go, ms in self.materials_of_go.items():
            for m in ms:
                self.gos_of_material[m].append(go)

    def chain(self, go: int) -> list:
        out = []
        while go in self.names and len(out) < 200:
            out.append(go)
            go = self.parent.get(go, 0)
        return out[::-1]

    def place(self, go: int) -> str:
        """Folder of what this game object shows: its prefab (by path) or file, then its parents."""
        chain = self.chain(go)
        if not chain:
            return f"{self.a.name} (other)"
        root = chain[0]
        own = self.paths.get((self.a.name, root))
        start = own[0] if own else f"{self.a.name}/{self.names[root]}"
        return "/".join([start] + [self.names[g] for g in chain[1:-1][:INNER]])

    def where(self, go: int) -> str:
        chain = self.chain(go)
        own = self.paths.get((self.a.name, chain[0])) if chain else None
        return " / ".join(([own[0]] if own else [self.a.name]) + [self.names[g] for g in chain])


def export_mesh(out: Path, key: str, pts: np.ndarray, parts: list) -> None:
    """The mesh for the page's 3D view: a script that hands it over as base64 (the page reads files from the disk, where fetch is refused)."""
    used = np.unique(np.concatenate([t.ravel() for t in parts]))
    remap = np.zeros(len(pts), np.int64)
    remap[used] = np.arange(len(used))
    head = np.array([len(used), len(parts)] + [len(t) * 3 for t in parts], "<u4")
    data = head.tobytes() + pts[used].astype("<f4").tobytes() + np.concatenate([remap[t].ravel() for t in parts]).astype("<u4").tobytes()
    (out / "m" / f"{key}.js").write_text(f'meshArrived("{key}","{base64.b64encode(data).decode()}")', encoding="ascii")


def catalogue(a: Assets, scene: Scene, out: Path, items: list, failed: collections.Counter) -> None:
    tag = "" if a.name == "resources.assets" else a.name.split(".")[0] + "-"
    index = {}
    for pid, (c, _, _) in sorted(a.objects.items()):
        if c not in (TEXTURE, MESH):
            continue
        b = a.read(pid)
        name, q = text(b)
        key = f"{tag}{pid}"
        e = {"k": "texture" if c == TEXTURE else "mesh", "n": name, "id": key, "file": a.name, "path": scene.paths.get((a.name, pid), [])[:3],
             "t": "", "L": "", "m3": 0, "z": 0, "info": "", "users": [], "rel": [], "mats": []}
        img = large = None
        try:
            if c == TEXTURE:
                w, h, fmt, img = picture(a, b, q)
                e["info"], e["z"] = f"{w} × {h} px, {fmt}", w * h
                if img is not None:
                    if img.getextrema()[3][0] == 255:
                        img = img.convert("RGB")
                    k = LARGE / max(img.size)
                    large = img.resize((max(4, round(img.width * min(k, 4))), max(4, round(img.height * min(k, 4)))), Image.LANCZOS)
                    k = THUMB / max(img.size)
                    img = img.resize((max(4, round(img.width * min(k, 8))), max(4, round(img.height * min(k, 8)))), Image.LANCZOS)
            else:
                g = geometry(a, b, q)
                if g is None:
                    e["info"] = "a mesh this tool can't read (compressed)"
                else:
                    pts, parts = g
                    tris = sum(len(t) for t in parts)
                    used = np.unique(np.concatenate([t.ravel() for t in parts]))
                    size = np.ptp(pts[used], axis=0)
                    e["info"] = f"{tris:,} triangles, {len(used):,} points, {len(parts)} part(s); {size[0]:.1f} × {size[1]:.1f} × {size[2]:.1f} m"
                    e["z"] = tris
                    img = drawing(pts, parts)
                    if 0 < tris <= MOST_TRIANGLES:
                        export_mesh(out, key, pts, parts)
                        e["m3"] = 1
        except Exception as x:
            e["info"] = e["info"] or "unreadable"
            failed[type(x).__name__] += 1
        for picture_, folder in ((img, "t"), (large, "L")):
            if picture_ is None:
                continue
            try:
                picture_.save(out / folder / f"{key}.webp", quality=72 if folder == "t" else 80)
                e[folder] = f"{folder}/{key}.webp"
            except (MemoryError, OSError, ValueError) as x:
                failed[f"{type(x).__name__}"] += 1
        if not e["t"]:
            failed["no picture: " + e["k"]] += 1

        # Where it sits and who uses it
        gos, folder = [], None
        if c == MESH:
            gos = scene.shown_by.get(pid, [])
            for go in gos:
                for m in scene.materials_of_go.get(go, []):
                    if m not in e["mats"]:
                        e["mats"].append(m)
        else:
            for m in scene.used_in.get(pid, []):
                e["mats"].append(m)
                gos += scene.gos_of_material.get(m, [])
                if m in scene.terrain_go:
                    gos.append(scene.terrain_go[m])
        if e["path"]:
            folder = e["path"][0].rsplit("/", 1)[0] if "/" in e["path"][0] else "(top)"
        elif gos:
            folder = scene.place(gos[0])
        else:
            folder = f"{a.name} (not placed: used by code or by another file)"
        e["folder"] = folder
        e["users"] = [scene.where(go) for go in gos[:12]]
        index[pid] = len(items)
        items.append(e)
    # Related items of this file: a mesh's pictures (through its materials), a picture's meshes.
    meshes_of_material = collections.defaultdict(list)
    for pid, i in index.items():
        if items[i]["k"] == "mesh":
            for m in items[i]["mats"]:
                meshes_of_material[m].append(i)
    for pid, i in index.items():
        e = items[i]
        rel = []
        for m in e["mats"]:
            rel += [index[t] for t in scene.textures_of.get(m, []) if t in index] if e["k"] == "mesh" else meshes_of_material.get(m, [])
        e["rel"] = list(dict.fromkeys(r for r in rel if r != i))[:40]
        e["mats"] = [scene.material_names.get(m, "?") for m in e["mats"]][:12]


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--game", default=r"C:\Geral\SP2_ALT")
    p.add_argument("--out", default=str(Path(__file__).resolve().parents[1] / "data" / "catalog"))
    args = p.parse_args()
    folder = next(Path(args.game).glob("*_Data"))
    out = Path(args.out)
    for sub in ("t", "L", "m"):
        shutil.rmtree(out / sub, ignore_errors=True)
        (out / sub).mkdir(parents=True, exist_ok=True)
    t0 = time.time()
    paths = resource_paths(folder)
    files = ["resources.assets", "globalgamemanagers.assets"] + sorted(x.name for x in folder.iterdir() if re.fullmatch(r"(level\d+|sharedassets\d+\.assets)", x.name))
    items, failed = [], collections.Counter()
    for file in files:
        try:
            a = Assets(folder, file)
        except SystemExit as x:
            print(x)
            continue
        found = len(items)
        catalogue(a, Scene(a, paths), out, items, failed)
        print(f"{file}: {len(items) - found} pictures and meshes ({time.time() - t0:.0f} s)")
    page = (Path(__file__).with_name("game_catalog.html").read_text(encoding="utf8")
            .replace("/*DATA*/[]", json.dumps(items, ensure_ascii=False, separators=(",", ":")).replace("</", "<\\/")))
    (out / "index.html").write_text(page, encoding="utf8")
    print(f"{len(items)} assets in {time.time() - t0:.0f} s -> {out / 'index.html'}; {sum(1 for e in items if e['path'])} with a path of their own, "
          f"{sum(e['m3'] for e in items)} meshes with a 3D view; {dict(failed)}")


if __name__ == "__main__":
    main()
