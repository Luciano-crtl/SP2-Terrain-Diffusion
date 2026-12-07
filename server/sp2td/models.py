"""Where the model files live: the Hugging Face cache, at pinned revisions.

Both repositories are pinned so a model update upstream cannot change the terrain of an existing seed.
"""
from __future__ import annotations

import hashlib
from pathlib import Path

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
