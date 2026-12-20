# RimProfiler: Lag Benchmark

On-demand performance profiler, safe bundle hibernation manager, and orphan `Lord` cleaner for **RimWorld 1.7** (`.NET 10` / Harmony).

![RimProfiler: Lag Benchmark](About/Preview.png)

## Key Features

- **Zero-Startup-Overhead Profiling**: Patches on demand only while a run is active and unpatches cleanly on completion or abort.
- **Two-Tier Diagnostics**: Separate views for **TPS**, **FPS/UI**, and **Transpilers**, with **Standard** (fast) and **Deep** (full-scan) depths plus per-mod method breakdowns and framework notes.
- **Centered Benchmark HUD**: Non-blocking overlay positioned in the center of the screen with warm-up, countdown, live metrics, and an **Abort** button.
- **Batch Mod Freeze (Per-Save Hibernation)**:
  - Multi-select mods/bundles with automatic dependency resolution (e.g., *Vehicle Framework* + *Vanilla Vehicles Expanded*).
  - Single pre-freeze backup save (`RimProfiler_PreFreeze_Batch_...`) before applying freezes.
  - Strict ownership checks for `Blueprint` / `Frame` entities via `entityDefToBuild.modContentPack`.
  - Safe vehicle handling: blocks freezing during active world-map vehicle/flight caravans and evacuates pawns/cargo before cleanup.
  - Persists suppressed hook/loop counts across save/reload and sorts frozen mods to the top of the manager.
- **Orphan `Lord` Scanner & Cleaner**: Detects stale/orphan `Lord` instances with protected checks for active quests, buildings, and events, creating a backup save before removal.
- **Export Redaction**: Keep real mod names inside the in-game report while individually redacting selected mods (`[Redacted Mod #1]`) on `Copy Summary` and `Export Full .txt`.

## Benchmarks (Real-World Validation)

Late-game colony (~208–209 active mods), 60 s isolated benchmarks (save & reload):

| Metric | Baseline (Run 1) | Final (Run 5) | Delta |
| :--- | :---: | :---: | :---: |
| **Avg TPS** | 39.89 | 62.28 | **+56.1%** |
| **Avg FPS** | 12.18 | 15.60 | **+28.1%** |
| **GC Gen2** | — | 0 | Cleared |
| **Layer B Hooks** | 3,063 | 2,750 | -313 |

> Note: Raw TPS/FPS figures reflect instrumented runs; use relative deltas across identical test conditions.

## Installation & Load Order

1. Place **Harmony** before **RimProfiler: Lag Benchmark** in your mod list.
2. Open the **Profiler** tab from the bottom HUD bar.
3. For source builds, target **RimWorld 1.7** (`net10.0`) and compile to `1.7/Assemblies/RimProfiler.dll`:

```bash
dotnet build -c Release
```
## Project Structure
```text
RimProfiler/
├── 1.7/
│   ├── Assemblies/
│   │   └── RimProfiler.dll
│   └── Textures/
│       └── UI/
│           └── Buttons/
│               └── MainButtons/
│                   └── RimProfiler.png
├── About/
│   ├── About.xml
│   └── Preview.png
├── Defs/
│   └── MainButtonDefs/
│       └── MainButtons.xml
├── Source/
│   ├── Components/
│   │   └── GameComponent_RimProfiler.cs
│   ├── Core/
│   │   ├── BenchmarkController.cs
│   │   ├── BenchmarkReport.cs
│   │   ├── KnownModNotes.cs
│   │   ├── MethodSlot.cs
│   │   ├── ModRegistry.cs
│   │   ├── PatchScanner.cs
│   │   ├── ProfilerEngine.cs
│   │   └── ReportExporter.cs
│   ├── Freeze/
│   │   ├── Dialog_FreezeMod.cs
│   │   ├── Dialog_ModFreezeManager.cs
│   │   ├── ModBundleResolver.cs
│   │   ├── ModFreezeInspector.cs
│   │   ├── ModHibernationEngine.cs
│   │   └── VehicleEvacuator.cs
│   ├── LordScanner/
│   │   ├── Dialog_OrphanLordCleaner.cs
│   │   └── OrphanLordScanner.cs
│   ├── UI/
│   │   ├── BenchmarkHudOverlay.cs
│   │   ├── MainTabWindow_Profiler.cs
│   │   ├── ProfilerControlPanel.cs
│   │   └── Window_BenchmarkReport.cs
│   ├── RimProfiler.csproj
│   └── RimProfilerMod.cs
├── .gitignore
├── LICENSE
├── LoadFolders.xml
└── README.md
```

## Caveats & Scope

- **Not a save-repair or world-gen rewrite tool:** Freezing world-generation or map-generation mods mid-save is not recommended; start a new colony if you want to change planet or map generation.
- **Keep backups:** Although the mod creates automatic pre-freeze and pre-cleanup saves, always keep a manual backup before running batch freezes or `Lord` cleanups.
- **Profiling overhead:** Raw TPS/FPS values during an active benchmark are lower due to instrumentation; compare relative gains across identical test runs.

