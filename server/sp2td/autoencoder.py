"""World option "Detail network: autoencoder": the decoder half of Terrain Diffusion's own autoencoder
(xandergos/terrain-diffusion-autoencoder, MIT) in place of the 30 m diffusion decoder.

The base network's 4 latents are the autoencoder's, unscaled, so it reads them as they are: one pass, no noise, about half the
GPU time of the diffusion decoder. The result is the mean of what the latents allow: the same mountains and valleys (2-8 m
apart), with 10-35 % less texture under ~100 m.

The pipeline calls the decoder as one step of a flow: x_t = C x0' + S v, output = C x_t - S net(...). AeDecoder answers with the
value of `net` that makes that step end on the autoencoder's residual, so everything around it (tiling, blending) is unchanged.
"""
from __future__ import annotations

import math
import time
from pathlib import Path

import numpy as np

from . import SERVER_ROOT, models

CACHE = SERVER_ROOT / ".cache" / "onnx" / ("autoencoder-" + models.EXTRAS["autoencoder"][1]["diffusion_pytorch_model.safetensors"][1][:8])
LATENT = 8  # native px per latent px
T = math.atan(80.0 / 0.5)  # the decoder's single step starts at sigma 80 (sigma_data 0.5)
C, S = math.cos(T), math.sin(T)


def prepared(tile: int, variant: str) -> Path:
    """The autoencoder's decoder as ONNX for tiles of `tile` native px: variant folded (fp32) or fp16. Made once."""
    from . import backend_onnx

    src = models.extra_dir("autoencoder")
    side = tile // LATENT
    CACHE.mkdir(parents=True, exist_ok=True)
    full = CACHE / f"decoder{tile}.folded.onnx"
    if not full.exists():
        t = time.perf_counter()
        _export(src, side, full)
        print(f"[sp2td] autoencoder exported for {tile} px tiles in {time.perf_counter() - t:.1f}s")
    if variant != "fp16":
        return full
    half = CACHE / f"decoder{tile}.fp16.onnx"
    if not half.exists():
        import onnx
        from onnxruntime.transformers.float16 import convert_float_to_float16

        m = convert_float_to_float16(onnx.load(str(full)), keep_io_types=True, op_block_list=backend_onnx.FP16_BLOCK)
        onnx.save(m, str(half.with_suffix(".tmp")))
        half.with_suffix(".tmp").replace(half)
    return half


def _export(src: Path, side: int, out: Path) -> None:
    import onnxruntime as ort
    import torch
    import torch.nn.functional as F
    from terrain_diffusion.models.edm_autoencoder import EDMAutoencoder
    from terrain_diffusion.onnx.export import _patch_resample

    class Decode(torch.nn.Module):
        def __init__(self):
            super().__init__()
            self.ae = EDMAutoencoder.from_pretrained(str(src)).eval()

        def forward(self, z):
            return self.ae.decode(z)

    z = torch.randn(1, 4, side, side, generator=torch.Generator().manual_seed(1))
    net = Decode()
    with torch.no_grad():
        want = net(z).numpy()
    _patch_resample(net)
    # The model normalises its weights on every call; the tracer then loses the kernel shapes. Record the weights of one
    # eager run and trace with those.
    conv, kernels = F.conv2d, []

    def record(x, weight, bias=None, stride=1, padding=0, dilation=1, groups=1):
        kernels.append(weight.detach().clone())
        return conv(x, weight, bias, 1, int(weight.shape[-1]) // 2, 1, groups)

    def replay(x, weight, bias=None, stride=1, padding=0, dilation=1, groups=1):
        k = kernels[replay.n % len(kernels)]
        replay.n += 1
        return conv(x, k, None, 1, int(k.shape[-1]) // 2, 1, groups if isinstance(groups, int) else 1)

    replay.n = 0
    raw = out.with_suffix(".raw")
    tmp = out.with_suffix(".tmp")
    try:
        with torch.no_grad():
            F.conv2d = record
            net(z)
            F.conv2d = replay
            torch.onnx.export(net, (z,), str(raw), input_names=["z"], output_names=["y"], opset_version=17, dynamo=False)
    finally:
        F.conv2d = conv
    so = ort.SessionOptions()
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
    so.optimized_model_filepath = str(tmp)
    got = ort.InferenceSession(str(raw), so, providers=["CPUExecutionProvider"]).run(None, {"z": z.numpy()})[0]
    raw.unlink()
    worst = float(np.abs(got - want).max())
    if worst > 1e-2:
        tmp.unlink()
        raise RuntimeError(f"the autoencoder's export differs from the original by {worst:g}")
    tmp.replace(out)


def make_decoder(net):
    """The pipeline's decoder_model from an OrtNet over prepared()."""
    import torch

    class AeDecoder(torch.nn.Module):
        def __init__(self):
            super().__init__()
            self.net = net

        def forward(self, x, noise_labels, conditional_inputs=()):
            z = x[:, 1:5, ::LATENT, ::LATENT].detach().to("cpu", torch.float32).contiguous().numpy()
            out = np.concatenate([self.net._run([z[k:k + 1]]) for k in range(z.shape[0])])
            return (torch.from_numpy(out) - C * x[:, :1]) / S

    return AeDecoder()
