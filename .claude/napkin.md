# Napkin — GameContainer error log

Read the whole file before any development. Each problem goes in as one line the moment it appears.

## 2026-12-09
- rtk hides part of grep/find/diff output ("+N hidden", "... filtered"). For evidence, run the command again with `rtk bypass <command>`; never conclude "not found" or "no diff" from a shortened output.
- `Nexus/ProjectSettings/ProjectSettings.asset` shows as `M` in `git status`, but `git diff --ignore-cr-at-eol` is empty: only line endings changed. It is not a #460 `NEXUS_ADS_FAULT_TESTS` residue. Do not revert it without asking the owner.
- #462 says "the framework still ships the 5.35.0.0 row". That is wrong in code: `AndroidSetup` installs only the UnityAds adapter (`PlatformCatalog.json` `nativeAdapter.key = UnityAds`). 5.35.0.0 appears only in `docs/SESSION_HANDOFF.md:22` (the cross-game standard comes from Wickling D70 / Formatron). Check an issue's premise against the code before taking it as given.
- The game repos' local `main` can be stale: read a game's state with `gh api repos/CevatAYDN/<game>/contents/<path>?ref=<branch>`, not from the local checkout.
- Every issue in this repo has the same author (CevatAYDN). Tell whether a game opened it from its body ("Seen from", "From Wickling", the game's name), not from the author.
- Napkin here is this file. The user-level `napkin` skill is a whiteboard that opens in the browser on the owner's desktop: do not launch it.
