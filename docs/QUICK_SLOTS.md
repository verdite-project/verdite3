# The quick slots

Settings ▸ Gameplay ▸ *Quick slots*, or QUICK SLOTS on the in-game GAMEPLAY page: two weapons,
two attack spells and five slots for a spell or an item, used without opening the menu. Off by
default. Verdite2's Shortcuts, on this game's own routines.

## Playing with them

| | pad | keys |
|---|---|---|
| swap the weapon | d-pad right | 1 or R |
| swap the attack spell | d-pad left | 2 or T |
| next, previous slot | d-pad down, up | 3, 4 |
| use the current slot | Select | Backspace, and the key for Select |
| use slot 1 to 5 at once | | none until chosen |

The equipment menu fills them: choosing a weapon or an attack spell asks which of the two, and
its last row (the spell or item for Select) asks which of the five. Backing out of the
question changes nothing. The keys are in Settings ▸ Gameplay ▸ *Quick slot keys*; one the
game's own controls are on stays the game's.

The setting has three forms. They differ only on a pad, and only in the world:

| `kf3.quickslots` | |
|---|---|
| 1 | the game's buttons, but for the d-pad |
| 2 | R1 attacks, L1 casts, Square uses the current slot; L2 and R2 do nothing |
| 3 | R2 attacks, L2 casts, R1 examines as Cross does, L1 uses the current slot; Square and Triangle do nothing |

The d-pad no longer walks in any of them. The stick does, and is told apart from the d-pad
(`HostWindow.PadStickButtons`) though the default bindings put both on the same bits.

## How it works

The game has one such slot already. `func_8002FE1C`, in the player's tick, casts the spell or
uses the item in it on a new press of action 12 (Select). The current quick slot **is** that
one: stepping puts the next slot's contents there, so casting, using, the item's count and
what may be used are all the game's. What is put away is the port's (`Loadout.cs`).

| file | |
|---|---|
| `QuickSlots.cs` | the hooks, and what each press does in the player's tick |
| `Loadout.cs` | the hands and the five slots, and their bytes |
| `Arsenal.cs` | the game's side: what is equipped, and its routines for changing it |
| `WhichSlot.cs` | the menu's question, a list of the game's own |
| `PadSlots.cs`, `SlotKeys.cs`, `Presses.cs` | the pad's three forms, the keys, and what they ask for |
| `Cards.cs` | the cards on the picture, drawn by the host's thread |
| `ItemModel.cs`, `ItemPicture.cs`, `NamePicture.cs`, `Picture.cs` | what is on them |

| address | |
|---|---|
| `0x801B25AF`, `0x801B25AB` | weapon, attack spell; `0xFF` none |
| `0x801B25AC`, `0x801B25AD` | the Select slot's spell, and its item |
| `func_8002BDC0(id)` | equips a weapon: reads its model off the disc there and then, queues its sounds, works out the stats |
| `func_8002B928(id)` | readies an attack spell and queues its sounds |
| `func_8002BA38(id)`, `func_8002BB5C(id)` | the slot's spell, its item; each clears the other |
| `0x801B248C` | eleven sound slots of 8 bytes, state at +4 (3 loading): 0 attack spell, 1 the slot's spell, 8 weapon |
| `0x801C1724`, `0x801C1728` | the disc queue's next and present request |
| `0x801B25A4` | s16, the swing's clock, -1 idle |
| `0x8002B468`, `0x8002860C`, `0x80028750` | a new character; a card save read; written (0 is success) |

A change is made only through those routines, and only when nothing is being read. A weapon
also waits for the end of a swing. What was asked for in the meantime happens then.

The equipment pages call the same routines, so a hook on each tells them apart by the return
address: `0x8001CFE8` the weapon page, `0x8001D378` the attack spells, `0x8001D73C` and
`0x8001D754` the slot's page, which calls both setters, one of them with nothing.

## What keeps them

* **A save state**: block `quickslots`, what is put away and what has been asked for.
* **A card save**: the game's own save has room for the current slot alone, so the rest is in
  `quickslots_slotN.txt` in the directory the cards are in. It is written over by every
  save to that number, so an older character's slots cannot come back, and a save with
  nothing put away and no file gets none. Without its file a card save loads with the slots empty.
* A new character has none.

## The cards

Three, bottom left: attack spell, slot, weapon. They go to the bottom right when the minimap
is bottom left. They show only with the game's own HP and MP display, and fade to a quarter after
four seconds without a change (`kf3.quickslots.fade`).

An item is drawn once from its model, `CD/COM/ITEM.T` entry *id*: the menu's preview model,
whose textures stay in video memory. The port reads the disc image itself. The six swords wider at the
point than at the guard are listed by number in `ItemPicture.cs`; without that they hang
upside down. A spell shows its name in the menu's font. Nothing is written to the game's
memory. `KF3_STAGE15=0` has no cards, though the slots work.

## Checked

* With the slots on and not used, the whole machine is the same at each of 300 ticks as with them off.
* `scripts/state_check.py slots`: a swap asked for in a swing, saved while it waits, happens at
  the same tick after a load and in a new process.
* Each pad form's buttons, by the pad word the game reads and the swing that starts
  (`quick pad=` on the shell), with no controller plugged in.
* One use takes one item.

`KF3_QUICKSLOTS_PROBE=1` logs each change. The shell's `quick` verb gives the state, presses
(`quick swapweapon`) and fills slots (`quick slot2=item:104`).
