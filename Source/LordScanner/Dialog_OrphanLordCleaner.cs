using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace RimProfiler.LordScanner
{
    /// <summary>Modal inspection and confirmation dialog for detected orphan/corrupted Lords.</summary>
    public sealed class Dialog_OrphanLordCleaner : Window
    {
        private readonly List<OrphanLordCandidate> candidates;
        private readonly bool isCommitmentMode;
        private Vector2 scrollPosition;

        public override Vector2 InitialSize => new Vector2(880f, 580f);

        public Dialog_OrphanLordCleaner(List<OrphanLordCandidate> candidates)
        {
            this.candidates = candidates ?? new List<OrphanLordCandidate>();
            isCommitmentMode = EnvironmentChecks.IsCommitmentMode();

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

            try
            {
                float y = 0f;

                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.UpperLeft;
                Widgets.Label(new Rect(0f, y, inRect.width - 30f, 30f), "Orphan & Corrupted Lord Scanner");
                y += 32f;

                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.8f, 0.8f, 0.8f);
                int safeCount = candidates.Count(c => c.IsSafeToClean);
                int warnCount = candidates.Count - safeCount;
                Widgets.Label(
                    new Rect(0f, y, inRect.width, 20f),
                    string.Format("Found {0} candidate(s): {1} safe to clean (checked by default), {2} suspicious / quest-linked (unchecked by default).",
                        candidates.Count, safeCount, warnCount));
                y += 22f;

                if (isCommitmentMode)
                {
                    Rect warnRect = new Rect(0f, y, inRect.width, 36f);
                    Widgets.DrawBoxSolid(warnRect, new Color(0.45f, 0.28f, 0.05f, 0.85f));
                    GUI.color = new Color(1f, 0.88f, 0.45f);
                    Text.Font = GameFont.Tiny;
                    Text.Anchor = TextAnchor.MiddleLeft;
                    Widgets.Label(
                        warnRect.ContractedBy(8f, 2f),
                        "Commitment Mode (Permadeath) detected: saving before cleanup will OVERWRITE your single save file and cannot be rolled back.");
                    y += 42f;
                }

                // Quick selection buttons.
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = Color.white;
                if (Widgets.ButtonText(new Rect(0f, y, 130f, 26f), "Select Safe Only"))
                {
                    for (int i = 0; i < candidates.Count; i++)
                        candidates[i].Selected = candidates[i].IsSafeToClean;
                }
                if (Widgets.ButtonText(new Rect(138f, y, 100f, 26f), "Select All"))
                {
                    for (int i = 0; i < candidates.Count; i++)
                        candidates[i].Selected = true;
                }
                if (Widgets.ButtonText(new Rect(246f, y, 105f, 26f), "Select None"))
                {
                    for (int i = 0; i < candidates.Count; i++)
                        candidates[i].Selected = false;
                }
                y += 32f;

                // Column headers.
                Rect headerRect = new Rect(0f, y, inRect.width - 16f, 24f);
                Widgets.DrawBoxSolid(headerRect, new Color(0.18f, 0.18f, 0.20f, 0.95f));
                DrawRowText(headerRect, "Map", "ID", "LordJob", "Faction", "P / B", "Ticks", "Status", true);
                y += 26f;

                float footerHeight = 46f;
                Rect listOuter = new Rect(0f, y, inRect.width, inRect.height - y - footerHeight);
                float rowHeight = 36f;
                float sectionHeaderHeight = 26f;

                float contentHeight = 0f;
                if (safeCount > 0) contentHeight += sectionHeaderHeight + safeCount * rowHeight;
                if (warnCount > 0) contentHeight += sectionHeaderHeight + warnCount * rowHeight;
                contentHeight += 8f;

                Rect viewRect = new Rect(0f, 0f, listOuter.width - 16f, contentHeight);
                Widgets.BeginScrollView(listOuter, ref scrollPosition, viewRect);

                float cy = 0f;
                bool drewSafeHeader = false;
                bool drewWarnHeader = false;
                int visibleIdx = 0;

                for (int i = 0; i < candidates.Count; i++)
                {
                    OrphanLordCandidate c = candidates[i];
                    if (c.IsSafeToClean && !drewSafeHeader)
                    {
                        drewSafeHeader = true;
                        DrawSectionBanner(new Rect(0f, cy, viewRect.width, sectionHeaderHeight), "Safe to Clean (Corrupted or Verified Orphan)", new Color(0.16f, 0.30f, 0.20f, 0.9f), new Color(0.65f, 1f, 0.72f));
                        cy += sectionHeaderHeight;
                    }
                    else if (!c.IsSafeToClean && !drewWarnHeader)
                    {
                        drewWarnHeader = true;
                        DrawSectionBanner(new Rect(0f, cy, viewRect.width, sectionHeaderHeight), "Suspicious / Quest-Linked (Review Carefully - Unchecked by Default)", new Color(0.38f, 0.30f, 0.08f, 0.9f), new Color(1f, 0.88f, 0.45f));
                        cy += sectionHeaderHeight;
                    }

                    Rect rowRect = new Rect(0f, cy, viewRect.width, rowHeight);
                    if (visibleIdx % 2 == 1)
                        Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.04f));
                    visibleIdx++;

                    if (Mouse.IsOver(rowRect))
                        Widgets.DrawHighlight(rowRect);

                    TooltipHandler.TipRegion(rowRect, c.Reason);

                    bool sel = c.Selected;
                    Widgets.Checkbox(new Vector2(6f, cy + 6f), ref sel);
                    c.Selected = sel;

                    string pb = c.ValidPawns + " / " + c.ValidBuildings;
                    DrawRowText(rowRect, c.MapName, "#" + c.LoadID, c.LordJobName, c.FactionName, pb, c.TicksInToil.ToString(), c.StatusBadge, false, c.StatusBadge);

                    cy += rowHeight;
                }

                Widgets.EndScrollView();

                // Footer buttons.
                float btnY = inRect.height - 36f;
                int selectedCount = candidates.Count(c => c.Selected);
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = Color.white;

                if (Widgets.ButtonText(new Rect(inRect.width - 110f, btnY, 110f, 34f), "Cancel"))
                {
                    Close();
                    return;
                }

                GUI.color = selectedCount > 0 ? new Color(1f, 0.82f, 0.55f) : Color.gray;
                bool clickedClean = Widgets.ButtonText(
                    new Rect(inRect.width - 375f, btnY, 255f, 34f),
                    "Backup Save & Clean Selected (" + selectedCount + ")");
                GUI.color = Color.white;

                if (clickedClean && selectedCount > 0)
                {
                    List<OrphanLordCandidate> chosen = candidates.Where(c => c.Selected).ToList();
                    if (isCommitmentMode)
                    {
                        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                            "You are in Commitment Mode (Permadeath). Cleaning " + chosen.Count + " Lord(s) will save and OVERWRITE your single save file first. Continue?",
                            delegate
                            {
                                Close();
                                OrphanLordScanner.BackupAndClean(chosen);
                            },
                            true));
                    }
                    else
                    {
                        Close();
                        OrphanLordScanner.BackupAndClean(chosen);
                    }
                }
            }
            finally
            {
                Text.Font = prevFont;
                Text.Anchor = prevAnchor;
                GUI.color = prevColor;
            }
        }

        private static void DrawSectionBanner(Rect rect, string text, Color bg, Color fg)
        {
            Widgets.DrawBoxSolid(rect, bg);
            Color prevColor = GUI.color;
            GameFont prevFont = Text.Font;
            TextAnchor prevAnchor = Text.Anchor;
            GUI.color = fg;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(rect.ContractedBy(8f, 0f), text);
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
        }

        private static void DrawRowText(
            Rect rect,
            string map,
            string id,
            string job,
            string faction,
            string pb,
            string ticks,
            string status,
            bool isHeader,
            string badgeType = null)
        {
            float x = 36f;
            float w = rect.width - x;
            float wMap = w * 0.16f;
            float wId = w * 0.08f;
            float wJob = w * 0.25f;
            float wFaction = w * 0.18f;
            float wPb = w * 0.08f;
            float wTicks = w * 0.10f;
            float wStatus = w * 0.15f;

            Text.Font = isHeader ? GameFont.Tiny : GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = isHeader ? new Color(0.85f, 0.85f, 0.90f) : Color.white;

            Widgets.Label(new Rect(x, rect.y, wMap - 4f, rect.height), map); x += wMap;
            Widgets.Label(new Rect(x, rect.y, wId - 4f, rect.height), id); x += wId;
            Widgets.Label(new Rect(x, rect.y, wJob - 4f, rect.height), job); x += wJob;
            Widgets.Label(new Rect(x, rect.y, wFaction - 4f, rect.height), faction); x += wFaction;

            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(new Rect(x, rect.y, wPb - 4f, rect.height), pb); x += wPb;
            Widgets.Label(new Rect(x, rect.y, wTicks - 4f, rect.height), ticks); x += wTicks;

            if (!isHeader)
            {
                if (badgeType == "Corrupted")
                    GUI.color = new Color(1f, 0.45f, 0.45f);
                else if (badgeType == "Orphaned")
                    GUI.color = new Color(0.65f, 1f, 0.65f);
                else
                    GUI.color = new Color(1f, 0.88f, 0.4f);
            }

            Widgets.Label(new Rect(x, rect.y, wStatus - 4f, rect.height), status);
            GUI.color = Color.white;
        }
    }
}
