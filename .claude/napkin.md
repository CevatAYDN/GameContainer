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
- The same heredoc problem turns `\n` inside a C# char or string literal into a raw newline: the #474 branch did not compile (`'<newline>'`), and the harness never builds `com.nexus.iap.unity`. Write C# with the Edit tool; after a shell edit check with `grep -n "'$"` or `od -c`.
- A package the harness does not compile (iap.unity, googleplay, capture, editor code) is proven only by a Unity run in the development project or its proof project. A green harness says nothing about it.
- `Assert.ThrowsAsync` (and `.Wait()`/`.Result`) on the main thread deadlocks a PlayMode test whose task resumes on Unity's SynchronizationContext: the batch run hangs. Use `yield return` over the task and catch.
- Do not remove a worktree or `branch -D` before `git log -1` shows the cherry-pick committed: a conflicting pick (#471) was lost that way and came back only through `CHERRY_PICK_HEAD`.
- A "keep both" conflict script must not be used on code: on `EconomyReceiptTests.cs` it put a test inside another method. Apply only the added hunk to a code file; keep-both is for changelog lines.
- Keep-both on a changelog can duplicate an entry when two branches carry it (#482 appeared twice, once with a stale test id). Grep the issue number after every changelog merge.
- Harness test ids must be unique across all suites: `CG21` existed in `CodeGenNamingSuite` when a branch added another `CG21` in `CodeGenSuite` (renamed `CG22`).
- PlayerPrefs written by a test persist in the registry (`HKCU\Software\Unity\UnityEditor\<company>\<product>`) into the next test and the next run. The #474 ledger made an unrelated IAP test fail until both IAP fixtures cleared the key in SetUp and TearDown.
- Unity IAP keeps its built-in store names registered: a test cannot `AddNewCustomStore` named `GooglePlay` (duplicate key). Drive Google Play logic with `SetStoreAsDefault(GooglePlay.Name)` and reflection, as `UnityIapAdapterTests` does.
- An audit scenario that no test can make fail is not a defect: #472's UIManager path stayed green without the fix (16/16), so the changelog and the issue name only what was reproduced.
- Agents that run in parallel must not write the CHANGELOG: they report the line and the main session writes it at merge time.
- A Unity test that compares `Time.fixedDeltaTime` with the literal it set fails: the engine stores its own rounding (0.01 reads back 0.00999999326). Compare with the value read back after setting it (#487).
- Full EditMode can fail a test on "[Error] Unexpected error in Burst compilation ... Error starting gRPC call / The response ended prematurely": Burst's local compiler service dropped a connection, and the test framework counts the unhandled error log against whichever test is running. Rerun the failing classes alone before calling it a defect (2026-12-09: 1161 / 1155 / 2 failed, the two classes alone 21 / 21, no Burst error).
- A changelog entry list differs per section: `### Added` entries in core's [Unreleased] sit without blank lines between them, `### Fixed` entries with one. Match the section.
- An agent's harness tolerance can hide a defect of its own: BigDouble's integer path at 1e-14 relative snapped 5e13 + 0.25 to a whole number. Ask what the tolerance must absorb (representation error, 1.2e-16 for 115) and lock the other side with a test (FV503).
- Unity can hang at exit on "Killing ADB server" after a batch test run; the result XML is already written. Kill only the PIDs you started, then read the XML.
- A relative `-testResults` path lands under `Nexus/` (the project folder), a relative `-logFile` under the working directory: name result files so they do not collide there.
- A harness test that only mirrors a package's code (Firebase reporter) proves the mirror, not the package: the red and green of a package the harness skips come from its proof project.
- A test that reaches its asset through `Resources.Load` reads the host project's asset, not the test's own (#515): overlay the test's own object instead.
- A notification the economy re-reads after a drain already applied it discards a throttled change made in between (lider RED on #505): every "apply once" rule needs both paths (drain and event) to agree on who consumed the import.
- Commit 293f249c (#488) was made in this checkout by a session that is not this one: check `git log` before assuming the tree holds only your work.
- In a Bash double-quoted string `"$W\$n.xml"` becomes `\$n` (an escaped dollar), so every run wrote to one file literally named `...$n.xml` and each run overwrote the last (2026-12-10, #429). Build Windows result paths with `cygpath -w` on the full path, never `\` before a variable.
- The LevelPlay PlayMode suite needs `-buildTarget Android` (the editor SDK mock answers only on a mobile target): on Win64 8 tests fail and 7 go inconclusive. Compare a proof's `total` and target with the last run of the same project before reading a red as a regression.
- A fixture that pins an SDK by version and source hash goes inconclusive (not red) on a new SDK version: check `inconclusive` in the result file, and extend the version list only when the pinned files are byte-identical.
- A persistence probe phase can fail with "Missing checks or terminal/check count mismatch" when logcat drops one CHECK line of a burst (2026-12-10: index 22 of 68 in 70 ms absent, index 23 present, so the app passed it; `Check` throws on failure). Read the gap's index against the probe source before calling it an economy failure; rerun once with a new RunName.
- NexusVerifyBuild's restore writes explicit defaults into `ProjectSettings.asset` after an Android build (`managedStrippingLevel: Android: 4` = Minimal, `il2cppCodeGeneration: Android: 0`, an empty `Android:` define): same values, new lines. Check `git diff --ignore-cr-at-eol` after gate 9 and restore the file; do not commit it.
- Gate 8 (clean consumer) runs the legacy Input Manager, so a test that uses a member under `ENABLE_INPUT_SYSTEM` without the same guard breaks every such consumer while the development project stays green (#520). Run gate 8 in every cycle that changes package tests.
