"""A page to look through every picture and mesh in the game's files (Unity 6, resources.assets), with a search box.

    server\\.venv\\Scripts\\python.exe -I server\\tools\\game_catalog.py --game "C:\\Geral\\SP2_ALT" --out server\\data\\catalog

Open index.html in the browser. Nothing is changed in the game. The page holds pictures of the game's content: it stays on this computer
(server/data is not in the repository).
"""
from __future__ import annotations

import argparse
import collections
import html
import io
import json
import re
import struct
import time
from pathlib import Path

import numpy as np
from PIL import Image

KINDS = {28: "texture", 43: "mesh"}
THUMB = 150


def align(p: int) -> int:
    return (p + 3) & ~3


class Assets:
    """The objects of one serialized file (version 22, no type trees, little-endian)."""

    def __init__(self, data_folder: Path, name: str):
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
        self.res = {}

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


def text(b: bytes, a: int = 0):
    n, = struct.unpack_from("<i", b, a)
    return b[a + 4:a + 4 + n].decode("utf8", "replace"), align(a + 4 + n)


FORMATS = {1: "Alpha8", 3: "RGB24", 4: "RGBA32", 5: "ARGB32", 10: "DXT1", 12: "DXT5", 24: "BC6H", 25: "BC7", 26: "BC4", 27: "BC5", 28: "DXT1 crunched",
           29: "DXT5 crunched", 63: "R8"}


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
    """(points, triangles as point indices, parts) of a Mesh whose fields start at p."""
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
    tri = [index[s[0] // wide:s[0] // wide + s[1]] + s[2] for s in subs if s[3] == 0]
    if not tri:
        return None
    tri = np.concatenate(tri)
    tri = tri[:len(tri) // 3 * 3].reshape(-1, 3)
    if len(tri) == 0 or tri.max() >= vc or not np.isfinite(pts).all():
        return None
    return pts, tri, subs


def drawing(pts: np.ndarray, tri: np.ndarray, rng) -> Image.Image:
    """The mesh seen from a corner above, lit; drawn with points spread over its triangles."""
    t = pts[tri]
    cross = np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0])
    area = np.linalg.norm(cross, axis=1)
    if area.sum() <= 0:
        return Image.new("RGB", (THUMB, THUMB), (200, 205, 212))
    pick = rng.choice(len(t), 45000, p=area / area.sum())
    r = rng.random((len(pick), 2))
    r = np.where(r.sum(1, keepdims=True) > 1, 1 - r, r)
    p = t[pick, 0] + (t[pick, 1] - t[pick, 0]) * r[:, :1] + (t[pick, 2] - t[pick, 0]) * r[:, 1:]
    normal = cross[pick] / np.maximum(area[pick], 1e-12)[:, None]
    yaw, pitch = 0.65, 0.4
    cy, sy, cp, sp = np.cos(yaw), np.sin(yaw), np.cos(pitch), np.sin(pitch)
    x = p[:, 0] * cy + p[:, 2] * sy
    d = -p[:, 0] * sy + p[:, 2] * cy
    y = p[:, 1] * cp - d * sp
    d = p[:, 1] * sp + d * cp
    span = max(np.ptp(x), np.ptp(y), 1e-6) * 1.08
    u = ((x - (x.min() + x.max()) / 2) / span * THUMB + THUMB / 2).astype(int).clip(0, THUMB - 1)
    v = (THUMB / 2 - (y - (y.min() + y.max()) / 2) / span * THUMB).astype(int).clip(0, THUMB - 1)
    light = 0.35 + 0.65 * np.abs(normal @ np.array([0.45, 0.75, 0.48]))
    img = np.full((THUMB, THUMB, 3), (226, 230, 236), np.uint8)
    o = np.argsort(d)
    img[v[o], u[o]] = (light[o, None] * np.array([190, 170, 140])).astype(np.uint8)
    return Image.fromarray(img)


def resource_paths(folder: Path) -> dict:
    """Object id in resources.assets -> the path Resources.Load takes (from the resource manager in globalgamemanagers)."""
    b = (folder / "globalgamemanagers").read_bytes()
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
                    if 0 <= f < 12 and 0 < pid < 10_000_000:
                        out[pid].append(s.decode())
                break
    return out


PAGE = """<!doctype html><meta charset=utf-8><title>SP2 assets</title><style>
body{font:14px system-ui;margin:0;background:#171b22;color:#dde3ea}header{position:sticky;top:0;background:#202733;padding:10px 14px;display:flex;gap:12px;
flex-wrap:wrap;align-items:center;z-index:2}input,select{font:inherit;padding:6px 9px;background:#12161d;color:inherit;border:1px solid #3b4656;border-radius:5px}
#q{width:280px}#g{display:grid;grid-template-columns:repeat(auto-fill,minmax(166px,1fr));gap:10px;padding:12px}.c{background:#232b37;border-radius:6px;padding:7px;
overflow-wrap:anywhere;font-size:12px}.c div.p{height:150px;display:flex;align-items:center;justify-content:center;background:repeating-conic-gradient(#39424f 0 25%,#2e3642 0 50%)
0/16px 16px}.c img{max-width:150px;max-height:150px}.c b{display:block;margin:5px 0 2px;font-size:13px}.m{color:#9aa7b8}.r{color:#8fd6a0}</style>
<header><input id=q placeholder="Search: name, path or object (e.g. grass rock)" autofocus><select id=k><option value="">Pictures and meshes<option value=texture>Pictures
<option value=mesh>Meshes</select><select id=s><option value=name>By name<option value=size>Largest first</select><label><input type=checkbox id=n> normal maps and masks too</label>
<label><input type=checkbox id=l> only what Resources.Load finds by itself</label><span id=c class=m></span></header><div id=g></div><script>
const A=DATA;const $=i=>document.getElementById(i);let show=[],at=0;
const aux=/(_n|_nrm|normal|normals|_ao|_mask|metallic|smoothness|specular|_occlusion|_height|_roughness|_mr|_orm|emission)$/i;
function more(){const f=document.createDocumentFragment();for(const e of show.slice(at,at+200)){const d=document.createElement('div');d.className='c';
const p=document.createElement('div');p.className='p';if(e.t){const i=new Image();i.loading='lazy';i.src=e.t;p.append(i)}else p.textContent='no preview';
const b=document.createElement('b');b.textContent=e.n;const m=document.createElement('div');m.className='m';m.textContent=e.i+' · id '+e.d+(e.u?' · in: '+e.u:'');d.append(p,b,m);
if(e.p){const r=document.createElement('div');r.className='r';r.textContent=e.p;d.append(r)}f.append(d)}$('g').append(f);at+=200}
function go(){const w=$('q').value.toLowerCase().split(/\\s+/).filter(Boolean);show=A.filter(e=>(!$('k').value||e.k==$('k').value)&&($('n').checked||e.k=='mesh'||!aux.test(e.n))
&&(!$('l').checked||e.p)&&w.every(x=>(e.n+' '+e.p+' '+e.u).toLowerCase().includes(x)));if($('s').value=='size')show=[...show].sort((a,b)=>b.z-a.z);
$('c').textContent=show.length+' of '+A.length;$('g').textContent='';at=0;more();scrollTo(0,0)}
for(const i of ['q','k','s','n','l'])$(i).addEventListener('input',go);addEventListener('scroll',()=>{if(innerHeight+scrollY>document.body.offsetHeight-900&&at<show.length)more()});go()</script>"""


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--game", default=r"C:\Geral\SP2_ALT")
    p.add_argument("--out", default=str(Path(__file__).resolve().parents[1] / "data" / "catalog"))
    args = p.parse_args()
    folder = next(Path(args.game).glob("*_Data"))
    out = Path(args.out)
    (out / "t").mkdir(parents=True, exist_ok=True)
    t0 = time.time()
    paths = resource_paths(folder)
    files = ["resources.assets", "globalgamemanagers.assets"] + sorted(x.name for x in folder.iterdir() if re.fullmatch(r"(level\d+|sharedassets\d+\.assets)", x.name))
    rows, failed = [], collections.Counter()
    rng = np.random.default_rng(1)
    for file in files:
        try:
            a = Assets(folder, file)
        except SystemExit as x:
            print(x)
            continue
        found = len(rows)
        read(a, file, paths if file == "resources.assets" else {}, out, rows, failed, rng)
        print(f"{file}: {len(rows) - found} pictures and meshes")
    rows.sort(key=lambda e: (e["n"].lower(), str(e["d"])))
    (out / "index.html").write_text(PAGE.replace("DATA", json.dumps(rows, ensure_ascii=False, separators=(",", ":")).replace("</", "<\\/")), encoding="utf8")
    print(f"{len(rows)} assets in {time.time() - t0:.0f} s -> {out / 'index.html'}; {sum(1 for e in rows if e['p'])} with a path of their own; {dict(failed)}")


def read(a: Assets, file: str, paths: dict, out: Path, rows: list, failed: collections.Counter, rng) -> None:
    """The pictures and meshes of one file into rows (their previews into out/t)."""
    tag = "" if file == "resources.assets" else file.split(".")[0] + ":"
    # Which game objects show each mesh, and which materials each picture is in.
    names = {}
    for pid, (c, _, _) in a.objects.items():
        if c == 1:
            b = a.read(pid)
            n, = struct.unpack_from("<i", b, 0)
            names[pid] = text(b, 4 + 12 * n + 4)[0]
    users = collections.defaultdict(list)
    ids = {pid for pid, (c, _, _) in a.objects.items() if c == 28}
    for pid, (c, _, _) in a.objects.items():
        if c == 33:
            b = a.read(pid)
            _, go, _, mesh = struct.unpack_from("<iqiq", b, 0)
            if go in names and names[go] not in users[mesh] and len(users[mesh]) < 4:
                users[mesh].append(names[go])
        elif c in (21, 1953259897):
            b = a.read(pid)
            name = text(b)[0]
            for q in range(0, len(b) - 12, 4):
                f, t = struct.unpack_from("<iq", b, q)
                if f == 0 and t in ids and name not in users[t] and len(users[t]) < 4:
                    users[t].append(name)
    for pid, (c, _, length) in sorted(a.objects.items()):
        if c not in KINDS:
            continue
        b = a.read(pid)
        name, q = text(b)
        e = {"k": KINDS[c], "n": name, "d": tag + str(pid), "u": ", ".join(users.get(pid, [])), "p": "; ".join(paths.get(pid, [])[:2]), "t": "", "z": 0}
        img = None
        try:
            if c == 28:
                w, h, fmt, img = picture(a, b, q)
                e["i"], e["z"] = f"{w}x{h} {fmt}", w * h
                if img is not None:
                    k = THUMB / max(img.size)
                    img = img.resize((max(4, round(img.width * min(k, 8))), max(4, round(img.height * min(k, 8)))))
                    if img.getextrema()[3][0] == 255:
                        img = img.convert("RGB")
            else:
                g = geometry(a, b, q)
                if g is None:
                    e["i"] = "mesh (not readable)"
                else:
                    size = np.ptp(g[0][np.unique(g[1])], axis=0)
                    e["i"], e["z"] = f"{len(g[1])} tri., {size[0]:.1f}x{size[1]:.1f}x{size[2]:.1f} m", len(g[1])
                    img = drawing(g[0], g[1], rng)
        except Exception as x:
            e.setdefault("i", "unreadable")
            failed[type(x).__name__] += 1
        if img is not None:
            try:
                img.save(out / f"t/{tag.rstrip(':')}{pid}.webp", quality=70)
                e["t"] = f"t/{tag.rstrip(':')}{pid}.webp"
            except (MemoryError, OSError, ValueError) as x:
                failed[f"{type(x).__name__}: {name}"] += 1
        if not e["t"]:
            failed["no preview: " + e["k"]] += 1
        rows.append(e)


if __name__ == "__main__":
    main()
