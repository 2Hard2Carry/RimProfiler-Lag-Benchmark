using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using HarmonyLib;
using RimProfiler.UI;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimProfiler.Core
{
    public enum BenchmarkPhase
    {
        Idle = 0,
        SavingPreBenchmark = 1,
        WarmingUp = 2,
        Benchmarking = 3,
        Reloading = 4,
    }

    /// <summary>
    /// Coordinates the benchmark lifecycle for both Isolated (Save &amp; Reload) and Live modes.
    /// Guarantees cleanup of Harmony patches and restored AutomaticPauseMode on completion, abort, or error.
    /// </summary>
    public static class BenchmarkController
    {
        public const double WarmupSeconds = 2.0;

        private static readonly Stopwatch phaseTimer = new Stopwatch();
        private static readonly Stopwatch hudSampleTimer = new Stopwatch();

        private static BenchmarkPhase phase = BenchmarkPhase.Idle;
        private static bool isIsolatedRun;
        private static int targetDurationSeconds = 30;
        private static Harmony profilerHarmony;

        private static bool hasSavedPauseMode;
        private static AutomaticPauseMode savedPauseMode = AutomaticPauseMode.MajorThreat;

        private static int startTick;
        private static int startFrame;
        private static int startGc0;
        private static int startGc1;
        private static int startGc2;
        private static ScanSummary lastScanSummary;

        private static int hudLastTick;
        private static int hudLastFrame;
        private static double liveTps;
        private static double liveFps;

        private static readonly MethodInfo TickManagerPauseMethod =
            typeof(TickManager).GetMethod("Pause", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

        private static readonly MethodInfo SuppressPausePrefixMethod =
            typeof(BenchmarkController).GetMethod(nameof(SuppressPausePrefix), BindingFlags.NonPublic | BindingFlags.Static);

        // Survives save reloads in static memory.
        public static BenchmarkReport LastReport { get; private set; }
        public static BenchmarkReport PendingReport { get; private set; }
        public static bool HasPendingReport { get; private set; }

        public static BenchmarkPhase Phase => phase;
        public static bool IsRunning => phase != BenchmarkPhase.Idle;
        public static bool IsIsolatedRun => isIsolatedRun;
        public static ScanDepth CurrentScanDepth { get; private set; } = ScanDepth.Standard;
        public static double LiveTps => liveTps;
        public static double LiveFps => liveFps;
        public static int TargetDurationSeconds => targetDurationSeconds;

        public static double RemainingSeconds
        {
            get
            {
                if (phase == BenchmarkPhase.WarmingUp)
                    return Math.Max(0.0, WarmupSeconds - phaseTimer.Elapsed.TotalSeconds);
                if (phase == BenchmarkPhase.Benchmarking)
                    return Math.Max(0.0, targetDurationSeconds - phaseTimer.Elapsed.TotalSeconds);
                return 0.0;
            }
        }

        public static float ProgressFraction
        {
            get
            {
                if (phase == BenchmarkPhase.WarmingUp)
                    return Mathf.Clamp01((float)(phaseTimer.Elapsed.TotalSeconds / WarmupSeconds));
                if (phase == BenchmarkPhase.Benchmarking && targetDurationSeconds > 0)
                    return Mathf.Clamp01((float)(phaseTimer.Elapsed.TotalSeconds / targetDurationSeconds));
                return 0f;
            }
        }

        /// <summary>Starts either an Isolated Benchmark (Save &amp; Reload) or Live Profile.</summary>
        public static void Start(bool isolated, int durationSeconds, ScanDepth scanDepth = ScanDepth.Standard)
        {
            if (IsRunning)
            {
                Messages.Message("[RimProfiler] A benchmark is already running.", MessageTypeDefOf.RejectInput, false);
                return;
            }

            if (Current.ProgramState != ProgramState.Playing || Current.Game == null || Find.TickManager == null)
            {
                Messages.Message("[RimProfiler] Load a colony before starting a benchmark.", MessageTypeDefOf.RejectInput, false);
                return;
            }

            if (isolated)
            {
                string mpReason;
                if (EnvironmentChecks.IsMultiplayerActive(out mpReason))
                {
                    Messages.Message("[RimProfiler] " + mpReason, MessageTypeDefOf.RejectInput, false);
                    return;
                }
            }

            targetDurationSeconds = (durationSeconds == 15 || durationSeconds == 30 || durationSeconds == 60) ? durationSeconds : 30;
            CurrentScanDepth = scanDepth;
            isIsolatedRun = isolated;
            liveTps = 0.0;
            liveFps = 0.0;

            CloseProfilerUi();

            if (!isolated)
            {
                BeginInstrumentedRun();
                return;
            }

            phase = BenchmarkPhase.SavingPreBenchmark;
            BenchmarkHudOverlay.EnsureOpen();
            try
            {
                Log.Message("[RimProfiler] Starting Isolated Benchmark (" + targetDurationSeconds + "s, " + CurrentScanDepth + " scan). Saving temporary checkpoint '" + BenchmarkIds.TempSaveName + "'...");
                GameDataSaveLoader.SaveGame(BenchmarkIds.TempSaveName);

                LongEventHandler.ExecuteWhenFinished(delegate
                {
                    if (phase != BenchmarkPhase.SavingPreBenchmark)
                        return;

                    string savePath = GenFilePaths.FilePathForSavedGame(BenchmarkIds.TempSaveName);
                    if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath))
                    {
                        Log.Warning("[RimProfiler] Pre-benchmark save file was not found at '" + savePath + "'. Aborting isolated benchmark.");
                        Messages.Message("[RimProfiler] Pre-benchmark save failed; isolated benchmark aborted.", MessageTypeDefOf.RejectInput, false);
                        phase = BenchmarkPhase.Idle;
                        BenchmarkHudOverlay.CloseIfOpen();
                        return;
                    }

                    BeginInstrumentedRun();
                });
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Failed to save pre-benchmark checkpoint: " + ex.Message);
                Messages.Message("[RimProfiler] Could not save pre-benchmark checkpoint. See log.", MessageTypeDefOf.RejectInput, false);
                phase = BenchmarkPhase.Idle;
                BenchmarkHudOverlay.CloseIfOpen();
            }
        }

        private static void BeginInstrumentedRun()
        {
            try
            {
                savedPauseMode = Prefs.AutomaticPauseMode;
                hasSavedPauseMode = true;
                Prefs.AutomaticPauseMode = AutomaticPauseMode.Never;

                profilerHarmony = new Harmony(BenchmarkIds.ProfilerHarmonyId);
                lastScanSummary = PatchScanner.ScanAndPatch(profilerHarmony, CurrentScanDepth);

                // Prevent events, letters, or mods from pausing the game while benchmarking.
                if (TickManagerPauseMethod != null && SuppressPausePrefixMethod != null)
                {
                    try
                    {
                        profilerHarmony.Patch(TickManagerPauseMethod, prefix: new HarmonyMethod(SuppressPausePrefixMethod) { priority = Priority.First });
                    }
                    catch (Exception ex)
                    {
                        Log.Warning("[RimProfiler] Could not patch TickManager.Pause to suppress auto-pause: " + ex.Message);
                    }
                }

                // Close any open letter/event window if needed and push speed to Ultrafast.
                if (Find.TickManager != null)
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;

                hudLastTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                hudLastFrame = Time.frameCount;
                hudSampleTimer.Reset();
                hudSampleTimer.Start();

                phaseTimer.Reset();
                phaseTimer.Start();
                phase = BenchmarkPhase.WarmingUp;
                BenchmarkHudOverlay.EnsureOpen();

                Log.Message("[RimProfiler] Warmup started (" + WarmupSeconds.ToString("F0") + "s) before " + targetDurationSeconds + "s measurement [" + CurrentScanDepth + "].");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Failed to start benchmark instrumentation: " + ex);
                CleanupAfterRun(false);
                phase = BenchmarkPhase.Idle;
                Messages.Message("[RimProfiler] Benchmark failed to start. See log for details.", MessageTypeDefOf.RejectInput, false);
            }
        }

        /// <summary>Called once per frame from GameComponent_RimProfiler.GameComponentUpdate.</summary>
        public static void Update()
        {
            // Lightweight safety net: clear any stale stack frames left over if a profiled mod threw last frame.
            ProfilerEngine.ResetThreadStack();

            if (phase != BenchmarkPhase.WarmingUp && phase != BenchmarkPhase.Benchmarking)
                return;

            BenchmarkHudOverlay.EnsureOpen();

            TickManager tm = Find.TickManager;
            if (tm == null)
            {
                Abort("Game session ended unexpectedly.");
                return;
            }

            if (tm.CurTimeSpeed != TimeSpeed.Ultrafast)
                tm.CurTimeSpeed = TimeSpeed.Ultrafast;

            UpdateLiveRates(tm);

            if (phase == BenchmarkPhase.WarmingUp)
            {
                if (phaseTimer.Elapsed.TotalSeconds >= WarmupSeconds)
                {
                    ProfilerEngine.ResetCounters();
                    startTick = tm.TicksGame;
                    startFrame = Time.frameCount;
                    startGc0 = GC.CollectionCount(0);
                    startGc1 = GC.CollectionCount(1);
                    startGc2 = GC.CollectionCount(2);

                    phaseTimer.Reset();
                    phaseTimer.Start();
                    ProfilerEngine.StartRecording();
                    phase = BenchmarkPhase.Benchmarking;
                    Log.Message("[RimProfiler] Warmup finished. Recording started for " + targetDurationSeconds + "s.");
                }
            }
            else if (phase == BenchmarkPhase.Benchmarking)
            {
                if (phaseTimer.Elapsed.TotalSeconds >= targetDurationSeconds)
                    CompleteBenchmark();
            }
        }

        private static void UpdateLiveRates(TickManager tm)
        {
            double elapsed = hudSampleTimer.Elapsed.TotalSeconds;
            if (elapsed < 0.25)
                return;

            int curTick = tm.TicksGame;
            int curFrame = Time.frameCount;
            liveTps = Math.Max(0.0, (curTick - hudLastTick) / elapsed);
            liveFps = Math.Max(0.0, (curFrame - hudLastFrame) / elapsed);
            hudLastTick = curTick;
            hudLastFrame = curFrame;
            hudSampleTimer.Reset();
            hudSampleTimer.Start();
        }

        private static void CompleteBenchmark()
        {
            phaseTimer.Stop();
            ProfilerEngine.Recording = false;

            double durationMs = phaseTimer.Elapsed.TotalMilliseconds;
            int totalTicks = Find.TickManager != null ? Math.Max(0, Find.TickManager.TicksGame - startTick) : 0;
            int totalFrames = Math.Max(0, Time.frameCount - startFrame);
            int gc0 = GC.CollectionCount(0) - startGc0;
            int gc1 = GC.CollectionCount(1) - startGc1;
            int gc2 = GC.CollectionCount(2) - startGc2;

            BenchmarkReport report;
            try
            {
                report = BenchmarkReport.Capture(
                    isIsolatedRun,
                    targetDurationSeconds,
                    durationMs,
                    totalTicks,
                    totalFrames,
                    gc0,
                    gc1,
                    gc2,
                    lastScanSummary);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Failed to capture benchmark report: " + ex);
                CleanupAfterRun(true);
                phase = BenchmarkPhase.Idle;
                Messages.Message("[RimProfiler] Failed to generate benchmark report. See log.", MessageTypeDefOf.RejectInput, false);
                return;
            }

            bool isolated = isIsolatedRun;
            CleanupAfterRun(true);

            LastReport = report;
            Log.Message(string.Format(
                "[RimProfiler] Benchmark finished in {0:F0} ms | Ticks: {1} (Avg TPS {2:F1}) | Frames: {3} (Avg FPS {4:F1}) | GC: {5}/{6}/{7} | Vanilla/Unattributed: {8:F1}%.",
                report.DurationMs, report.TotalTicks, report.AvgTps, report.TotalFrames, report.AvgFps,
                report.GcGen0, report.GcGen1, report.GcGen2, report.VanillaUnattributedCpuPercent));

            if (isolated)
            {
                PendingReport = report;
                HasPendingReport = true;
                phase = BenchmarkPhase.Reloading;

                try
                {
                    GameDataSaveLoader.LoadGame(BenchmarkIds.TempSaveName);
                }
                catch (Exception ex)
                {
                    Log.Warning("[RimProfiler] Failed to reload temporary save '" + BenchmarkIds.TempSaveName + "': " + ex.Message);
                    HasPendingReport = false;
                    PendingReport = null;
                    phase = BenchmarkPhase.Idle;
                    OpenReportWindow(report);
                    Messages.Message("[RimProfiler] Reload failed; report opened directly. Delete '" + BenchmarkIds.TempSaveName + "' manually if needed.", MessageTypeDefOf.CautionInput, false);
                }
            }
            else
            {
                phase = BenchmarkPhase.Idle;
                OpenReportWindow(report);
            }
        }

        public static void Abort(string reason = null)
        {
            if (phase == BenchmarkPhase.Idle)
                return;

            BenchmarkPhase previousPhase = phase;
            bool wasIsolated = isIsolatedRun;
            CleanupAfterRun(true);
            phase = BenchmarkPhase.Idle;
            HasPendingReport = false;
            PendingReport = null;

            string msg = string.IsNullOrEmpty(reason)
                ? "[RimProfiler] Benchmark aborted. All profiler patches removed."
                : "[RimProfiler] Benchmark aborted: " + reason;
            Log.Message(msg);
            Messages.Message(msg, MessageTypeDefOf.NeutralEvent, false);

            if (wasIsolated && previousPhase != BenchmarkPhase.SavingPreBenchmark)
                TryDeleteTempSave();
        }

        /// <summary>Called from GameComponent_RimProfiler.LoadedGame() after reloading the temporary save.</summary>
        public static void OnLoadedGame()
        {
            // Ensure no leftover profiler patches or HUD windows ever survive a load.
            if (phase != BenchmarkPhase.Idle && phase != BenchmarkPhase.Reloading)
                CleanupAfterRun(false);

            phase = BenchmarkPhase.Idle;
            BenchmarkHudOverlay.CloseIfOpen();

            if (!HasPendingReport)
                return;

            HasPendingReport = false;
            BenchmarkReport report = PendingReport ?? LastReport;
            PendingReport = null;

            TryDeleteTempSave();

            if (report == null)
                return;

            LongEventHandler.ExecuteWhenFinished(delegate
            {
                OpenReportWindow(report);
            });
        }

        public static void OpenReportWindow(BenchmarkReport report)
        {
            if (report == null)
                return;

            if (Find.TickManager != null)
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;

            if (Find.WindowStack != null)
                Find.WindowStack.Add(new Window_BenchmarkReport(report));
        }

        private static void CleanupAfterRun(bool pauseGame)
        {
            ProfilerEngine.Recording = false;
            phaseTimer.Stop();
            hudSampleTimer.Stop();
            BenchmarkHudOverlay.CloseIfOpen();

            if (profilerHarmony != null)
            {
                try
                {
                    profilerHarmony.UnpatchAll(BenchmarkIds.ProfilerHarmonyId);
                }
                catch (Exception ex)
                {
                    Log.Warning("[RimProfiler] Error while unpatching profiler Harmony hooks: " + ex.Message);
                }
                profilerHarmony = null;
            }

            ProfilerEngine.Clear();
            ModRegistry.Clear();
            lastScanSummary = null;

            if (hasSavedPauseMode)
            {
                Prefs.AutomaticPauseMode = savedPauseMode;
                hasSavedPauseMode = false;
            }

            if (pauseGame && Find.TickManager != null)
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        }

        private static void TryDeleteTempSave()
        {
            try
            {
                string savePath = GenFilePaths.FilePathForSavedGame(BenchmarkIds.TempSaveName);
                if (!string.IsNullOrEmpty(savePath) && File.Exists(savePath))
                {
                    File.Delete(savePath);
                    Log.Message("[RimProfiler] Deleted temporary benchmark save: " + savePath);
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Could not delete temporary benchmark save '" + BenchmarkIds.TempSaveName + "': " + ex.Message);
            }
        }

        private static void CloseProfilerUi()
        {
            try
            {
                Find.MainTabsRoot?.EscapeCurrentTab(false);
                if (Find.WindowStack != null)
                {
                    Find.WindowStack.TryRemove(typeof(Dialog_ModSettings), false);
                }
            }
            catch
            {
                // Non-fatal UI close attempt.
            }
        }

        private static bool SuppressPausePrefix()
        {
            return phase != BenchmarkPhase.WarmingUp && phase != BenchmarkPhase.Benchmarking;
        }
    }
}
