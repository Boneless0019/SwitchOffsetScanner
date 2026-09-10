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

## Headless parse check

```
SwitchOffsetScanner.exe --parse path\to\PokeDataOffsetsSV.cs
```

Prints the chains grouped by static base. Needs no console attached — useful for checking
the tool still understands a file after upstream changes it.

## Status

The parser is verified against the real SV, SWSH, PLZA and LA files. **Everything that
talks to a Switch is unverified** — there's no console on the machine this was written on.
The wire format was taken from `SysBot.Base` (`SwitchCommand.cs`, `SwitchSocketAsync.cs`)
rather than guessed: ASCII commands with `\r\n`, replies as hex plus a terminator, pointer
jumps in decimal, `pointerAll` returning eight big-endian bytes.

## Not built yet

- **Recover** — content match and state diff to find a moved base, plus "apply this delta
  to the others".
- **Chains** — pointer search. The weakest idea; a real one wants full RAM dumps and
  PointerSearcher-SSD.
