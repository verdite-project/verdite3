#!/usr/bin/env python3
"""Prove a save state exact: the same inputs from it give the same machine, tick for tick.

Every run is headless on the test clock (KF3_TESTCLOCK, one world tick a frame), so
two runs from one state are repeatable, and the port writes a hash of every part of
the machine at each tick (KF3_STATE_TRACE). A case is one start and four runs:

    plain     from the start, 2N ticks of input
    again     the same, to show that runs repeat at all; nothing else means anything
              until this one passes
    there     N ticks, save, play on elsewhere (another area), load, the last N again
    fresh     a new process that loads that save from the title, the last N ticks

"there" and "fresh" must match the second half of "plain" in every part.

    python3 scripts/state_check.py                  every case
    python3 scripts/state_check.py walk -n 300     one, longer
    python3 scripts/state_check.py --picture        the real renderer's picture, off-screen
    python3 scripts/state_check.py --list

A start is a state of the player's own disc's game, so none is shipped: it is made here,
once, from the memory card's saves and kept in statecheck/ (gitignored).
"""

from __future__ import annotations

import argparse
import concurrent.futures as cf
import hashlib
import json
import os
import shutil
import signal
import socket
import struct
import subprocess
import sys
import threading
import time
import zlib
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
EXE = REPO / "bin/Release/net10.0/KingsField3"
CUE = REPO / "disc/KingsField3.cue"
OUT = REPO / "statecheck"
JOBS = 4                             # games at once, over all the cases
GAMES = threading.BoundedSemaphore(JOBS)
SEEDED = ("carda.sav", "cardb.sav")


# The player's own words, and an object's record (docs/GAME_INTERNALS.md).
STATE, POS_X, POS_Y, POS_Z = 0x801B25E4, 0x801B25F0, 0x801B25F4, 0x801B25F8   # STATE is byte 1
FALL = 0x801B2654                                                            # high half: fall speed
AREA, STEP = 0x8018FAE4, 0x8018FAD4                                          # STEP: pending, and the loader's step
DEAD = 0x11


def record(i: int, field: int) -> int:
    return 0x80191A5C + i * 0x44 + field


@dataclass(frozen=True)
class At:
    """One tick of a run: the watched words."""
    row: dict[str, str]

    def word(self, a: int) -> int:
        return int(self.row[f"@{a:08X}"], 16)

    def signed(self, a: int) -> int:
        return (self.word(a) ^ 0x80000000) - 0x80000000

    @property
    def state(self) -> int:
        return self.word(STATE) >> 8 & 0xFF

    @property
    def fall(self) -> int:
        return ((self.word(FALL) >> 16) ^ 0x8000) - 0x8000


@dataclass
class Case:
    name: str
    start: str                       # the start it plays from, a key of STARTS
    inputs: str = "Up"               # held through the run
    pokes: tuple[tuple[int, str], ...] = ()   # (tick from the start, script step)
    env: tuple[tuple[str, str], ...] = ()
    save: int | None = None          # the tick the state is made at (-n)
    watch: tuple[int, ...] = ()      # words read each tick, for `proves`
    smooth: bool = False             # with the smoothers on, as it is played (see STRICT)
    log: str = ""                    # what the plain run's log must say
    proves: Callable[[list[At], int], str | None] | None = None   # the save fell where the name says


def state_is(state: int) -> Callable[[list[At], int], str | None]:
    return lambda rows, save: None if rows[save].state == state else f"state {rows[save].state:#x} at the save"


def falling(rows: list[At], save: int) -> str | None:
    if rows[save].fall <= 32:
        return f"fall speed {rows[save].fall} at the save"
    return None if rows[-1].signed(POS_Y) > rows[save].signed(POS_Y) else "it did not go on"


DOOR = 78   # area 5's: opened by hand, it swings toward a player north of it and pushes them back


def door_pushing(rows: list[At], save: int) -> str | None:
    """The door has the player at the save, and goes on pushing after it."""
    before, now, then = (rows[t].signed(POS_Z) for t in (save - 1, save, save + 1))
    return None if before < now < then else f"the player stood at {before}, {now}, {then} about the save"


EFFECTS, EFFECT_STRIDE = 0x801B80EC, 0x4C   # byte 0: 0xFF, or in use; the first few slots


def effect_out(rows: list[At], save: int) -> str | None:
    first = [EFFECTS + i * EFFECT_STRIDE for i in range(8)]
    return None if any(rows[save].word(a) & 0xFF != 0xFF for a in first) else "no effect in the first eight slots at the save"


def crossed(rows: list[At], save: int) -> str | None:
    if rows[save].word(STEP) & 0xFFFF == 0:
        return "the loader was idle at the save"
    return None if (rows[save].word(AREA) ^ rows[0].word(AREA)) & 0xFF or (rows[-1].word(AREA) ^ rows[0].word(AREA)) & 0xFF \
        else "never crossed"


HANDS = 0x801B25AC   # the slot's spell and item, a byte, and the weapon


def swap_waits(rows: list[At], save: int) -> str | None:
    """A weapon swap was asked for in a swing, waits at the save, and happens after it."""
    at, end = rows[save].word(HANDS) >> 24, rows[-1].word(HANDS) >> 24
    return None if (at, end) == (0, 1) else f"weapon {at} at the save and {end} at the end"


# How each start is made: environment for a run that ends with a state in slot 0. One with
# "from" plays on from another start.
STARTS: dict[str, dict[str, str]] = {
    "card": {"KF3_AUTOSTART": "1", "KF3_STATE_SCRIPT": "100:savenow:0 101:end"},
}

CASES = [
    Case("walk", "card"),
    Case("fight", "card", inputs="Square,Up"),
    Case("smooth", "card", inputs="Square,Up", smooth=True),
    Case("dying", "card", inputs="", pokes=((2, "kill"),), save=15, watch=(STATE,), proves=state_is(DEAD),
         env=(("KF3_AUTORELOAD", "0"),)),   # the reload on death is a case of its own
    Case("door", "card", inputs="", pokes=((1, "goto:98304,-12800,60500,2048"), (5, "hold:Cross"), (8, "hold:")), save=15,
         watch=(POS_Z,), proves=door_pushing),
    Case("falling", "card", inputs="", pokes=((1, "goto:83569,-18000,132288"), (2, "hold:Up")), save=9,
         watch=(POS_Y, FALL), proves=falling),
    Case("crossing", "card", inputs="", pokes=((1, "goto:114688,-12800,4500,0"), (4, "hold:Up")), save=3,
         watch=(AREA, STEP, POS_X, POS_Z), proves=crossed),
    Case("magic", "card", inputs="", pokes=((1, "spell:0"), (3, "hold:Triangle"), (6, "hold:")), save=6,
         watch=tuple(EFFECTS + i * EFFECT_STRIDE for i in range(8)), proves=effect_out),
    Case("classic", "card", inputs="Square,Up", env=(("KF3_WAVES", "0"), ("KF3_MODELWALK", "0"), ("KF3_POLYASM", "0"),
                                                       ("KF3_STAGE15", "0"), ("KF3_GPU_WORLD", "0"))),
    # Quick slots: a swap that waits for a swing's end, then a step and a use.
    Case("slots", "card", inputs="", pokes=((1, "poke:800C85E8,01010101"), (1, "quick:weapon=1"), (1, "quick:slot2=item:104"),
                                            (1, "poke:800C8650,03030303"), (2, "hold:Square"), (4, "hold:"),
                                            (6, "quick:swapweapon"), (45, "quick:next"), (50, "quick:use")),
         save=10, watch=(HANDS,), env=(("KF3_QUICKSLOTS", "1"),), proves=swap_waits),
    # A menu opened and closed: the save is of the first tick after it.
    Case("menu", "card", inputs="", pokes=((5, "pulse:Circle"),), save=7, log="back in the loop"),
]


def env_for(extra: dict[str, str]) -> dict[str, str]:
    env = {k: v for k, v in os.environ.items() if not k.startswith(("KF3_", "VERDITE"))}
    env.update({"KF3_HEADLESS": "1", "KF3_TURBO": "1", "KF3_TESTCLOCK": "1", "KF3_HANG": "0",
                "KF3_PREJIT": "0", "KF3_SCENE_DRIVER": "1",   # the warp step is refused without it
                "SDL_GAMECONTROLLER_IGNORE_DEVICES": "0x054C/0x0CE6"})   # a pad on the desk
    env.update(extra)
    return env


def run(where: Path, env: dict[str, str], states: Path | None = None, timeout: int = 60) -> Path:
    """One process in a folder of its own, with a copy of the cards and of some states."""
    shutil.rmtree(where, ignore_errors=True)
    where.mkdir(parents=True)
    for name in SEEDED:
        if (REPO / name).exists():
            shutil.copy2(REPO / name, where / name)
    if states:
        shutil.copytree(states, where / "states", ignore=shutil.ignore_patterns("history"))
    with GAMES, (where / "log.txt").open("wb") as log:
        proc = subprocess.run([str(EXE), str(CUE)], cwd=where, env=env_for(env), stdout=log,
                              stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, timeout=timeout)
    if proc.returncode != 0:
        tail = (where / "log.txt").read_text(errors="replace").splitlines()[-12:]
        raise RuntimeError(f"{where.name} ended with {proc.returncode}:\n  " + "\n  ".join(tail))
    refused = [l for l in (where / "log.txt").read_text(errors="replace").splitlines()
               if "states:" in l and '"ok":false' in l]
    if refused:
        raise RuntimeError(f"{where.name}: a step was refused: {refused[0]}")
    return where


MAKING = threading.RLock()   # one start may need another


def make_start(name: str) -> Path:
    folder = OUT / "starts" / name
    with MAKING:
        if not (folder / "states/slot0.state").exists():
            env = dict(STARTS[name])
            if base := env.pop("from", None):
                run(folder, env | {"KF3_STATE_LOAD": "0"}, make_start(base))
            else:
                run(folder, env)
            if not (folder / "states/slot0.state").exists():
                raise RuntimeError(f"start {name} made no state; see {folder}/log.txt")
    return folder / "states"


# The smoothers draw the frames after a load from the tick itself, having nothing earlier to
# carry from, so the picture's memory differs for a tick or two by design. Off, nothing may
# differ at all. With them on, everything must match from SETTLED on but the packets of
# frames past, and how far the interrupt poll has counted, which follows the drawing.
SETTLED = 5
STRICT = {"KF3_SMOOTH": "0", "KF3_SMOOTH_MODELS": "0", "KF3_TEXSCROLL": "hold"}


def ticks(trace: Path) -> list[dict[str, str]]:
    """The machine at each tick after the last mark."""
    rows: list[dict[str, str]] = []
    for line in trace.read_text().splitlines():
        if line.startswith("mark"):
            rows = []
            continue
        rows.append(dict(p.split("=") for p in line.split(" ")[1:]))
    return rows


def drawing(part: str) -> bool:
    page = int(part[4:], 16) if part.startswith("ram.") else 0
    return 0x116000 <= page < 0x14B000 or part == "Interrupts._countdown"   # the two packet buffers


# A vblank that falls due at a tick's edge is counted a poll earlier or later as the drawing
# before it differed. Right again by the next tick, or it is a fault.
GRID = {"FrameClock._count", "FrameClock._due", "LibEtc.LastWaitMs"}


def differ(a: list[dict[str, str]], b: list[dict[str, str]], n: int, smooth: bool = False,
           ignore: Callable[[str], bool] = lambda part: False) -> str | None:
    if len(a) < n or len(b) < n:
        return f"only {len(a)} and {len(b)} of {n} ticks to compare"
    slipped = False
    for i, (x, y) in enumerate(zip(a[:n], b[:n])):
        if smooth and i < SETTLED:
            continue
        bad = [k for k in x if x[k] != y.get(k) and not (smooth and drawing(k)) and not ignore(k)]
        if smooth and bad and set(bad) <= GRID and not slipped and i + 1 < n:
            slipped = True
            continue
        slipped = False
        if bad:
            return f"tick {i} of {n}: {len(bad)} part(s) differ: {', '.join(bad[:14])}"
    return None


def script(case: Case, at: int, first: int, last: int) -> list[str]:
    """The case's input for its ticks [first, last), played from trace tick `at`."""
    held = case.inputs
    for t, step in case.pokes:
        if t < first and step.startswith("hold:"):
            held = step.removeprefix("hold:")
    steps = [(at, f"hold:{held}")]
    steps += [(at + t - first, step) for t, step in case.pokes if first <= t < last]
    return [f"{t}:{step}" for t, step in steps]


def check(case: Case, n: int) -> list[str]:
    """What is wrong with a case, or nothing."""
    start = make_start(case.start)
    base = OUT / "runs" / case.name
    env = ({} if case.smooth else STRICT) | dict(case.env)
    save = n if case.save is None else case.save
    total = save + n
    if case.watch:
        env["KF3_STATE_WATCH"] = ",".join(f"{a:X}" for a in case.watch)

    def go(name: str, steps: list[str], states: Path, slot: int = 0) -> list[dict[str, str]]:
        run(base / name, env | {"KF3_STATE_LOAD": str(slot), "KF3_STATE_TRACE": "trace.txt",
                                "KF3_STATE_SCRIPT": " ".join(steps)}, states)
        return ticks(base / name / "trace.txt")

    # Tick 0 is the state itself, at the loop's top; a load's trace begins at it again.
    whole = script(case, 0, 0, total) + [f"{total}:end"]
    away = save + 120
    there = script(case, 0, 0, save) + [
        f"{save}:savenow:1",
        f"{save + 10}:hold:Down,Left", f"{save + 30}:warp:3", f"{save + 80}:hold:Square",
        f"{away}:loadnow:1"]
    there += script(case, away, save, total) + [f"{away + n}:end"]
    fresh = script(case, 0, save, total) + [f"{n}:end"]

    with cf.ThreadPoolExecutor(3) as pool:
        jobs = [pool.submit(go, "plain", whole, start), pool.submit(go, "again", whole, start),
                pool.submit(go, "there", there, start)]
        plain, again, back = (j.result() for j in jobs)
    new = go("fresh", fresh, base / "there/states", slot=1)

    wrong = []
    if case.proves and (why := case.proves([At(r) for r in plain[:total]], save)):
        wrong.append(f"the case is not what it is named for: {why}")
    if case.log not in (base / "plain/log.txt").read_text(errors="replace"):
        wrong.append(f"the case is not what it is named for: its log never says '{case.log}'")
    for name, a, b, count in (("again", plain, again, total), ("there", plain[save:], back, n), ("fresh", plain[save:], new, n)):
        if why := differ(a, b, count, case.smooth and name != "again"):
            wrong.append(f"{name}: {why}")
    return wrong


class StateBytes:
    """A state file taken apart, to make the ones an older build would have written."""

    def __init__(self, path: Path) -> None:
        b = path.read_bytes()
        size, = struct.unpack_from("<I", b, 12)
        self.header = dict(line.split("=", 1) for line in b[16:16 + size].decode().split("\n"))
        self.blocks: dict[str, bytes] = {}
        at = 16 + size
        count, = struct.unpack_from("<I", b, at)
        at += 4
        for _ in range(count):
            name = b[at + 1:at + 1 + b[at]].decode()   # none is as long as 128
            at += 1 + b[at]
            _, packed = struct.unpack_from("<II", b, at)
            self.blocks[name] = zlib.decompressobj(-15).decompress(b[at + 8:at + 8 + packed])
            at += 8 + packed

    def bytes(self) -> bytes:
        head = "\n".join(f"{k}={v}" for k, v in self.header.items()).encode()
        out = b"VERDSTAT" + struct.pack("<II", 1, len(head)) + head + struct.pack("<I", len(self.blocks))
        for name, data in self.blocks.items():
            z = zlib.compressobj(1, zlib.DEFLATED, -15)
            packed = z.compress(data) + z.flush()
            out += text(name) + struct.pack("<II", len(data), len(packed)) + packed
        return out + hashlib.sha256(out).digest()

    # ---- the machine's block: "machine", version, parts; a part is its name, how many fields,
    # and each field's name, shape and value (MachineState.Write)

    def swap(self, old: bytes, new: bytes) -> None:
        m = self.blocks["machine"]
        assert m.count(old) == 1, f"{old!r} is there {m.count(old)} times"
        self.blocks["machine"] = m.replace(old, new)

    def version(self, n: int) -> None:
        at = len(text("machine"))
        m = self.blocks["machine"]
        self.blocks["machine"] = m[:at] + struct.pack("<i", n) + m[at + 4:]

    def count(self, part: str, change: int) -> None:
        """How many fields a part says it has. Its name is followed by a small number, and
        no field's is."""
        m, key = self.blocks["machine"], text(part)
        at = next(i for i in finds(m, key) if 0 < struct.unpack_from("<I", m, i + len(key))[0] < 256) + len(key)
        had, = struct.unpack_from("<I", m, at)
        self.blocks["machine"] = m[:at] + struct.pack("<I", had + change) + m[at + 4:]

    def field(self, name: str, shape: str, size: int, make: Callable[[bytes], bytes]) -> None:
        """Replace a scalar field's whole record, given its value."""
        key = text(name) + text(shape)
        m = self.blocks["machine"]
        at, *more = finds(m, key)
        assert not more, f"{name} is there twice"
        end = at + len(key) + size
        self.blocks["machine"] = m[:at] + make(m[at + len(key):end]) + m[end:]


def text(s: str) -> bytes:
    """A short string as BinaryWriter has it."""
    return bytes([len(s)]) + s.encode()


def finds(b: bytes, key: bytes) -> list[int]:
    found, at = [], b.find(key)
    while at >= 0:
        found.append(at)
        at = b.find(key, at + 1)
    return found


def older_fields(s: StateBytes) -> None:
    """Layout 0 (StateUpgrades): a field since renamed, one since retyped, one since added, and
    two that are gone."""
    s.version(0)
    s.field("_countdown", "Int32", 4, lambda v: text("_pollsLeft") + text("Int32") + v)
    s.field("HI", "UInt32", 4, lambda v: text("HI") + text("UInt64") + v + bytes(4))
    s.field("_aligned", "Boolean", 1, lambda v: b"")
    s.count("LibPad", -1)
    s.field("_nextDue", "Double", 8, lambda v: text("_nextDue") + text("Double") + v
            + text("_gone") + text("Map<eByte,{a:Int16[];b:String}>") + b"\1" + struct.pack("<I", 1) + b"\7"
            + b"\1" + b"\1" + struct.pack("<Ihh", 2, 5, 6) + b"\0"
            + text("_goneToo") + text("List<String>") + b"\0")
    s.count("Timers", 2)


def older(n: int = 60) -> list[str]:
    """A state an older build would have written: it must play on as this build's own does."""
    start = make_start("card")
    base = OUT / "runs/older"
    shutil.rmtree(base, ignore_errors=True)
    fields = StateBytes(start / "slot0.state")
    older_fields(fields)
    (base / "fields_in").mkdir(parents=True)
    (base / "fields_in/slot0.state").write_bytes(fields.bytes())

    def go(name: str, states: Path) -> list[dict[str, str]]:
        run(base / name, STRICT | {"KF3_STATE_LOAD": "0", "KF3_STATE_TRACE": "trace.txt",
                                   "KF3_STATE_SCRIPT": f"0:hold:Square,Up {n}:end"}, states)
        return ticks(base / name / "trace.txt")

    with cf.ThreadPoolExecutor(2) as pool:
        plain, renamed = pool.submit(go, "plain", start), pool.submit(go, "fields", base / "fields_in")
        why = differ(plain.result(), renamed.result(), n)
    return [f"fields renamed, retyped, added and gone: {why}"] if why else []


def refusals(n: int = 24) -> list[str]:
    """Files that must not load, asked for in the middle of play: each is refused, and the game
    goes on exactly as if it had not been asked."""
    good = (make_start("card") / "slot0.state").read_bytes()
    folder = OUT / "runs/refusals/states"
    shutil.rmtree(folder.parent, ignore_errors=True)
    folder.mkdir(parents=True)
    head = 16 + int.from_bytes(good[12:16], "little")

    def resealed(b: bytes) -> bytes:
        return b[:-32] + hashlib.sha256(b[:-32]).digest()

    def header(old: bytes, new: bytes) -> bytes:
        at = good.index(old, 16, head) + len(old)
        assert at < head
        return resealed(good[:at] + new + good[at + len(new):])

    bad = {
        "cut short": good[:len(good) // 2],
        "one bit changed": good[:len(good) // 3] + bytes([good[len(good) // 3] ^ 1]) + good[len(good) // 3 + 1:],
        "a later format": resealed(good[:8] + (99).to_bytes(4, "little") + good[12:]),
        "another disc": header(b"disc=", b"9"),
        "not a state": b"hello" * 100,
    }
    def altered(change: Callable[[StateBytes], None]) -> bytes:
        s = StateBytes(make_start("card") / "slot0.state")
        change(s)
        return s.bytes()

    # Whole files, and none of them this machine's: what an update must not guess at.
    unfit = {
        "a newer layout": altered(lambda s: s.version(99)),
        "a field nobody accounts for": altered(lambda s: (s.field("_aligned", "Boolean", 1, lambda v: b""), s.count("LibPad", -1))),
        "a field of another type": altered(lambda s: s.field("HI", "UInt32", 4, lambda v: text("HI") + text("Int32") + v)),
        "code that is gone": altered(lambda s: s.swap(b"\1" + text("game"), b"\1" + text("gone"))),
    }
    (folder / "slot0.state").write_bytes(good)
    bad |= unfit
    for i, data in enumerate(bad.values(), 1):
        (folder / f"slot{i}.state").write_bytes(data)

    def go(name: str, steps: list[str]) -> list[dict[str, str]]:
        env = STRICT | {"KF3_STATE_LOAD": "0", "KF3_STATE_TRACE": "trace.txt", "KF3_STATE_SCRIPT": " ".join(steps)}
        run(OUT / "runs" / name, env, folder)
        return ticks(OUT / "runs" / name / "trace.txt")

    asks = [f"{2 + 2 * i}:loadnow:{i}" for i in range(1, len(bad) + 1)]
    with cf.ThreadPoolExecutor(2) as pool:
        plain = pool.submit(go, "refusals_plain", ["0:hold:Up", f"{n}:end"])
        asked = pool.submit(go, "refusals_asked", ["0:hold:Up", *asks, f"{n}:end"])
        a, b = plain.result(), asked.result()
    log = (OUT / "runs/refusals_asked/log.txt").read_text(errors="replace")
    wrong = [f"{name} was not refused" for i, name in enumerate(bad, 1) if f"Slot {i} was not loaded" not in log]
    if why := differ(a, b, n):
        wrong.append(f"the game was touched: {why}")
    return wrong


def death() -> list[str]:
    """Dying after a save state goes back to it, not to the memory card."""
    env = STRICT | {"KF3_STATE_LOAD": "0", "KF3_STATE_TRACE": "trace.txt", "KF3_AUTORELOAD": "1",
                    "KF3_STATE_SCRIPT": "0:hold:Up 20:save:3 40:hold: 41:kill 200:end"}
    run(OUT / "runs/death", env, make_start("card"))
    log = (OUT / "runs/death/log.txt").read_text(errors="replace")
    rows = ticks(OUT / "runs/death/trace.txt")
    # Asked for at tick 20 and made at the top of 21, before that tick's line is written.
    again = [t for t in range(42, len(rows)) if rows[t] == rows[21]]
    if "Slot 3 loaded" not in log:
        return ["the state was not loaded after the death"]
    return [] if again else ["no tick after the death is the state's"]


# What the real renderer keeps between frames depends on these; a state must suit each.
PICTURES: dict[str, dict[str, str]] = {
    "gpuworld": {},
    "packets": {"KF3_GPU_WORLD": "0"},
}


def picture(name: str, extra: dict[str, str], port: int, n: int = 25) -> list[str]:
    """The finished picture, read back from the real renderer on a display nobody sees: the same
    tick reached without stopping, by a load after playing elsewhere, and in a new process."""
    where = OUT / "runs/picture" / name
    start = make_start("card")

    def go(which: str, steps: list[str], states: Path, slot: int, at: int) -> tuple[str, Path]:
        run_at = where / which
        shutil.rmtree(run_at, ignore_errors=True)
        run_at.mkdir(parents=True)
        shutil.copytree(states, run_at / "states", ignore=shutil.ignore_patterns("history"))
        env = env_for(STRICT | extra | {"KF3_SHELL": str(at), "KF3_STATE_LOAD": str(slot), "KF3_STATE_TRACE": "trace.txt",
                                        "KF3_STATE_SCRIPT": " ".join(steps)})
        del env["KF3_HEADLESS"], env["KF3_TURBO"]
        (run_at / "settings.json").write_text(json.dumps({"CdPath": str(CUE), "Muted": True}))   # else it asks for the disc
        png = run_at / "picture.png"
        with GAMES, (run_at / "log.txt").open("wb") as log:
            game = subprocess.Popen(["gamescope", "--backend", "headless", "-W", "960", "-H", "540", "--", str(EXE), str(CUE)],
                                    cwd=run_at, env=env, stdout=log, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
                                    start_new_session=True)
            try:
                until = time.monotonic() + 60
                while "freeze" not in (run_at / "log.txt").read_text(errors="replace"):
                    if time.monotonic() > until or game.poll() is not None:
                        raise RuntimeError(f"{name}/{which} never reached its tick; see {run_at}/log.txt")
                    time.sleep(0.25)
                time.sleep(1.5)   # the frames in flight, and the caches that fill over a few
                ask(at, f"snap {png}")
                return ask(at, "snap hash"), png
            finally:
                os.killpg(game.pid, signal.SIGTERM)
                game.wait(10)

    play = ["1:hold:Square,Right"]
    whole = [*play, "40:savenow:1", f"{40 + n}:freeze"]
    there = [*play, "40:savenow:1", "45:warp:3", "95:release", "96:loadnow:1", f"{96 + n}:freeze"]
    plain, png = go("plain", whole, start, 0, port)
    again, _ = go("again", whole, start, 0, port)
    back, _ = go("there", there, start, 0, port)
    fresh, _ = go("fresh", ["0:hold:Square,Right", f"{n}:freeze"], where / "there/states", 1, port)
    wrong = [] if again == plain else [f"again: another picture; compare {where}/again/picture.png with plain's"]
    # A new process, and one that has been to another area, filled its texture atlas in another
    # order, which is the likely reason a filtered texel or two rounds the other way.
    for w, h in (("there", back), ("fresh", fresh)):
        if h != plain and (why := pixels_differ(png, where / w / "picture.png")):
            wrong.append(f"{w}: {why}; compare {where}/{w}/picture.png with plain's")
    return wrong


def pixels_differ(a: Path, b: Path, most: int = 50, step: int = 2) -> str | None:
    from PIL import Image, ImageChops   # only this needs it
    x, y = (Image.open(p).convert("RGB") for p in (a, b))
    if x.size != y.size:
        return f"{x.size} and {y.size} pixels"
    d = ImageChops.difference(x, y).tobytes()
    off = [max(v) for v in zip(d[0::3], d[1::3], d[2::3]) if any(v)]
    return f"{len(off)} pixels differ, by up to {max(off)}" if len(off) > most or max(off, default=0) > step else None


def ask(port: int, line: str) -> str:
    with socket.create_connection(("127.0.0.1", port), timeout=20) as s:
        s.sendall((line + "\n").encode())
        reply = json.loads(s.makefile().readline())
    if not reply.get("ok"):
        raise RuntimeError(f"{line}: {reply}")
    return str(reply.get("hash", ""))


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cases", nargs="*", help="which (all)")
    ap.add_argument("-n", type=int, default=150, help="ticks each side of the save (150, ten seconds of play)")
    ap.add_argument("--list", action="store_true")
    ap.add_argument("--remake", action="store_true", help="make the starts again")
    ap.add_argument("--picture", action="store_true", help="the real renderer's picture instead (needs gamescope)")
    args = ap.parse_args()
    if args.list:
        print("\n".join([*(c.name for c in CASES), "refusals", "older", "death"]))
        return 0
    if args.remake:
        shutil.rmtree(OUT / "starts", ignore_errors=True)
    chosen = [c for c in CASES if not args.cases or c.name in args.cases]
    others = [f for f in (refusals, older, death) if not args.cases or f.__name__ in args.cases]
    if not chosen and not others:
        ap.error("no such case; --list names them")

    failed = 0
    with cf.ThreadPoolExecutor(JOBS) as pool:
        # Starts first, once each, so two cases do not make the same one.
        list(pool.map(make_start, sorted({c.start for c in chosen} | {"card"})))
        if args.picture:
            make_start("card")
            jobs = [(f"picture {name}", pool.submit(picture, name, env, 27950 + i)) for i, (name, env) in enumerate(PICTURES.items())]
        else:
            jobs = [(c.name, pool.submit(check, c, args.n)) for c in chosen]
            jobs += [(f.__name__, pool.submit(f)) for f in others]
        for name, job in jobs:
            try:
                wrong = job.result()
            except (RuntimeError, subprocess.TimeoutExpired) as e:
                wrong = [str(e)]
            failed += bool(wrong)
            print(f"{'FAIL' if wrong else 'ok  '} {name}", *(f"\n       {w}" for w in wrong), flush=True)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
