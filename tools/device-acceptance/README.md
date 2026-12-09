# Device acceptance (Android)

Runs an Android player on the connected phone and records what a build gate cannot: the app
starts, survives a soak, comes back from the background, restarts after the OS kills it, and
leaves no crash, ANR or Unity exception in logcat. Evidence lands under
`Nexus/artifacts/<RunName>/` (`device-acceptance.json`, `logcat.log`; git-ignored). The
result names the player's commit as `playerCommit`, read from the `<apk>.commit` file that
`NexusVerifyBuild` writes beside the player (empty for a player built another way, such as a game's),
and the repository's HEAD at the run as `repoHeadAtRun` (issue #105). The repository's
`docs/RELEASE_GATES.md` cites the latest run.

```powershell
# 1. Build the development project's Android IL2CPP player (Assets/Scenes/NexusStarter.unity)
& "C:\Program Files\Unity\Hub\Editor\6000.6.12f1\Editor\Unity.exe" -batchmode -nographics -quit -projectPath Nexus -buildTarget Android -executeMethod NexusVerify.NexusVerifyBuild.BuildAndroidIL2CPP -logFile Nexus\artifacts\android-build.log
# 2. Run the acceptance on the connected device (the phone owner accepts the USB install)
./tools/device-acceptance/run.ps1 -RunName device-<date> -SoakSeconds 300
```

Any APK works (`-Apk path`): the package and launch activity are read from the archive with
`aapt` (found in the Android SDK, or given with `-Aapt path`), so a game's own player goes through
the same phases. `-AdbSerial` picks the phone when more than one device is connected.

| Phase | What is checked | Fails when |
|---|---|---|
| 16 KB pages, before install (issue #194) | the two checks of Android's [page-size guide](https://developer.android.com/guide/practices/page-sizes): `zipalign -c -P 16 -v 4` over the APK (the `zipalign` beside `aapt`), and every `LOAD` segment of each `lib/arm64-v8a/*.so` read with the NDK's `llvm-readelf -lW` (`SDK/../NDK` of the editor's Android player); recorded under `phases.pageAlignment` | zipalign does not verify, the APK has no arm64 library, or a library has a `LOAD` segment aligned below 16 KB (0x4000) |
| Cold start | a process exists 15 s after launch | no process |
| Soak (`-SoakSeconds`, default 300) | the process stays alive; `dumpsys meminfo` TOTAL PSS sampled every `-SampleSeconds` (default 30) | the process dies, or PSS grows more than `-MaxPssGrowthPercent` (default 50) between the first and last sample |
| Background and resume | HOME, 10 s, relaunch; the process is back (same pid recorded, a new pid is reported, not failed: Android may recreate it) | no process after relaunch |
| Kill and restart | `am force-stop`, relaunch; a process exists after 15 s | no process |
| Logcat | `FATAL EXCEPTION`, Unity exception lines and `[Nexus Ads] PolicyViolation` lines, counted only on lines logged by this app's processes (other apps on the phone log their own; a process Android recreated on resume counts as the app's); `ANR in <package>`, which the system logs, counted over the whole logcat; Unity's own Play Asset Delivery probe (`ClassNotFoundException ... AssetPackManager`, logged by every player without Play Core) is ignored | any of the four |
| Ads (`-ExpectAds Provider\|Simulator\|Idle`, off by default) | `com.nexus.ads`'s `[Nexus Ads] started mode=...` line on every launch (the package writes it from issue #52 on); the lines are recorded under `adsStarts` | fewer start lines than launches, or one with another mode |

`-ExpectAds` checks which side of the ad gate the phone is on: `Provider` where the real SDK
starts (a development build: a device in the settings' test device list with test mode on, or the
provider's published test units), `Simulator` on a device that is not listed (rule
`UnregisteredDevice`), `Idle` where nothing may run. The run
shows no ad. Whether the SDK then serves test ads is decided by the mediation's own dashboard;
LevelPlay adds no label of its own to a test ad (AdMob's "Test Ad" badge has no counterpart
there) and logs no line naming one; only the creative itself may say "test".

Exit codes: 0 passed, 1 failed (a phase above), 2 could not run: a missing APK, `aapt`, `zipalign` or `llvm-readelf`, no device,
or adb not reaching the phone. Every shell command the run reads ends with a marker the phone
echoes back; a command whose marker does not come back is tried again, 6 times 3 s apart, because
its exit code cannot tell a dropped adb connection from an answer (`pidof` exits 1 when the app is
gone). A Unity editor restarting adb mid-soak once made a live app look dead this way (issue #114).
A logcat with no line of the app's processes also ends the run with 2. When the run got as far as
the device, `device-acceptance.json` names the reason under `couldNotRun`.

Limits: no storage-interruption test (filling or detaching storage is not done safely on a
phone), no gameplay assertions, one device model. Run it on a game's player as well; the
framework's own player only shows that the runtime boots and idles.
