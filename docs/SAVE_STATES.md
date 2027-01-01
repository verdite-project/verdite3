# Save states

**F2 saves, F4 loads**, ten slots, with the last few saves kept by themselves. The
page is Settings ▸ Gameplay ▸ *Save states*. A state is the whole emulated machine at
one moment, as an emulator's is; the game's own memory card saves are separate and
are never touched. Ported from Verdite2, with the same rules; the addresses are this game's.

| | |
|---|---|
| Files | `states/slot0.state` to `slot9.state` and `states/history/` in the data folder |
| Saving | not while a menu, sign, conversation or movie is up: refused after a second, with a message |
| Loading | in a menu or conversation it waits and happens when that closes; from the title or the ending it starts the game itself |
| Dying | *Auto reload* goes back to the newer of the last card save and the last state made or loaded this session |
| Cost | a save holds the game about 30 ms, a load about 65 to 100 ms plus one frame of catching up |
| Off | `KF3_STATES=0` |

## The four rules

Verdite2's reported faults (a minecart leaving the player behind, the player falling
through the floor) are what a *partial* or a *mixed* load looks like: part of the world
from the state, part from the game's own loading or from something the port still
remembered. This game has nothing to ride: no object kind in `func_80047010` carries the
player. Its doors push them (kinds `0x00`, `0x01`, `0x1B`), and a fall, a crossing or a
spell in the air parts from the rest of the world in the same way if the load is mixed.

1. **The whole machine or nothing.** No list of important addresses, and no reload of
   the area on a load. `MachineState` (RecompOne `0134`) holds every field of every
   class that emulates something, and a field is left out only by being named.
2. **One safe point.** Recompiled code runs as C# calls, and a C# stack cannot be saved,
   so a state is made and put back only where nothing of the game is on it: the top of
   GAME.EXE's main loop, before stage 1 (`SafePoint`: `func_800341E8` with
   `RA == 0x80014F2C`), on a frame where the
   world ticks, so no smoothed position is in memory, and with `MachineState.Busy()`
   null: no disc read, module load, movie, interrupt or second thread half done.
3. **Nothing from before a load survives it.** The port's patches remember things about
   the game from frame to frame, and some write them back. All of it is dropped before
   any hook runs (below).
4. **Forgetting that fails a check.** See "The audit".

## What a patch has to do

A static field that describes the running game must be one of these:

| what it is | what to do |
|---|---|
| remembered from the game: a position to smooth from, a cached mesh | mark it `[Remembered]`; a load puts it back to its value at boot |
| the same, but needing more than that | listen for `StateRestoredEvent` |
| the player's own data the port keeps outside guest RAM | an `IStateCompanion`, a block of its own in the file: the waves' clock, the quick slots |
| written by the port into guest RAM and left there | `GuestEdits.Register`: withdrawn while a state is made, written again after a load, so a setting changed later finds no stale write in a state |

A time taken from the game's clock must read `GuestClock.NowMs`, which a load moves.
A `[Remembered]` field that is a setting would be reset by every load: do not mark one.

## The audit

`KF3_STATE_AUDIT=1` starts, checks and exits, 0 when it passes. It walks every static
field of the port, Verdite Core and the runtime that can change. One that is not
`[Remembered]`, not in a class a state holds, and not in `config/state_census.txt` fails
it. The list is a judgement, and its notes say why for each class that touches the game;
`KF3_STATE_AUDIT=list` prints what is not on it, to be read before it is added. It also
checks the file format (every byte changed and every length cut short is refused) and
the history rule, and that older states still load ("When what a state holds changes").
Shown to fail with one mark removed, with a field added to the machine and nothing said, and
with a new layout that has no step.

It cannot see instance fields, nor a judgement that was wrong. The next check does.

## The exactness check

`python3 scripts/state_check.py` (about 90 s) plays the same input from one state four
times, headless, with `KF3_TESTCLOCK=1` making a run repeatable, and compares a hash of
every part of the machine, 4 KB of RAM at a time, at every tick:

* **plain** and **again**: the same run twice. Nothing else means anything until these match.
* **there**: save, walk off, warp to another area, load, play on.
* **fresh**: a new process loads that file from the title.

The cases: walking, fighting, the smoothers on, every recompiled routine in place of the C#
ones (`classic`), a door pushing the player, a fall, the tick an area load is asked for, a
spell in the air, dying, a menu just closed. Each of the special ones also asserts it is
what it is named for at the tick of the save. A step the game refuses (a warp without
`KF3_SCENE_DRIVER=1`) fails its case: before that was checked, every **there** passed without
ever leaving the area.

Then states an older build would have written, which must play on the same; a file cut
short, altered, from another disc or a newer version, which must be refused with the game
going on untouched; and a death, which must go back to the state.

`--picture` does the same with the real renderer on a hidden `gamescope` display and
compares the finished picture.

**With the smoothers on, the first few ticks after a load may differ in the picture's own
memory** (packets, the ordering table): there is no earlier tick to carry from, so that
tick is drawn where it is. The interrupt poll then stands at another count, so a vblank due
at a tick's edge may be counted a poll early or late, for that one tick. Everything else
must match, and the `smooth` case checks it.

## The file

`Verdite.Core.StateFile`: a magic, a short text header (area, level, HP, time, and the
disc and memory layout it needs), named blocks packed with Deflate, and a SHA-256 of all
of it. A load reads, checks and parses everything before it changes anything. Writing is
on a worker thread, to a `.part` file that is then renamed.

**An update keeps older states.** A state is refused when it was made with a different
disc image (it holds absolute disc addresses), by a *newer* build, or while code was
resident that this build does not have; and when an update could give it no true value for
something the game depends on, which is a decision someone has to have made (below).

### When what a state holds changes

The machine's block holds every field under its name, with its shape as text beside it
(`StateShape`: `UInt32`, `Int16[]`, `{Item1:Int16;Item2:Int16}`, an enum as the integer it
is kept in), so a build reads what another wrote without knowing its types. The block says
which **layout** it is in, and `StateUpgrades` brings an older one up a step at a time
before this build's fields are looked up in it by name:

| the change | what to write in the step |
|---|---|
| a field removed | nothing: nobody asks for it |
| renamed | `m.Rename("Interrupts._old", "_new")` |
| retyped, or the same type meaning something else, or an enum renumbered | `m.Convert("CpuContext.HI", v => ...)` |
| added | `m.Add("LibPad._new", () => value)`: what the older build behaved as if it had |
| added, and no value would be true | raise `Oldest`: states before it are refused, and say so |

A path goes through arrays and lists (`Spu._v.Phase` is every voice's). **A field no step
accounts for refuses the state.** It is never left as the running game has it, which would
mix two moments, and the boot value is not assumed: someone writes the value down.

So, for a change to a class in `MachineState.Parts`: raise `StateUpgrades.Version` to N,
write `KF3_STATE_AUDIT=layout`'s output (its `[KF3]` lines left out) to
`State/layouts/N.txt`, and add the step. The audit fails until all of it is done: the
newest layout file must be exactly what the build writes, and an empty state of every
earlier one must come through the steps. The files hold names and types only, so they are
safe to commit. Never edit one that a release has written states in.

The port keeps nothing of its own above 2 MB here (Verdite2 moves its primitive buffer
there), so a state made with another memory size is refused.

**A companion's block** has a version of its own (`IStateCompanion.Version`), and `Upgrade`
turns an older one's bytes into this one's; without it the state loads as one that has no
such block. Changing the bytes and not the version is the one mistake nothing catches.

`config/state_port.txt` lists the port's side (memory, code, blocks), and the audit fails
when it is no longer so.

`state_check.py older` proves the mechanism on real loads: a state rewritten as layout 0, a
layout no build had, with a field renamed, retyped, added and gone, played on against the
same state from this build's own file. `refusals` has the ones that must not load.

The history keeps the newest 3, the newest of each of the last 6 ten-minute stretches,
and the last on each of the last 4 areas left (`StateHistory`).

## Measured, 2027-01-01

* `state_check.py -n 60`: all 13 cases pass.
* `--picture`, with and without the GPU world: the same picture to the pixel in a run
  repeated; after another area, or in a new process, at most 1 pixel of 1.6 million off by
  one step of colour.
* A state is about 2.1 MB.

Not judged: how a load looks and sounds to a person (music taking up again, any flash).
Not tried: the Japanese text with a save, a conversation in progress by hand, the endings.
