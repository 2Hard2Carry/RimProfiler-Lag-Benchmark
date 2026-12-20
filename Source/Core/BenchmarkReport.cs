using System;
using System.Collections.Generic;
using System.Linq;

namespace RimProfiler.Core
{
    public sealed class MethodReportRow
    {
        public int SlotIndex;
        public string ModKey;
        public string PackageId;
        public string ModName;
        public string MethodDisplayName;
        public string Detail;
        public MethodCategory Category;
        public SlotSource Source;
        public bool PerFrameUnit;
        public double SelfMs;
        public double InclusiveMs;
        public double RealCpuPercent;
        public double AvgMsPerUnit;
        public double MaxSpikeMs;
        public long Calls;
    }

    public sealed class ModReportRow
    {
        public string Key;
        public string PackageId;
        public string ModName;
        public bool IsSharedBucket;
        public double SelfMs;
        public double RealCpuPercent;
        public double AvgMsPerUnit;
        public bool PerFrameUnit;
        public double MaxSpikeMs;
        public long Calls;
        public string KnownNote;
        public List<MethodReportRow> Methods = new List<MethodReportRow>();
    }

    /// <summary>
    /// Immutable snapshot of a completed benchmark. Holds only plain CLR data so it safely survives
    /// save reloads and profiler unpatching.
    /// </summary>
    public sealed class BenchmarkReport
    {
        public DateTime Timestamp;
        public bool IsIsolatedMode;
        public int TargetDurationSeconds;
        public double DurationMs;
        public int TotalTicks;
        public int TotalFrames;
        public double AvgTps;
        public double AvgFps;
        public int GcGen0;
        public int GcGen1;
        public int GcGen2;
        public double TotalProfiledSelfMs;
        public double VanillaUnattributedMs;
        public double VanillaUnattributedCpuPercent;
        public long OverflowEvents;
        public ScanSummary ScanSummary;

        public List<ModReportRow> AllModRows = new List<ModReportRow>();
        public List<ModReportRow> TpsModRows = new List<ModReportRow>();
        public List<ModReportRow> FpsModRows = new List<ModReportRow>();
        public List<MethodReportRow> TranspilerRows = new List<MethodReportRow>();
        public List<MethodReportRow> AllActiveMethods = new List<MethodReportRow>();

        public static BenchmarkReport Capture(
            bool isIsolatedMode,
            int targetDurationSeconds,
            double durationMs,
            int totalTicks,
            int totalFrames,
            int gcGen0,
            int gcGen1,
            int gcGen2,
            ScanSummary scanSummary)
        {
            double safeDurationMs = durationMs > 0.001 ? durationMs : 0.001;
            double safeSeconds = safeDurationMs / 1000.0;
            int safeTicks = totalTicks > 0 ? totalTicks : 0;
            int safeFrames = totalFrames > 0 ? totalFrames : 0;

            var report = new BenchmarkReport
            {
                Timestamp = DateTime.Now,
                IsIsolatedMode = isIsolatedMode,
                TargetDurationSeconds = targetDurationSeconds,
                DurationMs = safeDurationMs,
                TotalTicks = safeTicks,
                TotalFrames = safeFrames,
                AvgTps = safeTicks / safeSeconds,
                AvgFps = safeFrames / safeSeconds,
                GcGen0 = Math.Max(0, gcGen0),
                GcGen1 = Math.Max(0, gcGen1),
                GcGen2 = Math.Max(0, gcGen2),
                OverflowEvents = ProfilerEngine.OverflowEvents,
                ScanSummary = scanSummary ?? new ScanSummary(),
            };

            MethodSlot[] slots = ProfilerEngine.Slots;
            IReadOnlyList<ModInfo> modList = ModRegistry.Mods;
            double ticksToMs = ProfilerEngine.TicksToMs;

            var allModBuckets = new Dictionary<string, ModReportRow>(StringComparer.OrdinalIgnoreCase);
            var tpsModBuckets = new Dictionary<string, ModReportRow>(StringComparer.OrdinalIgnoreCase);
            var fpsModBuckets = new Dictionary<string, ModReportRow>(StringComparer.OrdinalIgnoreCase);

            double totalSelfMs = 0.0;

            for (int i = 0; i < slots.Length; i++)
            {
                long selfRaw, inclRaw, calls, maxRaw;
                ProfilerEngine.ReadCounters(i, out selfRaw, out inclRaw, out calls, out maxRaw);
                if (calls <= 0 && selfRaw <= 0)
                    continue;

                MethodSlot slot = slots[i];
                ModInfo modInfo = (slot.ModIndex >= 0 && slot.ModIndex < modList.Count) ? modList[slot.ModIndex] : null;
                string modKey = modInfo != null ? modInfo.Key : ("mod:" + (slot.PackageId ?? "unknown"));
                bool isShared = modInfo != null && modInfo.IsSharedBucket;

                double selfMs = selfRaw * ticksToMs;
                double inclMs = inclRaw * ticksToMs;
                double maxMs = maxRaw * ticksToMs;
                double cpuPct = selfMs / safeDurationMs * 100.0;
                int unitDenom = slot.PerFrameUnit ? Math.Max(1, safeFrames) : Math.Max(1, safeTicks);

                var methodRow = new MethodReportRow
                {
                    SlotIndex = slot.SlotIndex,
                    ModKey = modKey,
                    PackageId = slot.PackageId ?? string.Empty,
                    ModName = slot.ModName ?? slot.PackageId ?? "Unknown",
                    MethodDisplayName = slot.MethodDisplayName ?? "?",
                    Detail = slot.Detail ?? string.Empty,
                    Category = slot.Category,
                    Source = slot.Source,
                    PerFrameUnit = slot.PerFrameUnit,
                    SelfMs = selfMs,
                    InclusiveMs = inclMs,
                    RealCpuPercent = cpuPct,
                    AvgMsPerUnit = selfMs / unitDenom,
                    MaxSpikeMs = maxMs,
                    Calls = calls,
                };

                report.AllActiveMethods.Add(methodRow);
                totalSelfMs += selfMs;

                AddToBucket(allModBuckets, modKey, methodRow.PackageId, methodRow.ModName, isShared, methodRow);

                if (slot.Category == MethodCategory.TPS)
                    AddToBucket(tpsModBuckets, modKey, methodRow.PackageId, methodRow.ModName, isShared, methodRow);
                else if (slot.Category == MethodCategory.FPS_UI)
                    AddToBucket(fpsModBuckets, modKey, methodRow.PackageId, methodRow.ModName, isShared, methodRow);
                else if (slot.Category == MethodCategory.TranspilerShared)
                    report.TranspilerRows.Add(methodRow);
            }

            report.TotalProfiledSelfMs = totalSelfMs;
            report.VanillaUnattributedMs = Math.Max(0.0, safeDurationMs - totalSelfMs);
            report.VanillaUnattributedCpuPercent = Math.Max(0.0, 100.0 - (totalSelfMs / safeDurationMs * 100.0));

            report.AllModRows = FinalizeBuckets(allModBuckets, safeDurationMs, safeTicks, safeFrames, false);
            report.TpsModRows = FinalizeBuckets(tpsModBuckets, safeDurationMs, safeTicks, safeFrames, false);
            report.FpsModRows = FinalizeBuckets(fpsModBuckets, safeDurationMs, safeTicks, safeFrames, true);
            report.TranspilerRows.Sort((a, b) => b.SelfMs.CompareTo(a.SelfMs));
            report.AllActiveMethods.Sort((a, b) => b.SelfMs.CompareTo(a.SelfMs));

            return report;
        }

        private static void AddToBucket(
            Dictionary<string, ModReportRow> buckets,
            string modKey,
            string packageId,
            string modName,
            bool isShared,
            MethodReportRow method)
        {
            ModReportRow row;
            if (!buckets.TryGetValue(modKey, out row))
            {
                row = new ModReportRow
                {
                    Key = modKey,
                    PackageId = packageId,
                    ModName = modName,
                    IsSharedBucket = isShared,
                };
                buckets[modKey] = row;
            }

            row.SelfMs += method.SelfMs;
            row.Calls += method.Calls;
            if (method.MaxSpikeMs > row.MaxSpikeMs)
                row.MaxSpikeMs = method.MaxSpikeMs;
            row.Methods.Add(method);
        }

        private static List<ModReportRow> FinalizeBuckets(
            Dictionary<string, ModReportRow> buckets,
            double durationMs,
            int totalTicks,
            int totalFrames,
            bool forcePerFrameUnit)
        {
            var list = new List<ModReportRow>(buckets.Count);
            foreach (ModReportRow row in buckets.Values)
            {
                row.Methods.Sort((a, b) => b.SelfMs.CompareTo(a.SelfMs));
                row.RealCpuPercent = row.SelfMs / durationMs * 100.0;

                bool perFrame = forcePerFrameUnit;
                if (!forcePerFrameUnit && row.Methods.Count > 0)
                {
                    double fpsSelf = 0.0;
                    double tpsSelf = 0.0;
                    for (int i = 0; i < row.Methods.Count; i++)
                    {
                        if (row.Methods[i].PerFrameUnit)
                            fpsSelf += row.Methods[i].SelfMs;
                        else
                            tpsSelf += row.Methods[i].SelfMs;
                    }
                    perFrame = fpsSelf > tpsSelf;
                }

                row.PerFrameUnit = perFrame;
                int denom = perFrame ? Math.Max(1, totalFrames) : Math.Max(1, totalTicks);
                row.AvgMsPerUnit = row.SelfMs / denom;

                if (row.RealCpuPercent > KnownModNotes.DisplayThresholdPercent)
                {
                    string note;
                    if (KnownModNotes.TryGetNote(row.PackageId, out note))
                        row.KnownNote = note;
                }

                list.Add(row);
            }

            list.Sort((a, b) => b.SelfMs.CompareTo(a.SelfMs));
            return list;
        }
    }
}
