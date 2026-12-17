# Changelog

## v1.0.0 (2026-12-17)

- Standalone Unity Doorstop v4 (x64) smart auto-battler for *Library of Ruina* (`GlobalGameManager.WithMods` remains `false`).
- Full turn-loop automation: Speed Dice rolling/stopping, global best-move-first card slotting across all librarians, Mass Attack defense evaluation, `LevelUpUI` Abnormality & Floor E.G.O. card scoring, and combat start.
- Combat AI rules: exact Melee-vs-Ranged (`Near` vs. `Far`) die recycling, Counter (`BehaviourType.Standby`) die handling and risk avoidance, queued enemy overkill tracking, Synchronization (`HasAssimilation` / sync E.G.O. guard), `IsNullifyPower()` checks, and untargetable/invulnerable multi-part target filtering.
- Gimmick handlers: *Today's Shy Look* smiling-face timing, *Fervent Beats* breakdown avoidance, *Queen of Hatred* Hysteria/Villain tracking, *Knight of Despair* Blessed Sword / Fatal sweep thresholds, *Little Red Riding Hooded Mercenary* Wolf heal/berserk rules, and *Xiao* Reverse Scale (`dragonAnger` / `dragonAngerDice`) Power-Null clash handling.
- In-game HUD pill (`F6` Full Auto toggle, `F7` manual slot, `Abno: Auto/Pause`) visible only during active battles.
- Rotating 2 MB combat log at `%LOCALAPPDATA%\ruina-companion\logs\autobattle.log` with `.prev.log` retention.
- Optional localhost bridge (`127.0.0.1:47291`) allowing live squad & passive succession updates while protecting locked Patrons and *Purple Tear* extra stance decks.
