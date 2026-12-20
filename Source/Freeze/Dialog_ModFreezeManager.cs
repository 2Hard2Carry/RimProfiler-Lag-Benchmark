using System;
using System.Collections.Generic;
using System.Linq;
using RimProfiler.Components;
using RimProfiler.Core;
using UnityEngine;
using Verse;

namespace RimProfiler.Freeze
{
    /// <summary>
    /// Unified Hibernation Manager showing currently frozen mods/bundles always at the top
    /// (with FROZEN badge, persisted hook counts, and quick Unfreeze), followed by non-frozen
    /// mods sorted by CPU impact (when a benchmark report exists) and then alphabetically,
    /// with multi-select checkboxes and Batch Freeze Selected.
    /// </summary>
    public sealed class Dialog_ModFreezeManager : Window
    {
        private sealed class DisplayRow
        {
            public bool IsFrozen;
            public bool IsRootBundle;
            public string PackageId;
            public string DisplayName;
            public ModContentPack Mod;
            public FrozenBundleRecord FrozenRecord;
            public int DependentCount;
            public double CpuPercent;
            public bool HasCpuData;
        }

        private readonly List<ModContentPack> allFreezableMods;
        private readonly Dictionary<string, ModContentPack> modByPid = new Dictionary<string, ModContentPack>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> dependentCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, double> cpuByPid = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> selectedPackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private string searchText = string.Empty;
        private Vector2 scrollPosition;

        public override Vector2 InitialSize => new Vector2(820f, 640f);

        public Dialog_ModFreezeManager()
        {
            allFreezableMods = ModBundleResolver.GetFreezableMods();
            for (int i = 0; i < allFreezableMods.Count; i++)
            {
                ModContentPack mod = allFreezableMods[i];
                string pid = ModBundleResolver.NormalizedPackageId(mod);
                if (!string.IsNullOrEmpty(pid) && !modByPid.ContainsKey(pid))
                    modByPid[pid] = mod;
                dependentCounts[pid] = ModBundleResolver.FindTransitiveDependents(mod).Count;
            }

            BenchmarkReport report = BenchmarkController.LastReport;
            if (report?.AllModRows != null)
            {
                for (int i = 0; i < report.AllModRows.Count; i++)
                {
                    ModReportRow row = report.AllModRows[i];
                    if (row == null || row.IsSharedBucket || string.IsNullOrEmpty(row.PackageId))
                        continue;
                    string norm = ModBundleResolver.NormalizePackageId(row.PackageId);
                    if (!string.IsNullOrEmpty(norm))
                        cpuByPid[norm] = row.RealCpuPercent;
                }
            }

            forcePause = true;
            doCloseX = true;
            absorbInputAroundWindow = true;
            draggable = true;
            resizeable = true;
            closeOnClickedOutside = false;
        }

        public override void DoWindowContents(Rect inRect)
        {
            GameFont prevFont = Text.Font;
            TextAnchor prevAnchor = Text.Anchor;
            Color prevColor = GUI.color;
            bool prevWordWrap = Text.WordWrap;

            try
            {
                float y = 0f;
                float w = inRect.width;

                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
                Widgets.Label(new Rect(0f, y, w - 34f, 30f), "Mod Freeze / Hibernation Manager");
                y += 30f;

                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.76f, 0.80f, 0.84f);
                string hint = cpuByPid.Count > 0
                    ? "Frozen mods/bundles appear first. Non-frozen mods are sorted by last benchmark CPU share, then alphabetically."
                    : "Frozen mods/bundles appear first. Non-frozen mods are sorted alphabetically (run a benchmark to sort by CPU impact).";
                Widgets.Label(new Rect(0f, y, w, 24f), hint);
                y += 26f;

                // Search bar + stats summary.
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = Color.white;
                Widgets.Label(new Rect(0f, y, 58f, 26f), "Search:");
                searchText = Widgets.TextField(new Rect(60f, y, 280f, 26f), searchText ?? string.Empty);
                if (!string.IsNullOrEmpty(searchText) && Widgets.ButtonText(new Rect(346f, y, 56f, 26f), "Clear"))
                    searchText = string.Empty;

                List<DisplayRow> rows = BuildSortedRows();
                int frozenCount = rows.Count(r => r.IsFrozen && r.IsRootBundle);
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = frozenCount > 0 ? new Color(0.55f, 0.88f, 1f) : new Color(0.72f, 0.76f, 0.80f);
                Widgets.Label(new Rect(410f, y, w - 414f, 26f),
                    frozenCount > 0 ? (frozenCount + " frozen bundle(s) pinned at top") : "No frozen bundles");
                GUI.color = Color.white;
                y += 32f;

                // Unified scrollable list (Frozen first, then non-frozen by CPU desc / alpha).
                float footerHeight = 46f;
                Rect listOuter = new Rect(0f, y, w, inRect.height - y - footerHeight);
                const float rowHeight = 34f;
                const float dividerHeight = 24f;

                int frozenRowCount = rows.Count(r => r.IsFrozen);
                int activeRowCount = rows.Count - frozenRowCount;
                float contentHeight = (frozenRowCount > 0 ? dividerHeight : 0f)
                                      + (frozenRowCount > 0 && activeRowCount > 0 ? dividerHeight : 0f)
                                      + rows.Count * rowHeight + 8f;

                Rect viewRect = new Rect(0f, 0f, listOuter.width - 16f, Math.Max(listOuter.height, contentHeight));
                Widgets.BeginScrollView(listOuter, ref scrollPosition, viewRect);

                float cy = 0f;
                bool drewFrozenHeader = false;
                bool drewActiveHeader = false;

                for (int i = 0; i < rows.Count; i++)
                {
                    DisplayRow row = rows[i];

                    if (row.IsFrozen && !drewFrozenHeader)
                    {
                        drewFrozenHeader = true;
                        DrawSectionHeader(new Rect(0f, cy, viewRect.width, dividerHeight),
                            "FROZEN MODS & BUNDLES (" + frozenRowCount + ")",
                            new Color(0.11f, 0.24f, 0.34f, 0.94f),
                            new Color(0.60f, 0.90f, 1f));
                        cy += dividerHeight;
                    }
                    else if (!row.IsFrozen && !drewActiveHeader && frozenRowCount > 0)
                    {
                        drewActiveHeader = true;
                        DrawSectionHeader(new Rect(0f, cy, viewRect.width, dividerHeight),
                            "ACTIVE MODS (" + activeRowCount + ")",
                            new Color(0.18f, 0.19f, 0.22f, 0.94f),
                            new Color(0.84f, 0.87f, 0.91f));
                        cy += dividerHeight;
                    }

                    Rect rowRect = new Rect(0f, cy, viewRect.width, rowHeight);
                    if (row.IsFrozen)
                        Widgets.DrawBoxSolid(rowRect, i % 2 == 0 ? new Color(0.10f, 0.17f, 0.24f, 0.72f) : new Color(0.08f, 0.14f, 0.20f, 0.72f));
                    else if (i % 2 == 1)
                        Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.035f));

                    if (Mouse.IsOver(rowRect))
                        Widgets.DrawHighlight(rowRect);

                    if (row.IsFrozen)
                        DrawFrozenRow(rowRect, row);
                    else
                        DrawActiveRow(rowRect, row);

                    cy += rowHeight;
                }

                if (rows.Count == 0)
                {
                    Text.Font = GameFont.Small;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    GUI.color = new Color(0.75f, 0.75f, 0.75f);
                    Widgets.Label(new Rect(0f, 12f, viewRect.width, 30f), "No mods match your search filter.");
                    GUI.color = Color.white;
                }

                Widgets.EndScrollView();

                // Footer: Batch Freeze Selected + Clear + Close.
                float btnY = inRect.height - 36f;
                int selCount = selectedPackageIds.Count;
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;

                GUI.color = selCount > 0 ? new Color(1f, 0.74f, 0.44f) : Color.gray;
                bool clickedBatch = Widgets.ButtonText(
                    new Rect(0f, btnY, 235f, 32f),
                    "Batch Freeze Selected (" + selCount + ")",
                    true,
                    true,
                    selCount > 0);
                GUI.color = Color.white;

                if (selCount > 0 && Widgets.ButtonText(new Rect(245f, btnY, 130f, 32f), "Clear Selection"))
                    selectedPackageIds.Clear();

                if (clickedBatch && selCount > 0)
                {
                    var chosen = new List<ModContentPack>();
                    foreach (string pid in selectedPackageIds)
                    {
                        ModContentPack mod;
                        if (modByPid.TryGetValue(pid, out mod) && mod != null && !ModHibernationEngine.IsFrozen(pid))
                            chosen.Add(mod);
                    }
                    if (chosen.Count > 0)
                        Find.WindowStack.Add(new Dialog_FreezeMod(chosen));
                }

                if (Widgets.ButtonText(new Rect(w - 110f, btnY, 110f, 32f), "Close"))
                    Close();
            }
            finally
            {
                Text.Font = prevFont;
                Text.Anchor = prevAnchor;
                GUI.color = prevColor;
                Text.WordWrap = prevWordWrap;
            }
        }

        private List<DisplayRow> BuildSortedRows()
        {
            string filter = (searchText ?? string.Empty).Trim();
            var rows = new List<DisplayRow>();
            var addedRootKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Clean any newly frozen items out of multi-select.
            selectedPackageIds.RemoveWhere(pid => ModHibernationEngine.IsFrozen(pid));

            // 1. Add currently frozen mods/bundles.
            GameComponent_RimProfiler comp = Current.Game?.GetComponent<GameComponent_RimProfiler>();
            List<FrozenBundleRecord> frozenRecords = comp?.FrozenBundles;
            if (frozenRecords != null)
            {
                for (int i = 0; i < frozenRecords.Count; i++)
                {
                    FrozenBundleRecord rec = frozenRecords[i];
                    if (rec == null || string.IsNullOrEmpty(rec.RootPackageId))
                        continue;

                    string rootKey = ModBundleResolver.NormalizePackageId(rec.RootPackageId);
                    addedRootKeys.Add(rootKey);

                    ModContentPack rootMod;
                    modByPid.TryGetValue(rootKey, out rootMod);
                    string name = !string.IsNullOrEmpty(rec.BundleName)
                        ? rec.BundleName
                        : (rootMod != null ? rootMod.Name : rec.RootPackageId);

                    if (filter.Length > 0 && !ContainsIgnoreCase(name, filter) && !ContainsIgnoreCase(rootKey, filter))
                        continue;

                    double cpu;
                    bool hasCpu = cpuByPid.TryGetValue(rootKey, out cpu);
                    int deps;
                    dependentCounts.TryGetValue(rootKey, out deps);

                    rows.Add(new DisplayRow
                    {
                        IsFrozen = true,
                        IsRootBundle = true,
                        PackageId = rootKey,
                        DisplayName = name,
                        Mod = rootMod,
                        FrozenRecord = rec,
                        DependentCount = deps,
                        CpuPercent = cpu,
                        HasCpuData = hasCpu,
                    });
                }
            }

            // 2. Add freezable mods (bundled children also grouped in the frozen section; non-frozen below).
            for (int i = 0; i < allFreezableMods.Count; i++)
            {
                ModContentPack mod = allFreezableMods[i];
                string pid = ModBundleResolver.NormalizedPackageId(mod);
                if (addedRootKeys.Contains(pid))
                    continue; // Already listed as a frozen root bundle row.

                FrozenBundleRecord owningRecord = ModHibernationEngine.FindFrozenRecordFor(pid);
                bool isFrozen = owningRecord != null;

                if (filter.Length > 0 && !ContainsIgnoreCase(mod.Name, filter) && !ContainsIgnoreCase(pid, filter))
                    continue;

                double cpu;
                bool hasCpu = cpuByPid.TryGetValue(pid, out cpu);
                int deps;
                dependentCounts.TryGetValue(pid, out deps);

                rows.Add(new DisplayRow
                {
                    IsFrozen = isFrozen,
                    IsRootBundle = false,
                    PackageId = pid,
                    DisplayName = mod.Name,
                    Mod = mod,
                    FrozenRecord = owningRecord,
                    DependentCount = deps,
                    CpuPercent = cpu,
                    HasCpuData = hasCpu,
                });
            }

            rows.Sort(delegate (DisplayRow a, DisplayRow b)
            {
                // Frozen always first.
                int frozenCmp = b.IsFrozen.CompareTo(a.IsFrozen);
                if (frozenCmp != 0)
                    return frozenCmp;

                if (a.IsFrozen)
                {
                    // Root bundles above their bundled children, then alphabetically.
                    int rootCmp = b.IsRootBundle.CompareTo(a.IsRootBundle);
                    if (rootCmp != 0)
                        return rootCmp;
                    return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
                }

                // Non-frozen: sort by CPU impact desc if available, then alphabetically.
                int hasCpuCmp = b.HasCpuData.CompareTo(a.HasCpuData);
                if (hasCpuCmp != 0)
                    return hasCpuCmp;
                if (a.HasCpuData && b.HasCpuData)
                {
                    int cpuCmp = b.CpuPercent.CompareTo(a.CpuPercent);
                    if (cpuCmp != 0)
                        return cpuCmp;
                }
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });

            return rows;
        }

        private void DrawFrozenRow(Rect row, DisplayRow item)
        {
            // FROZEN pill badge.
            Rect badge = new Rect(row.x + 8f, row.y + 7f, 62f, 20f);
            Widgets.DrawBoxSolid(badge, new Color(0.14f, 0.44f, 0.62f, 0.95f));
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = new Color(0.86f, 0.97f, 1f);
            Widgets.Label(badge, "FROZEN");

            // Label + persisted hook counts or parent bundle note.
            float unfreezeW = 92f;
            float labelX = badge.xMax + 10f;
            float labelW = Math.Max(100f, row.width - labelX - unfreezeW - 14f);
            Rect labelRect = new Rect(labelX, row.y, labelW, row.height);

            string detail = string.Empty;
            string parentName = null;
            string tip = item.DisplayName + "\n(" + item.PackageId + ")";
            if (item.IsRootBundle && item.FrozenRecord != null)
            {
                FrozenModStats stats = ModHibernationEngine.GetDisplayStats(item.FrozenRecord.RootPackageId);
                if (stats != null)
                {
                    detail = string.Format("  ({0} hooks frozen: {1} loops, {2} patches)",
                        stats.TotalHooksFrozen, stats.FrozenVoidLoops, stats.SuppressedHarmonyPatches);
                    tip += string.Format("\nLoops frozen: {0}\nHarmony patches suppressed: {1}\nTranspilers unpatched: {2}\nFrozen at: {3}",
                        stats.FrozenVoidLoops,
                        stats.SuppressedHarmonyPatches,
                        stats.SuppressedTranspilers,
                        string.IsNullOrEmpty(stats.FrozenTimestamp) ? "unknown" : stats.FrozenTimestamp);
                }
            }
            else if (item.FrozenRecord != null)
            {
                parentName = !string.IsNullOrEmpty(item.FrozenRecord.BundleName)
                    ? item.FrozenRecord.BundleName
                    : item.FrozenRecord.RootPackageId;
                detail = "  (via " + parentName + ")";
                tip += "\nFrozen as part of bundle: " + parentName;
            }

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = new Color(0.76f, 0.92f, 1f);
            Text.WordWrap = false;
            Widgets.Label(labelRect, item.DisplayName + detail);
            Text.WordWrap = true;
            TooltipHandler.TipRegion(labelRect, tip);

            // Quick Unfreeze button.
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleCenter;
            if (item.FrozenRecord != null)
            {
                Rect unfreezeRect = new Rect(row.xMax - unfreezeW - 8f, row.y + 5f, unfreezeW, 24f);
                TooltipHandler.TipRegion(unfreezeRect, item.IsRootBundle
                    ? "Unfreeze this mod/bundle and restore its runtime hooks."
                    : ("Unfreezes parent bundle: " + parentName));
                if (Widgets.ButtonText(unfreezeRect, "Unfreeze"))
                    ModHibernationEngine.UnfreezeBundle(item.FrozenRecord.RootPackageId);
            }
        }

        private void DrawActiveRow(Rect row, DisplayRow item)
        {
            // Multi-select checkbox.
            bool selected = selectedPackageIds.Contains(item.PackageId);
            bool prevSelected = selected;
            Widgets.Checkbox(new Vector2(row.x + 8f, row.y + 5f), ref selected);
            if (selected != prevSelected)
            {
                if (selected)
                    selectedPackageIds.Add(item.PackageId);
                else
                    selectedPackageIds.Remove(item.PackageId);
            }

            float btnW = 92f;
            float depW = item.DependentCount > 0 ? 78f : 0f;
            float cpuW = item.HasCpuData ? 78f : 0f;
            float rightReserve = btnW + depW + cpuW + 22f;
            float labelX = row.x + 38f;
            float labelW = Math.Max(140f, row.width - 38f - rightReserve);

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            Rect labelRect = new Rect(labelX, row.y, labelW, row.height);
            Text.WordWrap = false;
            Widgets.Label(labelRect, item.DisplayName);
            Text.WordWrap = true;
            TooltipHandler.TipRegion(labelRect, item.DisplayName + "\n(" + item.PackageId + ")");

            float rx = row.xMax - btnW - 8f;

            if (item.HasCpuData)
            {
                rx -= cpuW + 6f;
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = item.CpuPercent > 20.0
                    ? new Color(1f, 0.42f, 0.42f)
                    : (item.CpuPercent > 10.0 ? new Color(1f, 0.85f, 0.30f) : new Color(0.75f, 0.84f, 0.90f));
                Widgets.Label(new Rect(rx, row.y, cpuW, row.height), item.CpuPercent.ToString("F1") + "% CPU");
            }

            if (item.DependentCount > 0)
            {
                rx -= depW + 6f;
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = new Color(1f, 0.86f, 0.45f);
                Widgets.Label(new Rect(rx, row.y, depW, row.height), "+" + item.DependentCount + " dep(s)");
            }

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = new Color(1f, 0.80f, 0.50f);
            if (item.Mod != null && Widgets.ButtonText(new Rect(row.xMax - btnW - 8f, row.y + 5f, btnW, 24f), "Freeze..."))
                Find.WindowStack.Add(new Dialog_FreezeMod(item.Mod));

            GUI.color = Color.white;
        }

        private static void DrawSectionHeader(Rect rect, string text, Color bg, Color fg)
        {
            Widgets.DrawBoxSolid(rect, bg);
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = fg;
            Widgets.Label(rect.ContractedBy(8f, 0f), text);
            GUI.color = Color.white;
        }

        private static bool ContainsIgnoreCase(string haystack, string needle)
        {
            return !string.IsNullOrEmpty(haystack) && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
