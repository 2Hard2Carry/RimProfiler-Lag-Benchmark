using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace RimProfiler.Freeze
{
    /// <summary>
    /// Confirmation, dependency-bundle preview, world-map safety check, and purge options dialog
    /// before creating a backup save and freezing/hibernating a mod or framework bundle.
    /// </summary>
    public sealed class Dialog_FreezeMod : Window
    {
        private readonly List<ModContentPack> rootMods;
        private readonly bool isBatch;
        private readonly List<ModContentPack> detectedDependents;
        private readonly bool isCommitmentMode;
        private readonly FreezePurgeOptions options = new FreezePurgeOptions();

        private bool freezeEntireBundle = true;
        private ModFreezeBundle bundle;
        private FreezeInspectionResult inspection;
        private Vector2 scrollPosition;

        public override Vector2 InitialSize => new Vector2(800f, 670f);

        public Dialog_FreezeMod(ModContentPack rootMod)
            : this(rootMod != null ? new List<ModContentPack> { rootMod } : new List<ModContentPack>())
        {
        }

        public Dialog_FreezeMod(List<ModContentPack> mods)
        {
            rootMods = new List<ModContentPack>();
            var seen = new HashSet<ModContentPack>();
            if (mods != null)
            {
                for (int i = 0; i < mods.Count; i++)
                {
                    ModContentPack m = mods[i];
                    string blockReason;
                    if (m != null && !ModBundleResolver.IsHardBlocked(m, out blockReason) && seen.Add(m))
                        rootMods.Add(m);
                }
            }

            isBatch = rootMods.Count > 1;
            detectedDependents = new List<ModContentPack>();
            var seenDeps = new HashSet<ModContentPack>(rootMods);
            for (int i = 0; i < rootMods.Count; i++)
            {
                List<ModContentPack> deps = ModBundleResolver.FindTransitiveDependents(rootMods[i]);
                for (int d = 0; d < deps.Count; d++)
                {
                    if (seenDeps.Add(deps[d]))
                        detectedDependents.Add(deps[d]);
                }
            }
            detectedDependents.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            freezeEntireBundle = detectedDependents.Count > 0;
            isCommitmentMode = EnvironmentChecks.IsCommitmentMode();

            RebuildInspection();

            forcePause = true;
            doCloseX = true;
            absorbInputAroundWindow = true;
            draggable = true;
            resizeable = true;
            closeOnClickedOutside = false;
        }

        private void RebuildInspection()
        {
            bundle = ModBundleResolver.BuildBatchBundle(rootMods, freezeEntireBundle);
            inspection = ModFreezeInspector.Inspect(bundle);
        }

        public override void DoWindowContents(Rect inRect)
        {
            GameFont prevFont = Text.Font;
            TextAnchor prevAnchor = Text.Anchor;
            Color prevColor = GUI.color;

            try
            {
                float w = inRect.width;
                float footerHeight = 46f;
                Rect scrollOuter = new Rect(0f, 0f, w, inRect.height - footerHeight);
                float viewW = scrollOuter.width - 18f;

                float contentHeight = EstimateContentHeight(viewW);
                Rect viewRect = new Rect(0f, 0f, viewW, Math.Max(scrollOuter.height, contentHeight));

                Widgets.BeginScrollView(scrollOuter, ref scrollPosition, viewRect);
                float y = 0f;

                // Header.
                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
                string headerTitle = isBatch
                    ? ("Batch Freeze / Hibernate (" + rootMods.Count + " mods selected)")
                    : ("Freeze / Hibernate: " + (rootMods.Count > 0 ? rootMods[0].Name : "Unknown"));
                Widgets.Label(new Rect(0f, y, viewW, 30f), headerTitle);
                y += 30f;

                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.76f, 0.80f, 0.84f);
                string subHeader = isBatch
                    ? ("Selected: " + string.Join(", ", rootMods.ConvertAll(m => m.Name).ToArray()))
                    : ("Package ID: " + (rootMods.Count > 0 ? ModBundleResolver.NormalizedPackageId(rootMods[0]) : "unknown"));
                float subH = Math.Max(18f, Text.CalcHeight(subHeader, viewW));
                Widgets.Label(new Rect(0f, y, viewW, subH), subHeader);
                y += subH + 4f;

                // Framework warning banner.
                if (bundle != null && bundle.IsFrameworkBundle)
                {
                    y = DrawBanner(viewW, y, new Color(0.42f, 0.26f, 0.05f, 0.92f), new Color(1f, 0.88f, 0.45f),
                        "FRAMEWORK WARNING: This mod acts as a framework or dependency for other active mods. "
                        + "Freezing it without its dependent mods can leave broken references. Keep \"Freeze Entire Bundle\" enabled unless you understand the risk.");
                }

                // World-map blocking error banner.
                if (inspection.HasBlockingWorldObjects)
                {
                    string listText = BuildBlockingWorldObjectSummary();
                    y = DrawBanner(viewW, y, new Color(0.50f, 0.11f, 0.11f, 0.95f), new Color(1f, 0.78f, 0.78f),
                        "FREEZE BLOCKED — Active World-Map Vehicles / Caravans Detected!\n"
                        + "Land, disband, or return the following world objects before freezing so colonists on the world map are never lost:\n"
                        + listText);
                }

                // Commitment Mode banner.
                if (isCommitmentMode)
                {
                    y = DrawBanner(viewW, y, new Color(0.42f, 0.24f, 0.06f, 0.90f), new Color(1f, 0.86f, 0.48f),
                        "Commitment Mode (Permadeath) detected: the mandatory backup save will OVERWRITE your single save file before purging and freezing.");
                }

                // Dependency Bundle section.
                if (detectedDependents.Count > 0)
                {
                    y = DrawSectionTitle(viewW, y, "Dependency Bundle (" + detectedDependents.Count + " dependent mod(s) detected)");
                    bool newBundleToggle = freezeEntireBundle;
                    Text.Font = GameFont.Small;
                    Text.Anchor = TextAnchor.MiddleLeft;
                    GUI.color = Color.white;
                    Widgets.CheckboxLabeled(
                        new Rect(6f, y, viewW - 12f, 26f),
                        "Freeze Entire Bundle (Framework + all " + detectedDependents.Count + " dependent mod(s) together)",
                        ref newBundleToggle);
                    y += 28f;

                    if (newBundleToggle != freezeEntireBundle)
                    {
                        freezeEntireBundle = newBundleToggle;
                        RebuildInspection();
                    }

                    Rect modsBox = new Rect(6f, y, viewW - 12f, Math.Min(110f, 18f + bundle.Mods.Count * 18f));
                    Widgets.DrawBoxSolid(modsBox, new Color(0.11f, 0.12f, 0.15f, 0.88f));
                    Text.Font = GameFont.Tiny;
                    Text.Anchor = TextAnchor.UpperLeft;
                    GUI.color = new Color(0.84f, 0.88f, 0.92f);
                    float my = modsBox.y + 6f;
                    int shown = Math.Min(bundle.Mods.Count, 5);
                    for (int i = 0; i < shown; i++)
                    {
                        ModContentPack m = bundle.Mods[i];
                        string role = rootMods.Contains(m) ? "[Root] " : "[Dep]  ";
                        Widgets.Label(new Rect(modsBox.x + 8f, my, modsBox.width - 16f, 18f),
                            role + m.Name + " (" + ModBundleResolver.NormalizedPackageId(m) + ")");
                        my += 18f;
                    }
                    if (bundle.Mods.Count > shown)
                    {
                        Widgets.Label(new Rect(modsBox.x + 8f, my, modsBox.width - 16f, 18f),
                            "... and " + (bundle.Mods.Count - shown) + " more dependent mod(s).");
                    }
                    y += modsBox.height + 10f;
                }

                // Map Content Purge options.
                y = DrawSectionTitle(viewW, y, "Map & Pawn Content Purge (Opt-in — Humanlike Colonists & Standard Animals Stay Protected)");

                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = Color.white;

                string vehicleLabel = string.Format(
                    "Evacuate & remove active vehicles ({0} vehicle(s), {1} passenger(s) to safely disembark)",
                    inspection.VehiclePawns.Count, inspection.TotalVehiclePassengers);
                Widgets.CheckboxLabeled(new Rect(6f, y, viewW - 12f, 26f), vehicleLabel, ref options.RemoveVehicles);
                y += 24f;
                DrawHint(viewW, ref y, "Disembarks all passengers via Reflection, drops all cargo, and verifies zero humanlikes remain inside before destroying each vehicle.");

                string thingsLabel = string.Format(
                    "Destroy spawned/minified items, vehicle wrecks, buildings & blueprints ({0} object(s) across {1} map(s))",
                    inspection.TotalMapObjectsToDestroy, inspection.AffectedMapCount);
                Widgets.CheckboxLabeled(new Rect(6f, y, viewW - 12f, 26f), thingsLabel, ref options.DestroyItemsBuildingsBlueprints);
                y += 24f;
                DrawHint(viewW, ref y, string.Format(
                    "Includes {0} spawned/minified/wreck/building object(s) and {1} blueprint/frame(s). Non-bundle contents inside containers are dropped first.",
                    inspection.SpawnedItemsWrecksBuildingsCount, inspection.BlueprintsAndFramesCount));

                string miscLabel = string.Format(
                    "Remove matching crafting bills ({0}), Hediffs ({1}) & unfinished things ({2})",
                    inspection.MatchingBillCount, inspection.MatchingHediffCount, inspection.MatchingUnfinishedCount);
                Widgets.CheckboxLabeled(new Rect(6f, y, viewW - 12f, 26f), miscLabel, ref options.RemoveBillsHediffsUnfinished);
                y += 28f;

                // Safe Runtime Hibernation section.
                y = DrawSectionTitle(viewW, y, "Safe Runtime Hibernation (Serialization Remains Intact)");

                Text.Font = GameFont.Small;
                GUI.color = new Color(0.84f, 0.90f, 0.96f);
                Widgets.Label(new Rect(6f, y, viewW - 12f, 40f), string.Format(
                    "Will short-circuit {0} void runtime loop / pathing / region dirty-cell method(s) and unpatch {1} Harmony Prefix/Postfix/Finalizer hook(s).\n"
                    + "ExposeData, Scribe_*, FinalizeInit, ConstructComponents, and map/area loaders are NEVER patched.",
                    inspection.EstimatedRuntimeLoopMethods, inspection.MatchingHarmonyPatchCount));
                y += 44f;

                // Advanced Transpilers opt-in.
                GUI.color = new Color(1f, 0.88f, 0.48f);
                Widgets.CheckboxLabeled(
                    new Rect(6f, y, viewW - 12f, 26f),
                    string.Format("Advanced: Also unpatch {0} Harmony Transpiler(s) owned by this bundle (risky)", inspection.MatchingTranspilerCount),
                    ref options.UnpatchTranspilers);
                y += 24f;
                DrawHint(viewW, ref y, "Leave unchecked unless necessary. Unpatching transpilers mid-session can interact unexpectedly with other mods patching the same method.");

                // Mandatory backup note.
                y = DrawBanner(viewW, y, new Color(0.14f, 0.24f, 0.34f, 0.90f), new Color(0.75f, 0.92f, 1f),
                    "Mandatory Backup First: Before evacuating, purging, or freezing, RimProfiler saves "
                    + (isCommitmentMode
                        ? "your Commitment Mode save file"
                        : "RimProfiler_PreFreeze_" + bundle.SanitizedBackupTag + "_<timestamp>")
                    + " and only executes after verifying the save succeeded.");

                Widgets.EndScrollView();

                // Footer buttons.
                float btnY = inRect.height - 36f;
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = Color.white;

                if (Widgets.ButtonText(new Rect(w - 110f, btnY, 110f, 34f), "Cancel"))
                {
                    Close();
                    return;
                }

                bool canFreeze = bundle != null && !inspection.HasBlockingWorldObjects;
                GUI.color = canFreeze ? new Color(1f, 0.72f, 0.45f) : Color.gray;
                bool clickedFreeze = Widgets.ButtonText(
                    new Rect(w - 355f, btnY, 235f, 34f),
                    inspection.HasBlockingWorldObjects ? "Blocked (World Objects Active)" : "Backup Save & Freeze",
                    true,
                    true,
                    canFreeze);
                GUI.color = Color.white;

                if (clickedFreeze && canFreeze)
                {
                    bool requireConfirm = bundle.IsFrameworkBundle || isCommitmentMode || options.UnpatchTranspilers || isBatch;
                    if (requireConfirm)
                    {
                        string confirmText = BuildConfirmationMessage();
                        List<ModContentPack> chosenRoots = new List<ModContentPack>(rootMods);
                        bool chosenIncludeDeps = freezeEntireBundle;
                        FreezePurgeOptions chosenOptions = new FreezePurgeOptions
                        {
                            RemoveVehicles = options.RemoveVehicles,
                            DestroyItemsBuildingsBlueprints = options.DestroyItemsBuildingsBlueprints,
                            RemoveBillsHediffsUnfinished = options.RemoveBillsHediffsUnfinished,
                            UnpatchTranspilers = options.UnpatchTranspilers,
                        };
                        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                            confirmText,
                            delegate
                            {
                                Close();
                                ModHibernationEngine.ExecuteBatchBackupPurgeAndFreeze(chosenRoots, chosenIncludeDeps, chosenOptions);
                            },
                            true));
                    }
                    else
                    {
                        Close();
                        ModHibernationEngine.ExecuteBatchBackupPurgeAndFreeze(rootMods, freezeEntireBundle, options);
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

        private string BuildBlockingWorldObjectSummary()
        {
            var lines = new List<string>();
            int limit = Math.Min(6, inspection.BlockingWorldObjects.Count);
            for (int i = 0; i < limit; i++)
            {
                WorldObjectBlockInfo wo = inspection.BlockingWorldObjects[i];
                string tilePart = wo.TileId >= 0 ? ("tile " + wo.TileId) : "world map";
                lines.Add("  • " + wo.Label + " [" + wo.TypeName + ", " + tilePart + "]");
            }
            if (inspection.BlockingWorldObjects.Count > limit)
                lines.Add("  • ... and " + (inspection.BlockingWorldObjects.Count - limit) + " more world object(s).");
            return string.Join("\n", lines.ToArray());
        }

        private string BuildConfirmationMessage()
        {
            var parts = new List<string>();
            parts.Add("Freeze '" + bundle.BundleDisplayName + "' (" + bundle.Mods.Count + " mod(s))?");
            if (bundle.IsFrameworkBundle)
                parts.Add("WARNING: This is a framework/dependency bundle. RimProfiler will create a backup save first and keep ExposeData/serialization intact, but make sure you keep the backup safe.");
            if (isCommitmentMode)
                parts.Add("COMMITMENT MODE: The backup save will OVERWRITE your single permadeath save file.");
            if (options.UnpatchTranspilers)
                parts.Add("ADVANCED: Harmony transpilers owned by this bundle will also be unpatched.");
            parts.Add("Continue with Backup Save & Freeze?");
            return string.Join("\n\n", parts.ToArray());
        }

        private float EstimateContentHeight(float viewW)
        {
            float h = 580f;
            if (bundle != null && bundle.IsFrameworkBundle) h += 64f;
            if (inspection.HasBlockingWorldObjects) h += 120f;
            if (isCommitmentMode) h += 52f;
            if (detectedDependents.Count > 0) h += 160f;
            return h;
        }

        private static float DrawSectionTitle(float width, float y, string title)
        {
            GUI.color = new Color(1f, 1f, 1f, 0.16f);
            Widgets.DrawLineHorizontal(0f, y + 4f, width);
            GUI.color = new Color(0.68f, 0.88f, 1f);
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(2f, y + 8f, width - 4f, 20f), title.ToUpperInvariant());
            GUI.color = Color.white;
            return y + 30f;
        }

        private static float DrawBanner(float width, float y, Color bg, Color fg, string text)
        {
            Text.Font = GameFont.Tiny;
            float textHeight = Text.CalcHeight(text, width - 18f);
            float h = Math.Max(34f, textHeight + 14f);
            Rect r = new Rect(0f, y, width, h);
            Widgets.DrawBoxSolid(r, bg);
            GUI.color = fg;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(r.ContractedBy(9f, 5f), text);
            GUI.color = Color.white;
            return y + h + 8f;
        }

        private static void DrawHint(float width, ref float y, string text)
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = new Color(0.72f, 0.76f, 0.80f);
            float h = Math.Max(18f, Text.CalcHeight(text, width - 28f) + 2f);
            Widgets.Label(new Rect(26f, y, width - 28f, h), text);
            GUI.color = Color.white;
            y += h + 6f;
        }
    }
}
