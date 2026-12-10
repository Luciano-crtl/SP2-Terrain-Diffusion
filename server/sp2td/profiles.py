"""VRAM profiles: how the ONNX backend runs, picked from the GPU's dedicated memory.

Measured on an RX 7600 (BENCH.md, "Perfis de VRAM"), ORT DirectML, VRAM held by the server process:
    coarse network                ~0.05 GB
    base network                  ~1.0 GB weights + ~0.5 GB at latent batch 4 (~0.13 GB at batch 1)
    decoder network, 512 px tile  ~0.12 GB weights + ~2.1 GB activations  <- the big one
    decoder network, 256 px tile  ~0.12 GB weights + ~0.5 GB activations
fp16 (each world's `precision`): the decoder's activations stay the same size, but the networks run ~1.3-1.5x faster
on ~40 % less energy; the ground moves by 2 m (median; 46 m at p99) with the same roughness at 30 m.

The game shares the GPU, so a profile is picked only when its peak is about half the card or less.
"high" and "medium" give the same terrain (batch size does not change results). "low" uses 256 px decoder tiles,
which re-tiles the decoder's noise: large forms are the same, small details differ (see BENCH.md for how much).
"""
from __future__ import annotations

from dataclasses import dataclass, field

from . import gpu


@dataclass(frozen=True)
class Profile:
    name: str
    min_vram_mb: int  # smallest card (dedicated VRAM) this profile is picked for
    peak_vram_mb: int  # measured peak of the server process (RX 7600), for logs and the UI
    about: str
    settings: dict = field(default_factory=dict)


# Highest first.
PROFILES = {p.name: p for p in (
    Profile("high", 7000, 3725, "8 GB+ GPUs: latent batch 4, 512 px decoder tiles",
            dict(provider="dml", fixed_shapes=True, variant="folded", latents_batch_size=4)),
    Profile("medium", 5500, 3350, "6 GB GPUs: latent batch 1, 512 px decoder tiles (same terrain as high)",
            dict(provider="dml", fixed_shapes=True, variant="folded", latents_batch_size=1)),
    Profile("low", 3500, 2000, "4 GB GPUs: latent batch 2, 256 px decoder tiles (small details differ)",
            dict(provider="dml", fixed_shapes=True, variant="folded", latents_batch_size=2,
                 decoder_tile_size=256, decoder_tile_stride=192)),
    Profile("cpu", 0, 0, "no usable GPU: everything on the CPU (~30 s per new area; for pre-generation)",
            dict(provider="cpu", variant="folded", latents_batch_size=4)),
)}


def pick(vram_mb: int | None = None) -> Profile:
    """The best profile for a card with vram_mb of dedicated memory (default: DirectML's adapter 0)."""
    if vram_mb is None:
        a = gpu.primary_adapter()
        vram_mb = a.dedicated_mb if a else 0
    for p in PROFILES.values():  # highest first
        if vram_mb >= p.min_vram_mb:
            return p
    return PROFILES["cpu"]
