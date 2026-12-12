# Switch Offset Scanner

Gets your SysBot working again after a Pokémon game update.

When a game updates, the places in the Switch's memory that your bot reads can move, and
the bot stops working. This app finds where they moved to, tests the new places, and saves
the fix into your bot's files for you. You don't need to know what an offset is to use it.

## Using it

### First time: setup

The first time you open the app, it walks you through three short steps:

1. **Find your Switch.** It searches your home network for Switches running sys-botbase.
   If it can't find yours, type the Switch's address (on the Switch: System Settings >
   Internet > Connection Status, "IP Address"). If something is wrong, it says what in
   plain words: sys-botbase isn't running, nothing answered, no game is open, and so on.
2. **Find your bot folder.** It looks in the usual places (like `Desktop\BonesBot`) and
   shows which games it found settings for. You can browse to it if it's somewhere else.
   It also checks this PC has the .NET SDK, which rebuilding your bot needs, and links to
   the free download if it doesn't.
3. **Name it** (for example "Living room Switch") and finish.

You can add more Switches any time with **Add a Switch**.

### Every day: the home screen

The home screen shows each of your Switches with one of these:

- **Working**: everything your bot reads is where it should be.
- **Needs fixing**: something moved, usually because the game updated. A **Fix my bot**
  button appears.
- **Can't reach**: the Switch didn't answer. The card says why and what to try.

When you connect, the app asks the Switch which game is running and its version, and
compares that with your bot's files. If the game was updated, it tells you plainly, for
example "Pokémon Scarlet was updated from 4.0.0 to 4.0.1".

**See what was checked** lists each thing your bot reads in plain words, such as "Reads
the Pokémon in your boxes", with Working or Moved next to it.

### After a game update: Fix my bot

1. Stop your bot, stand somewhere in the open world with no menus open, and keep the
   Switch awake.
2. Press **Fix my bot**. It finds where everything moved, then tests the new places on
   your Switch before offering to save.
3. Press **Save the fix**. Your old file is kept as a backup next to it (named
   `...backup-<date>`), and the game version in your bot's files is updated to match.
4. Press **Build and restart bot**. Your bot reads these settings when it's built, so it
   has to be built again. The app closes your bot if it's open (the same as clicking its X,
   never forced), builds it the way Visual Studio does, and starts it again. If anything
   goes wrong it says what in plain words, and your saved fix stays either way. You can
   still rebuild in Visual Studio yourself (Build, then Rebuild Solution) if you prefer.

If it can't find something with confidence, it says so and saves nothing it isn't sure
about. Settings that are only used during a trade can't be tested without a trade
partner, so they're marked as untested.

### Advanced tools

The original three tools (Health Check, Base Sweep and Recover) are still here, under
**Advanced tools** at the bottom of the home screen, or by starting the app with
`--advanced`. The rest of this page describes them.

# Advanced tools

Dependency-free by design: it speaks sys-botbase over a raw socket and reads
`PokeDataOffsets*.cs` as **text**, so it never links `SysBot.Pokemon` and never costs
a merge conflict against upstream CrabBot.

## Why it's smaller than it sounds

A patch doesn't break offsets one at a time. Pointer chains look like:

```
PortalBoxStatusPointer = [0x475A0D0, 0x188, 0x350, 0xF0, 0x140, 0x78]
                          ^^^^^^^^^  ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^
                          static base   struct field offsets
```

The trailing hops are field offsets inside the game's own structures — they only move if
the developers reorganise the structs, which patches rarely do. The **static base** moves,
because code and data shift in the binary.

And the bases are shared. Run `--parse` on your own files:

| Game | Chains | Distinct static bases |
|------|--------|-----------------------|
| SV   | 11     | **6** |
| LA   | 11     | **5** |
| PLZA | 9      | **4** |

So "recover every SV offset" is really "find six numbers." Better still, those six sit
within ~180 KB of each other, so a patch usually displaces them by the same delta — find
one and the rest often fall out of arithmetic.

**SWSH is the exception**: 32 flat `const uint` heap addresses, no chains, no shared base.
Each would need re-deriving alone. But SwSh is finished software at 1.3.2 and won't be
patched again. The live risk is **SV and PLZA**.

## Health Check

The first thing to run after a patch — and worth running while things still work, so you
know what green looks like.

1. **Stop the bot**, so the two don't get in each other's way while you check.
   **Disconnect** lets go of the Switch without closing the app.
2. Enter the same IP the bot uses, **Connect**. It shows the title id and the main/heap
   bases, which alone confirms sys-botbase is alive.
3. Pick a `PokeDataOffsets*.cs` (it looks for `Desktop/BonesBot` on its own).
4. **Run Health Check.**

Each offset resolves and gets judged against what it's supposed to hold:

| Offset | Good means |
|---|---|
| `OverworldPointer`, `PortalBoxStatusPointer` | `0x11` / `0x10` / `0x14` |
| `IsConnectedPointer` | 0 or 1 |
| `CurrentBoxPointer` | 0–31 |
| `MyStatusPointer` | a trainer name made of letters trainer names use |
| `BoxStartPokemonPointer` | high-entropy slot data |

Those state values aren't invented — they're what `PokeRoutineExecutor9SV` already relies
on (`0x11` overworld, `0x10` portal, `0x14` box).

Then it **groups the moved chains by static base**. A chain counts as moved when it doesn't
resolve, or when it resolves but reads the wrong kind of data and no other chain on the same
base reads right (after a patch the old base usually still points *somewhere*). If all four
chains off `0x47350D8` are marked and everything else is green, exactly one number moved.

### Offsets that need a trade partner

`LinkTradePartner*`, `Trader1*` and `Trader2*` hold nothing unless someone is connected in
a link trade, so they report `NeedsPartner` rather than crying wolf. To judge them: open a
link trade on code **1111 1111** — a de-facto open code, so a stranger connects within
seconds — tick *"A trade partner is connected right now"*, and re-run. Back out with B
before confirming, or put in something you don't mind losing.

## Base Sweep

For the chains Health Check marked broken. **This is the tool's best idea.**

A patch moves the static base while the trail — struct field offsets — stays put. So the
unknown is *one number*. Rather than searching memory for pointers, Base Sweep keeps the
old trail and simply tries candidate bases: resolve `[candidate, ...oldTrail]`, then judge
what it lands on with the same test Health Check uses. The first one that reads back a
sane trainer name, or a valid `0x10`/`0x11`/`0x14`, is your answer.

A candidate only counts when **every chain on the same static base** reads right with it,
by the same tests Fix my bot uses. Bases move as a whole, so a real hit fixes its siblings
and a lucky one doesn't. Weak facts (a 0 or 1, a number under 32) can't confirm a base on
their own, the overworld byte must be `0x11` (so stand in the overworld while sweeping),
and if you type your trainer name, the trainer name must match it.

By default it only tries slots in the game's pointer table that actually hold a pointer,
read in a handful of bulk reads: a few hundred round trips instead of about 32,000. Untick
that to try every 8 bytes (the step must be a multiple of 8). A general pointer search is
deliberately **not** included; it wants full RAM dumps and PointerSearcher-SSD, and it
solves a problem you don't actually have.

Then **Apply delta to all moved chains**. The bases sit close together and patches usually
displace them as a group, so the delta that fixed one commonly fixes the rest in a single
pass. **Save fixed bases to the offsets file** writes them in and keeps the old file as a
backup. (Fix my bot on the home screen also updates the game version line.)

## Recover

For when the trail itself changed, or you're chasing an offset nobody has written down —
like a distinct "surprise trade is searching" state byte.

- **Snapshot** captures the watched region with a label.
- **Record** captures every N seconds until you stop. Use this for trades: you can't click
  at the instant a surprise trade matches, so record through the whole thing and pick the
  frames afterwards.
- **Find by state sequence** keeps only addresses that read each expected value across the
  frames you select, in order. `0x11, 0x10, 0x14` across overworld/portal/box is the
  portal-status fingerprint.
- **Find by content** searches for something you already know — your trainer name as
  UTF-16, or the bytes of a Pokémon you injected. Usually easier than state juggling.

Frames are stored as deltas against the first capture, so recording for minutes costs
kilobytes rather than gigabytes.

- **Look near** centres the region on where a chain ends. State bytes and trainer data live
  there, on the heap, not in the game's pointer table. It defaults to a chain that still
  reads right.
- **Find a chain SysBot can use**: a heap address changes every time the game starts, so it
  can't go in an offsets file as it is. Select a result and this follows the chains your
  file already has, one hop at a time; when the address sits inside an object one of them
  reaches, it gives you that chain plus the distance into the object (and copies it). Check
  it after restarting the game before you use it.

### Finding the surprise-trade state byte

`PokeTradeBotSV.cs` currently *assumes* the portal byte stays `0x10` while a surprise trade
searches, and says so in a comment. Record through a real one — overworld, portal, surprise
selected, searching, matched — and you learn the truth. Surprise Trade needs no partner, so
this needs nobody but you. It is irreversible, though: put in something you'd throw away.

For the link-trade partner offsets, open a trade on code **1111 1111**, tick the partner box
on Health Check, and re-run. Back out with B before confirming.

## Command line

```
SwitchOffsetScanner.exe                                        # home screen
SwitchOffsetScanner.exe --advanced                             # the advanced tools
SwitchOffsetScanner.exe --parse path\to\PokeDataOffsetsSV.cs   # chains grouped by base
SwitchOffsetScanner.exe --selftest                             # self-tests, including a fake Switch
```

## Status

**Verified:** the parser against the real SV, SWSH, PLZA, LA and BDSP files, and the
self-tests (`--selftest`). They include a fake Switch that speaks sys-botbase, on which
Fix my bot is run end to end: a simulated game update that moves every base, with decoy
pointers, using both a small test file and the real Scarlet/Violet file. It finds every
moved base, isn't fooled by the decoys, refuses to guess when it can't confirm, tests the
fix and saves it with a backup.

The self-tests also cover the advanced tools (moved chains, sweeps confirmed by sibling
chains, Recover's chain back) and Build and restart bot, including a real `dotnet build`
of a small program and its error messages.

**Not yet checked on a real Switch:** the screens themselves, the network search on a real
home network, Fix my bot after a real game update, and building and restarting a real bot.

**Unverified:** everything that talks to a Switch. There was no console on the machine this
was written on. The wire format was taken from `SysBot.Base` (`SwitchCommand.cs`,
`SwitchSocketAsync.cs`) rather than guessed — ASCII commands with `\r\n`, replies as hex
plus a terminator, pointer jumps in decimal, `pointerAll` returning eight big-endian bytes —
but reading it right is not the same as it working.

First run should be **Health Check while your offsets still work**. If it doesn't go green
across the board, the bug is in this tool, and that's much better to learn today than
during an outage.
