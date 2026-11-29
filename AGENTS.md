# AGENTS.md

## Accounts, characters and local setup stay out of the repository

This repository is public. Never put account names, character names, passwords, keys, connection
strings, the realm address or paths from your own machine in code, comments, tests, fixtures,
commit messages or pull requests. Refer to a character by role instead - the taxi sorceress, the
amazon, a mule - and rename captured fixtures (mule fixtures carry the account and character in the
file name and the `Character` field) before committing them.

The run configs, start scripts, logs, game data, analysis scripts and nips live in a folder outside
the repo whose location differs per machine. This file calls it `<bot folder>`.

## Strangers stop the bot

`<bot folder>\known-accounts.json` lists every account that is ours - farmers, party members,
mules - as `{ "knownAccounts": [ ... ] }`; `--knownaccounts` points elsewhere. A bot does not start
without it. A whisper from any other account lets the bot finish its run and exit without muling; any
other account joining a game (the join message carries the account) makes every client leave at once
and the bot exit. Nothing restarts it. `ConsoleBot/Escape` holds the logic; a new mule or party
account goes into the file before its first run, or the bots flee from it.

## Building

The start scripts in `<bot folder>` run
`src\ConsoleBot\bin\Release\net10.0\ConsoleBot.exe`, so that binary is the only build that counts:

```
dotnet build D2NG.slnx -c Release
```

Done when `ConsoleBot.exe` is newer than your edits. Confirm that before asking anyone to start a
run: a stale binary keeps running the old code silently, and the run then reads as a behaviour bug
in whatever you just changed.

A live run holds the exe and Release fails with MSB3027. Build `-c Debug` to keep checking that the
code compiles, and rebuild Release once the run stops. Leave `-p:BaseOutputPath` out of it —
redirecting the output makes the build pass while the stale binary stays where the scripts look.

When two bots need to be worked on at once, give one of them its own binary instead of taking turns:

```
dotnet publish src/ConsoleBot/ConsoleBot.csproj -c Release -o "<bot folder>/meph-build" --artifacts-path "<scratch dir outside the repo>"
```

`--artifacts-path` is the part that matters: with `-o` alone the intermediates still go through
`src/*/bin/Release` and the build fails with MSB3027 anyway. With both, nothing in the repo tree is
written, so this builds while another bot is mid-run out of the shared folder. The stale-binary trap
above still applies and is only avoided by launching the new folder's exe explicitly: give the bot
`-Dir '<bot folder>\<build folder>'` in `BotLauncher.ps1`'s `New-Bot` rather than the shared Release
folder.

The realm is still shared even when the binaries are not. Game creation is where that bites: four
bots cycling ~30s runs create games far faster than a single-run bot, and a batch running alongside
someone else's will land join refusals in their failure counts.

## Running tests

```
dotnet test --solution D2NG.slnx -c Release
```

Flags are forwarded to the test executable, which rejects any it does not own. `--nologo` is the
trap: the app exits 5 with `unknown option: --nologo`, and `dotnet test` then reports
`Zero tests ran` for **every** project, which reads as broken projects rather than a bad flag. Exit
code 5 always means a rejected argument, so check what is being forwarded before touching project
files.

## Tests

`src/ConsoleBot.Tests` holds the game-free logic lifted out of `ConsoleBot`. To test a bot class,
extract the pure part rather than reaching through a `Client`. New projects go in `D2NG.slnx`.

## Diagnosing a run

Every game a bot plays is recorded - each client's packets, the log lines and the bot's typed events -
in a `traces` folder beside its log file, one date folder per day and one folder per game. Unlike the
log, startup does not delete it; the oldest games are pruned once it passes its cap. `tools/Trace`
replays those packets through `Game`, and the `d2-trace` skill is where a diagnosis starts. The D2GS
packets are no longer written to the Debug log at all.

`bot:trace` (default true), `bot:traceFolder` (default `traces` beside the log; every config in `<bot folder>` sets
one shared traces folder outside the repo, and their `logFile`/`pickitLogFile` point into its `logs` folder) and
`bot:traceMaxGigabytes` (default 10) set it up. A value that does not parse logs a warning and keeps
the default rather than stopping the bot.

Every bot places a moving monster `simulated`: moved along its path at its speed. There is no setting
for it, and the bot neither logs nor traces the model. `Game` still implements
`legacy` (on the move packet's destination, its default for a `Game` made outside the bot and what bots
before 15 Nov 2026 ran) and `anchored` (the last position a packet confirmed), which `Trace` replays and
scores against. Simulated needs the walk speeds in `monster-resists.json`, which only a
`tools/MpqData` run from this code writes; with an older file it runs as legacy, and `MonsterSpeedTable`'s warning
(`simulated monster motion falls back to legacy`) is the only sign. Judge a change to the
movement model with `Trace accuracy` over a date folder of recorded games, not by watching a bot.

`Trace incidents` keeps a cache of earlier games per user in `%LOCALAPPDATA%\D2NG\Trace`; deleting it
changes no answer, only how long the next run takes. Every command also caches what reading a trace file
and replaying a client derived under `%LOCALAPPDATA%\D2NG\Trace\cache`, keyed on the files' lengths and
write times, the rules, the game data and the build; `--no-cache` must give byte-identical output, so a
difference is a bug in the cache, not in the game.

A handler registered with `GameServer.OnCoreReceivedPacketEvent` runs on the receive thread under the
lock that orders the trace, while bot threads wait on it to apply client actions: it only changes game
state. Anything that sends, waits, sleeps or calls bot code is an ordinary `OnReceivedPacketEvent` handler.

## Changing how Game reads the server

A replay must show the state the recording bot held, so every trace header names the client rules
version it was made under (files without one are version 0). A change to what `GameData` holds for the
same packets or client actions is a new rule in `D2NG.Core/ClientRules.cs` at a new version: both
behaviours stay implemented, switched by a bool the rules set at construction, and the live bot runs
`ClientRules.Latest`. `RulesGuardTests` replays its fixtures under every version and goes red when an
old version's state moves; its message gives the one command that adds the new version's golden values.
Score the change on recorded days before it ships: `Trace accuracy <date> --compare-rules <old>,<new>`
side by side, and `Trace replay <game> --rules latest` for what today's rules make of an old game.

## Measuring the cow bot

```
python "<bot folder>"/scripts/cow_kpi.py src/ConsoleBot/bin/Release/net10.0/testlog.txt
```

The KPI is experience per minute of wall clock. Experience is level wide, so one character's
gain measures what the whole party killed, and it prices the tradeoff the kill count cannot see:
mopping up three stragglers spread across the map earns almost nothing for the minutes it costs,
while a dense clear scores high. Judge it over ten games at least - per-game rates swing widely
with how the packs fall, and a promising eight-game figure has twice failed to survive to
seventeen. The report also breaks down idle time, holds, deaths, chickens, potions per character
and attacks per character, which is where a bad number gets explained.

`--character` picks whose experience to score; by default it is whoever was sampled in the most
games, so a character that died or chickened part way through a batch does not become the
yardstick. Experience comes off packets 0x1A-0x1C, not attribute 0x0D which the server never
sends, and what arrives on joining is the lifetime total - so the figure logged is a running
total and a game's gain is the difference between two samples of it. Sampling starts when a
character reaches the cow level, so the seconds of town setup are counted in the wall clock but
anything killed on the way in is not.

Muling is excluded: a game starts at the first `Joining game:` line, not at `Joining next game`,
because a mule detour sits between the two.

`ConsoleBot.exe` deletes the log at startup, so copy it somewhere before restarting the bot if the
batch still matters.

## One-off tooling

`ConsoleBot` is the farming bot. Setup and experiment code - creating mule characters, probing
packet formats, one-off migrations - does not belong in it. Reusable tooling gets its own project in
`tools/` (`MpqData`, `MpqDump`). Analysis scripts and true one-offs live outside this repo, in
`<bot folder>\scripts`, so the bot stays the thing that farms and the repo does not
accumulate scripts that only ran once.

## Muling

Rounds are planned by `D2NG.Mule/Packing` (planner, server room check, stash packer, repack) and executed by
`ConsoleBot/Mule/MuleTransfer`. Every mule pass writes the farmer's and each mule's containers as JSON to
`mule-fixtures/` next to the log; load one with `MuleFixture.Load` to replay a real situation in
`D2NG.Mule.Tests`.

`tools/ClassicToExpansion` moves items from the classic mules named in the classic mule config's
`toExpansion` block to the expansion mules, through a temporary character it creates, fills, converts
(MCP 0x18), mules out with the expansion mule config and deletes. Usage is at the top of its `Program.cs`.
`tools/MuleConsolidate` gathers what a nip matches from every mule the mule database names onto a few
target characters of the same game mode.

`tools/AccountTool drop` destroys items. Before running it, run the same command with `--dry-run`,
show the user the per-character list of what would be dropped, and run it for real only after they
approve that exact list. An approval covers that one run, not the next.

## Game data

The game data files live in a `data` folder beside the run configs (`<bot folder>\data`),
not in the build. `ConsoleBot` resolves that folder from the `--config` file's directory, overridable
with `--datadir`, and a file missing there falls back to a `data` folder beside the assembly - which
is how the test projects supply their own copies. `GameDataLocation` is the only thing that knows
this; do not build data paths by hand.

`item_data.txt` and `item_properties.txt` are required: no item can be parsed without them, so
startup fails immediately if they are absent rather than dying on the first drop. They are not
generated by anything, so `src/D2NG.Core.Tests/data` keeps a copy for the tests. `PacketSniffer`
decodes item packets too and needs `datadir=<folder>` for the same reason.

`monster-resists.json` is optional and generated. Regenerate it after the realm patches:

```
dotnet run --project tools/MpqData -c Release -- --gamedir "C:\Diablo II 1.09" --out "<bot folder>\data"
```

Without it the bot still runs, logs a warning, and falls back to the immunity cases hardcoded in
`AttackService` and `RushBot`, so a missing table shows up as slower kills rather than a crash.

The same run also writes `shrines.json`: the shrine rows of `patch_d2.mpq\data\global\excel\objects.bin`
(record index = object class id, Parm0 dword at +392 in 1.09's 464 byte records) as `ShrineTable`.
Parm0 is what decides the shrine: 1 always health, 2 always mana, 3 rolled from `shrines.txt`
(`ShrineType`) when the level is populated. Do not go by the row name - plain "Shrine" rows include
fixed health (84, 206) and mana (164-168) shrines. `areaMap.Shrines(table)` lists the preset shrines
of a level with their positions for the current seed; shrines from a level's random object groups
(Travincal's) are not preset and only exist as world objects once seen. Without the file shrines are
simply not recognised.

The same run writes `area-levels.json` (`AreaLevelTable`): every area's monster level in Normal, Nightmare
and Hell, classic and expansion, from `levels.bin` (MonLvl1-3 at +12, MonLvl1Ex-3Ex at +15 in 1.09's 712 byte
records; the record index is the area id). Classic is Normal plus 25 and 50 for every area, expansion is not
(Blood Moor 36 in Nightmare, 67 in Hell). The leveling bot picks its farming spots by it and falls back to
plus 25 and 50 when the file is missing, which only an expansion party would notice.

The same run writes `skills.json` (`SkillTable`): every skill's class, tab, parameters and damage
fields from the patch's `skills.bin`, which overrides the d2exp txt. The `mule-items` skill reads it,
with the base damage, speed and requirements now in `item-affixes.json`, to compute damage.

The same run writes `item-affixes.json` (`ItemAffixTable`): magic prefixes, suffixes and automagic,
item types, bases and cube recipes, decoded from the patch bins. Add `--report <dir>` to also get
`affixes-classic.md` and `affixes-expansion.md`, which list per item type every affix that can roll,
for magic and for rare/crafted, with the best range of each property. Those are the reference for
pickit rules - they live in `<bot folder>\nips`. The d2exp txt files are an older revision
than these bins (fewer item types and bases, different ranges and levels), and the bins carry
recipes for items no wiki knows (`rcr`, `rca`, `rce`, `rcp`), so take affix values from the report
and not from a wiki. Nothing reads `item-affixes.json` at runtime yet.

The same run writes `item-prices.json` (`ItemPriceTable`): the price columns of the bases, affixes,
itemstatcost, skills, uniques, set items, tomes and vendors. `ItemPrice.SellValue` turns it into
the gold a vendor pays for an item, and reproduces every sale in
`src/D2NG.Core.Tests/data/item-sales.jsonl`. Every sale the bot makes logs a `Sold item {json}`
line with the item packet and the gold paid; that is where new test cases come from.

The server rolls items from its own tables, and those do not always match the client's
`patch_d2.mpq`. The bin says small charms roll 3% faster run/walk ("of Inertia"), yet the realm
hands out 5% ones (77 in the mules, 63 on top ladder characters). Nothing local explains it: the launcher
`Diablo 09.exe` is an Avalonia UI app with no game data inside, and there are no loose excel
overrides. Treat the affix report as a strong guide, and real items (the mule database, the
armory at `armory.diablo09.com/armory/api/armory?character=<name>`) as the ground truth: never
call a roll impossible on the bins alone. The armory folds socketed runes and jewels into an
item's own stats (a Lem rune adds 50 gold find), so subtract them before reading a roll off it.

Read `patch_d2.mpq\data\global\excel\monstats.bin`, never the readable `monstats.txt` in
`d2exp.mpq`. The patch archive overrides the txt and they disagree on Hell physical resistance for
502 of 575 monsters, and the txt has separator rows that break the class-id alignment from about row
417. The bin's record index is the class id the server sends, which is what `NPCCodes.cs` is indexed
by.

On 1.09 immunity is absolute: Conviction and Lower Resist only started breaking immunities in 1.10,
so resistance >= 100 means that element does nothing at all.
