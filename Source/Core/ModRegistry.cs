using System;
using System.Collections.Generic;
using System.Reflection;
using Verse;

namespace RimProfiler.Core
{
    /// <summary>
    /// Maps assemblies and Harmony owners to running mods. Built on demand when a benchmark starts
    /// (never at game startup), so every mod is resolved regardless of load order.
    /// </summary>
    public static class ModRegistry
    {
        public const string SharedBucketKey = "__shared_transpilers__";
        public const string SharedBucketName = "Transpiled / Shared Bottlenecks";

        private static readonly List<ModInfo> mods = new List<ModInfo>();
        private static readonly Dictionary<string, ModInfo> byKey = new Dictionary<string, ModInfo>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<Assembly, ModContentPack> assemblyToMod = new Dictionary<Assembly, ModContentPack>();

        public static IReadOnlyList<ModInfo> Mods => mods;

        public static Assembly SelfAssembly => typeof(ModRegistry).Assembly;

        public static void Build()
        {
            mods.Clear();
            byKey.Clear();
            assemblyToMod.Clear();

            List<ModContentPack> running = LoadedModManager.RunningModsListForReading;
            for (int i = 0; i < running.Count; i++)
            {
                ModContentPack mod = running[i];
                if (mod?.assemblies?.loadedAssemblies == null)
                    continue;
                foreach (Assembly asm in mod.assemblies.loadedAssemblies)
                {
                    if (asm != null && !assemblyToMod.ContainsKey(asm))
                        assemblyToMod[asm] = mod;
                }
            }
        }

        public static void Clear()
        {
            mods.Clear();
            byKey.Clear();
            assemblyToMod.Clear();
        }

        public static ModContentPack ModOf(Assembly asm)
        {
            if (asm == null) return null;
            ModContentPack mod;
            return assemblyToMod.TryGetValue(asm, out mod) ? mod : null;
        }

        /// <summary>Player-facing package id, lower-cased (no "_steam" duplicate suffix).</summary>
        public static string NormalizedPackageId(ModContentPack mod)
        {
            if (mod == null) return string.Empty;
            string id = mod.PackageIdPlayerFacing;
            if (string.IsNullOrEmpty(id)) id = mod.PackageId ?? string.Empty;
            return id.ToLowerInvariant();
        }

        public static bool IsSelf(ModContentPack mod)
        {
            if (mod == null) return false;
            if (string.Equals(NormalizedPackageId(mod), RimProfilerMod.PackageId, StringComparison.OrdinalIgnoreCase))
                return true;
            return mod.assemblies?.loadedAssemblies != null && mod.assemblies.loadedAssemblies.Contains(SelfAssembly);
        }

        /// <summary>Core and official DLCs are never profiled as "mods".</summary>
        public static bool IsOfficial(ModContentPack mod)
        {
            return mod != null && (mod.IsOfficialMod || mod.IsCoreMod);
        }

        public static ModInfo ForMod(ModContentPack mod)
        {
            string pid = NormalizedPackageId(mod);
            return GetOrAdd("mod:" + pid, pid, mod.Name, false);
        }

        /// <summary>Resolves a Harmony patch to a mod via its declaring assembly; falls back to matching PackageId or raw Harmony owner id.</summary>
        public static ModInfo ForPatch(Assembly patchAssembly, string harmonyOwner)
        {
            ModContentPack mod = ModOf(patchAssembly);
            if (mod != null)
                return ForMod(mod);

            if (!string.IsNullOrEmpty(harmonyOwner))
            {
                List<ModContentPack> running = LoadedModManager.RunningModsListForReading;
                for (int i = 0; i < running.Count; i++)
                {
                    ModContentPack candidate = running[i];
                    if (candidate != null && string.Equals(NormalizedPackageId(candidate), harmonyOwner, StringComparison.OrdinalIgnoreCase))
                        return ForMod(candidate);
                }
            }

            string owner = string.IsNullOrEmpty(harmonyOwner) ? (patchAssembly?.GetName().Name ?? "unknown") : harmonyOwner;
            string asmName = patchAssembly?.GetName().Name ?? "?";
            return GetOrAdd("owner:" + owner, owner.ToLowerInvariant(), owner + " [" + asmName + "]", false);
        }

        public static ModInfo SharedBucket()
        {
            return GetOrAdd(SharedBucketKey, SharedBucketKey, SharedBucketName, true);
        }

        private static ModInfo GetOrAdd(string key, string packageId, string name, bool shared)
        {
            ModInfo info;
            if (byKey.TryGetValue(key, out info))
                return info;
            info = new ModInfo
            {
                Index = mods.Count,
                Key = key,
                PackageId = packageId,
                Name = string.IsNullOrEmpty(name) ? packageId : name,
                IsSharedBucket = shared,
            };
            mods.Add(info);
            byKey[key] = info;
            return info;
        }
    }
}
