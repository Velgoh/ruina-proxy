# Ruina Proxy

Standalone Unity Doorstop smart auto-battler and optional localhost live bridge for **Library of Ruina** on Windows. Replaces manual `Space` / `P` turn loops with tactical clash scoring, Melee-vs-Ranged recycling math, Abnormality and E.G.O. handling, and hotkeys right inside a normal Steam launch.

Runs 100% standalone inside *Library of Ruina* without needing any external app open. Optionally pairs with [ruina-prescript](https://github.com/Velgoh/ruina-prescript) over `127.0.0.1:47291` for live no-restart deck applies.

---

## Features

- **Full Turn Loop Automation:** Rolls and stops Speed Dice, plans moves globally across all librarians (highest-value move first), resolves clashes and unopposed redirects, starts combat, and closes out Abnormality / Floor E.G.O. pick popups.
- **Tactical Clash & Die Modeling:** Simulates exact Clash/Evade/Block win odds, Melee (`Near`) vs. Ranged (`Far`) die recycling, Counter (`Standby`) die defense and counter-risk penalties, `IsNullifyPower()` overrides, queued enemy overkill tracking, and untargetable/invulnerable part checks.
- **Abnormality & Boss Handlers (`133/133` Full-Game Ch.1–Ch.7 Coverage):** Timed combat pacing and clash/target rules across every playable stage (`UNVERIFIED_ITEMS = 0`), including all 10 Floor Realizations (*Keter Realization — Silent Girl*), the full *Reverberation Ensemble*, *The Black Silence* (same-turn *Bond*/*Soul Link* handling), *Distorted Reverberation Ensemble* (all 3 waves + scripted finale detection), *Little Red Riding Hooded Mercenary* (`206001`), *King of Greed* (`205003`), *Knight of Despair* (`205002`), *Punishing Bird*, *Price of Silence*, *Xiao*, *Queen of Hatred*, and *Pluto*.
- **E.G.O. & Synchronization Support:** Scores `LevelUpUI` Floor E.G.O. offers (Mass Attacks, team utility, dice averages) instead of blind first-slot picks, and avoids re-casting Synchronization E.G.O. while already assimilated.
- **Compact In-Battle HUD:** Visible only during active combat:
  - `F6` — Toggle **Auto: ON / OFF**
  - `F7` — Run one-shot smart card slotting (`Slot`) without starting combat
  - Pill button — Toggle **Abno: Auto / Pause** for manual Emotion/E.G.O. picks
- **Optional Live Deck Bridge (`127.0.0.1:47291`, v`1.2.0`):** Passive localhost TCP endpoint allowing external deck tools to query battle state and hot-apply Key Pages, passives, and 9-card decks on the Hub/Prep screens while protecting locked Patrons and *Purple Tear* extra stances. No dev `0Harmony.dll` dependency is required for normal gameplay.

---

## Vanilla Achievements Note

`RuinaCompanionBridge.dll` boots through **Unity Doorstop v4 (`winhttp.dll`)** on a normal Steam launch without `--withmods`. Because *Library of Ruina* does not activate its Steam Workshop mod loader (`GlobalGameManager.WithMods` stays `false`), normal Steam achievement unlocking remains intact.

---

## Requirements

- Windows 10/11 (x64)
- Steam installation of **Library of Ruina**
- **Unity Doorstop v4.6.0 (`win_x64`)** `winhttp.dll` (bundled in `RuinaCompanionBridge-v1.2.0.zip`, LGPL-2.1 — see `THIRD_PARTY_NOTICES.txt`; also obtainable from [NeighTools/UnityDoorstop](https://github.com/NeighTools/UnityDoorstop/releases))

---

## Installation

### 1-Click Install (`install.ps1`)

1. Download and extract `RuinaCompanionBridge-v1.2.0.zip` from [Releases](https://github.com/Velgoh/ruina-proxy/releases/latest).
2. Close *Library of Ruina* if running.
3. Run:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

   - Auto-detects Steam `Library Of Ruina` via registry and `libraryfolders.vdf`.
   - Pass `-GameDir "D:\Games\Library Of Ruina"` for non-standard locations.
   - Pass `-Uninstall` to cleanly remove the bridge without touching saves.
4. Launch **Library of Ruina** normally from Steam.

### Manual Install

1. Extract `RuinaCompanion\RuinaCompanionBridge.dll`, `doorstop_config.ini`, and `winhttp.dll` into your *Library of Ruina* game folder (alongside `LibraryOfRuina.exe`).
2. Launch **Library of Ruina** normally from Steam.

Verify it loaded by checking `%LOCALAPPDATA%\ruina-companion\logs\autobattle.log` for `[Doorstop] Entrypoint.Start() invoked` and `SmartAutoBattle initialized | GlobalGameManager.WithMods=False`.

---

## Logs & Troubleshooting

- Combat and bridge logs are written to `%LOCALAPPDATA%\ruina-companion\logs\autobattle.log`.
- Logs rotate automatically at **2 MB**, archiving the previous file to `autobattle.prev.log`.
- If the HUD pill does not appear in battle:
  - Confirm `winhttp.dll` (Doorstop v4 x64, not x86), `doorstop_config.ini`, and `RuinaCompanion\RuinaCompanionBridge.dll` are all in the folder containing `LibraryOfRuina.exe`.
  - Confirm `target_assembly=RuinaCompanion\RuinaCompanionBridge.dll` in `doorstop_config.ini` is unchanged.
  - Check `autobattle.log` for errors or phase transitions if a turn appears stalled.

---

## Optional Companion App

`ruina-proxy` works completely standalone inside the game. If you want automated Key Page selection, passive attribution, Chapter 1-7 deck optimization, Book Burn safety planning, and live no-restart deck applies over `127.0.0.1:47291`, install [ruina-prescript](https://github.com/Velgoh/ruina-prescript).

---

## Known Limitations

- **RNG Floors & Scripted Wipe Attacks:** Auto-battle optimizes expected Clash/Stagger/HP outcomes, not guaranteed survival when under-geared against scripted Mass Attacks or coin-flip spikes. Press `F6` at any time to pause Auto and take over manually.
- **`0Harmony.dll` Not Needed:** Normal launches never require `0Harmony.dll`; Harmony references are strictly isolated to internal bench tooling gated by `RUINA_BENCH_CONFIG`.

---

## Building from Source

Requirements: `.NET SDK` (`net472` targeting pack / Visual Studio or .NET SDK on Windows) and a local **Library of Ruina** Steam install for `Assembly-CSharp.dll` and Unity DLL references.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

If your game is installed in a non-standard directory:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -GameDir "D:\Games\Library Of Ruina"
```

Output is built to `src\bin\Release\RuinaCompanionBridge.dll`. Game DLLs are referenced with `<Private>false</Private>` and are never copied into build output or committed to source.

---

## Uninstall

Delete `winhttp.dll`, `doorstop_config.ini`, and the `RuinaCompanion\` folder from your *Library of Ruina* game directory. Your save files under `%USERPROFILE%\AppData\LocalLow\Project Moon\LibraryOfRuina\` are untouched.

---

## License & Copyright

This project is open source and licensed under the [MIT License](LICENSE). You are free to use, modify, distribute, and build upon this software, provided proper credit is given to the original author (Velgoh).

---

## Support

~~Glory to mankind.~~

May you find your book in this place.
