"""What grows where, from the climate of the coarse map (P15). Functions of the world alone: nothing is stored.

The same rules run in the plugin (Ground/Biomes.cs) for the textures and the trees; tests/biome_cases.json holds values both
must give. Change them together.

From a place's yearly mean temperature (brought to its height at 6.5 C/km), its seasonality (a sine year of amplitude
sqrt(2) x the standard deviation), its rain and the rain's variability:
- trees need a season (days above 0.9 C) of 94 days with a mean of 6.4 C: the tree line of Korner & Paulsen 2004,
  J. Biogeography 31;
- dryness: Holdridge's ratio of potential evaporation (58.93 mm x the biotemperature, the year's mean of the temperatures
  above 0 C) to the rain. Tree cover halves at 1.2, grass at 6; strongly seasonal rain takes up to 35 % of the trees;
- permanent snow where the three warmest months are colder than Ohmura et al. 1992 give for the rain at the equilibrium
  line of glaciers (P = 645 + 296 T + 9 T^2).
"""
from __future__ import annotations

import numpy as np

from .noise import smoothstep

LAPSE = 0.0065
NAMES = ("Ice and snow", "Tundra", "Boreal forest", "Temperate forest", "Tropical forest", "Open woodland", "Savanna",
         "Grassland", "Semi-desert", "Desert")
ICE, TUNDRA, BOREAL, TEMPERATE, TROPICAL, WOODLAND, SAVANNA, GRASSLAND, SEMIDESERT, DESERT = range(10)
# The plugin's legend lists the same colours.
COLOURS = np.array([(236, 241, 246), (158, 166, 140), (62, 104, 88), (84, 142, 70), (24, 98, 44), (146, 168, 84), (196, 184, 80),
                    (206, 206, 130), (214, 184, 136), (236, 212, 160)], dtype=np.float64)


def growth(temp: np.ndarray, tstd: np.ndarray, rain: np.ndarray, cv: np.ndarray) -> dict:
    """temp: yearly mean at the place (C); tstd: standard deviation of the months (C); rain (mm a year); cv (%).
    Returns trees, grass, snow (0..1), dry (Holdridge's ratio), season (days)."""
    t = np.asarray(temp, dtype=np.float64)
    amp = np.maximum(np.sqrt(2.0) * np.asarray(tstd, dtype=np.float64), 0.1)
    rain = np.maximum(np.asarray(rain, dtype=np.float64), 1.0)
    warm = t + 0.9 * amp
    a = np.arccos(-np.clip((t - 0.9) / amp, -1.0, 1.0))
    season = a / np.pi * 365.0
    mean = t + amp * np.sin(a) / np.maximum(a, 1e-3)
    a0 = np.arccos(-np.clip(t / amp, -1.0, 1.0))
    bio = np.clip((t * a0 + amp * np.sin(a0)) / np.pi, 0.0, 30.0)
    dry = 58.93 * bio / rain
    cold = smoothstep(5.4, 7.4, mean) * smoothstep(75.0, 110.0, season)
    trees = cold / (1.0 + (dry / 1.2) ** 3) * (1.0 - 0.35 * smoothstep(50.0, 110.0, cv))
    grass = smoothstep(1.0, 5.0, warm) / (1.0 + (dry / 6.0) ** 3)
    line = (-296.0 + np.sqrt(64396.0 + 36.0 * np.minimum(rain, 4000.0))) / 18.0
    snow = 1.0 - smoothstep(line - 0.5, line + 1.5, warm)
    return {"trees": trees * (1.0 - snow), "grass": grass * (1.0 - snow), "snow": snow, "dry": dry, "season": season,
            "cold": cold}


def classes(temp: np.ndarray, g: dict) -> np.ndarray:
    temp = np.asarray(temp, dtype=np.float64)
    trees, hot = g["trees"], temp >= 18.0
    out = np.where(g["dry"] < 3.0, GRASSLAND, np.where(g["dry"] < 6.0, SEMIDESERT, DESERT))
    out = np.where((g["cold"] < 0.5) & (g["dry"] < 6.0), TUNDRA, out)
    out = np.where(trees >= 0.12, np.where(hot, SAVANNA, WOODLAND), out)
    out = np.where(trees >= 0.45, np.where(hot, TROPICAL, np.where(temp < 4.0, BOREAL, TEMPERATE)), out)
    return np.where(g["snow"] >= 0.5, ICE, out).astype(np.int8)
