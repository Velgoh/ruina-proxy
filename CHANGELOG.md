# Changelog

## v1.2.0 (2026-12-29)

- **133/133 Full-Game Real-Engine Conquest (`UNVERIFIED_ITEMS = 0`):**
  - *Little Red Riding Hooded Mercenary (`206001`)*: Winning-clash interception of *Bloodstained Hunt* (`#901808`) and *Ferocious Fangs* (`#901807` `+10 HP` heal denial), anti-feed vetoes against losing voluntary redirects and weak one-sided pokes into Wolf's `strength1pw` Counter Guard, speed-ordered max-roll Wolf kill-steal protection (`ComputeMaxPossibleWolfHpDmg`), and unblocked *Howl* / *Bullet Shower* Mass-Attack defense.
  - *Briah & Early Realizations (`203005`, `204005`, `205002`, `205003`, `207001`)*: *King of Greed* (`205003`) diamond/portal clash & Mass pacing, *Knight of Despair* (`205002`) committed-intercept Fatal sword gating, *Scarecrow* (`207001`) Wisdom harvest defense, *Hod* / *Netzach* realization pacing, and bench `20x` combat speed + authentic in-memory floor-level override.
  - *Ch.6–Ch.7 Real-Save Audit Fixes (`209003`, `206005`, `207005`, `50014`, `70002`, `70006`, `70007`, `70009`, `210006`)*: *Blue Star* (`209003`) BP preservation, *Heart of Aspiration* (`210006`) `Learn`/`Eager`/`Disposal` handling, and *Pluto* (`70009`) Phase-1/Contract/`LevelUpUI` and Phase-2 Hex/Magic/Shade + *Lean, Bloody Wings* routing.
- **Version Sync (`1.2.0`):** Bumped `BridgeBehaviour.BridgeVersion` to `1.2.0` (matching `ruina-prescript` `v1.2.0`). Zero `0Harmony.dll` dependency for normal gameplay.

## v1.1.0 (2026-12-28)

- **100% Endgame Conquest (`210009`, `60003`, `60004` + All 10 Realizations & Ensemble):**
  - *Keter Realization — Silent Girl (`210009`)*: Exact `GetDiePowerMod`/`GetUnitContextPowerMod` modeling of `BlackHand_Attacked` (`+10 Power`), `PassiveAbility_1005551` (`+guiltCost Power`), and `Gaze` Power-Null (`ignorePower = true`), permanent *Purple Tear* Guard Stance (`609023`), *Heart of Aspiration* (`heart`) priority for *Angela*, hard veto against single-target attacks from *Guilt* holders into *Whispering Instincts*' `+guiltCost` counter-only pages (`#9910537`/`#9910538`), `Gaze` Power-Null clash exploitation, non-suicidal *Angela* protection (`< 70% HP`), enraged *Residual Desire* finish tiebreaker, post-*Residual Desire* *Remorse* focus, post-add / `Sin_Ready <= 2` *Guilt* (`9910505`) disposal, and Phase 3 `PassiveAbility_1005561` + *Cogito* (`9910021`) detection.
  - *The Black Silence (`60003`)*: Fixed `Perception-blocking Mask` targeting (`slotCount - 1` instead of `slotCount = 1` so all non-lowest-speed dice remain clashable), banned *BigBadWolf_Change* (`bigbadwolf2`) self-disable on *Gebura*, banned *Dark Flame* (`freischutz3`) on *Yesod*, added same-turn *Dark/Ashen Bond* -> *Unstable Bond* pairing to break *Soul Link*, and focused non-healing *Roland* (`60007`) over regenerating *Angelica* (`60107`).
  - *Distorted Reverberation Ensemble (`60004`)*: Fixed *IsDistortedEnsembleFight* / *IsPlutoFight* ID coverage across all 3 waves (`1401011`–`1410012`), banned *Dark Flame* (`freischutz3`) on *Yesod* and *waybackhome2* on *Chesed*, enforced Wave 1 focus (`Bremen -> Philip -> Eileen -> Greta` with one-sided *Greta* veto), Wave 2 focus (`Jae-heon -> Tanya -> Circus/Oswald`), Wave 3 focus (`Elena -> Pluto/Shades -> Argalia`), `LevelUpUI` stall recovery, and clean detection of the scripted `specialBattleEnding` finale.
- **Version Sync (`1.1.0`):** Bumped `BridgeBehaviour.BridgeVersion` to `1.1.0` (matching `ruina-prescript` `v1.1.0`). No `0Harmony.dll` is required or bundled for normal gameplay.

## v1.0.0 (2026-12-26)

- **Decomp-Verified Boss & Realization AI (Ch.1–Ch.7):**
  - *Punishing Bird (`208002`)*: Fixed `Degraded Pillar` zero-HP-damage baiting (`3/3 WON`).
  - *Judgement Bird (`208003`)*, *Price of Silence (`209002`)*, *Ozma (`207004`)*, *Road Home (`207003`)*, *Tiphereth Realization (`205005`)*, *Jae-heon (`70007`)*, *Tanya (`70006`)*, *Heart of Aspiration (`210006`)*: Verified winning handlers in the real engine.
  - *Yesod Floor E.G.O. & Abno Picks*: Fixed `Solemn Lament` (`buterflyDice` reuse) scoring above `Magic Bullet` friendly fire, and enabled `Chained Wrath` (`murderer2`) targeting on *Myo's Prowess* / *The Strongest* holders.
  - *Endgame Realization & Ensemble Mechanics*: Positive Light-spending reward on *Logging* (`207005`), BP-stagger priority on *Twilight* (`208004`), Guardian Apostle clash guard (`209004`), *Fresh Meat* BP stagger (`70003`), *Bremen* head-stagger & add clear (`70004`), *Vermilion Cross* focus (`70008`), *Silent Girl* add finishing & `Guilt` zero-cost gating (`210009`), and *Black Silence* `Dark/Ashen Bond` + `Black/WhiteEnergy` `SpiritLink` breaking (`60003`).
- **Purple Tear Extra-Deck Bridge Fallback:** Improved card-borrowing fallback when applying *Purple Tear* extra stance decks over the live bridge.
- **Version Sync (`1.0.0`) & Third-Party Notices:** Bumped `BridgeBehaviour.BridgeVersion` to `1.0.0` (matching `ruina-prescript` `v1.0.0`) and added `THIRD_PARTY_NOTICES.txt` crediting bundled UnityDoorstop v4.6.0 (`winhttp.dll`, LGPL-2.1). No `0Harmony.dll` is required or bundled for normal gameplay.

## v0.3.0 (2026-12-24)

- **Punishing Bird (`208002`) Fix:** Prevents librarians holding *Forest Keeper's Lock* (`#980224`) from playing hand-discarding pages (e.g., *Shock Round*, Thumb bullets) that destroy the Lock, allows any non-staggered Lock holder to bait Punishing Bird unopposed, and avoids reckless low-HP baits.
- **Public-User `0Harmony.dll` Isolation:** Normal-mode launches without `RUINA_BENCH_CONFIG` never load or JIT `HarmonyLib` (`AttachBenchRunner` and `BenchSafetyPatches.Install` isolated with `MethodImplOptions.NoInlining`).
- **Full Ch.1–Ch.7 Automation & Boss Handlers:** Expanded combat AI and realization/endgame handlers including *Price of Silence* copy-veto, *Gebura* / *Binah* / *Hokma* realizations, *Jester of Nihil*, *Crying Children*, *Argalia*, *Philip*, *Ozma*, *Pluto*, and *Eileen*, plus team-kill E.G.O. and fatal Mass Attack vetoes.
- **Bridge Version Sync (`0.3.0`):** Updated `BridgeBehaviour.BridgeVersion` to `0.3.0` to match `ruina-prescript`'s `EXPECTED_BRIDGE_VERSION = "0.3.0"`.
- **1-Click Installer (`install.ps1`):** Auto-detects Steam `Library Of Ruina` via registry and `libraryfolders.vdf`, supports `-GameDir` override and `-Uninstall`, cleans up legacy `Mods/` installs, and leaves user saves untouched.
- **Dynamic Steam Path & Log Rotation:** Build script and installer resolve Steam libraries dynamically; combat log rotates at 2 MB to `%LOCALAPPDATA%\ruina-companion\logs\autobattle.prev.log`.

## v0.1.0 (2026-12-17)

- Standalone Unity Doorstop v4 (x64) smart auto-battler for *Library of Ruina* (`GlobalGameManager.WithMods` remains `false`).
- Full turn-loop automation: Speed Dice rolling/stopping, global best-move-first card slotting across all librarians, Mass Attack defense evaluation, `LevelUpUI` Abnormality & Floor E.G.O. card scoring, and combat start.
- Combat AI rules: exact Melee-vs-Ranged (`Near` vs. `Far`) die recycling, Counter (`BehaviourType.Standby`) die handling and risk avoidance, queued enemy overkill tracking, Synchronization (`HasAssimilation` / sync E.G.O. guard), `IsNullifyPower()` checks, and untargetable/invulnerable multi-part target filtering.
- Gimmick handlers: *Today's Shy Look* smiling-face timing, *Fervent Beats* breakdown avoidance, *Queen of Hatred* Hysteria/Villain tracking, *Knight of Despair* Blessed Sword / Fatal sweep thresholds, *Little Red Riding Hooded Mercenary* Wolf heal/berserk rules, and *Xiao* Reverse Scale (`dragonAnger` / `dragonAngerDice`) Power-Null clash handling.
- In-game HUD pill (`F6` Full Auto toggle, `F7` manual slot, `Abno: Auto/Pause`) visible only during active battles.
- Rotating 2 MB combat log at `%LOCALAPPDATA%\ruina-companion\logs\autobattle.log` with `.prev.log` retention.
- Optional localhost bridge (`127.0.0.1:47291`) allowing live squad & passive succession updates while protecting locked Patrons and *Purple Tear* extra stance decks.
