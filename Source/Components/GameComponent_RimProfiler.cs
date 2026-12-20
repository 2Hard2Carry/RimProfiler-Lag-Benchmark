using System;
using System.Collections.Generic;
using RimProfiler.Core;
using RimProfiler.Freeze;
using RimProfiler.UI;
using Verse;

namespace RimProfiler.Components
{
    /// <summary>
    /// Hooks into RimWorld's per-game update, GUI, serialization, and save-reload lifecycle.
    /// Does zero work when no benchmark is running and no bundles are frozen.
    /// </summary>
    public sealed class GameComponent_RimProfiler : GameComponent
    {
        public List<FrozenBundleRecord> FrozenBundles = new List<FrozenBundleRecord>();
        public Dictionary<string, FrozenModStats> FrozenStats = new Dictionary<string, FrozenModStats>(StringComparer.OrdinalIgnoreCase);

        private List<string> tmpStatsKeys;
        private List<FrozenModStats> tmpStatsValues;

        public GameComponent_RimProfiler(Game game)
        {
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Collections.Look(ref FrozenBundles, "frozenBundles", LookMode.Deep);
            Scribe_Collections.Look(ref FrozenStats, "frozenStats", LookMode.Value, LookMode.Deep, ref tmpStatsKeys, ref tmpStatsValues);
            if (FrozenBundles == null)
                FrozenBundles = new List<FrozenBundleRecord>();

            if (Scribe.mode == LoadSaveMode.PostLoadInit || FrozenStats == null)
            {
                var normalized = new Dictionary<string, FrozenModStats>(StringComparer.OrdinalIgnoreCase);
                if (FrozenStats != null)
                {
                    foreach (KeyValuePair<string, FrozenModStats> kv in FrozenStats)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                            normalized[ModBundleResolver.NormalizePackageId(kv.Key)] = kv.Value;
                    }
                }
                FrozenStats = normalized;
            }
        }

        public override void StartedNewGame()
        {
            base.StartedNewGame();
            ModHibernationEngine.ClearAllActiveFreezePatches();
        }

        public override void LoadedGame()
        {
            base.LoadedGame();
            BenchmarkController.OnLoadedGame();
            List<FrozenBundleRecord> snapshot = FrozenBundles != null ? new List<FrozenBundleRecord>(FrozenBundles) : new List<FrozenBundleRecord>();
            var statsSnapshot = FrozenStats != null
                ? new Dictionary<string, FrozenModStats>(FrozenStats, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, FrozenModStats>(StringComparer.OrdinalIgnoreCase);
            LongEventHandler.ExecuteWhenFinished(delegate
            {
                ModHibernationEngine.SyncFrozenStateForLoadedGame(snapshot, statsSnapshot);
            });
        }

        public override void GameComponentTick()
        {
            base.GameComponentTick();
            if (BenchmarkController.IsRunning && ProfilerEngine.Recording)
                ProfilerEngine.ResetThreadStackIfNotInTickManager();
        }

        public override void GameComponentUpdate()
        {
            base.GameComponentUpdate();
            if (BenchmarkController.IsRunning)
                BenchmarkController.Update();
        }

        public override void GameComponentOnGUI()
        {
            base.GameComponentOnGUI();
            if (BenchmarkController.IsRunning)
                BenchmarkHudOverlay.EnsureOpen();
        }
    }
}
