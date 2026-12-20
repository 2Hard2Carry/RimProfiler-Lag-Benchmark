using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimProfiler.Core
{
    /// <summary>Formats, copies, and exports benchmark reports to disk.</summary>
    public static class ReportExporter
    {
        public static string GetReportsDirectory()
        {
            return Path.Combine(GenFilePaths.ConfigFolderPath, "RimProfiler_Reports");
        }

        public static string BuildClipboardSummary(BenchmarkReport report)
        {
            if (report == null)
                return string.Empty;

            var sb = new StringBuilder(2048);
            sb.AppendLine("**RimProfiler: Lag Benchmark Summary**");
            sb.AppendLine("Mode: " + (report.IsIsolatedMode ? "Isolated (Save & Reload)" : "Live Profile") + " | Scan Depth: " + report.ScanSummary.Depth);
            sb.AppendLine(string.Format(
                "Duration: {0:F1} ms ({1} ticks, {2} frames) | Avg TPS: {3:F1} | Avg FPS: {4:F1}",
                report.DurationMs, report.TotalTicks, report.TotalFrames, report.AvgTps, report.AvgFps));
            sb.AppendLine(string.Format(
                "GC Spikes: Gen0={0}, Gen1={1}, Gen2={2} | Vanilla/Unattributed: {3:F1}% ({4:F1} ms)",
                report.GcGen0, report.GcGen1, report.GcGen2, report.VanillaUnattributedCpuPercent, report.VanillaUnattributedMs));
            sb.AppendLine(string.Format(
                "Instrumented: {0} methods | Skipped: {1}",
                report.ScanSummary.Patched, report.ScanSummary.Skipped));
            sb.AppendLine();

            sb.AppendLine("**Top 10 Mods (by Self Time)**");
            var topMods = report.AllModRows.Take(10).ToList();
            if (topMods.Count == 0)
            {
                sb.AppendLine("- (No mod activity recorded)");
            }
            else
            {
                for (int i = 0; i < topMods.Count; i++)
                {
                    ModReportRow m = topMods[i];
                    string unit = m.PerFrameUnit ? "ms/frame" : "ms/tick";
                    sb.AppendLine(string.Format(
                        "{0}. {1} (`{2}`) - Self: {3:F2} ms | CPU: {4:F2}% | Avg: {5:F4} {6} | Max Spike: {7:F2} ms | Calls: {8}",
                        i + 1, m.ModName, m.PackageId, m.SelfMs, m.RealCpuPercent, m.AvgMsPerUnit, unit, m.MaxSpikeMs, m.Calls));
                    if (!string.IsNullOrEmpty(m.KnownNote))
                        sb.AppendLine("   Note: " + m.KnownNote);
                }
            }

            sb.AppendLine();
            sb.AppendLine("**Top 10 Methods (by Self Time)**");
            var topMethods = report.AllActiveMethods.Take(10).ToList();
            for (int i = 0; i < topMethods.Count; i++)
            {
                MethodReportRow mt = topMethods[i];
                sb.AppendLine(string.Format(
                    "{0}. [{1}] {2} ({3}) - Self: {4:F2} ms | CPU: {5:F2}% | Max: {6:F2} ms | Calls: {7}",
                    i + 1, CategoryLabel(mt.Category), mt.MethodDisplayName, mt.ModName,
                    mt.SelfMs, mt.RealCpuPercent, mt.MaxSpikeMs, mt.Calls));
            }

            if (report.TranspilerRows.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("**Top 5 Transpiled / Shared Bottlenecks**");
                var topTranspilers = report.TranspilerRows.Take(5).ToList();
                for (int i = 0; i < topTranspilers.Count; i++)
                {
                    MethodReportRow t = topTranspilers[i];
                    sb.AppendLine(string.Format(
                        "{0}. {1} - Self: {2:F2} ms | CPU: {3:F2}% | Max: {4:F2} ms | Calls: {5}",
                        i + 1, t.MethodDisplayName, t.SelfMs, t.RealCpuPercent, t.MaxSpikeMs, t.Calls));
                }
            }

            return sb.ToString();
        }

        public static string BuildFullReportText(BenchmarkReport report)
        {
            if (report == null)
                return string.Empty;

            var sb = new StringBuilder(8192);
            sb.AppendLine("========================================================================");
            sb.AppendLine("  RimProfiler: Lag Benchmark - Full Diagnostic Report");
            sb.AppendLine("========================================================================");
            sb.AppendLine("Timestamp:               " + report.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("Mode:                    " + (report.IsIsolatedMode ? "Isolated Benchmark (Save & Reload)" : "Live Profile (No Save/Reload)"));
            sb.AppendLine("Scan Depth:              " + report.ScanSummary.Depth);
            sb.AppendLine("Target Duration:         " + report.TargetDurationSeconds + " s");
            sb.AppendLine(string.Format("Measured Duration:       {0:F2} ms ({1:F2} s)", report.DurationMs, report.DurationMs / 1000.0));
            sb.AppendLine(string.Format("Total Ticks Simulated:   {0} (Avg TPS: {1:F2})", report.TotalTicks, report.AvgTps));
            sb.AppendLine(string.Format("Total Frames Rendered:   {0} (Avg FPS: {1:F2})", report.TotalFrames, report.AvgFps));
            sb.AppendLine(string.Format("GC Collections Delta:    Gen0={0}, Gen1={1}, Gen2={2}", report.GcGen0, report.GcGen1, report.GcGen2));
            sb.AppendLine(string.Format("Profiled Mod Self Time:  {0:F2} ms ({1:F2}%)", report.TotalProfiledSelfMs, report.TotalProfiledSelfMs / report.DurationMs * 100.0));
            sb.AppendLine(string.Format("Vanilla / Unattributed:  {0:F2} ms ({1:F2}%)", report.VanillaUnattributedMs, report.VanillaUnattributedCpuPercent));
            sb.AppendLine("  (Includes base-game simulation/rendering and indirect XML/Def bloat.)");
            sb.AppendLine();
            sb.AppendLine("Scan & Patch Summary:");
            sb.AppendLine(string.Format("  Mods Scanned:          {0}", report.ScanSummary.ModsScanned));
            sb.AppendLine(string.Format("  Layer A Overrides:     {0}", report.ScanSummary.LayerAOverrides));
            sb.AppendLine(string.Format("  Layer B Patch Methods: {0}", report.ScanSummary.LayerBPatchMethods));
            sb.AppendLine(string.Format("  Transpiled Targets:    {0}", report.ScanSummary.LayerBTranspiledTargets));
            sb.AppendLine(string.Format("  Instrumented Total:    {0}", report.ScanSummary.Patched));
            sb.AppendLine(string.Format("  Skipped / Unpatchable: {0} (guards: {1}, failures: {2})",
                report.ScanSummary.Skipped, report.ScanSummary.RejectedByGuards, report.ScanSummary.PatchFailures));
            sb.AppendLine(string.Format("  Scan Time: {0:F0} ms | Patch Time: {1:F0} ms | Stack Overflows: {2}",
                report.ScanSummary.ScanMs, report.ScanSummary.PatchMs, report.OverflowEvents));
            sb.AppendLine();

            sb.AppendLine("------------------------------------------------------------------------");
            sb.AppendLine("  ALL MODS (Sorted by Self Time)");
            sb.AppendLine("------------------------------------------------------------------------");
            for (int i = 0; i < report.AllModRows.Count; i++)
            {
                ModReportRow m = report.AllModRows[i];
                string unit = m.PerFrameUnit ? "ms/frame" : "ms/tick";
                sb.AppendLine(string.Format(
                    "{0,3}. {1} [{2}]", i + 1, m.ModName, m.PackageId));
                sb.AppendLine(string.Format(
                    "     Self: {0:F3} ms | Real CPU: {1:F2}% | Avg: {2:F4} {3} | Max Spike: {4:F3} ms | Calls: {5}",
                    m.SelfMs, m.RealCpuPercent, m.AvgMsPerUnit, unit, m.MaxSpikeMs, m.Calls));
                if (!string.IsNullOrEmpty(m.KnownNote))
                    sb.AppendLine("     Note: " + m.KnownNote);

                int limit = Math.Min(10, m.Methods.Count);
                for (int j = 0; j < limit; j++)
                {
                    MethodReportRow mt = m.Methods[j];
                    sb.AppendLine(string.Format(
                        "       - [{0}] {1} | Self: {2:F3} ms | Incl: {3:F3} ms | Max: {4:F3} ms | Calls: {5}",
                        CategoryLabel(mt.Category), mt.MethodDisplayName, mt.SelfMs, mt.InclusiveMs, mt.MaxSpikeMs, mt.Calls));
                }
                sb.AppendLine();
            }

            if (report.TranspilerRows.Count > 0)
            {
                sb.AppendLine("------------------------------------------------------------------------");
                sb.AppendLine("  TRANSPILED / SHARED BOTTLENECKS");
                sb.AppendLine("------------------------------------------------------------------------");
                for (int i = 0; i < report.TranspilerRows.Count; i++)
                {
                    MethodReportRow t = report.TranspilerRows[i];
                    sb.AppendLine(string.Format(
                        "{0,3}. {1}", i + 1, t.MethodDisplayName));
                    sb.AppendLine(string.Format(
                        "     Self: {0:F3} ms | Real CPU: {1:F2}% | Max Spike: {2:F3} ms | Calls: {3}",
                        t.SelfMs, t.RealCpuPercent, t.MaxSpikeMs, t.Calls));
                    if (!string.IsNullOrEmpty(t.Detail))
                        sb.AppendLine("     " + t.Detail);
                }
                sb.AppendLine();
            }

            if (report.ScanSummary.SampleFailures.Count > 0)
            {
                sb.AppendLine("------------------------------------------------------------------------");
                sb.AppendLine("  SAMPLE UNPATCHABLE METHODS (Harmless, skipped safely)");
                sb.AppendLine("------------------------------------------------------------------------");
                foreach (string f in report.ScanSummary.SampleFailures)
                    sb.AppendLine("  - " + f);
            }

            return sb.ToString();
        }

        public static void CopySummaryToClipboard(BenchmarkReport report)
        {
            if (report == null)
                return;

            try
            {
                GUIUtility.systemCopyBuffer = BuildClipboardSummary(report);
                Messages.Message("[RimProfiler] Summary copied to clipboard.", MessageTypeDefOf.PositiveEvent, false);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Failed to copy summary to clipboard: " + ex.Message);
                Messages.Message("[RimProfiler] Could not copy summary to clipboard. See log.", MessageTypeDefOf.RejectInput, false);
            }
        }

        public static string ExportFullReport(BenchmarkReport report)
        {
            if (report == null)
                return null;

            try
            {
                string dir = GetReportsDirectory();
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string fileName = string.Format("Benchmark_{0:yyyyMMdd_HHmmss}.txt", DateTime.Now);
                string fullPath = Path.Combine(dir, fileName);
                File.WriteAllText(fullPath, BuildFullReportText(report), Encoding.UTF8);

                Log.Message("[RimProfiler] Exported full report to: " + fullPath);
                Messages.Message("[RimProfiler] Report saved: " + fileName, MessageTypeDefOf.PositiveEvent, false);
                return fullPath;
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Failed to export full report: " + ex.Message);
                Messages.Message("[RimProfiler] Failed to export report. See log for details.", MessageTypeDefOf.RejectInput, false);
                return null;
            }
        }

        public static void OpenReportsFolder()
        {
            try
            {
                string dir = GetReportsDirectory();
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = dir,
                        UseShellExecute = true,
                    });
                }
                catch
                {
                    Application.OpenURL("file://" + dir.Replace('\\', '/'));
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Could not open reports folder: " + ex.Message);
                Messages.Message("[RimProfiler] Could not open reports folder. See log.", MessageTypeDefOf.RejectInput, false);
            }
        }

        internal static string CategoryLabel(MethodCategory category)
        {
            switch (category)
            {
                case MethodCategory.FPS_UI: return "FPS/UI";
                case MethodCategory.TranspilerShared: return "Transpiler";
                default: return "TPS";
            }
        }
    }
}
