"""Settlements, the roads between them and the airports they ask for (on the map; the airfields also on the ground).

    cities.py   the cities, from the coarse map alone (7.68 km cells): every region and every zoom of the map finds the same
    links.py    which cities are linked, the cells their road takes, the exact place where it crosses a region's border, and
                the roads inside a region on the 240 m ground
    settle.py   a region's plan: resources, towns and villages, what they live on, roads, airport requests
    names.py    names
    airfields.py  where the airports are built, and the ground levelled for them (a_<version>_<u>_<v>.json)
    roads.py    the roads on the ground (t_<version>_<u>_<v>.bin)
    villages.py streets, houses and ground of villages and small towns (v_<version>_<u>_<v>.bin)
    farms.py    farmland: estates, their fields, crops and roads (f_<version>_<u>_<v>.bin)
    store.py    the plans on disk, civ/<digest>/r_<u>_<v>.json beside the hydrology, and what a plan needs

Coordinates: "cells" are the 240 m cells of drainage.py, "squares" the coarse map's cells (32 cells; a region has 16 x 16).
Everything is a function of the world, its options and VERSION; the order regions are planned in does not matter.
"""
from .store import VERSION, Options, Store  # noqa: F401
