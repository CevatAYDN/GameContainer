> **Who this is for:** level 3, anyone deciding between DI frameworks on evidence. Pinned, reproducible measurements with their limits.

# Measured core DI comparison — 10 December 2026

Workload measurements of four real DI cores on the same three-object readonly
constructor graph, in two configurations: **reflection** (no candidate has generated
bindings) and **generated** (every candidate that has a generator uses it). They are not a
universal ranking, not frame-budget and not full `Context` startup evidence. Earlier
snapshots (7 October 2026, three candidates; 15 October 2026, Reflex 14.4.0 on Unity
6000.5.6f1) are archived: the latter as
[`docs/archive/PERFORMANCE_COMPARISON-2026-10-15.md`](../../../../docs/archive/PERFORMANCE_COMPARISON-2026-10-15.md);
numbers here replace them. This run moves Reflex to 14.5.0 and the editor to Unity 6000.6.12f1 (#429).

## Candidates

| Library | Version | Pinned commit | Host build |
|---|---|---|---|
| Nexus | package sources at the measuring commit `82f3378642cda91eb1f45776ad52a2429c255571` (`source-identity.json` in each run records the commit and the working-tree diff: the three pin lines of this change, `.claude/napkin.md` and the project settings) | — | real sources through the host harness (Unity APIs stubbed) |
| VContainer | 1.19.0 | `5401e5a7ebc4980a2b82141ffc26391a6547edd7` | `Runtime/` without `Runtime/Unity`, `NOT_UNITY3D` |
| Zenject | 9.2.0 | `c2e33500a84f9408a809deca2af2c55494ab2482` | `Source/` without Unity bridges, shipped `Zenject-usage.dll` |
| Reflex | 14.5.0 | `78d8477988abf9721acbbe0b363f05401a271163` | `Assets/Reflex/` without scene/GameObject injectors, `ContainerScope`, settings asset and Unity logger; `ENABLE_MONO` defined (expression-tree activator, as in a Mono player); `ReflexHostShims.cs` supplies `Assert`, `ListPool<T>`, `Application.dataPath`, JetBrains annotations and a silent logger |

In the reflection configuration no candidate uses source generation or reflection baking
(Nexus's generated registrations are removed with `NexusDI.ClearGeneratedRegistrations()`
before warmup). In the generated configuration (`run.ps1 -Generated`, `run-unity.ps1
-Generated`, define `NEXUS_COMPARE_GENERATED`) Nexus runs its generated binder (constructor
factories; the Roslyn generator on host, the editor generator in Unity) and VContainer its
source-generated injectors (`VContainer.SourceGenerator` built from the pinned commit, a
`RoslynAnalyzer` in Unity); the benchmark verifies both at runtime and refuses to run if
either is missing. Reflex's generator covers attribute injection only (no effect on this
constructor graph) and Zenject has none, so both are unchanged between configurations.
Lifetimes are lazy singletons or transients; resolved values and lifetimes are asserted. Each scenario warms up 4,000
times and takes seven rounds with rotated candidate order: cached resolve 200,000
operations per round, transient graph 20,000, register/build/first resolve 1,000.
The build workload includes common wrappers and available disposal: Zenject's core
has no disposal action; Reflex's `Container.Dispose` logs at Info level, which is
silenced on host (shim) and in the player (`ReflexSettings.LogLevel = Warning`) so
no candidate pays for logging.

Each cell is the median of the seven rounds. The best value of a row is bold.

## Host (.NET runtime 10.0.16, SDK 10.0.405, Windows 11 x64, Release)

Tiered compilation and server GC disabled; calibrated allocation counter
(positive control passed, 4120 bytes measured). Reflection: run
`comparison-20261210-reflection/reflection/host-results.json`; generated:
`comparison-20261210-generated/generated/host-results.json`.

| Workload | Nexus | VContainer | Zenject | Reflex |
|---|---:|---:|---:|---:|
| Reflection: cached resolve, ns/op | **10.32** | 34.42 | 235.80 | 44.39 |
| Reflection: transient three-node graph, ns/op | **145.93** | 207.09 | 1306.98 | 283.38 |
| Reflection: register/build/first resolve (warm metadata), ns/op | **1158.30** | 3054.60 | 4992.50 | 1239.30 |
| Generated: cached resolve, ns/op | **11.56** | 46.09 | 342.55 | 53.99 |
| Generated: transient three-node graph, ns/op | 212.62 | **100.39** | 1882.22 | 339.71 |
| Generated: register/build/first resolve (warm metadata), ns/op | **1708.00** | 3974.50 | 6092.40 | 1925.90 |
| Transient three-node graph, B/op (reflection / generated, one value when equal) | **72** | **72** | 432 | **72** |
| Register/build/first resolve, B/op (reflection / generated, one value when equal) | **1816** | 5920 / 5944 | 6216 | 2056 |

## Unity 6000.6.12f1 Mono player (Windows x64)

Non-development headless player (Mono 6.13.0), `NEXUS_DEBUG` off, same benchmark source.
Reflex is compiled by Unity from the pinned source as a UPM package, with the
`ReflexSettings` asset it requires created by the build script. The allocation positive
control returns 0 bytes in this Mono player, so bytes are unavailable (`-1` in JSON); this
is never a zero-allocation claim. Runs `comparison-20261210-reflection/reflection/unity-results.json`
(reflection) and `comparison-20261210-generated/generated/unity-results.json` (generated).

| Workload | Nexus | VContainer | Zenject | Reflex |
|---|---:|---:|---:|---:|
| Reflection: cached resolve, ns/op | **17.68** | 49.83 | 568.70 | 60.49 |
| Reflection: transient three-node graph, ns/op | **370.49** | 1596.17 | 5874.67 | 605.52 |
| Reflection: register/build/first resolve (warm metadata), ns/op | **5358.80** | 18646.60 | 27301.10 | 6160.10 |
| Generated: cached resolve, ns/op | **17.47** | 51.04 | 623.84 | 61.76 |
| Generated: transient three-node graph, ns/op | 462.81 | **302.37** | 6262.23 | 629.57 |
| Generated: register/build/first resolve (warm metadata), ns/op | 6309.60 | 19438.70 | 29626.30 | **6274.80** |

## Android ARM64 IL2CPP on a device

`run-unity.ps1 -Android` builds the same benchmark as a non-development Android IL2CPP
player (`player-android/Comparison.apk`, 26.0 MB: 26,000,106 bytes in the reflection run,
26,000,226 in the generated one; Unity 6000.6.12f1, IL2CPP build of 10 December 2026) and
runs it on the connected device through adb. Device: Xiaomi 2311DRK48G, Android 16,
arm64-v8a; the phone owner accepted the USB install. Allocation bytes are unavailable in
the player (`-1`). Runs `comparison-20261210-reflection/reflection/android-results.json`
(reflection) and `comparison-20261210-generated/generated/android-results.json`
(generated), each with `android-device.json`, `aapt-badging.json` and `android-logcat.log`.

| Workload | Nexus | VContainer | Zenject | Reflex |
|---|---:|---:|---:|---:|
| Reflection: cached resolve, ns/op | **30.05** | 126.14 | 636.61 | 184.41 |
| Reflection: transient three-node graph, ns/op | 5216.26 | **3057.95** | 10312.25 | 3807.12 |
| Reflection: register/build/first resolve (warm metadata), ns/op | 24136.60 | 39465.00 | 77809.40 | **16441.30** |
| Generated: cached resolve, ns/op | **29.06** | 125.02 | 635.64 | 194.16 |
| Generated: transient three-node graph, ns/op | 1277.40 | **769.22** | 12259.52 | 3296.16 |
| Generated: register/build/first resolve (warm metadata), ns/op | 25872.70 | 45988.40 | 65348.60 | **25517.80** |

Device runs drift between launches: Zenject, which has no generator and did not change,
measured 77.8 µs and 65.3 µs startup and 10.3 µs and 12.3 µs transient in the two runs
(thermal and clock state). Compare candidates within one run; do not read a library's
change between the reflection and the generated run as a generated-bindings gain unless it
is far larger than that drift. The same holds on host: Zenject's transient graph measured
1306.98 ns in the reflection run and 1882.22 ns in the generated one.

## Reading

All statements are read from the tables above; ratios are medians of one run divided by
another of the same run.

- Cached resolve: Nexus leads in every configuration on every platform: 2.8–4.3×
  VContainer and 3.4–6.7× Reflex (Zenject is 21.2–35.7× behind).
- Reflection, transient graph: Nexus leads on host (1.42× ahead of VContainer, 1.94× of
  Reflex) and in the Mono player (4.31× VContainer, 1.63× Reflex). On the device VContainer
  leads (3.06 µs), Reflex is second (3.81 µs) and Nexus third (5.22 µs: 1.71× VContainer,
  1.37× Reflex).
- Reflection, register/build/first resolve: Nexus leads on host (6.5% ahead of Reflex,
  2.64× VContainer) and in the Mono player (13.0% ahead of Reflex, 3.48× VContainer); on
  the device Reflex leads (16.4 µs) and Nexus (24.1 µs) is 1.47× behind it, ahead of
  VContainer (39.5 µs).
- Generated, transient graph: VContainer's generated injectors lead on all three runtimes
  (2.12× ahead of Nexus on host, 1.53× in the Mono player, 1.66× on the device). Nexus is
  second, ahead of Reflex (1.60× on host, 1.36× in the Mono player, 2.58× on the device).
  On the device the generated bindings cut Nexus's transient graph from 5.22 to 1.28 µs
  (4.1×) and VContainer's from 3.06 to 0.77 µs (4.0×); in the Mono player and on host the
  transient figure of Nexus is not lower in the generated run (370 → 463 ns and 146 → 213 ns),
  and Zenject drifts upward between those runs by a similar factor (see above).
- Generated, register/build/first resolve: Nexus leads on host (11.3% ahead of Reflex,
  2.33× VContainer); Reflex is ahead of Nexus by 0.6% in the Mono player and 1.4% on the
  device, within the drift described above. VContainer is 1.78–3.08× behind Nexus.
- Transient object creation allocates the three objects (72 B) for Nexus, VContainer and
  Reflex (Zenject 432 B). Host register/build/first resolve allocates 1816 B (Nexus),
  2056 B (Reflex), 5920 B reflection / 5944 B generated (VContainer) and 6216 B (Zenject).

## Reproduce

From the repository root (Git, .NET 10 SDK; the Unity runs need the Unity CLI and the
project's editor with Windows Mono support; `-Android` needs Android Build Support, adb
and one connected device that allows USB installs):

```powershell
./tools/nexus-comparison/run.ps1 -Dotnet dotnet
./tools/nexus-comparison/run-unity.ps1 -Dotnet dotnet -RunName reflection -ArtifactFolder comparison-20261210-reflection -Android
./tools/nexus-comparison/run.ps1 -Dotnet dotnet -Generated
./tools/nexus-comparison/run-unity.ps1 -Dotnet dotnet -RunName generated -ArtifactFolder comparison-20261210-generated -Android -Generated
```

The generated configuration uses its own artifact folder because the analyzer label and the
define stay in that Unity project.

The scripts pin the competitor commits, refuse modified checkouts, never overwrite
existing result JSON and record the Nexus source identity. Evidence (local,
git-ignored): `Nexus/artifacts/comparison-20261210-reflection/reflection/` and
`Nexus/artifacts/comparison-20261210-generated/generated/`. Official releases:
[VContainer 1.19.0](https://github.com/hadashiA/VContainer/releases/tag/1.19.0),
[Zenject 9.2.0](https://github.com/modesttree/Zenject/releases/tag/9.2.0),
[Reflex 14.5.0](https://github.com/gustavopsantos/Reflex/releases/tag/14.5.0).

## Limits

Warm metadata only; cold reflection and code generation, full `Context`
validation/service startup, scenes and providers, Windows IL2CPP (the comparison tool builds
no Windows IL2CPP player) and frame p95/p99 are outside this evidence; the device numbers come
from one phone model. The runs were measured on a workstation where another unrelated
process may have run, and device numbers drift between launches: compare candidates within
one run. Do not compare isolated figures across machines.
