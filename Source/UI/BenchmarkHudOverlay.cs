using RimProfiler.Core;
using UnityEngine;
using Verse;

namespace RimProfiler.UI
{
    /// <summary>
    /// Manages the centered, non-blocking live benchmark HUD card.
    /// </summary>
    public static class BenchmarkHudOverlay
    {
        private static Window_BenchmarkHud activeWindow;

        public static void EnsureOpen()
        {
            if (BenchmarkController.Phase == BenchmarkPhase.Idle || Find.WindowStack == null)
                return;

            if (activeWindow != null && Find.WindowStack.IsOpen(activeWindow))
                return;

            activeWindow = new Window_BenchmarkHud();
            Find.WindowStack.Add(activeWindow);
        }

        public static void CloseIfOpen()
        {
            if (activeWindow == null)
                return;

            Window_BenchmarkHud win = activeWindow;
            activeWindow = null;

            try
            {
                if (Find.WindowStack != null && Find.WindowStack.IsOpen(win))
                    Find.WindowStack.TryRemove(win, false);
            }
            catch
            {
                // Non-fatal window close guard.
            }
        }
    }

    /// <summary>
    /// Non-blocking, screen-centered HUD card displayed during a live or isolated benchmark.
    /// </summary>
    public sealed class Window_BenchmarkHud : Window
    {
        public const float CardWidth = 360f;
        public const float CardHeight = 132f;

        protected override float Margin => 0f;

        public override Vector2 InitialSize => new Vector2(CardWidth, CardHeight);

        public Window_BenchmarkHud()
        {
            absorbInputAroundWindow = false;
            preventCameraMotion = false;
            focusWhenOpened = false;
            closeOnClickedOutside = false;
            closeOnCancel = false;
            closeOnAccept = false;
            doWindowBackground = false;
            drawShadow = false;
            draggable = false;
            layer = WindowLayer.Super;
        }

        protected override void SetInitialSizeAndPosition()
        {
            windowRect = ComputeCenteredRect();
        }

        public override void PreOpen()
        {
            base.PreOpen();
            windowRect = ComputeCenteredRect();
        }

        private static Rect ComputeCenteredRect()
        {
            float x = (Verse.UI.screenWidth - CardWidth) * 0.5f;
            float y = (Verse.UI.screenHeight - CardHeight) * 0.5f;
            return new Rect(x, y, CardWidth, CardHeight);
        }

        public override void DoWindowContents(Rect inRect)
        {
            BenchmarkPhase phase = BenchmarkController.Phase;
            if (phase == BenchmarkPhase.Idle)
            {
                Close(false);
                return;
            }

            // Keep centered if the window is resized mid-benchmark.
            Rect centered = ComputeCenteredRect();
            if (windowRect.x != centered.x || windowRect.y != centered.y)
                windowRect = centered;

            GameFont prevFont = Text.Font;
            TextAnchor prevAnchor = Text.Anchor;
            Color prevColor = GUI.color;

            try
            {
                Rect card = new Rect(0f, 0f, inRect.width, inRect.height);
                Color accent = phase == BenchmarkPhase.Benchmarking
                    ? new Color(0.32f, 0.80f, 1f, 0.95f)
                    : new Color(1f, 0.80f, 0.30f, 0.95f);

                // Dark semi-transparent card with subtle crisp border.
                Widgets.DrawBoxSolid(card, new Color(0.08f, 0.08f, 0.08f, 0.88f));
                GUI.color = accent;
                Widgets.DrawBox(card, 1);
                GUI.color = Color.white;

                // Top row: Brand + Scan Depth badge.
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = new Color(0.70f, 0.78f, 0.86f);
                string modeLabel = BenchmarkController.IsIsolatedRun ? "Isolated Benchmark" : "Live Profile";
                Widgets.Label(new Rect(14f, 10f, 220f, 18f), "RimProfiler  •  " + modeLabel);

                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = BenchmarkController.CurrentScanDepth == ScanDepth.Deep
                    ? new Color(1f, 0.82f, 0.45f)
                    : new Color(0.55f, 0.88f, 1f);
                Widgets.Label(new Rect(card.width - 114f, 10f, 100f, 18f), BenchmarkController.CurrentScanDepth + " Scan");
                GUI.color = Color.white;

                // Phase & countdown.
                string label;
                switch (phase)
                {
                    case BenchmarkPhase.SavingPreBenchmark:
                        label = "Saving pre-benchmark checkpoint...";
                        break;
                    case BenchmarkPhase.WarmingUp:
                        label = string.Format("Warming up...  {0:F1}s", BenchmarkController.RemainingSeconds);
                        break;
                    case BenchmarkPhase.Benchmarking:
                        label = string.Format("Benchmarking...  {0:F1}s left", BenchmarkController.RemainingSeconds);
                        break;
                    case BenchmarkPhase.Reloading:
                        label = "Reloading pre-benchmark save...";
                        break;
                    default:
                        label = "Working...";
                        break;
                }

                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = Color.white;
                Widgets.Label(new Rect(14f, 28f, card.width - 28f, 28f), label);

                // Progress bar.
                Rect barBg = new Rect(14f, 62f, card.width - 28f, 12f);
                Widgets.DrawBoxSolid(barBg, new Color(0.20f, 0.22f, 0.26f, 0.95f));
                float fill = BenchmarkController.ProgressFraction;
                if (fill > 0f)
                {
                    Color fillColor = phase == BenchmarkPhase.Benchmarking
                        ? new Color(0.28f, 0.74f, 0.98f, 0.95f)
                        : new Color(0.96f, 0.76f, 0.26f, 0.95f);
                    Widgets.DrawBoxSolid(new Rect(barBg.x, barBg.y, barBg.width * fill, barBg.height), fillColor);
                }

                // Bottom row: TPS / FPS readout + Abort button.
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = new Color(0.88f, 0.92f, 0.96f);
                string rates = (phase == BenchmarkPhase.WarmingUp || phase == BenchmarkPhase.Benchmarking)
                    ? string.Format("TPS: {0:F0}   |   FPS: {1:F0}", BenchmarkController.LiveTps, BenchmarkController.LiveFps)
                    : "Please wait...";
                Widgets.Label(new Rect(14f, 84f, 220f, 34f), rates);

                bool canAbort = phase != BenchmarkPhase.Reloading;
                if (canAbort)
                {
                    GUI.color = new Color(1f, 0.56f, 0.56f);
                    Text.Font = GameFont.Small;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    if (Widgets.ButtonText(new Rect(card.width - 108f, 86f, 94f, 32f), "Abort"))
                        BenchmarkController.Abort();
                }
            }
            finally
            {
                Text.Font = prevFont;
                Text.Anchor = prevAnchor;
                GUI.color = prevColor;
            }
        }
    }
}
