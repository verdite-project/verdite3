# The minimap

Settings ▸ Gameplay ▸ *Minimap*, or MINIMAP on the in-game GAMEPLAY page: off, or a corner
of the picture. **Off by default.** N hides and shows it while playing. North is up, the
player is in the middle, a diamond is a save point. It shows the rooms entered;
*Show the whole area* shows the rest. M still opens the game's own map.

The idea is Verdite2's map mod; the code is not, because this game already holds what that
mod had to work out. Nothing is written to the game and nothing is saved by the port.

| what | from |
|---|---|
| the floor | the 80x80 tile grid, the player's layer (`u16 0x801B2644`, 0 or 5): a tile whose model is under 240 |
| the walls | the tile's collision shape, the records the player is tested against (below) |
| what is explored | the record the game keeps for PIXY'S MAP, saved on the memory card (below) |
| the heading | the nearest eighth of a turn, as the game's map points |

`FloorPlan.cs` reads, `Minimap.cs` has the options and draws. The game's thread reads at the
end of stage 15 (`Minimap.WorldDrawn`, not a menu's pass behind it) and hands the host's
thread an unchanging view. With no world frame for 250 ms, as in a menu, a movie or a load,
it goes away. It needs stage 15 in C# (`KF3_STAGE15=0` has no minimap).

## The walls

A tile's `+3` picks a shape from the area's bank at `0x801E4464`: a `u16` offset, then
halfwords: the radius scale, a count, and that many records, a type and its operands. The
types and their lengths are in `FloorPlan.Operands`. `0x20` to `0x25` are walls: a side, two
sides, a corner, a diagonal, a band, a block, each with where it starts, its top, and a
quarter turn added to the tile's. One lower than 512 over the floor is a step, and one
starting more than 1700 up is over the player's head; neither is drawn. Each tile is
sampled 8 by 8.

**Bit `0x40` of a tile's `+4` is not a wall for the player.** It stops only tests that ask
about pits (mask bit 1), which creatures do. Read as solid, it blanked floor the player
walks on in areas 1, 4 and 5.

## What is explored

* `0x801BA6FC`: 160 rooms of the loaded area, `{x, y, w, h}` bytes in half tiles.
* `0x801B594C`: `[x][z / 8]`, a bit a tile, set as the player steps on it, cleared when the
  area is left.
* `0x801B56CC`: 20 bytes an area, a bit a room. `func_8001BEA8` sets a room's when a tile of
  it was stepped on, as the map is opened, the area left or the game saved.

The minimap shows the rooms of the last, and any with a tile stepped on since. The rooms
cover 93 to 99 percent of the tiles with a floor, but 74 in area 10; a tile in no room is
shown near tiles stepped on, and forgotten when the area is left. The two "Seath's Space"
areas (25 and 27) have no rooms, and no minimap.

## Measured, 2027-01-01

* Walked from open floor in 22 areas, every position checked against the plan by a second
  implementation in Python: about 4,000, all on floor, none in a wall or off it.
* The whole machine is the same at each of 120 ticks with the minimap on and off.
* 144.0 fps with it on.

Not judged by eye: how it looks, its size and its colours. The compass is at the top right
and the HP panel at the left, so bottom right is the free corner.
