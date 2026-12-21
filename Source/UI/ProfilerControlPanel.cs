using RimProfiler.Core;
using RimProfiler.Freeze;
using RimProfiler.LordScanner;
using UnityEngine;
using Verse;

namespace RimProfiler.UI
{
    /// <summary>
    /// Shared control panel drawn by both the bottom-bar Profiler Main Tab and the Mod Settings page.
    /// </summary>
    public static class ProfilerControlPanel
    {
        private static readonly int[] DurationOptions = { 15, 30, 60 };

        public static void Draw(Rect rect, bool inSettings)
        {
            GameFont prevFont = Text.Font;
            TextAnchor prevAnchor = Text.Anchor;
            Color prevColor = GUI.color;
            bool prevWordWrap = Text.WordWrap;

            try
            {
                RimProfilerSettings settings = RimProfilerMod.Settings;
                int duration = settings != null ? settings.DurationSeconds : 30;
                ScanDepth scanDepth = settings != null ? settings.ScanDepth : ScanDepth.Standard;
                bool inGame = Current.ProgramState == ProgramState.Playing && Current.Game != null && Find.TickManager != null;
                bool running = BenchmarkController.IsRunning;

                string mpReason;
                bool isMultiplayer = EnvironmentChecks.IsMultiplayerActive(out mpReason);
                bool isCommitment = inGame && EnvironmentChecks.IsCommitmentMode();

                float y = rect.y;
                float x = rect.x;
                float w = rect.width;
                float descWidth = w - 8f;

                // Header.
                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
                Widgets.Label(new Rect(x, y, w, 30f), "RimProfiler: Lag Benchmark");
                y += 30f;

                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.75f, 0.78f, 0.82f);
                Widgets.Label(new Rect(x, y, w, 30f),
                    "Zero idle overhead: profiling hooks are injected only while a benchmark runs and removed immediately afterwards.");
                y += 32f;

                // Duration selector.
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = Color.white;
                Widgets.Label(new Rect(x, y, 140f, 28f), "Benchmark duration:");

                float btnX = x + 148f;
                for (int i = 0; i < DurationOptions.Length; i++)
                {
                    int opt = DurationOptions[i];
                    bool selected = duration == opt;
                    GUI.color = selected ? new Color(0.55f, 0.88f, 1f) : Color.white;
                    if (Widgets.ButtonText(new Rect(btnX, y, 68f, 28f), selected ? ("[" + opt + "s]") : (opt + "s")))
                    {
                        if (settings != null)
                        {
                            settings.DurationSeconds = opt;
                            settings.Write();
                        }
                        duration = opt;
                    }
                    btnX += 76f;
                }
                GUI.color = Color.white;
                y += 34f;

                // Scan Depth selector (Standard vs Deep).
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(new Rect(x, y, 140f, 28f), "Scan depth:");

                bool isStandard = scanDepth == ScanDepth.Standard;
                GUI.color = isStandard ? new Color(0.55f, 0.88f, 1f) : Color.white;
                if (Widgets.ButtonText(new Rect(x + 148f, y, 130f, 28f), isStandard ? "[Standard (Fast)]" : "Standard (Fast)"))
                {
                    if (settings != null)
                    {
                        settings.ScanDepth = ScanDepth.Standard;
                        settings.Write();
                    }
                    scanDepth = ScanDepth.Standard;
                }

                bool isDeep = scanDepth == ScanDepth.Deep;
                GUI.color = isDeep ? new Color(1f, 0.82f, 0.45f) : Color.white;
                if (Widgets.ButtonText(new Rect(x + 286f, y, 118f, 28f), isDeep ? "[Deep (Full)]" : "Deep (Full)"))
                {
                    if (settings != null)
                    {
                        settings.ScanDepth = ScanDepth.Deep;
                        settings.Write();
                    }
                    scanDepth = ScanDepth.Deep;
                }
                GUI.color = Color.white;
                y += 33f;

                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.UpperLeft;
                Text.WordWrap = true;
                GUI.color = new Color(0.73f, 0.77f, 0.81f);
                string scanDesc = isStandard
                    ? "Standard skips ultra-high-frequency StatWorker/StatPart/DrawAt/PostDraw calls to keep FPS/TPS responsive."
                    : "Deep includes StatWorker/StatPart/DrawAt/PostDraw (slower — best for micro-stutter or rendering hunts).";
                float scanDescHeight = Text.CalcHeight(scanDesc, descWidth) + 2f;
                Widgets.Label(new Rect(x + 4f, y, descWidth, scanDescHeight), scanDesc);
                GUI.color = Color.white;
                y += scanDescHeight + 6f;

                // Environment warnings.
                if (isMultiplayer)
                {
                    DrawBanner(new Rect(x, y, w, 38f), new Color(0.45f, 0.14f, 0.14f, 0.9f), new Color(1f, 0.72f, 0.72f), mpReason);
                    y += 44f;
                }
                else if (isCommitment)
                {
                    DrawBanner(new Rect(x, y, w, 40f), new Color(0.42f, 0.28f, 0.06f, 0.9f), new Color(1f, 0.88f, 0.45f),
                        "Commitment Mode (Permadeath) detected! Isolated Benchmark will save and reload your single save file. Live Profile is strongly recommended instead.");
                    y += 46f;
                }

                if (!inGame)
                {
                    DrawBanner(new Rect(x, y, w, 32f), new Color(0.22f, 0.24f, 0.28f, 0.9f), new Color(0.85f, 0.88f, 0.92f),
                        "Load a colony save to run a benchmark or scan for orphan Lords.");
                    y += 38f;
                }

                if (running)
                {
                    DrawBanner(new Rect(x, y, w, 32f), new Color(0.14f, 0.30f, 0.40f, 0.9f), new Color(0.70f, 0.94f, 1f),
                        "A benchmark is currently in progress. Use the on-screen HUD overlay to monitor or abort it.");
                    y += 38f;
                }

                // Mode 1: Isolated Benchmark.
                bool canIsolated = inGame && !running && !isMultiplayer;
                GUI.color = canIsolated ? new Color(0.68f, 0.94f, 0.74f) : Color.gray;
                bool clickedIsolated = Widgets.ButtonText(
                    new Rect(x, y, w, 38f),
                    "Start Isolated Benchmark (Save & Reload)",
                    true,
                    true,
                    canIsolated);
                GUI.color = Color.white;
                y += 40f;

                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.UpperLeft;
                Text.WordWrap = true;
                GUI.color = new Color(0.75f, 0.75f, 0.75f);
                string isolatedDesc =
                    "Recommended: auto-saves to RimProfiler_PreBenchmark, runs 2s warmup + " + duration + "s at Ultrafast, reloads and deletes the temp save.";
                float isolatedDescHeight = Text.CalcHeight(isolatedDesc, descWidth) + 2f;
                Widgets.Label(new Rect(x + 4f, y, descWidth, isolatedDescHeight), isolatedDesc);
                y += isolatedDescHeight + 6f;

                if (clickedIsolated && canIsolated)
                {
                    if (isCommitment)
                    {
                        int chosenDuration = duration;
                        ScanDepth chosenDepth = scanDepth;
                        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                            "Commitment Mode (Permadeath) is active. Isolated Benchmark will save over your permadeath save before benchmarking.\n\nLive Profile is recommended instead. Are you sure you want to continue with Isolated Benchmark?",
                            delegate
                            {
                                BenchmarkController.Start(true, chosenDuration, chosenDepth);
                            },
                            true));
                    }
                    else
                    {
                        BenchmarkController.Start(true, duration, scanDepth);
                    }
                }

                // Mode 2: Live Profile.
                bool canLive = inGame && !running;
                GUI.color = canLive ? new Color(0.72f, 0.88f, 1f) : Color.gray;
                bool clickedLive = Widgets.ButtonText(
                    new Rect(x, y, w, 36f),
                    "Start Live Profile (No Save/Reload)",
                    true,
                    true,
                    canLive);
                GUI.color = Color.white;
                y += 38f;

                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.UpperLeft;
                Text.WordWrap = true;
                GUI.color = new Color(0.75f, 0.75f, 0.75f);
                const string liveDesc =
                    "Measures in-place without saving or reloading (safe for Commitment Mode, SOS2, or quick UI/FPS checks).";
                float liveDescHeight = Text.CalcHeight(liveDesc, descWidth) + 2f;
                Widgets.Label(new Rect(x + 4f, y, descWidth, liveDescHeight), liveDesc);
                y += liveDescHeight + 8f;

                if (clickedLive && canLive)
                    BenchmarkController.Start(false, duration, scanDepth);

                // Open last report shortcut.
                if (BenchmarkController.LastReport != null && !running)
                {
                    Text.Font = GameFont.Small;
                    GUI.color = Color.white;
                    if (Widgets.ButtonText(new Rect(x, y, w, 30f), "Open Last Benchmark Report"))
                    {
                        BenchmarkController.OpenReportWindow(BenchmarkController.LastReport);
                    }
                    y += 36f;
                }

                // Separator.
                GUI.color = new Color(1f, 1f, 1f, 0.16f);
                Widgets.DrawLineHorizontal(x, y + 4f, w);
                GUI.color = Color.white;
                y += 14f;

                // Utility section: Orphan Lord Scanner + Mod Freeze / Hibernation.
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(new Rect(x, y, w, 24f), "Save Health & Optimization Utilities");
                y += 26f;

                bool canUseUtilities = inGame && !running;
                float halfW = (w - 8f) * 0.5f;

                GUI.color = canUseUtilities ? new Color(1f, 0.88f, 0.58f) : Color.gray;
                bool clickedScan = Widgets.ButtonText(
                    new Rect(x, y, halfW, 34f),
                    "Scan for Orphan Lords",
                    true,
                    true,
                    canUseUtilities);

                int frozenCount = inGame ? ModHibernationEngine.ActiveFrozenCount : 0;
                string freezeBtnLabel = frozenCount > 0
                    ? ("Mod Freeze / Hibernation (" + frozenCount + ")")
                    : "Mod Freeze / Hibernation...";
                GUI.color = canUseUtilities ? new Color(0.68f, 0.88f, 1f) : Color.gray;
                bool clickedFreeze = Widgets.ButtonText(
                    new Rect(x + halfW + 8f, y, halfW, 34f),
                    freezeBtnLabel,
                    true,
                    true,
                    canUseUtilities);
                GUI.color = Color.white;
                y += 36f;

                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.75f, 0.75f, 0.75f);
                Widgets.Label(new Rect(x + 4f, y, w - 8f, inSettings ? 36f : 32f),
                    "Clean broken Lords or safely freeze heavy mods / dependency bundles (e.g. Vehicle Framework + packs) with mandatory backup saves.");

                if (clickedScan && canUseUtilities)
                    OrphanLordScanner.ScanAndOpenDialog();
                if (clickedFreeze && canUseUtilities)
                    Find.WindowStack.Add(new Dialog_ModFreezeManager());
            }
            finally
            {
                Text.Font = prevFont;
                Text.Anchor = prevAnchor;
                GUI.color = prevColor;
                Text.WordWrap = prevWordWrap;
            }
        }

        private static void DrawBanner(Rect rect, Color bg, Color fg, string text)
        {
            Widgets.DrawBoxSolid(rect, bg);
            GUI.color = fg;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(rect.ContractedBy(8f, 2f), text);
            GUI.color = Color.white;
        }
    }
}
