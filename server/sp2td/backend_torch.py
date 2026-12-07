"""PyTorch backend: terrain-diffusion's WorldPipeline on DirectML (AMD/Intel GPUs on Windows), CUDA or CPU.

Port of RavenfieldMassBattle/mapgen/td.py. The upstream package has no setup.py and reads its global rasters through
paths relative to the current directory ("data/global/..."), so the pinned clone in server/third_party is put on
sys.path here and the working directory is switched to it while the pipeline binds.

DirectML needs patch_for_dml(): without it every MPConv output is wrong and the terrain comes out as deep ocean
(found with RavenfieldMassBattle/mapgen/diag_dml.py, see BENCH.md).
"""
from __future__ import annotations

import contextlib
import functools
import sys
import time
import types
from dataclasses import dataclass, field

import numpy as np

from . import TD_ROOT, models

if not TD_ROOT.exists():
    raise RuntimeError(f"terrain-diffusion clone not found at {TD_ROOT}; run server/setup.ps1")
if str(TD_ROOT) not in sys.path:
    sys.path.insert(0, str(TD_ROOT))


def resolve_device(name: str):
    """'dml' -> DirectML device, 'cpu', 'cuda', or 'auto' (dml if present). Returns (device, short name)."""
    import torch

    if name == "auto":
        try:
            import torch_directml

            if torch_directml.device_count() > 0:
                name = "dml"
        except ImportError:
            pass
        if name == "auto":
            name = "cuda" if torch.cuda.is_available() else "cpu"
    if name == "dml":
        import torch_directml

        return torch_directml.device(), "dml"
    return torch.device(name), name


# --- DirectML fixes -------------------------------------------------------------------------------------------------

def _resample_static(x, mode: str = "keep", factor: int = 2):
    """Same maths as mp_layers.resample without grouped (transposed) convolutions, which DirectML rejects.

    'down' is a 1x1 all-ones grouped conv with stride 2 == strided slice; 'up' is a 2x2 all-ones grouped
    transposed conv with stride 2 == nearest-neighbour repeat. Mirrors terrain_diffusion/onnx/export.py.
    """
    import torch.nn.functional as F

    if mode == "keep":
        return x
    if mode == "down":
        return x[:, :, ::factor, ::factor]
    if mode == "up":
        return x.repeat_interleave(factor, dim=2).repeat_interleave(factor, dim=3)
    if mode == "up_bilinear":
        return F.interpolate(x, scale_factor=float(factor), mode="bilinear", align_corners=False)
    raise ValueError(f"Unknown resample mode: {mode!r}")


def _mpconv_forward_frozen(self, x, gain=1):
    """MPConv.forward with the weight normalisation precomputed (eval only)."""
    import torch.nn as nn

    w = (self._w_frozen * gain).to(x.dtype)
    if w.ndim == 2:
        return nn.functional.linear(x, w)
    return nn.functional.conv2d(x, w, padding=(0 if self.no_padding else w.shape[-1] // 2), groups=self.groups)


def freeze_mpconv_weights(*nets) -> int:
    """Precompute MPConv's normalize(w) / sqrt(fan_in) on the CPU, before moving the networks to the device.

    DirectML computes torch.linalg.vector_norm(dim=None, keepdim=True) + torch.add(alpha=...) wrongly, which turned
    every MPConv output into garbage. The weights are constant at inference time, so this is exact; it also removes
    a per-call normalisation.
    """
    import torch
    from terrain_diffusion.models.mp_layers import MPConv, normalize

    n = 0
    for net in nets:
        if net is None:
            continue
        for module in net.modules():
            if isinstance(module, MPConv) and not hasattr(module, "_w_frozen"):
                with torch.no_grad():
                    w = normalize(module.weight.detach().to("cpu", torch.float32))
                    w = w * (1.0 / np.sqrt(w[0].numel()))
                module.register_buffer("_w_frozen", w.to(module.weight.dtype))
                module.forward = types.MethodType(_mpconv_forward_frozen, module)
                n += 1
    return n


def _normalize_safe(x, dim=None, eps=1e-4):
    """mp_layers.normalize without torch.linalg.vector_norm / torch.add(alpha=), which DirectML gets wrong."""
    import torch

    if dim is None:
        norm = torch.sqrt(torch.sum(x * x)).reshape([1] * x.ndim)
    else:
        norm = torch.sqrt(torch.sum(x * x, dim=dim, keepdim=True))
    alpha = float(np.sqrt(norm.numel() / x.numel()))
    return x / (eps + norm * alpha)


def _mp_sum_safe(args, w=None):
    """mp_layers.mp_sum with the weight norm computed on the host (w is a constant list/float)."""
    if w is None:
        ws = [1.0 / len(args)] * len(args)
    elif isinstance(w, (float, int)):
        ws = [1.0 - float(w), float(w)]
    else:
        ws = [float(v) for v in w]
    denom = float(np.sqrt(sum(v * v for v in ws)))
    out = args[0] * (ws[0] / denom)
    for a, v in zip(args[1:], ws[1:]):
        out = out + a * (v / denom)
    return out


def patch_ops_for_dml() -> None:
    """Swap normalize/mp_sum in the upstream modules (process-wide; harmless on other devices)."""
    from terrain_diffusion.models import mp_layers, unet_block

    for mod in (mp_layers, unet_block):
        mod.normalize = _normalize_safe
        mod.mp_sum = _mp_sum_safe


def patch_resample_for_dml(*nets) -> int:
    """Replace the grouped-conv resample (DirectML raises on it) with the static version."""
    from terrain_diffusion.models.unet_block import UNetBlock

    n = 0
    for net in nets:
        if net is None:
            continue
        for module in net.modules():
            if isinstance(module, UNetBlock) and isinstance(module.resample, functools.partial):
                kw = module.resample.keywords
                module.resample = functools.partial(_resample_static, mode=kw.get("mode", "keep"),
                                                    factor=kw.get("factor", 2))
                n += 1
    return n


def patch_for_dml(*nets) -> None:
    """All three DirectML fixes. Required on DirectML: without them the output is garbage (all deep ocean)."""
    for m in nets:
        if m is not None:
            m.eval()
    patch_ops_for_dml()
    patch_resample_for_dml(*nets)
    freeze_mpconv_weights(*nets)


# --- World ----------------------------------------------------------------------------------------------------------

@dataclass
class World:
    """A bound WorldPipeline plus the facts the server needs about it."""

    pipeline: object
    device_name: str
    native_resolution: float  # metres per pixel of get()
    seed: int
    load_seconds: float
    load_breakdown: dict = field(default_factory=dict)  # step -> seconds

    def get(self, i1: int, j1: int, i2: int, j2: int, with_climate: bool = True):
        """Elevation (H, W) float32 in metres and climate (4, H, W) or None.

        Climate channels: temperature °C, temperature seasonality, precipitation mm/yr, precipitation CV %.
        Coordinates are native pixels (30 m); i is the row (north->south), j the column.
        """
        import torch

        with torch.no_grad():
            out = self.pipeline.get(i1, j1, i2, j2, with_climate=with_climate)
        elev = out["elev"].detach().float().cpu().numpy()
        climate = None
        if with_climate and out.get("climate") is not None:
            climate = out["climate"][:4].detach().float().cpu().numpy()
        return elev, climate


def bind(pipeline) -> None:
    """pipeline.bind() with the working directory at the clone (it reads data/global/... relatively)."""
    with contextlib.chdir(TD_ROOT):
        pipeline.bind()


def load_world(seed: int, device: str = "auto", dtype: str | None = None, dml_patch: str = "full",
               latents_batch_size: int = 4, log_mode: str = "info", **pipeline_kwargs) -> World:
    """Load the 30 m pipeline on a device and bind it.

    dtype: None (fp32) or 'fp16'. dml_patch: 'full' (default), or 'resample-only' to show what DirectML does without
    the numerical fixes (only the resample fix is needed for it to run at all). Ignored off DirectML.
    """
    import torch
    from terrain_diffusion.inference.world_pipeline import WorldPipeline

    t0 = time.perf_counter()
    steps = {}
    dev, dev_name = resolve_device(device)
    steps["device"] = time.perf_counter() - t0
    t = time.perf_counter()
    pipeline = WorldPipeline.from_pretrained(str(models.torch_model_dir(download=True)), seed=seed,
                                             latents_batch_size=latents_batch_size, log_mode=log_mode,
                                             dtype=dtype, **pipeline_kwargs)
    steps["read_weights"] = time.perf_counter() - t
    t = time.perf_counter()
    nets = (pipeline.coarse_model, pipeline.base_model, pipeline.decoder_model)
    if dev_name == "dml":
        if dml_patch == "full":
            patch_for_dml(*nets)
        elif dml_patch == "resample-only":
            patch_resample_for_dml(*nets)
        else:
            raise ValueError(f"dml_patch must be 'full' or 'resample-only', not {dml_patch!r}")
    steps["dml_patch"] = time.perf_counter() - t
    t = time.perf_counter()
    pipeline.to(dev)
    steps["to_device"] = time.perf_counter() - t
    t = time.perf_counter()
    bind(pipeline)
    steps["bind"] = time.perf_counter() - t
    torch.set_grad_enabled(False)
    seconds = time.perf_counter() - t0
    print(f"[sp2td] torch pipeline on {dev_name} ({dtype or 'fp32'}) ready in {seconds:.1f}s "
          f"(native {pipeline.native_resolution} m/px, seed {pipeline.seed})", flush=True)
    return World(pipeline, dev_name, float(pipeline.native_resolution), int(pipeline.seed), seconds, steps)
