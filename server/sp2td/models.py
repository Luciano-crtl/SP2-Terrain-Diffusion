"""Where the model files live: server/.cache/models/export (put there by install.py) or the Hugging Face cache, at pinned revisions.

Both repositories are pinned so a model update upstream cannot change the terrain of an existing seed.
"""
from __future__ import annotations

import hashlib
from pathlib import Path

from . import SERVER_ROOT

TORCH_REPO = "xandergos/terrain-diffusion-30m"
TORCH_REVISION = "9ef8030cb805b433b98ec25c5dddefbac07a9e26"

ONNX_REPO = "xandergos/terrain-diffusion-30m-onnx"
ONNX_REVISION = "ad2df557eca5645f588766101cf3bc3682455c3e"
# name -> (size in bytes, sha256 or None), from the HF API at ONNX_REVISION.
ONNX_FILES = {
    "coarse_model.onnx": (22497125, "d6ca15b21b2e35d5e594a9ac7a4249a2376590c0ad2b5b49a1e6e2d033450008"),
    "decoder_model.onnx": (223854143, "6473ae47ca6ec4d743d30fe4f5d381fe4158899714eff09b762005bdbdef68c1"),
    "base_model.onnx": (2029994361, "543de788f73d0a4012685c908259f615601102aace4751aeccec64154ba145c0"),
    "pipeline_data.json": (12226, None),
    "world_pipeline_config.json": (774, None),
}


# The installer's copy of the export: install.py deletes the big networks once their fp16 versions are made (backend_onnx.py).
EXPORT = SERVER_ROOT / ".cache" / "models" / "export"


def torch_model_dir(download: bool = False) -> Path:
    """Local snapshot of the torch weights (config.json + coarse/base/decoder subfolders)."""
    from huggingface_hub import snapshot_download

    try:
        return Path(snapshot_download(TORCH_REPO, revision=TORCH_REVISION, local_files_only=True))
    except Exception:
        if not download:
            raise
    print(f"[models] downloading {TORCH_REPO}@{TORCH_REVISION[:8]} (~1.14 GB) to the Hugging Face cache")
    return Path(snapshot_download(TORCH_REPO, revision=TORCH_REVISION))


def _sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(16 << 20), b""):
            h.update(block)
    return h.hexdigest()


def onnx_model_dir(download: bool = False, verify: bool = False) -> Path | None:
    """Folder holding the official ONNX export, or None when it is not in the cache and download is False.

    A download is checked against the published sizes and sha256; verify=True rechecks a cached copy (~10 s).
    """
    if all((EXPORT / name).exists() and (EXPORT / name).stat().st_size == size for name, (size, _) in ONNX_FILES.items()):
        return EXPORT
    from huggingface_hub import hf_hub_download

    folder = None
    for name, (size, sha) in ONNX_FILES.items():
        try:
            p = Path(hf_hub_download(ONNX_REPO, name, revision=ONNX_REVISION, local_files_only=True))
            fresh = False
        except Exception:
            if not download:
                return None
            print(f"[models] downloading {ONNX_REPO}/{name} ({size / 1e6:.0f} MB)")
            p = Path(hf_hub_download(ONNX_REPO, name, revision=ONNX_REVISION))
            fresh = True
        if p.stat().st_size != size:
            raise RuntimeError(f"{p}: {p.stat().st_size} bytes, expected {size}")
        if sha and (fresh or verify) and _sha256(p) != sha:
            raise RuntimeError(f"{p}: sha256 mismatch")
        folder = p.parent
    return folder


def config_dir() -> Path | None:
    """Folder with world_pipeline_config.json; the networks themselves may be gone (install.py keeps only the versions in use)."""
    return EXPORT if (EXPORT / "world_pipeline_config.json").exists() else onnx_model_dir()


def fetch(url: str, target: Path, size: int | None, sha: str | None, say=print) -> None:
    """Downloads a file, checked by size and sha256. An interrupted download goes on where it stopped."""
    import time
    from urllib.error import HTTPError
    from urllib.request import Request, urlopen

    target.parent.mkdir(parents=True, exist_ok=True)
    part = target.with_name(target.name + ".part")
    if not size:
        part.unlink(missing_ok=True)  # nothing says how much of it is there
    failures = 0
    while True:
        have = part.stat().st_size if part.exists() else 0
        if size and have > size:
            part.unlink()
            continue
        if size and have == size:
            break
        try:
            headers = {"User-Agent": "terrain-setup"}
            if have:
                headers["Range"] = f"bytes={have}-"
            with urlopen(Request(url, headers=headers), timeout=60) as r:  # noqa: S310 (https addresses written in this file)
                if have and r.status != 206:  # the server sent the whole file again
                    have = 0
                told = time.monotonic()
                with open(part, "ab" if have else "wb") as f:
                    while block := r.read(1 << 20):
                        f.write(block)
                        have += len(block)
                        if size and size > 5e6 and time.monotonic() - told > 1:
                            told = time.monotonic()
                            say(f"    {target.name}: {have / 1e6:.0f} of {size / 1e6:.0f} MB ({100 * have / size:.0f} %)")
            if not size or have == size:
                break
            raise OSError(f"the connection ended at {have} of {size} bytes")
        except HTTPError as e:
            if e.code < 500 and e.code not in (408, 429):
                raise RuntimeError(f"{url}: {e}") from None
            error = e
        except OSError as e:
            error = e
        failures += 1
        if failures > 8:
            raise RuntimeError(f"{url}: {error}")
        say(f"    {target.name}: {error}; trying again")
        time.sleep(min(30, 2 ** failures))
    if sha and _sha256(part) != sha:
        part.unlink()
        raise RuntimeError(f"{target.name}: the downloaded file is not the expected one (sha256)")
    part.replace(target)


def _take(sources: list, target: Path, size: int | None, sha: str | None) -> bool:
    """The published file from one of these places of this computer, if it is there: a second name for it on the same drive, else a copy."""
    import os
    import shutil

    for source in map(Path, sources):
        try:
            if not source.is_file() or (size and source.stat().st_size != size) or (sha and _sha256(source) != sha):
                continue
            target.parent.mkdir(parents=True, exist_ok=True)
            target.unlink(missing_ok=True)
            try:
                os.link(source.resolve(), target)
            except OSError:
                part = target.with_name(target.name + ".copy")
                shutil.copyfile(source, part)
                part.replace(target)
            return True
        except OSError:
            continue
    return False


def fetch_export(say=print, found: dict | None = None) -> Path:
    """The ONNX export in EXPORT: from the files found on this computer where they are the same, else downloaded (2.28 GB)."""
    for name, (size, sha) in ONNX_FILES.items():
        p = EXPORT / name
        if p.exists() and p.stat().st_size == size:
            continue
        if _take((found or {}).get(f"export/{name}", ()), p, size, sha):
            say(f"  {name}: already on this computer")
            continue
        say(f"  {name} ({size / 1e6:.0f} MB)" if size > 1e6 else f"  {name}")
        fetch(f"https://huggingface.co/{ONNX_REPO}/resolve/{ONNX_REVISION}/{name}", p, size, sha, say)
    return EXPORT


# --- optional networks (world options), kept in server/.cache/models/<set>: name -> (size, sha256) --------------------
# Both are checked by sha256, so a new upload upstream cannot change the terrain of an existing seed.
EXTRAS = {
    # MIT. Its decoder half reads the base network's latents directly (autoencoder.py).
    "autoencoder": ("xandergos/terrain-diffusion-autoencoder", {
        "config.json": (476, "754fc47b6096f27c9637e9e0ef76a55c82b24bcf3ebfb2e658cb8e02488b999e"),
        "diffusion_pytorch_model.safetensors": (81968196, "bd3d81e93fc514deb0ab8494f2212d956f42bca1e76eb547da93bd66e539ff8a"),
    }),
    # Apache 2.0, (c) 2026 TerrainSR contributors; LICENSE and NOTICE stay beside the files (terrainsr.py).
    "terrainsr": ("joe-gibbs/terrainsr", {
        "LICENSE": (None, "3ddf9be5c28fe27dad143a5dc76eea25222ad1dd68934a047064e56ed2fa40c5"),
        "NOTICE": (None, "644a5c6c1948c31630974e35bd29a492ad22975c24dd07f9cbc09ab4f868f822"),
        "onnx/step-tile.onnx": (17657986, "7a678903df98fe6723e0a9966f1771b16a18c6fa4228e11f96540a63d2d6fd05"),
        "onnx/decoder.onnx": (1557357, "73b7412678329b95b5b4a45d6d07f2eeab889f41378d987f0640224e8ae88171"),
        "onnx/schedule.json": (408, "14530394bad56f3bbc689c61755c8d363c5ce6f1dd169f300889547b6a55f1e0"),
        "weights/latent_stats.json": (None, "6bc41a12159260a3ed975a25dda9c4c2abee5598cbf41dc1b979ca54ba5fd5d3"),
    }),
}


def extra_dir(name: str, download: bool = False, found: dict | None = None) -> Path:
    """Folder of an optional network's files. Raises with what to run when they are not there and download is False."""
    repo, files = EXTRAS[name]
    folder = SERVER_ROOT / ".cache" / "models" / name
    for file, (size, sha) in files.items():
        p = folder / file
        if p.exists() and (size is None or p.stat().st_size == size):
            continue
        if not download:
            raise RuntimeError(f"the {name} files are not downloaded ({file}); run the mod's installer and tick this add-on (or server/setup.ps1 -Extras download)")
        if _take((found or {}).get(f"{name}/{file}", ()), p, size, sha):
            print(f"  {file}: already on this computer")
            continue
        print(f"[models] downloading {repo}/{file}" + (f" ({size / 1e6:.0f} MB)" if size and size > 1e6 else ""))
        fetch(f"https://huggingface.co/{repo}/resolve/main/{file}", p, size, sha)
    return folder
