# Switch Offset Scanner

Gets SysBot back online after a game patch moves the RAM offsets.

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

1. **Stop the bot.** sys-botbase accepts one connection at a time.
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
| `MyStatusPointer` | a readable UTF-16 trainer name |
| `BoxStartPokemonPointer` | high-entropy slot data |

Those state values aren't invented — they're what `PokeRoutineExecutor9SV` already relies
on (`0x11` overworld, `0x10` portal, `0x14` box).

Then it **groups the failures by static base**. If all four chains off `0x47350D8` are red
and everything else is green, exactly one number moved.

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

That's one round trip per candidate instead of a RAM-dump pointer search. At the default
±128 KB with an 8-byte step it's about 32,000 probes — minutes, not days. A general
pointer search is deliberately **not** included; it wants full RAM dumps and
PointerSearcher-SSD, and it solves a problem you don't actually have.

Then **Apply delta to all broken chains**. The bases sit close together and patches usually
displace them as a group, so the delta that fixed one commonly fixes the rest in a single
pass. When it does, the whole file falls out of one sweep.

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

### Finding the surprise-trade state byte

`PokeTradeBotSV.cs` currently *assumes* the portal byte stays `0x10` while a surprise trade
searches, and says so in a comment. Record through a real one — overworld, portal, surprise
selected, searching, matched — and you learn the truth. Surprise Trade needs no partner, so
this needs nobody but you. It is irreversible, though: put in something you'd throw away.

For the link-trade partner offsets, open a trade on code **1111 1111**, tick the partner box
on Health Check, and re-run. Back out with B before confirming.

## Command line

```
SwitchOffsetScanner.exe --parse path\to\PokeDataOffsetsSV.cs   # chains grouped by base
SwitchOffsetScanner.exe --selftest                             # pure-logic checks
```

## Status

**Verified:** the parser against the real SV, SWSH, PLZA and LA files, and 11 self-tests
covering frame diffing, state-sequence intersection (including rejecting a two-of-three
decoy), content search and offset parsing.

**Unverified:** everything that talks to a Switch. There was no console on the machine this
was written on. The wire format was taken from `SysBot.Base` (`SwitchCommand.cs`,
`SwitchSocketAsync.cs`) rather than guessed — ASCII commands with `\r\n`, replies as hex
plus a terminator, pointer jumps in decimal, `pointerAll` returning eight big-endian bytes —
but reading it right is not the same as it working.

First run should be **Health Check while your offsets still work**. If it doesn't go green
across the board, the bug is in this tool, and that's much better to learn today than
during an outage.
