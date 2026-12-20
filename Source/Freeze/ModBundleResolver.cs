using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimProfiler.Core;
using Verse;

namespace RimProfiler.Freeze
{
    /// <summary>
    /// Represents a single mod or a framework + all active mods that depend on it.
    /// Provides fast lookup sets for package IDs, ModContentPacks, and loaded assemblies.
    /// </summary>
    public sealed class ModFreezeBundle
    {
        public ModContentPack RootMod;
        public string RootPackageId;
        public string RootName;
        public List<ModContentPack> Mods = new List<ModContentPack>();
        public List<ModContentPack> DependentMods = new List<ModContentPack>();
        public HashSet<string> PackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<Assembly> Assemblies = new HashSet<Assembly>();
        public HashSet<ModContentPack> ModSet = new HashSet<ModContentPack>();
        public string BundleDisplayName;
        public string SanitizedBackupTag;
        public bool IsFrameworkBundle;

        public bool ContainsMod(ModContentPack mod)
        {
            if (mod == null)
                return false;
            if (ModSet.Contains(mod))
                return true;
            return ContainsPackageId(mod.PackageIdPlayerFacing) || ContainsPackageId(mod.PackageId);
        }

        public bool ContainsPackageId(string packageId)
        {
            if (string.IsNullOrEmpty(packageId))
                return false;
            string norm = ModBundleResolver.NormalizePackageId(packageId);
            return PackageIds.Contains(norm) || PackageIds.Contains(packageId);
        }

        public bool ContainsAssembly(Assembly asm)
        {
            return asm != null && Assemblies.Contains(asm);
        }
    }

    /// <summary>
    /// Resolves active mods and transitive dependency bundles (e.g., Vehicle Framework +
    /// Vanilla Vehicles Expanded + vehicle packs) via ModMetaData.Dependencies.
    /// </summary>
    public static class ModBundleResolver
    {
        private static readonly HashSet<string> KnownFrameworkIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "smashphil.vehicleframework",
            "oskarpotocki.vanillafactionsexpandedcore",
            "erdelf.humanoidalienraces",
            "unlimitedhugs.hugslib",
            "adaptive.storage.framework",
            "bradson.fishery",
            "jecstools.jecstools",
            "jecrell.jecstools",
        };

        public static string NormalizePackageId(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;
            string trimmed = raw.Trim().ToLowerInvariant();
            if (trimmed.EndsWith("_steam", StringComparison.Ordinal))
                trimmed = trimmed.Substring(0, trimmed.Length - 6);
            return trimmed;
        }

        public static string NormalizedPackageId(ModContentPack mod)
        {
            if (mod == null)
                return string.Empty;
            string id = mod.PackageIdPlayerFacing;
            if (string.IsNullOrEmpty(id))
                id = mod.PackageId;
            return NormalizePackageId(id);
        }

        public static bool IsHardBlocked(ModContentPack mod, out string reason)
        {
            reason = null;
            if (mod == null)
            {
                reason = "Invalid mod entry.";
                return true;
            }

            if (mod.IsCoreMod)
            {
                reason = "RimWorld Core cannot be frozen.";
                return true;
            }

            if (mod.IsOfficialMod)
            {
                reason = "Official RimWorld DLCs cannot be frozen.";
                return true;
            }

            if (ModRegistry.IsSelf(mod))
            {
                reason = "RimProfiler cannot freeze itself.";
                return true;
            }

            string pid = NormalizedPackageId(mod);
            if (string.Equals(pid, "brrainz.harmony", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Harmony is required by RimProfiler and cannot be frozen.";
                return true;
            }

            if (mod.assemblies?.loadedAssemblies != null)
            {
                Assembly harmonyAsm = typeof(Harmony).Assembly;
                for (int i = 0; i < mod.assemblies.loadedAssemblies.Count; i++)
                {
                    Assembly asm = mod.assemblies.loadedAssemblies[i];
                    if (asm == null) continue;
                    if (asm == harmonyAsm || string.Equals(asm.GetName().Name, "0Harmony", StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "Harmony is required by RimProfiler and cannot be frozen.";
                        return true;
                    }
                    if (asm == ModRegistry.SelfAssembly)
                    {
                        reason = "RimProfiler cannot freeze itself.";
                        return true;
                    }
                }
            }

            return false;
        }

        public static bool IsHardBlockedByPackageId(string packageId, out string reason)
        {
            reason = null;
            string norm = NormalizePackageId(packageId);
            if (string.IsNullOrEmpty(norm))
            {
                reason = "Invalid package ID.";
                return true;
            }
            if (norm == "ludeon.rimworld")
            {
                reason = "RimWorld Core cannot be frozen.";
                return true;
            }
            if (norm.StartsWith("ludeon.rimworld.", StringComparison.Ordinal))
            {
                reason = "Official RimWorld DLCs cannot be frozen.";
                return true;
            }
            if (norm == "brrainz.harmony")
            {
                reason = "Harmony is required by RimProfiler and cannot be frozen.";
                return true;
            }
            if (norm == BenchmarkIds.PackageId)
            {
                reason = "RimProfiler cannot freeze itself.";
                return true;
            }

            ModContentPack mod = FindModByPackageId(norm);
            if (mod != null)
                return IsHardBlocked(mod, out reason);

            return false;
        }

        public static bool IsKnownFramework(ModContentPack mod)
        {
            if (mod == null)
                return false;
            return KnownFrameworkIds.Contains(NormalizedPackageId(mod));
        }

        public static ModContentPack FindModByPackageId(string packageId)
        {
            if (string.IsNullOrEmpty(packageId))
                return null;

            string norm = NormalizePackageId(packageId);
            List<ModContentPack> running = LoadedModManager.RunningModsListForReading;
            if (running == null)
                return null;

            for (int i = 0; i < running.Count; i++)
            {
                ModContentPack mod = running[i];
                if (mod == null) continue;
                if (string.Equals(NormalizedPackageId(mod), norm, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(mod.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                {
                    return mod;
                }
            }

            return null;
        }

        public static List<ModContentPack> GetFreezableMods()
        {
            var list = new List<ModContentPack>();
            List<ModContentPack> running = LoadedModManager.RunningModsListForReading;
            if (running == null)
                return list;

            for (int i = 0; i < running.Count; i++)
            {
                ModContentPack mod = running[i];
                string reason;
                if (mod != null && !IsHardBlocked(mod, out reason))
                    list.Add(mod);
            }

            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        /// <summary>
        /// Finds all active non-hard-blocked mods that directly or transitively list rootMod
        /// in their About.xml modDependencies (including alternativePackageIds).
        /// </summary>
        public static List<ModContentPack> FindTransitiveDependents(ModContentPack rootMod)
        {
            var dependents = new List<ModContentPack>();
            if (rootMod == null)
                return dependents;

            List<ModContentPack> running = LoadedModManager.RunningModsListForReading;
            if (running == null || running.Count == 0)
                return dependents;

            var visitedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();

            string rootNorm = NormalizedPackageId(rootMod);
            if (string.IsNullOrEmpty(rootNorm))
                return dependents;

            visitedIds.Add(rootNorm);
            if (!string.IsNullOrEmpty(rootMod.PackageId))
                visitedIds.Add(NormalizePackageId(rootMod.PackageId));
            queue.Enqueue(rootNorm);

            while (queue.Count > 0)
            {
                string currentDepId = queue.Dequeue();

                for (int i = 0; i < running.Count; i++)
                {
                    ModContentPack candidate = running[i];
                    if (candidate == null || candidate == rootMod)
                        continue;

                    string blockReason;
                    if (IsHardBlocked(candidate, out blockReason))
                        continue;

                    string candNorm = NormalizedPackageId(candidate);
                    if (string.IsNullOrEmpty(candNorm) || visitedIds.Contains(candNorm))
                        continue;

                    if (ModDependsOn(candidate, currentDepId))
                    {
                        visitedIds.Add(candNorm);
                        dependents.Add(candidate);
                        queue.Enqueue(candNorm);
                    }
                }
            }

            dependents.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return dependents;
        }

        private static bool ModDependsOn(ModContentPack candidate, string targetNormalizedPackageId)
        {
            ModMetaData meta = candidate?.ModMetaData;
            if (meta == null)
                return false;

            List<ModDependency> deps;
            try
            {
                deps = meta.Dependencies;
            }
            catch
            {
                return false;
            }

            if (deps == null || deps.Count == 0)
                return false;

            for (int i = 0; i < deps.Count; i++)
            {
                ModDependency dep = deps[i];
                if (dep == null) continue;

                if (string.Equals(NormalizePackageId(dep.packageId), targetNormalizedPackageId, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (dep.alternativePackageIds != null)
                {
                    for (int a = 0; a < dep.alternativePackageIds.Count; a++)
                    {
                        if (string.Equals(NormalizePackageId(dep.alternativePackageIds[a]), targetNormalizedPackageId, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }

            return false;
        }

        public static ModFreezeBundle BuildBundle(ModContentPack rootMod, bool includeDependents)
        {
            if (rootMod == null)
                return null;

            List<ModContentPack> dependents = FindTransitiveDependents(rootMod);
            string rootNorm = NormalizedPackageId(rootMod);

            var bundle = new ModFreezeBundle
            {
                RootMod = rootMod,
                RootPackageId = rootNorm,
                RootName = rootMod.Name ?? rootNorm,
                DependentMods = dependents,
                IsFrameworkBundle = dependents.Count > 0 || IsKnownFramework(rootMod),
            };

            AddModToBundle(bundle, rootMod);
            if (includeDependents)
            {
                for (int i = 0; i < dependents.Count; i++)
                    AddModToBundle(bundle, dependents[i]);
            }

            if (includeDependents && dependents.Count > 0)
            {
                bundle.BundleDisplayName = bundle.RootName + " + " + dependents.Count + " dependent mod(s)";
                bundle.SanitizedBackupTag = SanitizeBackupTag(bundle.RootName + "_Bundle");
            }
            else
            {
                bundle.BundleDisplayName = bundle.RootName;
                bundle.SanitizedBackupTag = SanitizeBackupTag(bundle.RootName);
            }

            return bundle;
        }

        public static ModFreezeBundle BuildBatchBundle(List<ModContentPack> rootMods, bool includeDependents)
        {
            var uniqueRoots = new List<ModContentPack>();
            var seenRoots = new HashSet<ModContentPack>();
            if (rootMods != null)
            {
                for (int i = 0; i < rootMods.Count; i++)
                {
                    ModContentPack m = rootMods[i];
                    string blockReason;
                    if (m != null && !IsHardBlocked(m, out blockReason) && seenRoots.Add(m))
                        uniqueRoots.Add(m);
                }
            }

            if (uniqueRoots.Count == 0)
                return null;

            if (uniqueRoots.Count == 1)
                return BuildBundle(uniqueRoots[0], includeDependents);

            ModContentPack primary = uniqueRoots[0];
            var allDeps = new List<ModContentPack>();
            var seenDeps = new HashSet<ModContentPack>(uniqueRoots);
            bool anyFramework = false;

            for (int i = 0; i < uniqueRoots.Count; i++)
            {
                ModContentPack root = uniqueRoots[i];
                if (IsKnownFramework(root))
                    anyFramework = true;

                List<ModContentPack> deps = FindTransitiveDependents(root);
                if (deps.Count > 0)
                    anyFramework = true;

                for (int d = 0; d < deps.Count; d++)
                {
                    if (seenDeps.Add(deps[d]))
                        allDeps.Add(deps[d]);
                }
            }

            allDeps.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            var bundle = new ModFreezeBundle
            {
                RootMod = primary,
                RootPackageId = NormalizedPackageId(primary),
                RootName = uniqueRoots.Count + " selected mods",
                DependentMods = allDeps,
                IsFrameworkBundle = anyFramework,
                SanitizedBackupTag = "Batch_" + uniqueRoots.Count + "Mods",
            };

            for (int i = 0; i < uniqueRoots.Count; i++)
                AddModToBundle(bundle, uniqueRoots[i]);

            if (includeDependents)
            {
                for (int i = 0; i < allDeps.Count; i++)
                    AddModToBundle(bundle, allDeps[i]);
            }

            bundle.BundleDisplayName = (includeDependents && allDeps.Count > 0)
                ? (uniqueRoots.Count + " selected mods + " + allDeps.Count + " dependent mod(s)")
                : (uniqueRoots.Count + " selected mods");

            return bundle;
        }

        public static ModFreezeBundle BuildBundleFromPackageIds(string rootPackageId, string bundleName, IEnumerable<string> packageIds)
        {
            var bundle = new ModFreezeBundle
            {
                RootPackageId = NormalizePackageId(rootPackageId),
                RootName = string.IsNullOrEmpty(bundleName) ? rootPackageId : bundleName,
                BundleDisplayName = string.IsNullOrEmpty(bundleName) ? rootPackageId : bundleName,
                SanitizedBackupTag = SanitizeBackupTag(string.IsNullOrEmpty(bundleName) ? rootPackageId : bundleName),
            };

            if (packageIds != null)
            {
                foreach (string rawId in packageIds)
                {
                    if (string.IsNullOrEmpty(rawId)) continue;
                    string norm = NormalizePackageId(rawId);
                    bundle.PackageIds.Add(norm);
                    bundle.PackageIds.Add(rawId.Trim().ToLowerInvariant());

                    ModContentPack mod = FindModByPackageId(norm);
                    string blockReason;
                    if (mod != null && !IsHardBlocked(mod, out blockReason))
                    {
                        if (bundle.RootMod == null && norm == bundle.RootPackageId)
                            bundle.RootMod = mod;
                        else if (mod != bundle.RootMod)
                            bundle.DependentMods.Add(mod);
                        AddModToBundle(bundle, mod);
                    }
                }
            }

            if (bundle.RootMod == null)
            {
                ModContentPack root = FindModByPackageId(bundle.RootPackageId);
                string blockReason;
                if (root != null && !IsHardBlocked(root, out blockReason))
                {
                    bundle.RootMod = root;
                    AddModToBundle(bundle, root);
                }
            }

            bundle.IsFrameworkBundle = bundle.DependentMods.Count > 0 || (bundle.RootMod != null && IsKnownFramework(bundle.RootMod));
            return bundle;
        }

        private static void AddModToBundle(ModFreezeBundle bundle, ModContentPack mod)
        {
            if (mod == null || !bundle.ModSet.Add(mod))
                return;

            bundle.Mods.Add(mod);

            string norm = NormalizedPackageId(mod);
            if (!string.IsNullOrEmpty(norm))
                bundle.PackageIds.Add(norm);
            if (!string.IsNullOrEmpty(mod.PackageId))
                bundle.PackageIds.Add(mod.PackageId.ToLowerInvariant());
            if (!string.IsNullOrEmpty(mod.PackageIdPlayerFacing))
                bundle.PackageIds.Add(mod.PackageIdPlayerFacing.ToLowerInvariant());

            if (mod.assemblies?.loadedAssemblies != null)
            {
                for (int i = 0; i < mod.assemblies.loadedAssemblies.Count; i++)
                {
                    Assembly asm = mod.assemblies.loadedAssemblies[i];
                    if (asm != null && !PatchScanner.IsInfrastructureAssembly(asm))
                        bundle.Assemblies.Add(asm);
                }
            }
        }

        public static string SanitizeBackupTag(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "Mod";

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length && sb.Length < 36; i++)
            {
                char c = raw[i];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                    sb.Append(c);
                else if (c == ' ' || c == '.')
                    sb.Append('_');
                else if (Array.IndexOf(invalid, c) >= 0)
                    continue;
            }

            string result = sb.ToString().Trim('_', '-');
            while (result.Contains("__"))
                result = result.Replace("__", "_");
            return string.IsNullOrEmpty(result) ? "Mod" : result;
        }
    }
}
