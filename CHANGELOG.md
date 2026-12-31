# Changelog

## 0.10.0

New
- Villages and cities: houses, blocks, towers up to 26 floors, factories, squares, parks and yards, with pavements, street lamps, power lines and chimney smoke. Styles follow the climate. At night windows go dark one by one.
- Farmland: 17 crops, pastures with cattle, farms and dirt roads, placed by soil, climate and water.
- Places outside the towns: nuclear, coal, solar, wind and hydroelectric power stations (dams with a flooded valley), refineries, container ports, open-pit mines, oil fields, observatories, lighthouses, lookout towers, masts, petrol stations and power lines.
- Motorways with interchanges, roundabouts and tunnels.
- Freight railways from mines, plants and farming villages to the ports, with bridges, tunnels, level crossings and yards.
- World settings: Villages, Farms and Railways sliders (0 = none). The flight panel has switches for buildings, lights, smoke and farms.

Fixed
- Water no longer shows on fields beside rivers or as blue patches on distant mountains.
- Waves are calm in rivers and shallow water, and shallow sea has its lighter colour.

Your worlds stay: the terrain is not generated again. Roads, towns and the ground under them are planned anew in the background, about 2 minutes for each region (123 km), the first time you fly there.

Known limits
- No people, cars, trains or other traffic yet.
- With TerrainSR on, towns and ports cost more frames. The Low and Medium presets help.
- Some roads and railways run on long viaducts.

## 0.9.2.1

- Airports: trees no longer hide the runway. Every tree stays under the surfaces real airports keep free (approach, take-off and sides), by its own height, the ground under it and the kind of airport, with a safety margin.
- Airports: the forest ends in smaller, scattered trees and bushes instead of a straight wall.
- Airports: grass, flowers and small stones grow up to the edge of the pavement.
- Small stones on the ground near the camera everywhere.
- New option in the config file: [Airports] TreeClearance (1 = as real airports, more = lower trees, 0 = as in 0.9.2).

Your worlds stay as they are: nothing is generated again.

## 0.9.2

New
- Airports: regional, local, dirt and mountain strips, on levelled ground, with buildings, hangars with working doors, runway lights and a beacon at night.
- Roads between cities, villages and airports, with bridges, pillars, parapets and junctions.
- World map (key M): Civilization layer with cities, villages, roads and airports. Right-click near a runway to start on it or on its approach.
- "Procedural only" worlds can start on a runway.
- World settings: Airports and Roads sliders (0 = none).

Fixed
- Light lines between ground tiles.
- Teleporting onto a bridge no longer drops you into the river.

Your worlds stay: the terrain is not generated again, only the ground under runways and roads is levelled. Set both sliders to 0 to do without them.

Known limits
- Cities and villages are only names on the map for now.
- Some roads run on long viaducts, and a few airports have no road.
- Small steps can remain where roads meet aprons or other roads.
