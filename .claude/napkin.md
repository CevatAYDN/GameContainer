# Napkin — GameContainer error log

Read the whole file before any development. Each problem goes in as one line the moment it appears.

## 2026-12-09
- rtk hides part of grep/find/diff output ("+N hidden", "... filtered"). For evidence, run the command again with `rtk bypass <command>`; never conclude "not found" or "no diff" from a shortened output.
- `Nexus/ProjectSettings/ProjectSettings.asset` shows as `M` in `git status`, but `git diff --ignore-cr-at-eol` is empty: only line endings changed. It is not a #460 `NEXUS_ADS_FAULT_TESTS` residue. Do not revert it without asking the owner.
- #462 says "the framework still ships the 5.35.0.0 row". That is wrong in code: `AndroidSetup` installs only the UnityAds adapter (`PlatformCatalog.json` `nativeAdapter.key = UnityAds`). 5.35.0.0 appears only in `docs/SESSION_HANDOFF.md:22` (the cross-game standard comes from Wickling D70 / Formatron). Check an issue's premise against the code before taking it as given.
- The game repos' local `main` can be stale: read a game's state with `gh api repos/CevatAYDN/<game>/contents/<path>?ref=<branch>`, not from the local checkout.
- Every issue in this repo has the same author (CevatAYDN). Tell whether a game opened it from its body ("Seen from", "From Wickling", the game's name), not from the author.
- Napkin here is this file. The user-level `napkin` skill is a whiteboard that opens in the browser on the owner's desktop: do not launch it.
- A test that writes `PlayerSettings` and restores `""` in TearDown leaves an empty `iPhone: ` entry in `ProjectSettings.asset` (#460, first try). Tests read and write defines through a seam (`AdsFaultBuildSymbols.ReadDefines`/`WriteDefines`), never the project's settings; a game that runs Nexus tests would get the diff too.
- `ForBuild` normalizes spaces: never write defines back unless the symbol is really there, or a game's `"A; B"` gets rewritten for nothing.
- A recovery that relies on `SessionState` does not survive a batch build that fails and quits the editor (Wickling's build-apk). Prefer stateless cleanup on editor load.
- `BuildPlayerContext.BuildPlayerOptions` is read-only in 6000.6.8f1 (getter only, struct copy): the `extraScriptingDefines` idea for #460 does not work (lider read the DLLs).
- A Python heredoc turns `\b` in a C# verbatim regex into a backspace byte (0x08): the #462 check compiled but never matched. Check new regex lines with `od -c` or `grep -c -P '\x08'`, or write them with Edit.
- Batch PlayMode on this PC plays no audio: `AudioSource.isPlaying` stays false after `Play()`. A test that needs busy voices ends Inconclusive here; lock the contract another way (#461 checks the voice count after start).
- Red by a missing API is not a red run. Add the API as a stub that keeps the old behaviour (#467 `IsStoreStarting => false`, #461 a no-op property), run red, then implement.
