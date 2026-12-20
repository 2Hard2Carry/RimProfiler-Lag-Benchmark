using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimProfiler.Freeze
{
    public sealed class WorldObjectBlockInfo
    {
        public WorldObject WorldObject;
        public string Label;
        public string TypeName;
        public int TileId;
        public bool IsCriticalVehicleOrCaravan;
    }

    public sealed class FreezePurgeOptions
    {
        public bool RemoveVehicles = true;
        public bool DestroyItemsBuildingsBlueprints = true;
        public bool RemoveBillsHediffsUnfinished = true;
        public bool UnpatchTranspilers = false;
    }

    public sealed class FreezeInspectionResult
    {
        public ModFreezeBundle Bundle;
        public List<WorldObjectBlockInfo> BlockingWorldObjects = new List<WorldObjectBlockInfo>();
        public List<Pawn> VehiclePawns = new List<Pawn>();
        public int TotalVehiclePassengers;
        public int SpawnedItemsWrecksBuildingsCount;
        public int BlueprintsAndFramesCount;
        public int MatchingBillCount;
        public int MatchingHediffCount;
        public int MatchingUnfinishedCount;
        public int AffectedMapCount;
        public int EstimatedRuntimeLoopMethods;
        public int MatchingHarmonyPatchCount;
        public int MatchingTranspilerCount;

        public bool HasBlockingWorldObjects => BlockingWorldObjects.Count > 0;
        public int TotalMapObjectsToDestroy => SpawnedItemsWrecksBuildingsCount + BlueprintsAndFramesCount;
    }

    public sealed class FreezePurgeSummary
    {
        public int VehiclesRemoved;
        public int VehiclesSkipped;
        public int PawnsEvacuated;
        public int CargoItemsDropped;
        public int MapThingsDestroyed;
        public int BillsRemoved;
        public int HediffsRemoved;
        public int UnfinishedRemoved;
        public List<string> SkippedVehicleWarnings = new List<string>();
    }

    /// <summary>
    /// Scans the active colony and world map for bundle content before freezing, blocks freezing
    /// if active vehicle caravans / aerial vehicles exist on the world map, and safely purges
    /// selected content categories while strictly protecting humanlike pawns and standard animals.
    /// </summary>
    public static class ModFreezeInspector
    {
        public static FreezeInspectionResult Inspect(ModFreezeBundle bundle)
        {
            var result = new FreezeInspectionResult { Bundle = bundle };
            if (bundle == null)
                return result;

            // 1. World Map safety check (block active VehicleCaravan, AerialVehicleInFlight, or bundle WorldObjects).
            try
            {
                List<WorldObject> worldObjects = Find.WorldObjects?.AllWorldObjects;
                if (worldObjects != null)
                {
                    for (int i = 0; i < worldObjects.Count; i++)
                    {
                        WorldObject wo = worldObjects[i];
                        if (wo == null || wo.Destroyed)
                            continue;

                        Type wt = wo.GetType();
                        bool fromBundleAsm = bundle.ContainsAssembly(wt.Assembly);
                        bool fromBundleDef = wo.def != null && bundle.ContainsMod(wo.def.modContentPack);
                        bool isVehicleWorldObj = wt.Name.IndexOf("VehicleCaravan", StringComparison.OrdinalIgnoreCase) >= 0
                                                 || wt.Name.IndexOf("AerialVehicle", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (fromBundleAsm || (fromBundleDef && isVehicleWorldObj))
                        {
                            result.BlockingWorldObjects.Add(new WorldObjectBlockInfo
                            {
                                WorldObject = wo,
                                Label = SafeWorldObjectLabel(wo),
                                TypeName = wt.Name,
                                TileId = SafeWorldTileId(wo),
                                IsCriticalVehicleOrCaravan = isVehicleWorldObj,
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Error scanning WorldObjects for freeze bundle '" + bundle.BundleDisplayName + "': " + ex.Message);
            }

            // 2. Scan all loaded maps.
            List<Map> maps = Find.Maps;
            var countedPawns = new HashSet<Pawn>();
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    if (map == null || map.listerThings == null)
                        continue;

                    bool mapTouched = false;
                    List<Thing> things = map.listerThings.AllThings;
                    if (things != null)
                    {
                        for (int i = 0; i < things.Count; i++)
                        {
                            Thing t = things[i];
                            if (t == null || t.Destroyed)
                                continue;

                            Pawn pawn = t as Pawn;
                            if (pawn != null)
                            {
                                if (VehicleEvacuator.IsBundleVehiclePawn(pawn, bundle))
                                {
                                    result.VehiclePawns.Add(pawn);
                                    result.TotalVehiclePassengers += VehicleEvacuator.GetPawnsInsideVehicle(pawn).Count;
                                    mapTouched = true;
                                }
                                else if (countedPawns.Add(pawn))
                                {
                                    result.MatchingHediffCount += CountMatchingHediffs(pawn, bundle);
                                }
                                continue;
                            }

                            if (t is UnfinishedThing uft)
                            {
                                if (IsUnfinishedFromBundle(uft, bundle))
                                {
                                    result.MatchingUnfinishedCount++;
                                    mapTouched = true;
                                }
                                continue;
                            }

                            if (IsBlueprintOrFrame(t))
                            {
                                if (IsBlueprintOrFrameFromBundle(t, bundle))
                                {
                                    result.BlueprintsAndFramesCount++;
                                    mapTouched = true;
                                }
                                continue;
                            }

                            if (IsBundleThingOrMinified(t, bundle))
                            {
                                result.SpawnedItemsWrecksBuildingsCount++;
                                mapTouched = true;
                            }

                            IBillGiver billGiver = t as IBillGiver;
                            if (billGiver != null)
                                result.MatchingBillCount += CountMatchingBills(billGiver, bundle);
                        }
                    }

                    if (mapTouched)
                        result.AffectedMapCount++;
                }
            }

            // 3. Also count matching Hediffs on living world pawns (caravans / off-map colonists).
            try
            {
                List<Pawn> worldPawns = Find.WorldPawns?.AllPawnsAlive;
                if (worldPawns != null)
                {
                    for (int i = 0; i < worldPawns.Count; i++)
                    {
                        Pawn p = worldPawns[i];
                        if (p != null && !p.Destroyed && countedPawns.Add(p))
                            result.MatchingHediffCount += CountMatchingHediffs(p, bundle);
                    }
                }
            }
            catch
            {
                // Ignore world pawn read errors.
            }

            // 4. Estimate runtime loop targets & Harmony patches owned by the bundle.
            result.EstimatedRuntimeLoopMethods = ModHibernationEngine.FindHibernateTargetMethods(bundle).Count;
            ModHibernationEngine.CountMatchingHarmonyPatches(bundle, out result.MatchingHarmonyPatchCount, out result.MatchingTranspilerCount);

            return result;
        }

        public static FreezePurgeSummary PurgeMapAndPawnContent(ModFreezeBundle bundle, FreezePurgeOptions options)
        {
            var summary = new FreezePurgeSummary();
            if (bundle == null || options == null)
                return summary;

            List<Map> maps = Find.Maps;
            var processedPawns = new HashSet<Pawn>();

            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    if (map == null || map.listerThings == null || map.listerThings.AllThings == null)
                        continue;

                    // Snapshot lists first so destroying things never invalidates enumeration.
                    var allSnapshot = new List<Thing>(map.listerThings.AllThings);
                    var vehicles = new List<Pawn>();
                    var thingsToDestroy = new List<Thing>();
                    var unfinishedToDestroy = new List<UnfinishedThing>();

                    for (int i = 0; i < allSnapshot.Count; i++)
                    {
                        Thing t = allSnapshot[i];
                        if (t == null || t.Destroyed)
                            continue;

                        Pawn pawn = t as Pawn;
                        if (pawn != null)
                        {
                            if (VehicleEvacuator.IsBundleVehiclePawn(pawn, bundle))
                                vehicles.Add(pawn);
                            else
                                processedPawns.Add(pawn);
                            continue;
                        }

                        if (options.RemoveBillsHediffsUnfinished)
                        {
                            IBillGiver billGiver = t as IBillGiver;
                            if (billGiver != null)
                                summary.BillsRemoved += RemoveMatchingBills(billGiver, bundle);

                            if (t is UnfinishedThing uft && IsUnfinishedFromBundle(uft, bundle))
                            {
                                unfinishedToDestroy.Add(uft);
                                continue;
                            }
                        }

                        if (options.DestroyItemsBuildingsBlueprints)
                        {
                            if (IsBlueprintOrFrame(t))
                            {
                                if (IsBlueprintOrFrameFromBundle(t, bundle))
                                    thingsToDestroy.Add(t);
                                continue;
                            }
                            if (IsBundleThingOrMinified(t, bundle))
                                thingsToDestroy.Add(t);
                        }
                    }

                    // 1. Evacuate and destroy matching VehiclePawns first (strict colonist protection).
                    if (options.RemoveVehicles)
                    {
                        for (int i = 0; i < vehicles.Count; i++)
                        {
                            Pawn v = vehicles[i];
                            if (v == null || v.Destroyed)
                                continue;

                            int evac;
                            int dropped;
                            string failReason;
                            if (VehicleEvacuator.TryEvacuateAndDestroyVehicle(v, map, out evac, out dropped, out failReason))
                            {
                                summary.VehiclesRemoved++;
                                summary.PawnsEvacuated += evac;
                                summary.CargoItemsDropped += dropped;
                            }
                            else
                            {
                                summary.VehiclesSkipped++;
                                summary.PawnsEvacuated += evac;
                                summary.CargoItemsDropped += dropped;
                                if (!string.IsNullOrEmpty(failReason))
                                {
                                    summary.SkippedVehicleWarnings.Add(failReason);
                                    Log.Warning("[RimProfiler] " + failReason);
                                }
                            }
                        }
                    }

                    // 2. Destroy unfinished things matching the bundle.
                    if (options.RemoveBillsHediffsUnfinished)
                    {
                        for (int i = 0; i < unfinishedToDestroy.Count; i++)
                        {
                            UnfinishedThing uft = unfinishedToDestroy[i];
                            if (uft == null || uft.Destroyed)
                                continue;
                            try
                            {
                                uft.Destroy(DestroyMode.Vanish);
                                summary.UnfinishedRemoved++;
                            }
                            catch (Exception ex)
                            {
                                Log.Warning("[RimProfiler] Could not destroy unfinished thing '" + uft.LabelShort + "': " + ex.Message);
                            }
                        }
                    }

                    // 3. Destroy matching items, wrecks, buildings, minified things, blueprints, and frames.
                    if (options.DestroyItemsBuildingsBlueprints)
                    {
                        for (int i = 0; i < thingsToDestroy.Count; i++)
                        {
                            Thing t = thingsToDestroy[i];
                            if (t == null || t.Destroyed)
                                continue;

                            // Drop any contained items/pawns from bundle container buildings before removing the building.
                            TryDropHeldContentsIfContainer(t, map);

                            try
                            {
                                t.Destroy(DestroyMode.Vanish);
                                summary.MapThingsDestroyed++;
                            }
                            catch (Exception ex)
                            {
                                Log.Warning("[RimProfiler] Could not destroy thing '" + SafeThingLabel(t) + "': " + ex.Message);
                            }
                        }
                    }
                }
            }

            // 4. Remove matching Hediffs across all map pawns and living world pawns.
            if (options.RemoveBillsHediffsUnfinished)
            {
                try
                {
                    List<Pawn> worldPawns = Find.WorldPawns?.AllPawnsAlive;
                    if (worldPawns != null)
                    {
                        for (int i = 0; i < worldPawns.Count; i++)
                        {
                            Pawn p = worldPawns[i];
                            if (p != null && !p.Destroyed)
                                processedPawns.Add(p);
                        }
                    }
                }
                catch
                {
                    // Ignore.
                }

                foreach (Pawn pawn in processedPawns)
                    summary.HediffsRemoved += RemoveMatchingHediffs(pawn, bundle);
            }

            return summary;
        }

        private static bool IsBundleThingOrMinified(Thing t, ModFreezeBundle bundle)
        {
            if (t == null || t is Pawn || t is UnfinishedThing || IsBlueprintOrFrame(t))
                return false;

            if (t is MinifiedThing minified)
            {
                Thing inner = minified.InnerThing;
                if (inner != null && (bundle.ContainsMod(inner.def?.modContentPack) || bundle.ContainsAssembly(inner.GetType().Assembly)))
                    return true;
            }

            if (t.def != null && bundle.ContainsMod(t.def.modContentPack))
                return true;

            if (bundle.ContainsAssembly(t.GetType().Assembly))
                return true;

            return false;
        }

        internal static bool IsBlueprintOrFrame(Thing t)
        {
            return t != null && (t is Blueprint || t is Frame || (t.def != null && t.def.entityDefToBuild != null));
        }

        /// <summary>
        /// Strict ownership check for blueprints and frames: ownership comes EXCLUSIVELY from
        /// thing.def.entityDefToBuild.modContentPack.PackageId (never thing.def.modContentPack,
        /// never null, and never ludeon.rimworld or any official DLC).
        /// </summary>
        internal static bool IsBlueprintOrFrameFromBundle(Thing t, ModFreezeBundle bundle)
        {
            if (t == null || bundle == null || t.def == null)
                return false;

            BuildableDef buildTarget = t.def.entityDefToBuild;
            if (buildTarget == null)
                return false;

            ModContentPack ownerMod = buildTarget.modContentPack;
            if (ownerMod == null || ownerMod.IsCoreMod || ownerMod.IsOfficialMod)
                return false;

            string pkgId = ownerMod.PackageId;
            if (string.IsNullOrEmpty(pkgId))
                return false;

            string norm = ModBundleResolver.NormalizePackageId(pkgId);
            if (string.IsNullOrEmpty(norm)
                || norm == "ludeon.rimworld"
                || norm.StartsWith("ludeon.rimworld.", StringComparison.Ordinal))
            {
                return false;
            }

            return bundle.ContainsPackageId(pkgId) || bundle.ContainsPackageId(ownerMod.PackageIdPlayerFacing);
        }

        private static bool IsUnfinishedFromBundle(UnfinishedThing uft, ModFreezeBundle bundle)
        {
            if (uft == null) return false;
            if (uft.def != null && bundle.ContainsMod(uft.def.modContentPack))
                return true;
            if (uft.Recipe != null && bundle.ContainsMod(uft.Recipe.modContentPack))
                return true;
            return false;
        }

        private static int CountMatchingBills(IBillGiver giver, ModFreezeBundle bundle)
        {
            if (giver?.BillStack == null) return 0;
            int count = 0;
            try
            {
                List<Bill> bills = giver.BillStack.Bills;
                if (bills == null) return 0;
                for (int i = 0; i < bills.Count; i++)
                {
                    Bill b = bills[i];
                    if (b != null && b.recipe != null && bundle.ContainsMod(b.recipe.modContentPack))
                        count++;
                }
            }
            catch
            {
                // Ignore.
            }
            return count;
        }

        private static int RemoveMatchingBills(IBillGiver giver, ModFreezeBundle bundle)
        {
            if (giver?.BillStack == null) return 0;
            int removed = 0;
            try
            {
                List<Bill> bills = giver.BillStack.Bills;
                if (bills == null) return 0;
                for (int i = bills.Count - 1; i >= 0; i--)
                {
                    Bill b = bills[i];
                    if (b != null && b.recipe != null && bundle.ContainsMod(b.recipe.modContentPack))
                    {
                        giver.BillStack.Delete(b);
                        removed++;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Error while removing matching bills: " + ex.Message);
            }
            return removed;
        }

        private static int CountMatchingHediffs(Pawn pawn, ModFreezeBundle bundle)
        {
            if (pawn?.health?.hediffSet?.hediffs == null) return 0;
            int count = 0;
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff h = hediffs[i];
                if (h != null && h.def != null && bundle.ContainsMod(h.def.modContentPack))
                    count++;
            }
            return count;
        }

        private static int RemoveMatchingHediffs(Pawn pawn, ModFreezeBundle bundle)
        {
            if (pawn?.health?.hediffSet?.hediffs == null) return 0;
            int removed = 0;
            var toRemove = new List<Hediff>();
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff h = hediffs[i];
                if (h != null && h.def != null && bundle.ContainsMod(h.def.modContentPack))
                    toRemove.Add(h);
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                try
                {
                    pawn.health.RemoveHediff(toRemove[i]);
                    removed++;
                }
                catch (Exception ex)
                {
                    Log.Warning("[RimProfiler] Could not remove Hediff '" + toRemove[i].Label + "' from pawn '" + SafeThingLabel(pawn) + "': " + ex.Message);
                }
            }
            return removed;
        }

        private static void TryDropHeldContentsIfContainer(Thing thing, Map map)
        {
            if (thing == null || map == null || thing is MinifiedThing)
                return;

            IThingHolder holder = thing as IThingHolder;
            if (holder == null)
                return;

            try
            {
                ThingOwner inner = holder.GetDirectlyHeldThings();
                if (inner != null && inner.Count > 0)
                {
                    IntVec3 cell = thing.Position.IsValid && thing.Position.InBounds(map) ? thing.Position : map.Center;
                    inner.TryDropAll(cell, map, ThingPlaceMode.Near);
                }
            }
            catch
            {
                // Non-fatal container drop attempt.
            }
        }

        private static string SafeWorldObjectLabel(WorldObject wo)
        {
            try { return !string.IsNullOrEmpty(wo.LabelCap) ? wo.LabelCap : wo.GetType().Name; }
            catch { return wo?.GetType().Name ?? "WorldObject"; }
        }

        private static int SafeWorldTileId(WorldObject wo)
        {
            try { return wo.Tile.tileId; }
            catch { return -1; }
        }

        private static string SafeThingLabel(Thing thing)
        {
            try { return thing.LabelShortCap; }
            catch { return thing?.GetType().Name ?? "?"; }
        }
    }
}
