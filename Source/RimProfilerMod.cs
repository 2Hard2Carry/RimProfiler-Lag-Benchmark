using System;
using System.Collections.Generic;
using System.Reflection;
using RimProfiler.UI;
using UnityEngine;
using Verse;

namespace RimProfiler
{
    public static class BenchmarkIds
    {
        public const string PackageId = "rimprofiler.lagbenchmark";
        public const string ProfilerHarmonyId = "rimprofiler.lagbenchmark.active";
        public const string FreezeHarmonyIdPrefix = "rimprofiler.lagbenchmark.freeze.";
        public const string FreezeUnpatcherHarmonyId = "rimprofiler.lagbenchmark.freeze.unpatcher";
        public const string TempSaveName = "RimProfiler_PreBenchmark";

        public static bool IsOwnHarmonyOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner))
                return false;
            return owner == ProfilerHarmonyId
                || owner == FreezeUnpatcherHarmonyId
                || owner.StartsWith(FreezeHarmonyIdPrefix, StringComparison.Ordinal);
        }
    }

    public enum ScanDepth
    {
        Standard = 0,
        Deep = 1,
    }

    public sealed class RimProfilerSettings : ModSettings
    {
        public int DurationSeconds = 30;
        public ScanDepth ScanDepth = ScanDepth.Standard;

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref DurationSeconds, "durationSeconds", 30);
            Scribe_Values.Look(ref ScanDepth, "scanDepth", ScanDepth.Standard);
            if (DurationSeconds != 15 && DurationSeconds != 30 && DurationSeconds != 60)
                DurationSeconds = 30;
        }
    }

    /// <summary>
    /// Mod entry point. Strictly does NOT scan or apply Harmony patches at startup; all profiling
    /// instrumentation is injected on demand when the user starts a benchmark.
    /// </summary>
    public sealed class RimProfilerMod : Mod
    {
        public const string PackageId = BenchmarkIds.PackageId;

        public static RimProfilerSettings Settings { get; private set; }

        public RimProfilerMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<RimProfilerSettings>();
        }

        public override string SettingsCategory()
        {
            return "RimProfiler: Lag Benchmark";
        }

        public override void DoSettingsWindowContents(Rect inRect)
        {
            ProfilerControlPanel.Draw(inRect, true);
        }
    }

    /// <summary>Detects runtime conditions that affect safe profiling or save/reload behavior.</summary>
    public static class EnvironmentChecks
    {
        private static readonly string[] MultiplayerPackageIds =
        {
            "rwmt.multiplayer",
            "zetrith.multiplayer",
        };

        public static bool IsMultiplayerActive(out string reason)
        {
            reason = null;
            try
            {
                List<ModContentPack> running = LoadedModManager.RunningModsListForReading;
                if (running != null)
                {
                    for (int i = 0; i < running.Count; i++)
                    {
                        ModContentPack mod = running[i];
                        if (mod == null) continue;
                        string pid = mod.PackageIdPlayerFacing ?? mod.PackageId ?? string.Empty;
                        for (int j = 0; j < MultiplayerPackageIds.Length; j++)
                        {
                            if (string.Equals(pid, MultiplayerPackageIds[j], StringComparison.OrdinalIgnoreCase))
                            {
                                reason = "RimWorld Multiplayer mod detected (" + mod.Name + "). Isolated Benchmark is disabled to prevent desyncs.";
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore enumeration errors during early states.
            }

            try
            {
                // Reflect Multiplayer.API.MP.IsInMultiplayer if another MP fork is loaded.
                Type mpType = GenTypes.GetTypeInAnyAssembly("Multiplayer.API.MP");
                if (mpType != null)
                {
                    PropertyInfo prop = mpType.GetProperty("IsInMultiplayer", BindingFlags.Public | BindingFlags.Static);
                    if (prop != null && prop.PropertyType == typeof(bool) && (bool)prop.GetValue(null, null))
                    {
                        reason = "Active Multiplayer session detected. Isolated Benchmark is disabled to prevent desyncs.";
                        return true;
                    }
                }
            }
            catch
            {
                // Safe fallback if Multiplayer API isn't present.
            }

            return false;
        }

        public static bool IsCommitmentMode()
        {
            return Current.Game != null && Current.Game.Info != null && Current.Game.Info.permadeathMode;
        }
    }
}
