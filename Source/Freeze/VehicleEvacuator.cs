using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Verse;

namespace RimProfiler.Freeze
{
    /// <summary>
    /// Reflection-only helper for detecting, inspecting, evacuating, and safely removing
    /// VehiclePawn (or any non-humanlike Pawn subclass declared by a target freeze bundle).
    /// Zero hard compile-time dependency on Vehicles.dll or SmashTools.dll.
    /// </summary>
    public static class VehicleEvacuator
    {
        private sealed class VehicleTypeCache
        {
            public PropertyInfo PropAllPawnsAboard;
            public PropertyInfo PropAllColonistsAboard;
            public PropertyInfo PropAllInventoryPawns;
            public PropertyInfo PropHandlers;
            public FieldInfo FieldHandlers;
            public MethodInfo MethodDisembarkAll;
            public MethodInfo MethodDisembarkAllFromInventory;
            public MethodInfo MethodDisembarkPawn;
            public MethodInfo MethodRecachePawnCount;
            public MethodInfo MethodRecacheInventoryPawns;
        }

        private sealed class HandlerTypeCache
        {
            public FieldInfo FieldThingOwner;
            public PropertyInfo PropThingOwner;
        }

        private static readonly Dictionary<Type, VehicleTypeCache> vehicleCache = new Dictionary<Type, VehicleTypeCache>();
        private static readonly Dictionary<Type, HandlerTypeCache> handlerCache = new Dictionary<Type, HandlerTypeCache>();

        /// <summary>
        /// Returns true ONLY for non-humanlike Pawn subclasses belonging to the target freeze bundle
        /// (e.g., Vehicles.VehiclePawn). Standard colonists and vanilla animals always return false.
        /// </summary>
        public static bool IsBundleVehiclePawn(Pawn pawn, ModFreezeBundle bundle)
        {
            if (pawn == null || pawn.Destroyed || bundle == null)
                return false;

            // Strict protection: never treat humanlike colonists, slaves, prisoners, or guests as removable vehicles.
            try
            {
                if (pawn.RaceProps != null && pawn.RaceProps.Humanlike)
                    return false;
            }
            catch
            {
                return false;
            }

            Type pawnType = pawn.GetType();
            if (pawnType == typeof(Pawn))
                return false;

            if (bundle.ContainsAssembly(pawnType.Assembly))
                return true;

            if (string.Equals(pawnType.Name, "VehiclePawn", StringComparison.Ordinal)
                && pawn.def != null
                && bundle.ContainsMod(pawn.def.modContentPack))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Collects all pawns currently held inside a vehicle (handlers/seats, cached aboard lists,
        /// and inventory innerContainer) without modifying game state.
        /// </summary>
        public static List<Pawn> GetPawnsInsideVehicle(Pawn vehicle)
        {
            var result = new List<Pawn>();
            if (vehicle == null)
                return result;

            var seen = new HashSet<Pawn> { vehicle };
            VehicleTypeCache vc = GetVehicleCache(vehicle.GetType());

            CollectPawnsFromMember(vc.PropAllPawnsAboard, vehicle, seen, result);
            CollectPawnsFromMember(vc.PropAllColonistsAboard, vehicle, seen, result);
            CollectPawnsFromMember(vc.PropAllInventoryPawns, vehicle, seen, result);

            IEnumerable handlers = GetHandlersEnumerable(vehicle, vc);
            if (handlers != null)
            {
                foreach (object handler in handlers)
                {
                    ThingOwner owner = GetHandlerThingOwner(handler);
                    CollectPawnsFromThingOwner(owner, seen, result);
                }
            }

            try
            {
                if (vehicle.inventory != null && vehicle.inventory.innerContainer != null)
                    CollectPawnsFromThingOwner(vehicle.inventory.innerContainer, seen, result);
            }
            catch
            {
                // Ignore broken inventory container reads.
            }

            return result;
        }

        /// <summary>
        /// Evacuates all passengers and cargo from a bundle vehicle onto its map cell, verifies zero
        /// living passengers remain inside, and only then calls Destroy(DestroyMode.Vanish).
        /// </summary>
        public static bool TryEvacuateAndDestroyVehicle(
            Pawn vehicle,
            Map fallbackMap,
            out int evacuatedPawns,
            out int droppedItems,
            out string failureReason)
        {
            evacuatedPawns = 0;
            droppedItems = 0;
            failureReason = null;

            if (vehicle == null || vehicle.Destroyed)
                return true;

            Map targetMap = vehicle.Map ?? fallbackMap;
            IntVec3 dropCell = vehicle.Position;
            if (targetMap == null)
            {
                failureReason = "Vehicle '" + SafeLabel(vehicle) + "' has no valid map for safe evacuation.";
                return false;
            }
            if (!dropCell.IsValid || !dropCell.InBounds(targetMap))
                dropCell = targetMap.Center;

            VehicleTypeCache vc = GetVehicleCache(vehicle.GetType());
            List<Pawn> snapshot = GetPawnsInsideVehicle(vehicle);

            // Track living humanlike/colonist pawns so we can verify none were lost during evacuation.
            var criticalPawns = new List<Pawn>();
            for (int i = 0; i < snapshot.Count; i++)
            {
                Pawn p = snapshot[i];
                if (p != null && !p.Dead && !p.Destroyed && IsHumanlikeSafe(p))
                    criticalPawns.Add(p);
            }

            // 1. Invoke native VehiclePawn disembark methods via Reflection.
            InvokeSafe(vc.MethodDisembarkAll, vehicle);
            InvokeSafe(vc.MethodDisembarkAllFromInventory, vehicle);

            // 2. Fallback: explicitly drain every handler ThingOwner.
            IEnumerable handlers = GetHandlersEnumerable(vehicle, vc);
            if (handlers != null)
            {
                var toMove = new List<Pawn>();
                foreach (object handler in handlers)
                {
                    ThingOwner owner = GetHandlerThingOwner(handler);
                    if (owner == null) continue;

                    toMove.Clear();
                    try
                    {
                        for (int i = 0; i < owner.Count; i++)
                        {
                            Pawn p = owner[i] as Pawn;
                            if (p != null && p != vehicle)
                                toMove.Add(p);
                        }
                    }
                    catch
                    {
                        continue;
                    }

                    for (int i = 0; i < toMove.Count; i++)
                    {
                        Pawn p = toMove[i];
                        if (ForceExtractAndPlacePawn(p, owner, targetMap, dropCell))
                            evacuatedPawns++;
                    }
                }
            }

            // 3. Fallback for any remaining pawn from the initial snapshot that is still not spawned.
            for (int i = 0; i < snapshot.Count; i++)
            {
                Pawn p = snapshot[i];
                if (p == null || p.Destroyed || p.Dead || p.Spawned)
                    continue;

                if (vc.MethodDisembarkPawn != null)
                {
                    try { vc.MethodDisembarkPawn.Invoke(vehicle, new object[] { p }); }
                    catch { /* Fallback below. */ }
                }

                if (!p.Spawned)
                {
                    ThingOwner holderOwner = null;
                    try
                    {
                        if (p.holdingOwner != null)
                            holderOwner = p.holdingOwner;
                    }
                    catch
                    {
                        holderOwner = null;
                    }

                    if (ForceExtractAndPlacePawn(p, holderOwner, targetMap, dropCell))
                        evacuatedPawns++;
                }
            }

            // 4. Drop all carried cargo/inventory safely on the ground.
            try
            {
                if (vehicle.inventory != null && vehicle.inventory.innerContainer != null && vehicle.inventory.innerContainer.Count > 0)
                {
                    int beforeCount = vehicle.inventory.innerContainer.Count;
                    vehicle.inventory.innerContainer.TryDropAll(dropCell, targetMap, ThingPlaceMode.Near);
                    droppedItems = Math.Max(0, beforeCount - vehicle.inventory.innerContainer.Count);

                    // Second pass if any pawn/thing remained in innerContainer.
                    if (vehicle.inventory.innerContainer.Count > 0)
                    {
                        var leftovers = new List<Thing>();
                        for (int i = 0; i < vehicle.inventory.innerContainer.Count; i++)
                            leftovers.Add(vehicle.inventory.innerContainer[i]);

                        for (int i = 0; i < leftovers.Count; i++)
                        {
                            Thing t = leftovers[i];
                            if (t == null) continue;
                            Thing dropped;
                            if (vehicle.inventory.innerContainer.TryDrop(t, dropCell, targetMap, ThingPlaceMode.Near, out dropped))
                                droppedItems++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Error while dropping inventory from vehicle '" + SafeLabel(vehicle) + "': " + ex.Message);
            }

            // 5. Refresh VehiclePawn cached lists if available.
            InvokeSafe(vc.MethodRecachePawnCount, vehicle);
            InvokeSafe(vc.MethodRecacheInventoryPawns, vehicle);

            // Count snapshot pawns that are now safely spawned (e.g., via DisembarkAll).
            int spawnedFromSnapshot = 0;
            for (int i = 0; i < snapshot.Count; i++)
            {
                Pawn p = snapshot[i];
                if (p != null && !p.Destroyed && p.Spawned)
                    spawnedFromSnapshot++;
            }
            if (spawnedFromSnapshot > evacuatedPawns)
                evacuatedPawns = spawnedFromSnapshot;

            // 6. STRICT VERIFICATION: Never destroy a vehicle if any living passenger or humanlike remains inside.
            List<Pawn> remaining = GetPawnsInsideVehicle(vehicle);
            for (int i = 0; i < remaining.Count; i++)
            {
                Pawn rem = remaining[i];
                if (rem != null && !rem.Destroyed && (!rem.Dead || IsHumanlikeSafe(rem)))
                {
                    failureReason = "Refused to destroy vehicle '" + SafeLabel(vehicle) + "': pawn '" + SafeLabel(rem) + "' could not be confirmed disembarked.";
                    return false;
                }
            }

            for (int i = 0; i < criticalPawns.Count; i++)
            {
                Pawn cp = criticalPawns[i];
                if (cp == null || cp.Destroyed)
                {
                    failureReason = "Refused to destroy vehicle '" + SafeLabel(vehicle) + "': humanlike pawn state became invalid during evacuation.";
                    return false;
                }
                if (!cp.Spawned && IsHeldByVehicle(cp, vehicle, vc))
                {
                    failureReason = "Refused to destroy vehicle '" + SafeLabel(vehicle) + "': colonist/humanlike '" + SafeLabel(cp) + "' is still unspawned inside the vehicle.";
                    return false;
                }
                if (!cp.Spawned)
                {
                    failureReason = "Refused to destroy vehicle '" + SafeLabel(vehicle) + "': colonist/humanlike '" + SafeLabel(cp) + "' could not be placed on the map.";
                    return false;
                }
            }

            // 7. Also verify no humanlike pawns are sitting inside vehicle.inventory.innerContainer.
            try
            {
                if (vehicle.inventory != null && vehicle.inventory.innerContainer != null)
                {
                    for (int i = 0; i < vehicle.inventory.innerContainer.Count; i++)
                    {
                        Pawn invPawn = vehicle.inventory.innerContainer[i] as Pawn;
                        if (invPawn != null && !invPawn.Destroyed && (!invPawn.Dead || IsHumanlikeSafe(invPawn)))
                        {
                            failureReason = "Refused to destroy vehicle '" + SafeLabel(vehicle) + "': pawn '" + SafeLabel(invPawn) + "' remains in vehicle inventory.";
                            return false;
                        }
                    }
                }
            }
            catch
            {
                failureReason = "Refused to destroy vehicle '" + SafeLabel(vehicle) + "': failed to verify empty inventory container.";
                return false;
            }

            // 8. Safe to destroy.
            try
            {
                vehicle.Destroy(DestroyMode.Vanish);
                return true;
            }
            catch (Exception ex)
            {
                failureReason = "Destroy failed for vehicle '" + SafeLabel(vehicle) + "': " + ex.Message;
                return false;
            }
        }

        private static bool ForceExtractAndPlacePawn(Pawn pawn, ThingOwner owner, Map map, IntVec3 cell)
        {
            if (pawn == null || pawn.Destroyed)
                return false;

            try
            {
                if (owner != null && owner.Contains(pawn))
                {
                    Thing dropped;
                    if (owner.TryDrop(pawn, cell, map, ThingPlaceMode.Near, out dropped))
                        return true;
                    owner.Remove(pawn);
                }
            }
            catch
            {
                try { owner?.Remove(pawn); }
                catch { /* Try direct placement below. */ }
            }

            try
            {
                if (!pawn.Spawned)
                {
                    if (GenPlace.TryPlaceThing(pawn, cell, map, ThingPlaceMode.Near))
                        return true;
                    IntVec3 spawnCell = CellFinder.StandableCellNear(cell, map, 6f);
                    if (!spawnCell.IsValid) spawnCell = cell;
                    GenSpawn.Spawn(pawn, spawnCell, map);
                    return pawn.Spawned;
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Failed to place evacuated pawn '" + SafeLabel(pawn) + "': " + ex.Message);
                return false;
            }
        }

        private static bool IsHeldByVehicle(Pawn pawn, Pawn vehicle, VehicleTypeCache vc)
        {
            try
            {
                IThingHolder holder = pawn.ParentHolder;
                int depth = 0;
                while (holder != null && depth < 6)
                {
                    if (ReferenceEquals(holder, vehicle))
                        return true;
                    holder = holder.ParentHolder;
                    depth++;
                }
            }
            catch
            {
                // Continue checking handler owners below.
            }

            IEnumerable handlers = GetHandlersEnumerable(vehicle, vc);
            if (handlers != null)
            {
                foreach (object handler in handlers)
                {
                    ThingOwner owner = GetHandlerThingOwner(handler);
                    try
                    {
                        if (owner != null && owner.Contains(pawn))
                            return true;
                    }
                    catch
                    {
                        // Ignore.
                    }
                }
            }

            return false;
        }

        private static bool IsHumanlikeSafe(Pawn pawn)
        {
            try
            {
                return pawn != null && pawn.RaceProps != null && pawn.RaceProps.Humanlike;
            }
            catch
            {
                return true; // Fail safe: protect the pawn when uncertain.
            }
        }

        private static void CollectPawnsFromMember(PropertyInfo prop, object instance, HashSet<Pawn> seen, List<Pawn> result)
        {
            if (prop == null)
                return;
            try
            {
                IEnumerable seq = prop.GetValue(instance, null) as IEnumerable;
                if (seq == null) return;
                foreach (object item in seq)
                {
                    Pawn p = item as Pawn;
                    if (p != null && seen.Add(p))
                        result.Add(p);
                }
            }
            catch
            {
                // Ignore getter errors on unusual subclasses.
            }
        }

        private static void CollectPawnsFromThingOwner(ThingOwner owner, HashSet<Pawn> seen, List<Pawn> result)
        {
            if (owner == null)
                return;
            try
            {
                for (int i = 0; i < owner.Count; i++)
                {
                    Pawn p = owner[i] as Pawn;
                    if (p != null && seen.Add(p))
                        result.Add(p);
                }
            }
            catch
            {
                // Ignore container errors.
            }
        }

        private static IEnumerable GetHandlersEnumerable(Pawn vehicle, VehicleTypeCache vc)
        {
            try
            {
                if (vc.PropHandlers != null)
                    return vc.PropHandlers.GetValue(vehicle, null) as IEnumerable;
                if (vc.FieldHandlers != null)
                    return vc.FieldHandlers.GetValue(vehicle) as IEnumerable;
            }
            catch
            {
                // Ignore.
            }
            return null;
        }

        private static ThingOwner GetHandlerThingOwner(object handler)
        {
            if (handler == null)
                return null;

            Type t = handler.GetType();
            HandlerTypeCache hc;
            if (!handlerCache.TryGetValue(t, out hc))
            {
                hc = new HandlerTypeCache
                {
                    FieldThingOwner = t.GetField("thingOwner", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
                    PropThingOwner = t.GetProperty("ThingOwner", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                                     ?? t.GetProperty("thingOwner", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
                };
                handlerCache[t] = hc;
            }

            try
            {
                if (hc.FieldThingOwner != null)
                    return hc.FieldThingOwner.GetValue(handler) as ThingOwner;
                if (hc.PropThingOwner != null)
                    return hc.PropThingOwner.GetValue(handler, null) as ThingOwner;
            }
            catch
            {
                // Ignore.
            }
            return null;
        }

        private static VehicleTypeCache GetVehicleCache(Type type)
        {
            VehicleTypeCache vc;
            if (vehicleCache.TryGetValue(type, out vc))
                return vc;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            vc = new VehicleTypeCache
            {
                PropAllPawnsAboard = FindProperty(type, "AllPawnsAboard", flags),
                PropAllColonistsAboard = FindProperty(type, "AllColonistsAboard", flags),
                PropAllInventoryPawns = FindProperty(type, "AllInventoryPawns", flags),
                PropHandlers = FindProperty(type, "Handlers", flags),
                FieldHandlers = FindField(type, "handlers", flags),
                MethodDisembarkAll = FindZeroArgMethod(type, "DisembarkAll", flags),
                MethodDisembarkAllFromInventory = FindZeroArgMethod(type, "DisembarkAllFromInventory", flags),
                MethodDisembarkPawn = FindSingleParamMethod(type, "DisembarkPawn", typeof(Pawn), flags),
                MethodRecachePawnCount = FindZeroArgMethod(type, "RecachePawnCount", flags),
                MethodRecacheInventoryPawns = FindZeroArgMethod(type, "RecacheInventoryPawns", flags),
            };
            vehicleCache[type] = vc;
            return vc;
        }

        private static PropertyInfo FindProperty(Type t, string name, BindingFlags flags)
        {
            Type cur = t;
            while (cur != null && cur != typeof(object))
            {
                PropertyInfo p = cur.GetProperty(name, flags | BindingFlags.DeclaredOnly);
                if (p != null) return p;
                cur = cur.BaseType;
            }
            return null;
        }

        private static FieldInfo FindField(Type t, string name, BindingFlags flags)
        {
            Type cur = t;
            while (cur != null && cur != typeof(object))
            {
                FieldInfo f = cur.GetField(name, flags | BindingFlags.DeclaredOnly);
                if (f != null) return f;
                cur = cur.BaseType;
            }
            return null;
        }

        private static MethodInfo FindZeroArgMethod(Type t, string name, BindingFlags flags)
        {
            Type cur = t;
            while (cur != null && cur != typeof(object))
            {
                MethodInfo m = cur.GetMethod(name, flags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (m != null) return m;
                cur = cur.BaseType;
            }
            return null;
        }

        private static MethodInfo FindSingleParamMethod(Type t, string name, Type paramType, BindingFlags flags)
        {
            Type cur = t;
            while (cur != null && cur != typeof(object))
            {
                MethodInfo m = cur.GetMethod(name, flags | BindingFlags.DeclaredOnly, null, new[] { paramType }, null);
                if (m != null) return m;
                cur = cur.BaseType;
            }
            return null;
        }

        private static void InvokeSafe(MethodInfo method, object target)
        {
            if (method == null)
                return;
            try
            {
                method.Invoke(target, null);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Reflection call " + method.Name + " failed: " + (ex.InnerException?.Message ?? ex.Message));
            }
        }

        private static string SafeLabel(Thing thing)
        {
            try { return thing.LabelShortCap; }
            catch { return thing?.GetType().Name ?? "?"; }
        }
    }
}
