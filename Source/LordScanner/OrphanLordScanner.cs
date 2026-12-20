using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace RimProfiler.LordScanner
{
    public sealed class OrphanLordCandidate
    {
        public Map Map;
        public string MapName;
        public Lord Lord;
        public int LoadID;
        public string LordJobName;
        public string FactionName;
        public int ValidPawns;
        public int ValidBuildings;
        public int TotalOwnedPawns;
        public int TotalOwnedBuildings;
        public int TicksInToil;
        public string StatusBadge;
        public string Reason;
        public bool IsSafeToClean;
        public bool Selected;
    }

    /// <summary>
    /// Scans all loaded maps for structurally corrupted or orphaned Lords, preserving legitimate
    /// Mech Cluster, turret, newly spawned, and ongoing-quest Lords. Cleans only after a backup save succeeds.
    /// </summary>
    public static class OrphanLordScanner
    {
        public const int MinOrphanAgeTicks = 2500;

        private sealed class QuestPartFieldCache
        {
            public FieldInfo[] LordFields;
            public FieldInfo[] LordEnumerableFields;
            public FieldInfo[] StringFields;
        }

        private static readonly Dictionary<Type, QuestPartFieldCache> questFieldCache = new Dictionary<Type, QuestPartFieldCache>();

        public static void ScanAndOpenDialog()
        {
            if (Current.ProgramState != ProgramState.Playing || Find.Maps == null)
            {
                Messages.Message("[RimProfiler] Load a colony before scanning for orphan Lords.", MessageTypeDefOf.RejectInput, false);
                return;
            }

            List<OrphanLordCandidate> candidates = ScanAllMaps();
            if (candidates.Count == 0)
            {
                Messages.Message("No orphan or corrupted Lords detected.", MessageTypeDefOf.PositiveEvent, false);
                return;
            }

            Find.WindowStack.Add(new Dialog_OrphanLordCleaner(candidates));
        }

        public static List<OrphanLordCandidate> ScanAllMaps()
        {
            var results = new List<OrphanLordCandidate>();
            List<Map> maps = Find.Maps;
            if (maps == null || maps.Count == 0)
                return results;

            HashSet<Lord> questReferencedLords;
            HashSet<string> ongoingQuestTags;
            List<string> ongoingQuestPrefixes;
            BuildOngoingQuestIndex(out questReferencedLords, out ongoingQuestTags, out ongoingQuestPrefixes);

            for (int m = 0; m < maps.Count; m++)
            {
                Map map = maps[m];
                if (map == null || map.lordManager == null || map.lordManager.lords == null)
                    continue;

                string mapName = GetMapDisplayName(map);
                List<Lord> lords = map.lordManager.lords;

                for (int i = 0; i < lords.Count; i++)
                {
                    Lord lord = lords[i];
                    if (lord == null)
                        continue;

                    try
                    {
                        OrphanLordCandidate candidate = EvaluateLord(map, mapName, lord, questReferencedLords, ongoingQuestTags, ongoingQuestPrefixes);
                        if (candidate != null)
                            results.Add(candidate);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning("[RimProfiler] Error while inspecting Lord #" + lord.loadID + " on map '" + mapName + "': " + ex.Message);
                    }
                }
            }

            // Sort Safe-to-Clean first, then corrupted before orphaned, then oldest first.
            results.Sort(delegate (OrphanLordCandidate a, OrphanLordCandidate b)
            {
                int safeCmp = b.IsSafeToClean.CompareTo(a.IsSafeToClean);
                if (safeCmp != 0) return safeCmp;
                int statusCmp = string.Compare(a.StatusBadge, b.StatusBadge, StringComparison.Ordinal);
                if (statusCmp != 0) return statusCmp;
                return b.TicksInToil.CompareTo(a.TicksInToil);
            });

            return results;
        }

        private static OrphanLordCandidate EvaluateLord(
            Map map,
            string mapName,
            Lord lord,
            HashSet<Lord> questReferencedLords,
            HashSet<string> ongoingQuestTags,
            List<string> ongoingQuestPrefixes)
        {
            string corruptionReason = null;
            bool isCorrupted = false;
            string lordJobName = "NULL";

            try
            {
                LordJob job = lord.LordJob;
                if (job == null)
                {
                    isCorrupted = true;
                    corruptionReason = "LordJob is null.";
                }
                else
                {
                    lordJobName = job.GetType().Name;
                }
            }
            catch (Exception ex)
            {
                isCorrupted = true;
                lordJobName = "ERROR";
                corruptionReason = "LordJob getter threw " + ex.GetType().Name + ".";
            }

            if (!isCorrupted)
            {
                try
                {
                    if (lord.Graph == null)
                    {
                        isCorrupted = true;
                        corruptionReason = "StateGraph is null.";
                    }
                }
                catch (Exception ex)
                {
                    isCorrupted = true;
                    corruptionReason = "Graph getter threw " + ex.GetType().Name + ".";
                }
            }

            if (!isCorrupted)
            {
                try
                {
                    if (lord.CurLordToil == null)
                    {
                        isCorrupted = true;
                        corruptionReason = "CurLordToil is null.";
                    }
                }
                catch (Exception ex)
                {
                    isCorrupted = true;
                    corruptionReason = "CurLordToil getter threw " + ex.GetType().Name + ".";
                }
            }

            int totalPawns = lord.ownedPawns != null ? lord.ownedPawns.Count : 0;
            int validPawns = 0;
            if (lord.ownedPawns != null)
            {
                for (int p = 0; p < lord.ownedPawns.Count; p++)
                {
                    Pawn pawn = lord.ownedPawns[p];
                    if (pawn != null && !pawn.Dead && !pawn.Destroyed && pawn.Spawned)
                        validPawns++;
                }
            }

            int totalBuildings = lord.ownedBuildings != null ? lord.ownedBuildings.Count : 0;
            int validBuildings = 0;
            if (lord.ownedBuildings != null)
            {
                for (int b = 0; b < lord.ownedBuildings.Count; b++)
                {
                    Building building = lord.ownedBuildings[b];
                    if (building != null && !building.Destroyed && building.Spawned)
                        validBuildings++;
                }
            }

            string factionName = lord.faction != null ? lord.faction.Name : "None";
            int ticksInToil = lord.ticksInToil;

            if (isCorrupted)
            {
                return new OrphanLordCandidate
                {
                    Map = map,
                    MapName = mapName,
                    Lord = lord,
                    LoadID = lord.loadID,
                    LordJobName = lordJobName,
                    FactionName = factionName,
                    ValidPawns = validPawns,
                    ValidBuildings = validBuildings,
                    TotalOwnedPawns = totalPawns,
                    TotalOwnedBuildings = totalBuildings,
                    TicksInToil = ticksInToil,
                    StatusBadge = "Corrupted",
                    Reason = corruptionReason,
                    IsSafeToClean = true,
                    Selected = true,
                };
            }

            // Healthy non-empty Lords (including Mech Clusters / turret Lords with buildings) are skipped.
            if (validPawns > 0 || validBuildings > 0)
                return null;

            bool isQuestLinked = IsLinkedToOngoingQuest(lord, questReferencedLords, ongoingQuestTags, ongoingQuestPrefixes);
            bool isYoung = ticksInToil <= MinOrphanAgeTicks;

            if (!isQuestLinked && !isYoung)
            {
                return new OrphanLordCandidate
                {
                    Map = map,
                    MapName = mapName,
                    Lord = lord,
                    LoadID = lord.loadID,
                    LordJobName = lordJobName,
                    FactionName = factionName,
                    ValidPawns = 0,
                    ValidBuildings = 0,
                    TotalOwnedPawns = totalPawns,
                    TotalOwnedBuildings = totalBuildings,
                    TicksInToil = ticksInToil,
                    StatusBadge = "Orphaned",
                    Reason = "0 valid pawns/buildings, > " + MinOrphanAgeTicks + " ticks in toil, no ongoing quest link.",
                    IsSafeToClean = true,
                    Selected = true,
                };
            }

            string badge = isQuestLinked ? "Quest-Linked" : "Young / Empty";
            string warnReason = isQuestLinked
                ? "Empty Lord, but referenced by an ongoing Quest. Removing it could softlock the quest."
                : "Empty Lord, but younger than " + MinOrphanAgeTicks + " ticks (may belong to a newly spawned event).";

            return new OrphanLordCandidate
            {
                Map = map,
                MapName = mapName,
                Lord = lord,
                LoadID = lord.loadID,
                LordJobName = lordJobName,
                FactionName = factionName,
                ValidPawns = 0,
                ValidBuildings = 0,
                TotalOwnedPawns = totalPawns,
                TotalOwnedBuildings = totalBuildings,
                TicksInToil = ticksInToil,
                StatusBadge = badge,
                Reason = warnReason,
                IsSafeToClean = false,
                Selected = false,
            };
        }

        private static bool IsLinkedToOngoingQuest(
            Lord lord,
            HashSet<Lord> questReferencedLords,
            HashSet<string> ongoingQuestTags,
            List<string> ongoingQuestPrefixes)
        {
            if (questReferencedLords.Contains(lord))
                return true;

            if (lord.questTags == null || lord.questTags.Count == 0)
                return false;

            for (int i = 0; i < lord.questTags.Count; i++)
            {
                string tag = lord.questTags[i];
                if (string.IsNullOrEmpty(tag))
                    continue;
                if (ongoingQuestTags.Contains(tag))
                    return true;
                for (int p = 0; p < ongoingQuestPrefixes.Count; p++)
                {
                    if (tag.StartsWith(ongoingQuestPrefixes[p], StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        private static void BuildOngoingQuestIndex(
            out HashSet<Lord> referencedLords,
            out HashSet<string> questTags,
            out List<string> questPrefixes)
        {
            referencedLords = new HashSet<Lord>();
            questTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            questPrefixes = new List<string>();

            QuestManager qm = Find.QuestManager;
            if (qm == null || qm.QuestsListForReading == null)
                return;

            List<Quest> quests = qm.QuestsListForReading;
            for (int i = 0; i < quests.Count; i++)
            {
                Quest quest = quests[i];
                if (quest == null || quest.State != QuestState.Ongoing)
                    continue;

                questPrefixes.Add("Quest" + quest.id + ".");

                if (quest.tags != null)
                {
                    for (int t = 0; t < quest.tags.Count; t++)
                    {
                        if (!string.IsNullOrEmpty(quest.tags[t]))
                            questTags.Add(quest.tags[t]);
                    }
                }

                List<QuestPart> parts = quest.PartsListForReading;
                if (parts == null)
                    continue;

                for (int p = 0; p < parts.Count; p++)
                {
                    QuestPart part = parts[p];
                    if (part == null)
                        continue;

                    try
                    {
                        QuestPartFieldCache cache = GetOrBuildFieldCache(part.GetType());
                        for (int f = 0; f < cache.LordFields.Length; f++)
                        {
                            Lord l = cache.LordFields[f].GetValue(part) as Lord;
                            if (l != null)
                                referencedLords.Add(l);
                        }

                        for (int f = 0; f < cache.LordEnumerableFields.Length; f++)
                        {
                            IEnumerable seq = cache.LordEnumerableFields[f].GetValue(part) as IEnumerable;
                            if (seq == null) continue;
                            foreach (object item in seq)
                            {
                                Lord l = item as Lord;
                                if (l != null)
                                    referencedLords.Add(l);
                            }
                        }

                        for (int f = 0; f < cache.StringFields.Length; f++)
                        {
                            string s = cache.StringFields[f].GetValue(part) as string;
                            if (!string.IsNullOrEmpty(s))
                                questTags.Add(s);
                        }
                    }
                    catch
                    {
                        // Ignore reflection read errors on exotic modded QuestParts.
                    }
                }
            }
        }

        private static QuestPartFieldCache GetOrBuildFieldCache(Type type)
        {
            QuestPartFieldCache cache;
            if (questFieldCache.TryGetValue(type, out cache))
                return cache;

            var lordFields = new List<FieldInfo>();
            var lordEnumFields = new List<FieldInfo>();
            var stringFields = new List<FieldInfo>();

            Type cur = type;
            while (cur != null && cur != typeof(object))
            {
                FieldInfo[] fields = cur.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    FieldInfo fi = fields[i];
                    Type ft = fi.FieldType;
                    if (typeof(Lord).IsAssignableFrom(ft))
                    {
                        lordFields.Add(fi);
                    }
                    else if (typeof(IEnumerable).IsAssignableFrom(ft) && ft != typeof(string) && ft.IsGenericType)
                    {
                        Type[] args = ft.GetGenericArguments();
                        if (args.Length == 1 && typeof(Lord).IsAssignableFrom(args[0]))
                            lordEnumFields.Add(fi);
                    }
                    else if (ft == typeof(string) && (fi.Name.IndexOf("Signal", StringComparison.OrdinalIgnoreCase) >= 0 || fi.Name.IndexOf("Tag", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        stringFields.Add(fi);
                    }
                }
                cur = cur.BaseType;
            }

            cache = new QuestPartFieldCache
            {
                LordFields = lordFields.ToArray(),
                LordEnumerableFields = lordEnumFields.ToArray(),
                StringFields = stringFields.ToArray(),
            };
            questFieldCache[type] = cache;
            return cache;
        }

        /// <summary>
        /// Saves a backup first, waits for the save to finish via LongEventHandler, and only then
        /// removes the selected Lords with exception-safe fallback cleanup.
        /// </summary>
        public static void BackupAndClean(List<OrphanLordCandidate> selected)
        {
            if (selected == null || selected.Count == 0)
            {
                Messages.Message("[RimProfiler] No Lords selected for cleanup.", MessageTypeDefOf.NeutralEvent, false);
                return;
            }

            bool isCommitment = EnvironmentChecks.IsCommitmentMode();
            string backupName;
            if (isCommitment && !string.IsNullOrEmpty(Current.Game?.Info?.permadeathModeUniqueName))
                backupName = Current.Game.Info.permadeathModeUniqueName;
            else
                backupName = string.Format("RimProfiler_PreLordCleanup_{0:yyyyMMdd_HHmmss}", DateTime.Now);

            try
            {
                Log.Message("[RimProfiler] Saving backup '" + backupName + "' before cleaning " + selected.Count + " selected Lord(s)...");
                GameDataSaveLoader.SaveGame(backupName);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Backup save failed before Lord cleanup: " + ex.Message);
                Messages.Message("[RimProfiler] Backup save failed; cleanup aborted. See log.", MessageTypeDefOf.RejectInput, false);
                return;
            }

            var targets = new List<OrphanLordCandidate>(selected);
            LongEventHandler.ExecuteWhenFinished(delegate
            {
                string savePath = GenFilePaths.FilePathForSavedGame(backupName);
                if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath))
                {
                    Log.Warning("[RimProfiler] Expected backup save '" + savePath + "' was not found. Aborting Lord cleanup.");
                    Messages.Message("[RimProfiler] Backup save verification failed; cleanup aborted.", MessageTypeDefOf.RejectInput, false);
                    return;
                }

                int removedCount = 0;
                int fallbackCount = 0;

                for (int i = 0; i < targets.Count; i++)
                {
                    OrphanLordCandidate item = targets[i];
                    if (item == null || item.Map == null || item.Map.lordManager == null || item.Map.lordManager.lords == null || item.Lord == null)
                        continue;

                    if (!item.Map.lordManager.lords.Contains(item.Lord))
                        continue;

                    bool usedFallback = false;
                    try
                    {
                        item.Map.lordManager.RemoveLord(item.Lord);
                        removedCount++;
                    }
                    catch (Exception ex)
                    {
                        usedFallback = true;
                        fallbackCount++;
                        Log.Warning("[RimProfiler] RemoveLord threw for Lord #" + item.LoadID + " (" + item.LordJobName + ") on map '" + item.MapName + "': " + ex.Message + ". Running fallback cleanup.");

                        try
                        {
                            if (item.Lord.ownedPawns != null)
                            {
                                for (int p = 0; p < item.Lord.ownedPawns.Count; p++)
                                {
                                    Pawn pawn = item.Lord.ownedPawns[p];
                                    if (pawn != null && pawn.mindState != null)
                                        pawn.mindState.duty = null;
                                }
                            }
                        }
                        catch (Exception pawnEx)
                        {
                            Log.Warning("[RimProfiler] Could not clear pawn duties for Lord #" + item.LoadID + ": " + pawnEx.Message);
                        }

                        if (item.Map.lordManager.lords.Remove(item.Lord))
                            removedCount++;
                    }

                    Log.Message(string.Format(
                        "[RimProfiler] Removed Lord #{0} (LordJob: {1}, Map: {2}, Status: {3}{4}).",
                        item.LoadID, item.LordJobName, item.MapName, item.StatusBadge, usedFallback ? ", Fallback" : string.Empty));
                }

                string summaryMsg = string.Format(
                    "[RimProfiler] Cleaned {0} Lord(s){1}. Backup save: {2}",
                    removedCount,
                    fallbackCount > 0 ? " (" + fallbackCount + " via fallback removal)" : string.Empty,
                    backupName);

                Log.Message(summaryMsg);
                Messages.Message(summaryMsg, MessageTypeDefOf.PositiveEvent, false);
            });
        }

        private static string GetMapDisplayName(Map map)
        {
            if (map == null)
                return "Unknown Map";
            try
            {
                if (map.Parent != null && !string.IsNullOrEmpty(map.Parent.LabelCap))
                    return map.Parent.LabelCap + " (#" + map.Index + ")";
            }
            catch
            {
                // Fallback below.
            }
            return "Map #" + map.Index;
        }
    }
}
