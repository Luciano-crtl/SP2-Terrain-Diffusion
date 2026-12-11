"""The world settings the game sends with /world/open (the creation screen's sliders and the reserved zones).

Coordinates: game metres, X east, Z north (the plugin's world space). A native model pixel (i, j) sits at
X = j * spacing, Z = -i * spacing, with spacing = 30 m * horizontal scale.
"""
from __future__ import annotations

import hashlib
import json
from dataclasses import asdict, dataclass, field

GENERATOR = "p11.0"  # bump when the layout code changes what a block looks like: the server then drops cached blocks


def _clamp(v, lo, hi, default):
    try:
        v = float(v)
    except (TypeError, ValueError):
        return default
    if v != v:  # NaN
        return default
    return lo if v < lo else hi if v > hi else v


@dataclass
class Zone:
    """A rectangle the generator keeps under water: the vanilla islands (kind "lake": a lake of size_km around them,
    surrounded by land) or an add-on island (kind "island": open sea of size_km around it)."""
    kind: str
    name: str
    min_x: float
    min_z: float
    max_x: float
    max_z: float
    size_km: float

    @staticmethod
    def from_json(o: dict) -> "Zone":
        kind = str(o.get("kind", "island"))
        if kind not in ("lake", "island"):
            kind = "island"
        x0, x1 = sorted((float(o.get("minX", 0)), float(o.get("maxX", 0))))
        z0, z1 = sorted((float(o.get("minZ", 0)), float(o.get("maxZ", 0))))
        return Zone(kind=kind, name=str(o.get("name", kind))[:60], min_x=x0, min_z=z0, max_x=x1, max_z=z1,
                    size_km=_clamp(o.get("sizeKm", 25), 1.0, 400.0, 25.0))

    def to_json(self) -> dict:
        return {"kind": self.kind, "name": self.name, "minX": round(self.min_x, 1), "minZ": round(self.min_z, 1),
                "maxX": round(self.max_x, 1), "maxZ": round(self.max_z, 1), "sizeKm": round(self.size_km, 3)}


@dataclass
class WorldSettings:
    mode: str = "Hybrid"
    horizontal_scale: float = 1.0
    vertical_exaggeration: float = 1.0
    water_bias: float = 0.0
    lake_size_km: float = 25.0
    plate_size_km: float = 5000.0
    sub_plate_km: float = 1250.0  # size of the small plates the large ones are made of (capped by plate_size_km)
    # The coarse map's relief scaled by the tectonic setting (relief.py): 0 = the model's own, 1 = the Earth's factors.
    relief_strength: float = 1.0
    # Noise the coarse model sees on our elevation (its cond_snr for that channel; the 30 m export's own value is 0.5):
    # lower = it follows the tectonic map more closely, higher = it makes up more of its own.
    elevation_cond_noise: float = 0.5
    tectonic_activity: float = 1.0
    temperature_offset_c: float = 0.0
    humidity: float = 1.0
    prevailing_wind_deg: float = 270.0
    # Climate from the geography (climate.py): coasts and the land the wind crosses, as on the Earth (0 = off, 1 = Earth).
    climate_geography: float = 1.0
    # Latitude zones: game km from the equator to 60 degrees (0 = no zones); the latitude at the world's origin.
    climate_zones_km: float = 0.0
    start_latitude_deg: float = 40.0
    # Rock relief the geology carves into the blocks (geology.py): ledges, joints, ribs, gullies (0 = off, 1 = normal).
    rock_relief: float = 1.0
    # Rivers and lakes (hydrology.py, drainage.py, valleys.py): 0 = off (no carving, the sea floods every basin below sea level).
    hydrology: float = 1.0
    # How wide the rivers are for their water (1 = as on the Earth); their depth follows.
    river_size: float = 1.0
    # Number format of the base and decoder networks: fp32, or fp16 (faster, less power; the ground moves by metres).
    precision: str = "fp32"
    # The network that draws the 30 m detail from the latents: "diffusion" (the model's decoder) or "autoencoder"
    # (autoencoder.py: faster, a little smoother).
    decoder: str = "diffusion"
    zones: list = field(default_factory=list)

    @property
    def spacing(self) -> float:
        """Game metres between native samples."""
        return 30.0 * self.horizontal_scale

    @staticmethod
    def from_json(o: dict | None) -> "WorldSettings":
        o = o or {}
        s = WorldSettings(
            mode="ProceduralOnly" if o.get("mode") == "ProceduralOnly" else "Hybrid",
            horizontal_scale=_clamp(o.get("horizontalScale"), 0.25, 4.0, 1.0),
            vertical_exaggeration=_clamp(o.get("verticalExaggeration"), 0.25, 3.0, 1.0),
            water_bias=_clamp(o.get("waterBias"), -1.0, 1.0, 0.0),
            lake_size_km=_clamp(o.get("lakeSizeKm"), 1.0, 400.0, 25.0),
            plate_size_km=_clamp(o.get("plateSizeKm"), 100.0, 8000.0, 5000.0),
            sub_plate_km=_clamp(o.get("subPlateKm"), 25.0, 8000.0, 1250.0),
            relief_strength=_clamp(o.get("reliefStrength"), 0.0, 2.0, 1.0),
            elevation_cond_noise=_clamp(o.get("elevationCondNoise"), 0.02, 2.0, 0.5),
            tectonic_activity=_clamp(o.get("tectonicActivity"), 0.0, 3.0, 1.0),
            temperature_offset_c=_clamp(o.get("temperatureOffsetC"), -30.0, 30.0, 0.0),
            humidity=_clamp(o.get("humidity"), 0.1, 3.0, 1.0),
            prevailing_wind_deg=_clamp(o.get("prevailingWindDeg"), 0.0, 360.0, 270.0) % 360.0,
            climate_geography=_clamp(o.get("climateGeography"), 0.0, 2.0, 1.0),
            climate_zones_km=_clamp(o.get("climateZonesKm"), 0.0, 40000.0, 0.0),
            start_latitude_deg=_clamp(o.get("startLatitudeDeg"), 0.0, 60.0, 40.0),
            rock_relief=_clamp(o.get("rockRelief"), 0.0, 2.0, 1.0),
            hydrology=1.0 if _clamp(o.get("hydrology"), 0.0, 1.0, 1.0) >= 0.5 else 0.0,
            river_size=_clamp(o.get("riverSize"), 0.5, 3.0, 1.0),
            precision="fp16" if str(o.get("precision", "")).lower() == "fp16" else "fp32",
            decoder="autoencoder" if str(o.get("decoder", "")).lower() == "autoencoder" else "diffusion",
        )
        if 0.0 < s.climate_zones_km < 250.0:
            s.climate_zones_km = 250.0
        s.zones = [Zone.from_json(z) for z in (o.get("zones") or []) if isinstance(z, dict)][:32]
        return s

    def to_json(self) -> dict:
        d = asdict(self)
        d["zones"] = [z.to_json() for z in self.zones]
        if self.precision == "fp32":
            del d["precision"]  # keeps the cache keys of the worlds made before the option
        if self.decoder == "diffusion":
            del d["decoder"]  # likewise
        return d

    def digest(self) -> str:
        """Short hash of everything that shapes the terrain, for the block cache key."""
        text = json.dumps({"generator": GENERATOR, **self.to_json()}, sort_keys=True, separators=(",", ":"))
        return hashlib.sha1(text.encode("utf-8")).hexdigest()[:16]

    def describe(self) -> str:
        z = ", ".join(f"{q.kind} '{q.name}' {q.size_km:g} km" for q in self.zones) or "none"
        return (f"{self.mode}, scale {self.horizontal_scale:g}x{self.vertical_exaggeration:g}, water {self.water_bias:+g}, "
                f"plates {self.plate_size_km:g}/{self.sub_plate_km:g} km x{self.tectonic_activity:g}, relief x{self.relief_strength:g}, "
                f"elevation noise {self.elevation_cond_noise:g}, {self.temperature_offset_c:+g} C, "
                f"humidity {self.humidity:g}, wind from {self.prevailing_wind_deg:g}, climate geography x{self.climate_geography:g}, "
                f"latitude zones {f'{self.climate_zones_km:g} km from {self.start_latitude_deg:g} deg' if self.climate_zones_km > 0 else 'off'}, "
                f"rock relief x{self.rock_relief:g}, rivers {f'x{self.river_size:g}' if self.hydrology > 0 else 'off'}, {self.precision}, {self.decoder} decoder; "
                f"zones: {z}")
