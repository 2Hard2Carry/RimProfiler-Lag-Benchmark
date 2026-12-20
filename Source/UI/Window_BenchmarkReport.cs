using System;
using System.Collections.Generic;
using System.Linq;
using RimProfiler.Core;
using RimProfiler.Freeze;
using UnityEngine;
using Verse;

namespace RimProfiler.UI
{
    /// <summary>Interactive benchmark results window with category tabs, search, sorting, and method drill-down.</summary>
    public sealed class Window_BenchmarkReport : Window
    {
        private enum ReportTab
        {
            All = 0,
            Tps = 1,
            Fps = 2,
            Transpilers = 3,
        }

        private enum SortColumn
        {
            Name = 0,
            SelfMs = 1,
            CpuPercent = 2,
            AvgMs = 3,
            MaxSpikeMs = 4,
            Calls = 5,
        }

        private static readonly Color YellowThreshold = new Color(1f, 0.85f, 0.30f);
        private static readonly Color RedThreshold = new Color(1f, 0.40f, 0.40f);
        private static readonly Color CyanNote = new Color(0.45f, 0.90f, 1f);
        private static readonly Color VanillaRowBg = new Color(0.16f, 0.22f, 0.28f, 0.55f);

        private readonly BenchmarkReport report;
        private ReportTab currentTab = ReportTab.All;
        private SortColumn sortColumn = SortColumn.SelfMs;
        private bool sortDescending = true;
        private string searchText = string.Empty;
        private Vector2 scrollPosition;
        private readonly HashSet<string> expandedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public override Vector2 InitialSize => new Vector2(940f, 720f);

        public Window_BenchmarkReport(BenchmarkReport report)
        {
            this.report = report;
            forcePause = true;
            doCloseX = true;
            resizeable = true;
            draggable = true;
            closeOnClickedOutside = false;
        }

        public override void DoWindowContents(Rect inRect)
        {
            if (report == null)
            {
                Widgets.Label(inRect, "No benchmark data available.");
                return;
            }

            GameFont prevFont = Text.Font;
            TextAnchor prevAnchor = Text.Anchor;
            Color prevColor = GUI.color;

            try
            {
                float y = 0f;
                float w = inRect.width;

                // Title & Mode.
                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
                string modeTag = report.IsIsolatedMode ? "Isolated Benchmark" : "Live Profile";
                Widgets.Label(new Rect(0f, y, w - 34f, 30f), "RimProfiler Report — " + modeTag + " (" + report.ScanSummary.Depth + ")");
                y += 30f;

                // Summary telemetry card.
                Rect summaryRect = new Rect(0f, y, w, 50f);
                Widgets.DrawBoxSolid(summaryRect, new Color(0.13f, 0.14f, 0.17f, 0.95f));
                GUI.color = new Color(1f, 1f, 1f, 0.12f);
                Widgets.DrawBox(summaryRect, 1);
                GUI.color = Color.white;

                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleLeft;
                string line1 = string.Format(
                    "Duration: {0:F2} s ({1:F0} ms)   |   Total Ticks: {2}   |   Avg TPS: {3:F1}   |   Total Frames: {4}   |   Avg FPS: {5:F1}",
                    report.DurationMs / 1000.0, report.DurationMs, report.TotalTicks, report.AvgTps, report.TotalFrames, report.AvgFps);
                string line2 = string.Format(
                    "GC Spikes (Gen0/1/2): {0} / {1} / {2}   |   Vanilla / Unattributed CPU: {3:F1}% ({4:F0} ms)   |   Instrumented: {5}   |   Skipped: {6}",
                    report.GcGen0, report.GcGen1, report.GcGen2,
                    report.VanillaUnattributedCpuPercent, report.VanillaUnattributedMs,
                    report.ScanSummary.Patched, report.ScanSummary.Skipped);
                Widgets.Label(new Rect(10f, y + 4f, w - 20f, 20f), line1);
                GUI.color = new Color(0.84f, 0.88f, 0.92f);
                Widgets.Label(new Rect(10f, y + 25f, w - 20f, 20f), line2);
                GUI.color = Color.white;
                y += 58f;

                // Category tabs.
                float tabBarHeight = 32f;
                var tabs = new List<TabRecord>
                {
                    new TabRecord("All", delegate { currentTab = ReportTab.All; scrollPosition = Vector2.zero; }, currentTab == ReportTab.All),
                    new TabRecord("Simulation (TPS)", delegate { currentTab = ReportTab.Tps; scrollPosition = Vector2.zero; }, currentTab == ReportTab.Tps),
                    new TabRecord("Render & UI (FPS)", delegate { currentTab = ReportTab.Fps; scrollPosition = Vector2.zero; }, currentTab == ReportTab.Fps),
                    new TabRecord("Transpilers / Shared", delegate { currentTab = ReportTab.Transpilers; scrollPosition = Vector2.zero; }, currentTab == ReportTab.Transpilers),
                };
                Rect tabRect = new Rect(0f, y + tabBarHeight, w, 0f);
                TabDrawer.DrawTabs(tabRect, tabs);
                y += tabBarHeight + 6f;

                // Search bar.
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(new Rect(0f, y, 58f, 26f), "Search:");
                searchText = Widgets.TextField(new Rect(60f, y, 280f, 26f), searchText ?? string.Empty);
                if (!string.IsNullOrEmpty(searchText) && Widgets.ButtonText(new Rect(346f, y, 56f, 26f), "Clear"))
                    searchText = string.Empty;

                if (currentTab != ReportTab.Transpilers)
                {
                    Text.Font = GameFont.Tiny;
                    Text.Anchor = TextAnchor.MiddleRight;
                    GUI.color = new Color(0.74f, 0.78f, 0.82f);
                    Widgets.Label(new Rect(410f, y, w - 410f, 26f), "Click any mod row to expand its Top 5 heaviest methods.");
                    GUI.color = Color.white;
                }
                y += 32f;

                // Column header row.
                Rect colHeaderRect = new Rect(0f, y, w - 16f, 26f);
                Widgets.DrawBoxSolid(colHeaderRect, new Color(0.18f, 0.19f, 0.23f, 0.96f));
                DrawSortableHeaders(colHeaderRect);
                y += 28f;

                // Scrollable results list.
                float footerHeight = 44f;
                Rect listOuter = new Rect(0f, y, w, inRect.height - y - footerHeight);

                if (currentTab == ReportTab.Transpilers)
                    DrawTranspilerList(listOuter);
                else
                    DrawModList(listOuter);

                // Footer action buttons.
                float btnY = inRect.height - 34f;
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = Color.white;

                if (Widgets.ButtonText(new Rect(0f, btnY, 145f, 32f), "Copy Summary"))
                    ReportExporter.CopySummaryToClipboard(report);

                if (Widgets.ButtonText(new Rect(155f, btnY, 150f, 32f), "Export Full .txt"))
                    ReportExporter.ExportFullReport(report);

                if (Widgets.ButtonText(new Rect(315f, btnY, 170f, 32f), "Open Reports Folder"))
                    ReportExporter.OpenReportsFolder();

                if (Widgets.ButtonText(new Rect(w - 110f, btnY, 110f, 32f), "Close"))
                    Close();
            }
            finally
            {
                Text.Font = prevFont;
                Text.Anchor = prevAnchor;
                GUI.color = prevColor;
            }
        }

        private void DrawSortableHeaders(Rect rect)
        {
            ColumnWidths widths = GetColumnWidths(rect.width);
            float x = rect.x;
            string avgLabel = currentTab == ReportTab.Fps ? "Avg (ms/frame)" : "Avg (ms/tick)";
            string nameLabel = currentTab == ReportTab.Transpilers ? "Transpiled Target (Shared)" : "Mod Name";

            DrawHeaderButton(new Rect(x, rect.y, widths.Name, rect.height), nameLabel, SortColumn.Name, TextAnchor.MiddleLeft); x += widths.Name;
            DrawHeaderButton(new Rect(x, rect.y, widths.Self, rect.height), "Self Time (ms)", SortColumn.SelfMs, TextAnchor.MiddleRight); x += widths.Self;
            DrawHeaderButton(new Rect(x, rect.y, widths.Cpu, rect.height), "Real CPU %", SortColumn.CpuPercent, TextAnchor.MiddleRight); x += widths.Cpu;
            DrawHeaderButton(new Rect(x, rect.y, widths.Avg, rect.height), avgLabel, SortColumn.AvgMs, TextAnchor.MiddleRight); x += widths.Avg;
            DrawHeaderButton(new Rect(x, rect.y, widths.Max, rect.height), "Max Spike (ms)", SortColumn.MaxSpikeMs, TextAnchor.MiddleRight); x += widths.Max;
            DrawHeaderButton(new Rect(x, rect.y, widths.Calls, rect.height), "Calls", SortColumn.Calls, TextAnchor.MiddleRight);
        }

        private void DrawHeaderButton(Rect rect, string label, SortColumn col, TextAnchor anchor)
        {
            if (Mouse.IsOver(rect))
                Widgets.DrawHighlight(rect);

            string text = label;
            if (sortColumn == col)
                text += sortDescending ? " v" : " ^";

            Text.Font = GameFont.Tiny;
            Text.Anchor = anchor;
            GUI.color = sortColumn == col ? new Color(0.75f, 0.92f, 1f) : new Color(0.88f, 0.88f, 0.90f);
            Widgets.Label(rect.ContractedBy(4f, 0f), text);
            GUI.color = Color.white;

            if (Widgets.ButtonInvisible(rect))
            {
                if (sortColumn == col)
                    sortDescending = !sortDescending;
                else
                {
                    sortColumn = col;
                    sortDescending = col != SortColumn.Name;
                }
            }
        }

        private void DrawModList(Rect outer)
        {
            List<ModReportRow> rows = GetFilteredSortedMods();
            float viewWidth = outer.width - 16f;
            ColumnWidths widths = GetColumnWidths(viewWidth);

            const float modRowHeight = 28f;
            const float methodRowHeight = 22f;
            const float noteHeight = 28f;
            const float vanillaRowHeight = 40f;

            float totalHeight = vanillaRowHeight + 6f;
            for (int i = 0; i < rows.Count; i++)
            {
                ModReportRow m = rows[i];
                totalHeight += modRowHeight;
                if (!string.IsNullOrEmpty(m.KnownNote))
                    totalHeight += noteHeight;
                if (expandedMods.Contains(m.Key))
                    totalHeight += Math.Min(5, m.Methods.Count) * methodRowHeight + 4f;
            }
            if (rows.Count == 0)
                totalHeight += 32f;

            Rect viewRect = new Rect(0f, 0f, viewWidth, Math.Max(outer.height, totalHeight));
            Widgets.BeginScrollView(outer, ref scrollPosition, viewRect);

            float cy = 0f;

            // Informational Vanilla / Unattributed row.
            Rect vanillaRect = new Rect(0f, cy, viewWidth, vanillaRowHeight);
            Widgets.DrawBoxSolid(vanillaRect, VanillaRowBg);
            DrawVanillaRow(vanillaRect, widths);
            cy += vanillaRowHeight + 4f;

            if (rows.Count == 0)
            {
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = new Color(0.75f, 0.75f, 0.75f);
                Widgets.Label(new Rect(0f, cy, viewWidth, 30f), "No matching mod entries recorded.");
                GUI.color = Color.white;
            }

            for (int i = 0; i < rows.Count; i++)
            {
                ModReportRow m = rows[i];
                bool expanded = expandedMods.Contains(m.Key);

                Rect rowRect = new Rect(0f, cy, viewWidth, modRowHeight);
                if (i % 2 == 1)
                    Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.035f));
                if (Mouse.IsOver(rowRect))
                    Widgets.DrawHighlight(rowRect);

                DrawModRow(rowRect, m, expanded, widths);

                Rect infoClickRect = new Rect(rowRect.x, rowRect.y, rowRect.width - widths.Action, rowRect.height);
                if (Widgets.ButtonInvisible(infoClickRect))
                {
                    if (!expandedMods.Add(m.Key))
                        expandedMods.Remove(m.Key);
                }
                cy += modRowHeight;

                if (!string.IsNullOrEmpty(m.KnownNote))
                {
                    Rect noteRect = new Rect(22f, cy, viewWidth - 28f, noteHeight);
                    Text.Font = GameFont.Tiny;
                    Text.Anchor = TextAnchor.UpperLeft;
                    GUI.color = CyanNote;
                    Widgets.Label(noteRect, "Note: " + m.KnownNote);
                    GUI.color = Color.white;
                    cy += noteHeight;
                }

                if (expanded)
                {
                    int limit = Math.Min(5, m.Methods.Count);
                    for (int j = 0; j < limit; j++)
                    {
                        MethodReportRow mt = m.Methods[j];
                        Rect mRect = new Rect(22f, cy, viewWidth - 24f, methodRowHeight);
                        Widgets.DrawBoxSolid(mRect, new Color(0.10f, 0.12f, 0.15f, 0.55f));
                        DrawMethodSubRow(mRect, mt, widths);
                        if (!string.IsNullOrEmpty(mt.Detail))
                            TooltipHandler.TipRegion(mRect, mt.Detail);
                        cy += methodRowHeight;
                    }
                    cy += 4f;
                }
            }

            Widgets.EndScrollView();
        }

        private void DrawTranspilerList(Rect outer)
        {
            List<MethodReportRow> rows = GetFilteredSortedTranspilers();
            float viewWidth = outer.width - 16f;
            ColumnWidths widths = GetColumnWidths(viewWidth);
            const float rowHeight = 28f;

            float totalHeight = Math.Max(outer.height, Math.Max(1, rows.Count) * rowHeight + 8f);
            Rect viewRect = new Rect(0f, 0f, viewWidth, totalHeight);
            Widgets.BeginScrollView(outer, ref scrollPosition, viewRect);

            if (rows.Count == 0)
            {
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = new Color(0.75f, 0.75f, 0.75f);
                Widgets.Label(new Rect(0f, 8f, viewWidth, 30f), "No active transpiled methods matched the current filter.");
                GUI.color = Color.white;
                Widgets.EndScrollView();
                return;
            }

            float cy = 0f;
            for (int i = 0; i < rows.Count; i++)
            {
                MethodReportRow t = rows[i];
                Rect rowRect = new Rect(0f, cy, viewWidth, rowHeight);
                if (i % 2 == 1)
                    Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.035f));
                if (Mouse.IsOver(rowRect))
                    Widgets.DrawHighlight(rowRect);
                if (!string.IsNullOrEmpty(t.Detail))
                    TooltipHandler.TipRegion(rowRect, t.Detail);

                DrawTranspilerRow(rowRect, t, widths);
                cy += rowHeight;
            }

            Widgets.EndScrollView();
        }

        private void DrawVanillaRow(Rect rect, ColumnWidths widths)
        {
            float x = rect.x;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = new Color(0.78f, 0.88f, 0.96f);
            Widgets.Label(
                new Rect(x + 6f, rect.y + 2f, widths.Name - 10f, rect.height - 4f),
                "Vanilla / Unattributed (info)\nBase-game simulation/rendering and indirect XML/Def bloat (no C# code).");
            x += widths.Name;

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(x, rect.y, widths.Self - 4f, rect.height), report.VanillaUnattributedMs.ToString("F2")); x += widths.Self;
            Widgets.Label(new Rect(x, rect.y, widths.Cpu - 4f, rect.height), report.VanillaUnattributedCpuPercent.ToString("F2") + "%"); x += widths.Cpu;
            Widgets.Label(new Rect(x, rect.y, widths.Avg - 4f, rect.height), "-"); x += widths.Avg;
            Widgets.Label(new Rect(x, rect.y, widths.Max - 4f, rect.height), "-"); x += widths.Max;
            Widgets.Label(new Rect(x, rect.y, widths.Calls - 4f, rect.height), "-");
            GUI.color = Color.white;
        }

        private static void DrawModRow(Rect rect, ModReportRow m, bool expanded, ColumnWidths widths)
        {
            float x = rect.x;
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            string prefix = expanded ? "[-] " : "[+] ";
            Widgets.Label(new Rect(x + 4f, rect.y, widths.Name - 8f, rect.height), prefix + m.ModName);
            TooltipHandler.TipRegion(new Rect(x, rect.y, widths.Name, rect.height), m.ModName + "\n(" + m.PackageId + ")");
            x += widths.Name;

            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(x, rect.y, widths.Self - 4f, rect.height), m.SelfMs.ToString("F2")); x += widths.Self;

            GUI.color = CpuColor(m.RealCpuPercent);
            Widgets.Label(new Rect(x, rect.y, widths.Cpu - 4f, rect.height), m.RealCpuPercent.ToString("F2") + "%"); x += widths.Cpu;
            GUI.color = Color.white;

            string unitSuffix = m.PerFrameUnit ? "/f" : "/t";
            Widgets.Label(new Rect(x, rect.y, widths.Avg - 4f, rect.height), m.AvgMsPerUnit.ToString("F4") + unitSuffix); x += widths.Avg;

            GUI.color = SpikeColor(m.MaxSpikeMs);
            Widgets.Label(new Rect(x, rect.y, widths.Max - 4f, rect.height), m.MaxSpikeMs.ToString("F2")); x += widths.Max;
            GUI.color = Color.white;

            Widgets.Label(new Rect(x, rect.y, widths.Calls - 4f, rect.height), m.Calls.ToString("N0")); x += widths.Calls;

            if (!m.IsSharedBucket && Current.Game != null)
            {
                string blockReason;
                ModContentPack mod = ModBundleResolver.FindModByPackageId(m.PackageId);
                if (mod != null && !ModBundleResolver.IsHardBlocked(mod, out blockReason))
                {
                    Rect actRect = new Rect(x + 6f, rect.y + 3f, widths.Action - 10f, rect.height - 6f);
                    bool isFrozen = ModHibernationEngine.IsFrozen(m.PackageId);
                    Text.Font = GameFont.Tiny;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    if (isFrozen)
                    {
                        GUI.color = new Color(0.55f, 0.85f, 1f);
                        Widgets.Label(actRect, "Frozen");
                    }
                    else
                    {
                        GUI.color = new Color(1f, 0.80f, 0.50f);
                        if (Widgets.ButtonText(actRect, "Freeze"))
                            Find.WindowStack.Add(new Dialog_FreezeMod(mod));
                    }
                    GUI.color = Color.white;
                }
            }
        }

        private static void DrawMethodSubRow(Rect rect, MethodReportRow mt, ColumnWidths widths)
        {
            float nameCol = widths.Name - 22f;
            float x = rect.x;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = new Color(0.84f, 0.87f, 0.90f);

            string cat = ReportExporter.CategoryLabel(mt.Category);
            Widgets.Label(new Rect(x + 4f, rect.y, nameCol - 6f, rect.height), "[" + cat + "] " + mt.MethodDisplayName);
            x += nameCol;

            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(x, rect.y, widths.Self - 4f, rect.height), mt.SelfMs.ToString("F2")); x += widths.Self;

            GUI.color = CpuColor(mt.RealCpuPercent);
            Widgets.Label(new Rect(x, rect.y, widths.Cpu - 4f, rect.height), mt.RealCpuPercent.ToString("F2") + "%"); x += widths.Cpu;
            GUI.color = new Color(0.84f, 0.87f, 0.90f);

            Widgets.Label(new Rect(x, rect.y, widths.Avg - 4f, rect.height), mt.AvgMsPerUnit.ToString("F4")); x += widths.Avg;

            GUI.color = SpikeColor(mt.MaxSpikeMs);
            Widgets.Label(new Rect(x, rect.y, widths.Max - 4f, rect.height), mt.MaxSpikeMs.ToString("F2")); x += widths.Max;
            GUI.color = new Color(0.84f, 0.87f, 0.90f);

            Widgets.Label(new Rect(x, rect.y, widths.Calls - 4f, rect.height), mt.Calls.ToString("N0"));
            GUI.color = Color.white;
        }

        private static void DrawTranspilerRow(Rect rect, MethodReportRow t, ColumnWidths widths)
        {
            float x = rect.x;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            Widgets.Label(new Rect(x + 4f, rect.y, widths.Name - 8f, rect.height), t.MethodDisplayName);
            x += widths.Name;

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(x, rect.y, widths.Self - 4f, rect.height), t.SelfMs.ToString("F2")); x += widths.Self;

            GUI.color = CpuColor(t.RealCpuPercent);
            Widgets.Label(new Rect(x, rect.y, widths.Cpu - 4f, rect.height), t.RealCpuPercent.ToString("F2") + "%"); x += widths.Cpu;
            GUI.color = Color.white;

            string unitSuffix = t.PerFrameUnit ? "/f" : "/t";
            Widgets.Label(new Rect(x, rect.y, widths.Avg - 4f, rect.height), t.AvgMsPerUnit.ToString("F4") + unitSuffix); x += widths.Avg;

            GUI.color = SpikeColor(t.MaxSpikeMs);
            Widgets.Label(new Rect(x, rect.y, widths.Max - 4f, rect.height), t.MaxSpikeMs.ToString("F2")); x += widths.Max;
            GUI.color = Color.white;

            Widgets.Label(new Rect(x, rect.y, widths.Calls - 4f, rect.height), t.Calls.ToString("N0"));
        }

        private List<ModReportRow> GetFilteredSortedMods()
        {
            List<ModReportRow> source;
            if (currentTab == ReportTab.Tps)
                source = report.TpsModRows;
            else if (currentTab == ReportTab.Fps)
                source = report.FpsModRows;
            else
                source = report.AllModRows;

            string filter = (searchText ?? string.Empty).Trim();
            IEnumerable<ModReportRow> query = source;
            if (filter.Length > 0)
            {
                query = query.Where(m =>
                    ContainsIgnoreCase(m.ModName, filter)
                    || ContainsIgnoreCase(m.PackageId, filter)
                    || m.Methods.Any(mt => ContainsIgnoreCase(mt.MethodDisplayName, filter)));
            }

            List<ModReportRow> list = query.ToList();
            list.Sort(CompareMods);
            return list;
        }

        private List<MethodReportRow> GetFilteredSortedTranspilers()
        {
            string filter = (searchText ?? string.Empty).Trim();
            IEnumerable<MethodReportRow> query = report.TranspilerRows;
            if (filter.Length > 0)
            {
                query = query.Where(t =>
                    ContainsIgnoreCase(t.MethodDisplayName, filter)
                    || ContainsIgnoreCase(t.Detail, filter));
            }

            List<MethodReportRow> list = query.ToList();
            list.Sort(CompareMethods);
            return list;
        }

        private int CompareMods(ModReportRow a, ModReportRow b)
        {
            int cmp;
            switch (sortColumn)
            {
                case SortColumn.Name: cmp = string.Compare(a.ModName, b.ModName, StringComparison.OrdinalIgnoreCase); break;
                case SortColumn.CpuPercent: cmp = a.RealCpuPercent.CompareTo(b.RealCpuPercent); break;
                case SortColumn.AvgMs: cmp = a.AvgMsPerUnit.CompareTo(b.AvgMsPerUnit); break;
                case SortColumn.MaxSpikeMs: cmp = a.MaxSpikeMs.CompareTo(b.MaxSpikeMs); break;
                case SortColumn.Calls: cmp = a.Calls.CompareTo(b.Calls); break;
                default: cmp = a.SelfMs.CompareTo(b.SelfMs); break;
            }
            return sortDescending ? -cmp : cmp;
        }

        private int CompareMethods(MethodReportRow a, MethodReportRow b)
        {
            int cmp;
            switch (sortColumn)
            {
                case SortColumn.Name: cmp = string.Compare(a.MethodDisplayName, b.MethodDisplayName, StringComparison.OrdinalIgnoreCase); break;
                case SortColumn.CpuPercent: cmp = a.RealCpuPercent.CompareTo(b.RealCpuPercent); break;
                case SortColumn.AvgMs: cmp = a.AvgMsPerUnit.CompareTo(b.AvgMsPerUnit); break;
                case SortColumn.MaxSpikeMs: cmp = a.MaxSpikeMs.CompareTo(b.MaxSpikeMs); break;
                case SortColumn.Calls: cmp = a.Calls.CompareTo(b.Calls); break;
                default: cmp = a.SelfMs.CompareTo(b.SelfMs); break;
            }
            return sortDescending ? -cmp : cmp;
        }

        private static bool ContainsIgnoreCase(string haystack, string needle)
        {
            return !string.IsNullOrEmpty(haystack) && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Color CpuColor(double pct)
        {
            if (pct > 20.0) return RedThreshold;
            if (pct > 10.0) return YellowThreshold;
            return Color.white;
        }

        private static Color SpikeColor(double ms)
        {
            if (ms > 40.0) return RedThreshold;
            if (ms > 15.0) return YellowThreshold;
            return Color.white;
        }

        private struct ColumnWidths
        {
            public float Name;
            public float Self;
            public float Cpu;
            public float Avg;
            public float Max;
            public float Calls;
            public float Action;
        }

        private static ColumnWidths GetColumnWidths(float totalWidth)
        {
            float self = 94f;
            float cpu = 80f;
            float avg = 104f;
            float max = 94f;
            float calls = 78f;
            float action = 72f;
            float name = Mathf.Max(200f, totalWidth - (self + cpu + avg + max + calls + action));
            return new ColumnWidths
            {
                Name = name,
                Self = self,
                Cpu = cpu,
                Avg = avg,
                Max = max,
                Calls = calls,
                Action = action,
            };
        }
    }
}
