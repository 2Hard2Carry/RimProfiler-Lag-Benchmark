using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimProfiler.Components;
using RimProfiler.Core;
using RimWorld;
using Verse;

namespace RimProfiler.Freeze
{
    /// <summary>Per-save record of a frozen mod or dependency bundle.</summary>
    public sealed class FrozenBundleRecord : IExposable
    {
        public string RootPackageId;
        public string BundleName;
        public List<string> PackageIds = new List<string>();
        public bool UnpatchTranspilers;

        public void ExposeData()
        {
            Scribe_Values.Look(ref RootPackageId, "rootPackageId");
            Scribe_Values.Look(ref BundleName, "bundleName");
            Scribe_Collections.Look(ref PackageIds, "packageIds", LookMode.Value);
            Scribe_Values.Look(ref UnpatchTranspilers, "unpatchTranspilers", false);
            if (PackageIds == null)
                PackageIds = new List<string>();
        }
    }

    /// <summary>Persisted telemetry for a frozen mod or dependency bundle across save/reload cycles.</summary>
    public sealed class FrozenModStats : IExposable
    {
        public int SuppressedHarmonyPatches;
        public int SuppressedTranspilers;
        public int FrozenVoidLoops;
        public string FrozenTimestamp;

        public int TotalHooksFrozen => FrozenVoidLoops + SuppressedHarmonyPatches + SuppressedTranspilers;

        public void ExposeData()
        {
            Scribe_Values.Look(ref SuppressedHarmonyPatches, "suppressedHarmonyPatches", 0);
            Scribe_Values.Look(ref SuppressedTranspilers, "suppressedTranspilers", 0);
            Scribe_Values.Look(ref FrozenVoidLoops, "frozenVoidLoops", 0);
            Scribe_Values.Look(ref FrozenTimestamp, "frozenTimestamp");
        }
    }

    public sealed class HibernationResult
    {
        public int LoopsFrozen;
        public int PatchesUnpatched;
        public int TranspilersUnpatched;
        public int SkippedMethods;
        public int FailedPatches;
    }

    /// <summary>
    /// Safe runtime hibernation engine.
    ///
    /// Strictly NEVER patches ExposeData, Scribe_*, FinalizeInit, ConstructComponents, or any
    /// map/area/save loading lifecycle method so save serialization remains 100% intact.
    /// Short-circuits only allowlisted void runtime loops and pathing/region dirty-cell rebuilds,
    /// and unpatches Harmony hooks belonging to any assembly or owner in the frozen bundle.
    /// </summary>
    public static class ModHibernationEngine
    {
        private const BindingFlags ScanFlags =
            BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly MethodInfo SkipPrefixMethod =
            typeof(ModHibernationEngine).GetMethod(nameof(SkipPrefix), BindingFlags.Public | BindingFlags.Static);

        // IRONCLAD denylist: any method matching any token is NEVER patched during hibernation.
        private static readonly string[] ForbiddenNameTokens =
        {
            "ExposeData",
            "Scribe",
            "FinalizeInit",
            "ConstructComponents",
            "PostLoadInit",
            "LoadedGame",
            "StartedNewGame",
            "PostMapInit",
            "MapGenerated",
            "MapRemoved",
            "SpawnSetup",
            "DeSpawn",
            "Destroy",
            "PostInit",
            "Init",
            "Setup",
            "Reset",
            "Clear",
            "Dispose",
            "Release",
            "Load",
            "Save",
            "Area",
            "Blueprint",
        };

        private static readonly HashSet<string> ExactDrawMethodNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "DrawAt",
            "PostDraw",
            "MapComponentDraw",
            "DrawGUIOverlay",
            "DynamicDrawPhaseAt",
            "ProcessPostTickVisuals",
        };

        private static readonly string[] PathingTypeTokens =
        {
            "PathGrid",
            "Pathing",
            "PathFinder",
            "RegionDirty",
            "RegionUpdater",
            "RegionAndRoom",
            "RegionGrid",
            "GridDebouncer",
        };

        private static readonly string[] PathingMethodTokens =
        {
            "Dirty",
            "Notify",
            "Recalculate",
            "Rebuild",
            "Regenerate",
            "RequestGrid",
            "UpdateRegion",
            "BeginCapturing",
            "EndCapturing",
            "CreateOrUpdate",
        };

        // Currently active hibernation instances in this session keyed by normalized root packageId.
        private static readonly Dictionary<string, Harmony> activeHarmonies = new Dictionary<string, Harmony>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, HibernationResult> activeStats = new Dictionary<string, HibernationResult>(StringComparer.OrdinalIgnoreCase);

        public static bool IsFrozen(string rootOrMemberPackageId)
        {
            if (string.IsNullOrEmpty(rootOrMemberPackageId))
                return false;
            string norm = ModBundleResolver.NormalizePackageId(rootOrMemberPackageId);
            if (activeHarmonies.ContainsKey(norm))
                return true;

            GameComponent_RimProfiler comp = Current.Game?.GetComponent<GameComponent_RimProfiler>();
            if (comp?.FrozenBundles == null)
                return false;

            for (int i = 0; i < comp.FrozenBundles.Count; i++)
            {
                FrozenBundleRecord rec = comp.FrozenBundles[i];
                if (rec == null) continue;
                if (string.Equals(ModBundleResolver.NormalizePackageId(rec.RootPackageId), norm, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (rec.PackageIds != null)
                {
                    for (int p = 0; p < rec.PackageIds.Count; p++)
                    {
                        if (string.Equals(ModBundleResolver.NormalizePackageId(rec.PackageIds[p]), norm, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            return false;
        }

        public static FrozenBundleRecord FindFrozenRecordFor(string packageId)
        {
            if (string.IsNullOrEmpty(packageId))
                return null;

            string norm = ModBundleResolver.NormalizePackageId(packageId);
            GameComponent_RimProfiler comp = Current.Game?.GetComponent<GameComponent_RimProfiler>();
            if (comp?.FrozenBundles == null)
                return null;

            // Prefer an exact root match first, then fall back to a bundle member match.
            for (int i = 0; i < comp.FrozenBundles.Count; i++)
            {
                FrozenBundleRecord rec = comp.FrozenBundles[i];
                if (rec != null && string.Equals(ModBundleResolver.NormalizePackageId(rec.RootPackageId), norm, StringComparison.OrdinalIgnoreCase))
                    return rec;
            }

            for (int i = 0; i < comp.FrozenBundles.Count; i++)
            {
                FrozenBundleRecord rec = comp.FrozenBundles[i];
                if (rec?.PackageIds == null) continue;
                for (int p = 0; p < rec.PackageIds.Count; p++)
                {
                    if (string.Equals(ModBundleResolver.NormalizePackageId(rec.PackageIds[p]), norm, StringComparison.OrdinalIgnoreCase))
                        return rec;
                }
            }

            return null;
        }

        public static int ActiveFrozenCount
        {
            get
            {
                GameComponent_RimProfiler comp = Current.Game?.GetComponent<GameComponent_RimProfiler>();
                return comp?.FrozenBundles != null ? comp.FrozenBundles.Count : activeHarmonies.Count;
            }
        }

        public static HibernationResult GetStats(string rootPackageId)
        {
            if (string.IsNullOrEmpty(rootPackageId)) return null;
            HibernationResult res;
            return activeStats.TryGetValue(ModBundleResolver.NormalizePackageId(rootPackageId), out res) ? res : null;
        }

        /// <summary>
        /// Returns merged freeze stats for UI display: uses live counts when &gt; 0 and falls back
        /// to persisted GameComponent stats so reload never resets displayed counts to 0.
        /// </summary>
        public static FrozenModStats GetDisplayStats(string rootPackageId)
        {
            if (string.IsNullOrEmpty(rootPackageId))
                return null;

            string rootKey = ModBundleResolver.NormalizePackageId(rootPackageId);
            HibernationResult live;
            activeStats.TryGetValue(rootKey, out live);

            FrozenModStats saved = null;
            GameComponent_RimProfiler comp = Current.Game?.GetComponent<GameComponent_RimProfiler>();
            if (comp?.FrozenStats != null)
            {
                if (!comp.FrozenStats.TryGetValue(rootKey, out saved))
                {
                    foreach (KeyValuePair<string, FrozenModStats> kv in comp.FrozenStats)
                    {
                        if (string.Equals(ModBundleResolver.NormalizePackageId(kv.Key), rootKey, StringComparison.OrdinalIgnoreCase))
                        {
                            saved = kv.Value;
                            break;
                        }
                    }
                }
            }

            if (live == null && saved == null)
                return null;

            int loops = (live != null && live.LoopsFrozen > 0) ? live.LoopsFrozen : (saved != null ? saved.FrozenVoidLoops : 0);
            int patches = (live != null && live.PatchesUnpatched > 0) ? live.PatchesUnpatched : (saved != null ? saved.SuppressedHarmonyPatches : 0);
            int transpilers = (live != null && live.TranspilersUnpatched > 0) ? live.TranspilersUnpatched : (saved != null ? saved.SuppressedTranspilers : 0);

            return new FrozenModStats
            {
                FrozenVoidLoops = loops,
                SuppressedHarmonyPatches = patches,
                SuppressedTranspilers = transpilers,
                FrozenTimestamp = saved?.FrozenTimestamp,
            };
        }

        [HarmonyPriority(Priority.First)]
        public static bool SkipPrefix()
        {
            return false;
        }

        /// <summary>
        /// Checks whether a method is strictly safe to short-circuit during hibernation:
        /// must return void, pass PatchScanner safety guards, and NOT match any serialization,
        /// init, spawn/despawn, destroy, load/save, or area method name.
        /// </summary>
        internal static bool IsMethodSafeToHibernate(MethodBase method, out string reason)
        {
            reason = null;
            if (method == null)
            {
                reason = "null method";
                return false;
            }
            if (method is ConstructorInfo)
            {
                reason = "constructor";
                return false;
            }
            if (method.IsSpecialName)
            {
                reason = "special name (property/operator/event)";
                return false;
            }

            MethodInfo mi = method as MethodInfo;
            if (mi == null)
            {
                reason = "not a MethodInfo";
                return false;
            }
            if (mi.ReturnType != typeof(void))
            {
                reason = "non-void return type (" + mi.ReturnType.Name + ")";
                return false;
            }

            string name = mi.Name ?? string.Empty;
            for (int i = 0; i < ForbiddenNameTokens.Length; i++)
            {
                if (name.IndexOf(ForbiddenNameTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    reason = "forbidden lifecycle/serialization token (" + ForbiddenNameTokens[i] + ")";
                    return false;
                }
            }

            if (!IsAllowlistedRuntimeLoop(mi))
            {
                reason = "not an allowlisted runtime loop or pathing/region rebuild listener";
                return false;
            }

            return PatchScanner.IsPatchable(mi, out reason);
        }

        private static bool IsAllowlistedRuntimeLoop(MethodInfo mi)
        {
            string name = mi.Name ?? string.Empty;
            if (name.IndexOf("Tick", StringComparison.Ordinal) >= 0
                || name.IndexOf("Update", StringComparison.Ordinal) >= 0
                || name.IndexOf("OnGUI", StringComparison.Ordinal) >= 0
                || ExactDrawMethodNames.Contains(name))
            {
                return true;
            }

            string typeName = mi.DeclaringType?.Name ?? string.Empty;
            bool isPathOrRegionType = false;
            for (int i = 0; i < PathingTypeTokens.Length; i++)
            {
                if (typeName.IndexOf(PathingTypeTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    isPathOrRegionType = true;
                    break;
                }
            }

            if (isPathOrRegionType)
            {
                for (int i = 0; i < PathingMethodTokens.Length; i++)
                {
                    if (name.IndexOf(PathingMethodTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }

            return false;
        }

        public static List<MethodInfo> FindHibernateTargetMethods(ModFreezeBundle bundle)
        {
            var results = new List<MethodInfo>();
            if (bundle == null || bundle.Assemblies.Count == 0)
                return results;

            var seen = new HashSet<MethodInfo>();
            foreach (Assembly asm in bundle.Assemblies)
            {
                if (asm == null || PatchScanner.IsInfrastructureAssembly(asm))
                    continue;

                Type[] types;
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types.Where(t => t != null).ToArray();
                }
                catch
                {
                    continue;
                }

                for (int t = 0; t < types.Length; t++)
                {
                    Type type = types[t];
                    if (type == null || type.IsInterface || type.ContainsGenericParameters)
                        continue;

                    MethodInfo[] methods;
                    try { methods = type.GetMethods(ScanFlags); }
                    catch { continue; }

                    for (int m = 0; m < methods.Length; m++)
                    {
                        MethodInfo mi = methods[m];
                        if (mi == null || seen.Contains(mi))
                            continue;

                        string reason;
                        if (IsMethodSafeToHibernate(mi, out reason))
                        {
                            seen.Add(mi);
                            results.Add(mi);
                        }
                    }
                }
            }

            return results;
        }

        public static void CountMatchingHarmonyPatches(ModFreezeBundle bundle, out int regularPatchCount, out int transpilerCount)
        {
            regularPatchCount = 0;
            transpilerCount = 0;
            if (bundle == null)
                return;

            List<MethodBase> originals;
            try { originals = Harmony.GetAllPatchedMethods().ToList(); }
            catch { return; }

            for (int i = 0; i < originals.Count; i++)
            {
                MethodBase orig = originals[i];
                if (orig == null) continue;
                Patches info;
                try { info = Harmony.GetPatchInfo(orig); }
                catch { continue; }
                if (info == null) continue;

                regularPatchCount += CountMatching(info.Prefixes, bundle);
                regularPatchCount += CountMatching(info.Postfixes, bundle);
                regularPatchCount += CountMatching(info.Finalizers, bundle);
                regularPatchCount += CountMatching(info.InnerPrefixes, bundle);
                regularPatchCount += CountMatching(info.InnerPostfixes, bundle);
                regularPatchCount += CountMatching(info.InnerFinalizers, bundle);
                transpilerCount += CountMatching(info.Transpilers, bundle);
            }
        }

        private static int CountMatching(IEnumerable<Patch> patches, ModFreezeBundle bundle)
        {
            if (patches == null) return 0;
            int count = 0;
            foreach (Patch p in patches)
            {
                if (IsPatchOwnedByBundle(p, bundle))
                    count++;
            }
            return count;
        }

        private static bool IsPatchOwnedByBundle(Patch p, ModFreezeBundle bundle)
        {
            if (p == null || BenchmarkIds.IsOwnHarmonyOwner(p.owner))
                return false;

            if (bundle.ContainsPackageId(p.owner))
                return true;

            try
            {
                MethodInfo pm = p.PatchMethod;
                if (pm != null && bundle.ContainsAssembly(pm.DeclaringType?.Assembly))
                    return true;
            }
            catch
            {
                // Ignore broken patch method metadata.
            }

            return false;
        }

        public static HibernationResult ApplyRuntimeHibernation(ModFreezeBundle bundle, bool unpatchTranspilers)
        {
            var result = new HibernationResult();
            if (bundle == null || string.IsNullOrEmpty(bundle.RootPackageId))
                return result;

            string rootKey = ModBundleResolver.NormalizePackageId(bundle.RootPackageId);

            // Replace any previous freeze Harmony instance for the same root key cleanly.
            Harmony oldHarmony;
            if (activeHarmonies.TryGetValue(rootKey, out oldHarmony))
            {
                try { oldHarmony.UnpatchAll(BenchmarkIds.FreezeHarmonyIdPrefix + rootKey); }
                catch { /* Continue. */ }
                activeHarmonies.Remove(rootKey);
            }

            var freezeHarmony = new Harmony(BenchmarkIds.FreezeHarmonyIdPrefix + rootKey);
            var skipPrefix = new HarmonyMethod(SkipPrefixMethod) { priority = Priority.First };

            // 1. Short-circuit allowlisted runtime loops and pathing/region rebuild listeners.
            List<MethodInfo> targets = FindHibernateTargetMethods(bundle);
            for (int i = 0; i < targets.Count; i++)
            {
                MethodInfo target = targets[i];
                try
                {
                    freezeHarmony.Patch(target, prefix: skipPrefix);
                    result.LoopsFrozen++;
                }
                catch (Exception ex)
                {
                    result.FailedPatches++;
                    result.SkippedMethods++;
                    if (result.FailedPatches <= 5)
                        Log.Warning("[RimProfiler] Freeze skipped method '" + target.DeclaringType?.Name + "." + target.Name + "': " + ex.Message);
                }
            }

            activeHarmonies[rootKey] = freezeHarmony;

            // 2. Unpatch Harmony patches owned by any assembly or owner in the bundle.
            var unpatcher = new Harmony(BenchmarkIds.FreezeUnpatcherHarmonyId);
            List<MethodBase> originals;
            try { originals = Harmony.GetAllPatchedMethods().ToList(); }
            catch { originals = new List<MethodBase>(); }

            for (int i = 0; i < originals.Count; i++)
            {
                MethodBase orig = originals[i];
                if (orig == null) continue;
                Patches info;
                try { info = Harmony.GetPatchInfo(orig); }
                catch { continue; }
                if (info == null) continue;

                result.PatchesUnpatched += UnpatchMatchingList(unpatcher, orig, info.Prefixes, bundle);
                result.PatchesUnpatched += UnpatchMatchingList(unpatcher, orig, info.Postfixes, bundle);
                result.PatchesUnpatched += UnpatchMatchingList(unpatcher, orig, info.Finalizers, bundle);
                result.PatchesUnpatched += UnpatchMatchingList(unpatcher, orig, info.InnerPrefixes, bundle);
                result.PatchesUnpatched += UnpatchMatchingList(unpatcher, orig, info.InnerPostfixes, bundle);
                result.PatchesUnpatched += UnpatchMatchingList(unpatcher, orig, info.InnerFinalizers, bundle);

                if (unpatchTranspilers)
                    result.TranspilersUnpatched += UnpatchMatchingList(unpatcher, orig, info.Transpilers, bundle);
            }

            activeStats[rootKey] = result;
            return result;
        }

        private static int UnpatchMatchingList(Harmony unpatcher, MethodBase original, IEnumerable<Patch> patches, ModFreezeBundle bundle)
        {
            if (patches == null)
                return 0;

            var toRemove = new List<MethodInfo>();
            foreach (Patch p in patches)
            {
                if (!IsPatchOwnedByBundle(p, bundle))
                    continue;
                try
                {
                    MethodInfo pm = p.PatchMethod;
                    if (pm != null)
                        toRemove.Add(pm);
                }
                catch
                {
                    // Skip unresolvable patch method.
                }
            }

            int removed = 0;
            for (int i = 0; i < toRemove.Count; i++)
            {
                try
                {
                    unpatcher.Unpatch(original, toRemove[i]);
                    removed++;
                }
                catch (Exception ex)
                {
                    Log.Warning("[RimProfiler] Could not unpatch '" + toRemove[i].Name + "' on '" + original.Name + "': " + ex.Message);
                }
            }
            return removed;
        }

        /// <summary>
        /// Mandatory backup-first freeze pipeline:
        /// 1. Re-validates world-map safety check (blocks if active VehicleCaravan/AerialVehicle exists).
        /// 2. Saves RimProfiler_PreFreeze_{BundleName}_{Timestamp} (or permadeath save).
        /// 3. Inside LongEventHandler.ExecuteWhenFinished (after verifying the save file exists),
        ///    evacuates &amp; purges selected content, applies runtime hibernation, and persists the record.
        /// </summary>
        public static void ExecuteBackupPurgeAndFreeze(ModFreezeBundle bundle, FreezePurgeOptions options)
        {
            if (bundle == null || options == null)
                return;

            FreezeInspectionResult check = ModFreezeInspector.Inspect(bundle);
            if (check.HasBlockingWorldObjects)
            {
                string blockMsg = "[RimProfiler] Freeze BLOCKED: " + check.BlockingWorldObjects.Count + " active world-map object(s) from '"
                                  + bundle.BundleDisplayName + "' detected. Land, disband, or return all vehicle caravans / aerial vehicles first.";
                Log.Warning(blockMsg);
                Messages.Message(blockMsg, MessageTypeDefOf.RejectInput, false);
                return;
            }

            bool isCommitment = EnvironmentChecks.IsCommitmentMode();
            string backupName;
            if (isCommitment && !string.IsNullOrEmpty(Current.Game?.Info?.permadeathModeUniqueName))
                backupName = Current.Game.Info.permadeathModeUniqueName;
            else
                backupName = string.Format("RimProfiler_PreFreeze_{0}_{1:yyyyMMdd_HHmmss}", bundle.SanitizedBackupTag, DateTime.Now);

            try
            {
                Log.Message("[RimProfiler] Saving mandatory backup '" + backupName + "' before freezing '" + bundle.BundleDisplayName + "'...");
                GameDataSaveLoader.SaveGame(backupName);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Pre-freeze backup save failed: " + ex.Message);
                Messages.Message("[RimProfiler] Backup save failed; freeze aborted safely.", MessageTypeDefOf.RejectInput, false);
                return;
            }

            LongEventHandler.ExecuteWhenFinished(delegate
            {
                string savePath = GenFilePaths.FilePathForSavedGame(backupName);
                if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath))
                {
                    Log.Warning("[RimProfiler] Expected backup save '" + savePath + "' not found on disk. Aborting freeze.");
                    Messages.Message("[RimProfiler] Backup verification failed; freeze aborted safely.", MessageTypeDefOf.RejectInput, false);
                    return;
                }

                // Purge BEFORE applying hibernation prefixes so VehiclePawn disembark/destroy run normally.
                FreezePurgeSummary purge = ModFreezeInspector.PurgeMapAndPawnContent(bundle, options);
                HibernationResult hib = ApplyRuntimeHibernation(bundle, options.UnpatchTranspilers);

                SaveRecordToGame(bundle, options.UnpatchTranspilers, hib);

                string summary = string.Format(
                    "[RimProfiler] Froze '{0}'. Vehicles removed: {1} ({2} skipped), pawns evacuated: {3}, cargo dropped: {4}, items/buildings/blueprints destroyed: {5}, bills/hediffs/unfinished removed: {6}/{7}/{8}, loops frozen: {9}, patches unpatched: {10}{11}. Backup: {12}",
                    bundle.BundleDisplayName,
                    purge.VehiclesRemoved,
                    purge.VehiclesSkipped,
                    purge.PawnsEvacuated,
                    purge.CargoItemsDropped,
                    purge.MapThingsDestroyed,
                    purge.BillsRemoved,
                    purge.HediffsRemoved,
                    purge.UnfinishedRemoved,
                    hib.LoopsFrozen,
                    hib.PatchesUnpatched,
                    hib.TranspilersUnpatched > 0 ? (" (transpilers: " + hib.TranspilersUnpatched + ")") : string.Empty,
                    backupName);

                Log.Message(summary);

                if (purge.VehiclesSkipped > 0)
                {
                    Messages.Message(
                        "[RimProfiler] Froze '" + bundle.BundleDisplayName + "' WITH WARNING: " + purge.VehiclesSkipped
                        + " vehicle(s) were skipped because passenger evacuation could not be verified. See log.",
                        MessageTypeDefOf.CautionInput,
                        false);
                }
                else
                {
                    Messages.Message(
                        "[RimProfiler] Froze '" + bundle.BundleDisplayName + "' (" + hib.LoopsFrozen + " loops, "
                        + hib.PatchesUnpatched + " patches). Backup: " + backupName,
                        MessageTypeDefOf.PositiveEvent,
                        false);
                }
            });
        }

        /// <summary>
        /// Batch backup-first freeze pipeline for one or more selected mods (and optionally their
        /// transitive dependents). Takes ONE mandatory backup save, runs a single combined purge,
        /// and hibernates each independent bundle so every root bundle can be unfrozen separately.
        /// </summary>
        public static void ExecuteBatchBackupPurgeAndFreeze(List<ModContentPack> rootMods, bool includeDependents, FreezePurgeOptions options)
        {
            if (rootMods == null || rootMods.Count == 0 || options == null)
                return;

            var uniqueRoots = new List<ModContentPack>();
            var seen = new HashSet<ModContentPack>();
            for (int i = 0; i < rootMods.Count; i++)
            {
                ModContentPack m = rootMods[i];
                string blockReason;
                if (m != null && !ModBundleResolver.IsHardBlocked(m, out blockReason) && seen.Add(m))
                    uniqueRoots.Add(m);
            }

            if (uniqueRoots.Count == 0)
                return;

            if (uniqueRoots.Count == 1)
            {
                ExecuteBackupPurgeAndFreeze(ModBundleResolver.BuildBundle(uniqueRoots[0], includeDependents), options);
                return;
            }

            ModFreezeBundle combined = ModBundleResolver.BuildBatchBundle(uniqueRoots, includeDependents);
            if (combined == null)
                return;

            FreezeInspectionResult check = ModFreezeInspector.Inspect(combined);
            if (check.HasBlockingWorldObjects)
            {
                string blockMsg = "[RimProfiler] Batch freeze BLOCKED: " + check.BlockingWorldObjects.Count + " active world-map object(s) from '"
                                  + combined.BundleDisplayName + "' detected. Land, disband, or return all vehicle caravans / aerial vehicles first.";
                Log.Warning(blockMsg);
                Messages.Message(blockMsg, MessageTypeDefOf.RejectInput, false);
                return;
            }

            bool isCommitment = EnvironmentChecks.IsCommitmentMode();
            string backupName;
            if (isCommitment && !string.IsNullOrEmpty(Current.Game?.Info?.permadeathModeUniqueName))
                backupName = Current.Game.Info.permadeathModeUniqueName;
            else
                backupName = string.Format("RimProfiler_PreFreeze_{0}_{1:yyyyMMdd_HHmmss}", combined.SanitizedBackupTag, DateTime.Now);

            try
            {
                Log.Message("[RimProfiler] Saving mandatory backup '" + backupName + "' before batch freezing '" + combined.BundleDisplayName + "'...");
                GameDataSaveLoader.SaveGame(backupName);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Pre-freeze backup save failed: " + ex.Message);
                Messages.Message("[RimProfiler] Backup save failed; batch freeze aborted safely.", MessageTypeDefOf.RejectInput, false);
                return;
            }

            LongEventHandler.ExecuteWhenFinished(delegate
            {
                string savePath = GenFilePaths.FilePathForSavedGame(backupName);
                if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath))
                {
                    Log.Warning("[RimProfiler] Expected backup save '" + savePath + "' not found on disk. Aborting batch freeze.");
                    Messages.Message("[RimProfiler] Backup verification failed; batch freeze aborted safely.", MessageTypeDefOf.RejectInput, false);
                    return;
                }

                // Purge once across the union before applying hibernation prefixes.
                FreezePurgeSummary purge = ModFreezeInspector.PurgeMapAndPawnContent(combined, options);

                // Determine independent roots: when includeDependents is true, skip roots already pulled in by another root.
                var independentRoots = new List<ModContentPack>();
                if (!includeDependents)
                {
                    independentRoots.AddRange(uniqueRoots);
                }
                else
                {
                    var coveredByAnother = new HashSet<ModContentPack>();
                    for (int i = 0; i < uniqueRoots.Count; i++)
                    {
                        List<ModContentPack> deps = ModBundleResolver.FindTransitiveDependents(uniqueRoots[i]);
                        for (int d = 0; d < deps.Count; d++)
                        {
                            if (seen.Contains(deps[d]) && deps[d] != uniqueRoots[i])
                                coveredByAnother.Add(deps[d]);
                        }
                    }

                    for (int i = 0; i < uniqueRoots.Count; i++)
                    {
                        if (!coveredByAnother.Contains(uniqueRoots[i]))
                            independentRoots.Add(uniqueRoots[i]);
                    }
                    if (independentRoots.Count == 0)
                        independentRoots.AddRange(uniqueRoots);
                }

                int totalLoops = 0;
                int totalPatches = 0;
                int totalTranspilers = 0;

                for (int i = 0; i < independentRoots.Count; i++)
                {
                    ModFreezeBundle single = ModBundleResolver.BuildBundle(independentRoots[i], includeDependents);
                    if (single == null) continue;
                    HibernationResult hib = ApplyRuntimeHibernation(single, options.UnpatchTranspilers);
                    SaveRecordToGame(single, options.UnpatchTranspilers, hib);
                    totalLoops += hib.LoopsFrozen;
                    totalPatches += hib.PatchesUnpatched;
                    totalTranspilers += hib.TranspilersUnpatched;
                }

                string summary = string.Format(
                    "[RimProfiler] Batch froze '{0}' ({1} bundle(s)). Vehicles removed: {2} ({3} skipped), pawns evacuated: {4}, cargo dropped: {5}, items/buildings/blueprints destroyed: {6}, bills/hediffs/unfinished removed: {7}/{8}/{9}, loops frozen: {10}, patches unpatched: {11}{12}. Backup: {13}",
                    combined.BundleDisplayName,
                    independentRoots.Count,
                    purge.VehiclesRemoved,
                    purge.VehiclesSkipped,
                    purge.PawnsEvacuated,
                    purge.CargoItemsDropped,
                    purge.MapThingsDestroyed,
                    purge.BillsRemoved,
                    purge.HediffsRemoved,
                    purge.UnfinishedRemoved,
                    totalLoops,
                    totalPatches,
                    totalTranspilers > 0 ? (" (transpilers: " + totalTranspilers + ")") : string.Empty,
                    backupName);

                Log.Message(summary);

                if (purge.VehiclesSkipped > 0)
                {
                    Messages.Message(
                        "[RimProfiler] Batch froze '" + combined.BundleDisplayName + "' WITH WARNING: " + purge.VehiclesSkipped
                        + " vehicle(s) were skipped because passenger evacuation could not be verified. See log.",
                        MessageTypeDefOf.CautionInput,
                        false);
                }
                else
                {
                    Messages.Message(
                        "[RimProfiler] Froze " + independentRoots.Count + " bundle(s) (" + totalLoops + " loops, "
                        + totalPatches + " patches). Backup: " + backupName,
                        MessageTypeDefOf.PositiveEvent,
                        false);
                }
            });
        }

        private static void SaveRecordToGame(ModFreezeBundle bundle, bool unpatchTranspilers, HibernationResult hib)
        {
            GameComponent_RimProfiler comp = Current.Game?.GetComponent<GameComponent_RimProfiler>();
            if (comp == null)
                return;

            if (comp.FrozenBundles == null)
                comp.FrozenBundles = new List<FrozenBundleRecord>();
            if (comp.FrozenStats == null)
                comp.FrozenStats = new Dictionary<string, FrozenModStats>(StringComparer.OrdinalIgnoreCase);

            string rootKey = ModBundleResolver.NormalizePackageId(bundle.RootPackageId);
            comp.FrozenBundles.RemoveAll(r => r == null || string.Equals(ModBundleResolver.NormalizePackageId(r.RootPackageId), rootKey, StringComparison.OrdinalIgnoreCase));

            var pkgList = new List<string>();
            for (int i = 0; i < bundle.Mods.Count; i++)
            {
                string pid = ModBundleResolver.NormalizedPackageId(bundle.Mods[i]);
                if (!string.IsNullOrEmpty(pid) && !pkgList.Contains(pid))
                    pkgList.Add(pid);
            }
            if (pkgList.Count == 0 && !string.IsNullOrEmpty(rootKey))
                pkgList.Add(rootKey);

            comp.FrozenBundles.Add(new FrozenBundleRecord
            {
                RootPackageId = rootKey,
                BundleName = bundle.BundleDisplayName,
                PackageIds = pkgList,
                UnpatchTranspilers = unpatchTranspilers,
            });

            if (hib != null)
            {
                comp.FrozenStats[rootKey] = new FrozenModStats
                {
                    FrozenVoidLoops = hib.LoopsFrozen,
                    SuppressedHarmonyPatches = hib.PatchesUnpatched,
                    SuppressedTranspilers = hib.TranspilersUnpatched,
                    FrozenTimestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                };
            }
        }

        public static void UnfreezeBundle(string rootPackageId)
        {
            string rootKey = ModBundleResolver.NormalizePackageId(rootPackageId);
            Harmony harmony;
            if (activeHarmonies.TryGetValue(rootKey, out harmony))
            {
                try { harmony.UnpatchAll(BenchmarkIds.FreezeHarmonyIdPrefix + rootKey); }
                catch (Exception ex) { Log.Warning("[RimProfiler] Error unfreezing '" + rootKey + "': " + ex.Message); }
                activeHarmonies.Remove(rootKey);
            }
            activeStats.Remove(rootKey);

            GameComponent_RimProfiler comp = Current.Game?.GetComponent<GameComponent_RimProfiler>();
            if (comp?.FrozenBundles != null)
            {
                comp.FrozenBundles.RemoveAll(r => r == null || string.Equals(ModBundleResolver.NormalizePackageId(r.RootPackageId), rootKey, StringComparison.OrdinalIgnoreCase));
            }
            if (comp?.FrozenStats != null)
            {
                comp.FrozenStats.Remove(rootKey);
            }

            string msg = "[RimProfiler] Unfroze '" + rootKey + "'. Reload or restart RimWorld to fully restore previously unpatched Harmony hooks.";
            Log.Message(msg);
            Messages.Message(msg, MessageTypeDefOf.NeutralEvent, false);
        }

        public static void ClearAllActiveFreezePatches()
        {
            foreach (KeyValuePair<string, Harmony> kv in activeHarmonies)
            {
                try { kv.Value.UnpatchAll(BenchmarkIds.FreezeHarmonyIdPrefix + kv.Key); }
                catch { /* Continue. */ }
            }
            activeHarmonies.Clear();
            activeStats.Clear();
        }

        /// <summary>
        /// Re-applies runtime hibernation for any bundles saved in the loaded colony's GameComponent.
        /// Preserves persisted loop/patch counts whenever live re-application reports 0 (e.g. patches
        /// were already removed earlier in the same process session before reloading).
        /// </summary>
        public static void SyncFrozenStateForLoadedGame(
            List<FrozenBundleRecord> records,
            Dictionary<string, FrozenModStats> persistedStats = null)
        {
            ClearAllActiveFreezePatches();

            if (records == null || records.Count == 0)
                return;

            GameComponent_RimProfiler comp = Current.Game?.GetComponent<GameComponent_RimProfiler>();
            if (comp != null && comp.FrozenStats == null)
                comp.FrozenStats = new Dictionary<string, FrozenModStats>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < records.Count; i++)
            {
                FrozenBundleRecord rec = records[i];
                if (rec == null || string.IsNullOrEmpty(rec.RootPackageId))
                    continue;

                string blockReason;
                if (ModBundleResolver.IsHardBlockedByPackageId(rec.RootPackageId, out blockReason))
                    continue;

                ModFreezeBundle bundle = ModBundleResolver.BuildBundleFromPackageIds(rec.RootPackageId, rec.BundleName, rec.PackageIds);
                if (bundle.Assemblies.Count == 0 && bundle.PackageIds.Count == 0)
                    continue;

                string rootKey = ModBundleResolver.NormalizePackageId(rec.RootPackageId);
                FrozenModStats prev = FindStatsCaseInsensitive(persistedStats, rootKey)
                                      ?? FindStatsCaseInsensitive(comp?.FrozenStats, rootKey);

                HibernationResult res = ApplyRuntimeHibernation(bundle, rec.UnpatchTranspilers);

                int loops = res.LoopsFrozen > 0 ? res.LoopsFrozen : (prev != null ? prev.FrozenVoidLoops : 0);
                int patches = res.PatchesUnpatched > 0 ? res.PatchesUnpatched : (prev != null ? prev.SuppressedHarmonyPatches : 0);
                int transpilers = res.TranspilersUnpatched > 0 ? res.TranspilersUnpatched : (prev != null ? prev.SuppressedTranspilers : 0);
                string timestamp = !string.IsNullOrEmpty(prev?.FrozenTimestamp)
                    ? prev.FrozenTimestamp
                    : DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                res.LoopsFrozen = loops;
                res.PatchesUnpatched = patches;
                res.TranspilersUnpatched = transpilers;
                activeStats[rootKey] = res;

                if (comp != null)
                {
                    comp.FrozenStats[rootKey] = new FrozenModStats
                    {
                        FrozenVoidLoops = loops,
                        SuppressedHarmonyPatches = patches,
                        SuppressedTranspilers = transpilers,
                        FrozenTimestamp = timestamp,
                    };
                }

                Log.Message("[RimProfiler] Re-applied hibernation for saved bundle '" + rec.BundleName + "' (" + loops + " loops, " + patches + " patches).");
            }
        }

        private static FrozenModStats FindStatsCaseInsensitive(Dictionary<string, FrozenModStats> dict, string rootKey)
        {
            if (dict == null || string.IsNullOrEmpty(rootKey))
                return null;
            FrozenModStats found;
            if (dict.TryGetValue(rootKey, out found))
                return found;
            foreach (KeyValuePair<string, FrozenModStats> kv in dict)
            {
                if (string.Equals(ModBundleResolver.NormalizePackageId(kv.Key), rootKey, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }
    }
}
