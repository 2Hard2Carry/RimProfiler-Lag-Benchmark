using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimProfiler.Core
{
    /// <summary>Statistics of one scan + patch pass (shown in the report for transparency).</summary>
    public sealed class ScanSummary
    {
        public ScanDepth Depth = ScanDepth.Standard;
        public int ModsScanned;
        public int LayerAOverrides;
        public int LayerBPatchMethods;
        public int LayerBTranspiledTargets;
        public int Patched;
        public int Skipped;
        public int RejectedByGuards;
        public int PatchFailures;
        public double ScanMs;
        public double PatchMs;
        public readonly List<string> SampleFailures = new List<string>();
    }

    /// <summary>
    /// Finds every method worth instrumenting and wraps it with the <see cref="ProfilerEngine"/> hooks.
    /// Runs ONLY when the user starts a benchmark (never in a static constructor at startup).
    ///
    /// Layer A - direct mod-owned code: overrides of well-known RimWorld TPS / FPS hotspots declared in mod assemblies.
    /// Layer B - Harmony injections: the mods' own prefix/postfix/finalizer methods (never the vanilla original),
    ///           plus transpiled originals, wrapped as a shared bucket because transpiled IL cannot be separated.
    /// </summary>
    public static class PatchScanner
    {
        private const BindingFlags DeclaredInstance = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private sealed class Rule
        {
            public Type BaseType;
            public HashSet<string> Names;
            public MethodCategory Category;
        }

        private sealed class TranspiledInfo
        {
            public MethodBase Original;
            public readonly List<string> Owners = new List<string>();
        }

        private sealed class PatchCandidate
        {
            public MethodInfo PatchMethod;
            public ModInfo Mod;
            public SlotSource Source;
            public MethodCategory Category;
            public string Owner;
            public readonly List<string> Targets = new List<string>();
        }

        // ------------------------------------------------------------------------------------------

        public static ScanSummary ScanAndPatch(Harmony profilerHarmony, ScanDepth scanDepth = ScanDepth.Standard)
        {
            var summary = new ScanSummary { Depth = scanDepth };
            var sw = Stopwatch.StartNew();

            ModRegistry.Build();

            var slots = new List<MethodSlot>(2048);
            var lookup = new Dictionary<MethodBase, int>(2048);

            // ---- Layer B first: snapshot existing Harmony state BEFORE we add anything ----
            CollectHarmonyLayer(slots, lookup, summary, scanDepth);

            // ---- Layer A: direct overrides inside mod assemblies ----
            CollectModOverrides(slots, lookup, summary, scanDepth);

            summary.ScanMs = sw.Elapsed.TotalMilliseconds;

            // The hooks must be able to resolve slots the moment the first patch goes live.
            ProfilerEngine.Install(slots, lookup);

            // ---- Apply patches (lightweight Prefix + Postfix to preserve JIT optimization & inlining) ----
            sw.Reset();
            sw.Start();
            var prefix = new HarmonyMethod(ProfilerEngine.PrefixMethod) { priority = Priority.First };
            var postfix = new HarmonyMethod(ProfilerEngine.PostfixMethod) { priority = Priority.Last };

            for (int i = 0; i < slots.Count; i++)
            {
                MethodSlot slot = slots[i];
                try
                {
                    profilerHarmony.Patch(slot.Method, prefix: prefix, postfix: postfix);
                    summary.Patched++;
                }
                catch (Exception ex)
                {
                    summary.PatchFailures++;
                    summary.Skipped++;
                    if (summary.SampleFailures.Count < 8)
                        summary.SampleFailures.Add(slot.MethodDisplayName + ": " + ex.GetType().Name + " - " + FirstLine(ex.Message));
                }
            }
            summary.PatchMs = sw.Elapsed.TotalMilliseconds;

            // Method references are no longer needed after patching.
            for (int i = 0; i < slots.Count; i++)
                slots[i].Method = null;

            Log.Message("[RimProfiler] Instrumented " + summary.Patched + " methods [" + scanDepth + " scan] (" + summary.LayerAOverrides + " mod overrides, "
                        + summary.LayerBPatchMethods + " Harmony patch methods, " + summary.LayerBTranspiledTargets + " transpiled targets) across "
                        + summary.ModsScanned + " mods. Skipped: " + summary.Skipped + ". Scan " + summary.ScanMs.ToString("F0") + " ms, patch "
                        + summary.PatchMs.ToString("F0") + " ms.");
            if (summary.SampleFailures.Count > 0)
                Log.Message("[RimProfiler] Sample of unpatchable methods (harmless, they are simply not profiled):\n  " + string.Join("\n  ", summary.SampleFailures.ToArray()));

            return summary;
        }

        // ------------------------------------------------------------------------------------------
        //  Layer B - Harmony
        // ------------------------------------------------------------------------------------------

        private static void CollectHarmonyLayer(List<MethodSlot> slots, Dictionary<MethodBase, int> lookup, ScanSummary summary, ScanDepth scanDepth)
        {
            List<MethodBase> originals;
            try
            {
                originals = Harmony.GetAllPatchedMethods().ToList();
            }
            catch (Exception ex)
            {
                Log.Warning("[RimProfiler] Could not enumerate Harmony patches: " + ex.Message);
                return;
            }

            var candidates = new Dictionary<MethodInfo, PatchCandidate>();
            var candidateOrder = new List<PatchCandidate>();
            var transpiled = new List<TranspiledInfo>();

            foreach (MethodBase original in originals)
            {
                if (original == null) continue;
                if (scanDepth == ScanDepth.Standard && IsUltraHighFrequencyTarget(original))
                {
                    summary.Skipped++;
                    continue;
                }
                Patches info;
                try { info = Harmony.GetPatchInfo(original); }
                catch { continue; }
                if (info == null) continue;

                MethodCategory originalCategory = ClassifyOriginal(original);
                string originalName = ShortName(original);

                AddPatches(info.Prefixes, SlotSource.HarmonyPrefix, originalCategory, originalName, candidates, candidateOrder, summary);
                AddPatches(info.Postfixes, SlotSource.HarmonyPostfix, originalCategory, originalName, candidates, candidateOrder, summary);
                AddPatches(info.Finalizers, SlotSource.HarmonyFinalizer, originalCategory, originalName, candidates, candidateOrder, summary);
#if RW17
                // Harmony 3 infix patches (inner prefixes/postfixes/finalizers) are regular mod methods too.
                AddPatches(info.InnerPrefixes, SlotSource.HarmonyInfix, originalCategory, originalName, candidates, candidateOrder, summary);
                AddPatches(info.InnerPostfixes, SlotSource.HarmonyInfix, originalCategory, originalName, candidates, candidateOrder, summary);
                AddPatches(info.InnerFinalizers, SlotSource.HarmonyInfix, originalCategory, originalName, candidates, candidateOrder, summary);
#endif

                if (info.Transpilers != null && info.Transpilers.Count > 0)
                {
                    var t = new TranspiledInfo { Original = original };
                    foreach (Patch p in info.Transpilers)
                    {
                        if (p == null || BenchmarkIds.IsOwnHarmonyOwner(p.owner)) continue;
                        string ownerName = ResolveOwnerName(p);
                        if (!t.Owners.Contains(ownerName))
                            t.Owners.Add(ownerName);
                    }
                    if (t.Owners.Count > 0)
                        transpiled.Add(t);
                }
            }

            // Transpiled targets: wrap the original itself and attribute it to the shared bucket.
            ModInfo shared = ModRegistry.SharedBucket();
            foreach (TranspiledInfo t in transpiled)
            {
                string reason;
                if (!IsPatchable(t.Original, out reason))
                {
                    summary.RejectedByGuards++;
                    summary.Skipped++;
                    continue;
                }
                if (lookup.ContainsKey(t.Original)) continue;

                MethodCategory unitCategory = ClassifyOriginal(t.Original);
                string label = "[" + ShortName(t.Original) + "] (Transpilers: " + string.Join(" + ", t.Owners.ToArray()) + ")";
                AddSlot(slots, lookup, new MethodSlot
                {
                    ModIndex = shared.Index,
                    PackageId = shared.PackageId,
                    ModName = shared.Name,
                    MethodDisplayName = label,
                    Category = MethodCategory.TranspilerShared,
                    Source = SlotSource.TranspiledTarget,
                    PerFrameUnit = unitCategory == MethodCategory.FPS_UI,
                    Detail = "Original method body including all transpiled changes by: " + string.Join(", ", t.Owners.ToArray()),
                    Method = t.Original,
                });
                summary.LayerBTranspiledTargets++;
            }

            foreach (PatchCandidate c in candidateOrder)
            {
                if (lookup.ContainsKey(c.PatchMethod)) continue;
                string kind = SourceLabel(c.Source);
                string targets = c.Targets.Count == 1 ? c.Targets[0] : (c.Targets[0] + " +" + (c.Targets.Count - 1) + " more");
                AddSlot(slots, lookup, new MethodSlot
                {
                    ModIndex = c.Mod.Index,
                    PackageId = c.Mod.PackageId,
                    ModName = c.Mod.Name,
                    MethodDisplayName = ShortName(c.PatchMethod) + " (" + kind + " on " + targets + ")",
                    Category = c.Category,
                    Source = c.Source,
                    PerFrameUnit = c.Category == MethodCategory.FPS_UI,
                    Detail = "Harmony owner: " + c.Owner + "; patches " + string.Join(", ", c.Targets.Take(6).ToArray()) + (c.Targets.Count > 6 ? ", ..." : ""),
                    Method = c.PatchMethod,
                });
                summary.LayerBPatchMethods++;
            }
        }

        private static void AddPatches(IEnumerable<Patch> patches, SlotSource source, MethodCategory originalCategory, string originalName,
            Dictionary<MethodInfo, PatchCandidate> candidates, List<PatchCandidate> order, ScanSummary summary)
        {
            if (patches == null) return;
            foreach (Patch patch in patches)
            {
                if (patch == null || BenchmarkIds.IsOwnHarmonyOwner(patch.owner))
                    continue;

                MethodInfo pm;
                try { pm = patch.PatchMethod; }
                catch { pm = null; }

                if (pm == null || pm is DynamicMethod)
                {
                    summary.RejectedByGuards++;
                    summary.Skipped++;
                    continue;
                }

                PatchCandidate existing;
                if (candidates.TryGetValue(pm, out existing))
                {
                    if (!existing.Targets.Contains(originalName))
                        existing.Targets.Add(originalName);
                    // A patch used on both UI and simulation targets counts as simulation.
                    if (originalCategory == MethodCategory.TPS)
                        existing.Category = MethodCategory.TPS;
                    continue;
                }

                Assembly asm = pm.DeclaringType?.Assembly;
                if (asm == null || asm == ModRegistry.SelfAssembly)
                    continue;

                ModContentPack mod = ModRegistry.ModOf(asm);
                if (mod != null && (ModRegistry.IsSelf(mod) || ModRegistry.IsOfficial(mod)))
                    continue;

                string reason;
                if (!IsPatchable(pm, out reason))
                {
                    summary.RejectedByGuards++;
                    summary.Skipped++;
                    continue;
                }

                var candidate = new PatchCandidate
                {
                    PatchMethod = pm,
                    Mod = ModRegistry.ForPatch(asm, patch.owner),
                    Source = source,
                    Category = originalCategory,
                    Owner = patch.owner,
                };
                candidate.Targets.Add(originalName);
                candidates[pm] = candidate;
                order.Add(candidate);
            }
        }

        private static string ResolveOwnerName(Patch p)
        {
            try
            {
                MethodInfo pm = p.PatchMethod;
                ModContentPack mod = ModRegistry.ModOf(pm?.DeclaringType?.Assembly);
                if (mod != null) return mod.Name;
            }
            catch
            {
                // fall through to the raw owner id
            }
            return p.owner ?? "unknown";
        }

        // ------------------------------------------------------------------------------------------
        //  Layer A - mod overrides
        // ------------------------------------------------------------------------------------------

        private static List<Rule> BuildRules(ScanDepth scanDepth)
        {
            var rules = new List<Rule>();
            void Add(Type t, MethodCategory cat, params string[] names)
            {
                if (t != null)
                    rules.Add(new Rule { BaseType = t, Category = cat, Names = new HashSet<string>(names) });
            }

            // ---- Simulation (TPS) ----
            Add(typeof(Thing), MethodCategory.TPS, "Tick", "TickRare", "TickLong", "TickInterval");
            Add(typeof(ThingComp), MethodCategory.TPS, "CompTick", "CompTickRare", "CompTickLong", "CompTickInterval");
            Add(typeof(Hediff), MethodCategory.TPS, "Tick", "TickInterval", "PostTick", "PostTickInterval");
            Add(typeof(HediffComp), MethodCategory.TPS, "CompPostTick", "CompPostTickInterval", "CompTick", "CompTickRare", "CompTickLong");
            Add(typeof(Gene), MethodCategory.TPS, "Tick", "TickInterval");
            Add(typeof(MapComponent), MethodCategory.TPS, "MapComponentTick");
            Add(typeof(GameComponent), MethodCategory.TPS, "GameComponentTick");
            Add(typeof(WorldComponent), MethodCategory.TPS, "WorldComponentTick");
            Add(typeof(WorldObject), MethodCategory.TPS, "Tick", "TickInterval");
            Add(typeof(WorkGiver), MethodCategory.TPS, "HasJobOnThing", "JobOnThing", "PotentialWorkThingsGlobal", "HasJobOnCell", "JobOnCell");
            Add(typeof(ThinkNode), MethodCategory.TPS, "TryGiveJob", "TryIssueJobPackage");
            Add(typeof(ThoughtWorker), MethodCategory.TPS, "CurrentStateInternal", "CurrentSocialStateInternal");
            Add(typeof(Need), MethodCategory.TPS, "NeedInterval");

            if (scanDepth == ScanDepth.Deep)
            {
                Add(typeof(StatWorker), MethodCategory.TPS, "GetValueUnfinalized");
                Add(typeof(StatPart), MethodCategory.TPS, "TransformValue");
            }

            // ---- Render & UI (FPS) ----
            Add(typeof(MapComponent), MethodCategory.FPS_UI, "MapComponentUpdate", "MapComponentOnGUI");
            Add(typeof(GameComponent), MethodCategory.FPS_UI, "GameComponentUpdate", "GameComponentOnGUI");
            Add(typeof(WorldComponent), MethodCategory.FPS_UI, "WorldComponentUpdate", "WorldComponentOnGUI");
            if (scanDepth == ScanDepth.Deep)
            {
                Add(typeof(Thing), MethodCategory.FPS_UI, "DrawAt", "DrawGUIOverlay", "DrawExtraSelectionOverlays");
                Add(typeof(ThingComp), MethodCategory.FPS_UI, "PostDraw", "DrawGUIOverlay", "CompGetGizmosExtra", "PostDrawExtraSelectionOverlays");
            }
            else
            {
                Add(typeof(Thing), MethodCategory.FPS_UI, "DrawGUIOverlay", "DrawExtraSelectionOverlays");
                Add(typeof(ThingComp), MethodCategory.FPS_UI, "DrawGUIOverlay", "CompGetGizmosExtra", "PostDrawExtraSelectionOverlays");
            }
            Add(typeof(Window), MethodCategory.FPS_UI, "DoWindowContents");
            return rules;
        }

        private static bool IsUltraHighFrequencyTarget(MethodBase original)
        {
            if (original == null) return false;
            string name = original.Name ?? string.Empty;
            if (name == "DrawAt" || name == "PostDraw" || name == "GetValueUnfinalized" || name == "TransformValue")
                return true;

            Type t = original.DeclaringType;
            while (t != null)
            {
                if (t == typeof(StatWorker) || t == typeof(StatPart))
                    return true;
                t = t.BaseType;
            }
            return false;
        }

        private static void CollectModOverrides(List<MethodSlot> slots, Dictionary<MethodBase, int> lookup, ScanSummary summary, ScanDepth scanDepth)
        {
            List<Rule> rules = BuildRules(scanDepth);
            List<ModContentPack> running = LoadedModManager.RunningModsListForReading;
            var seenAssemblies = new HashSet<Assembly>();

            foreach (ModContentPack mod in running)
            {
                if (mod == null || ModRegistry.IsOfficial(mod) || ModRegistry.IsSelf(mod))
                    continue;
                if (mod.assemblies?.loadedAssemblies == null || mod.assemblies.loadedAssemblies.Count == 0)
                    continue;

                summary.ModsScanned++;
                ModInfo modInfo = null;

                foreach (Assembly asm in mod.assemblies.loadedAssemblies)
                {
                    if (asm == null || !seenAssemblies.Add(asm) || IsInfrastructureAssembly(asm))
                        continue;

                    foreach (Type type in SafeGetTypes(asm))
                    {
                        if (type == null || type.IsInterface || type.ContainsGenericParameters)
                            continue;

                        for (int r = 0; r < rules.Count; r++)
                        {
                            Rule rule = rules[r];
                            if (!type.IsSubclassOf(rule.BaseType))
                                continue;

                            MethodInfo[] methods;
                            try { methods = type.GetMethods(DeclaredInstance); }
                            catch { break; }

                            for (int m = 0; m < methods.Length; m++)
                            {
                                MethodInfo method = methods[m];
                                if (!rule.Names.Contains(method.Name) || lookup.ContainsKey(method))
                                    continue;

                                string reason;
                                if (!IsPatchable(method, out reason))
                                {
                                    summary.RejectedByGuards++;
                                    summary.Skipped++;
                                    continue;
                                }

                                if (modInfo == null)
                                    modInfo = ModRegistry.ForMod(mod);

                                AddSlot(slots, lookup, new MethodSlot
                                {
                                    ModIndex = modInfo.Index,
                                    PackageId = modInfo.PackageId,
                                    ModName = modInfo.Name,
                                    MethodDisplayName = ShortName(method),
                                    Category = rule.Category,
                                    Source = SlotSource.ModOverride,
                                    PerFrameUnit = rule.Category == MethodCategory.FPS_UI,
                                    Detail = "Override of " + rule.BaseType.Name + "." + method.Name + " in " + (type.FullName ?? type.Name),
                                    Method = method,
                                });
                                summary.LayerAOverrides++;
                            }
                        }
                    }
                }
            }
        }

        // ------------------------------------------------------------------------------------------
        //  Guards & helpers
        // ------------------------------------------------------------------------------------------

        private static void AddSlot(List<MethodSlot> slots, Dictionary<MethodBase, int> lookup, MethodSlot slot)
        {
            slot.SlotIndex = slots.Count;
            slots.Add(slot);
            lookup[slot.Method] = slot.SlotIndex;
        }

        /// <summary>
        /// Rejects everything that must never be patched: this mod, Harmony/MonoMod, System.*, UnityEngine.*, Verse.Log,
        /// abstract/generic/extern methods, dynamic methods and methods without an IL body.
        /// </summary>
        internal static bool IsPatchable(MethodBase method, out string reason)
        {
            reason = null;
            try
            {
                if (method == null) { reason = "null"; return false; }
                if (method is ConstructorInfo) { reason = "constructor"; return false; }
                if (method is DynamicMethod) { reason = "DynamicMethod"; return false; }
                string runtimeTypeName = method.GetType().Name;
                if (runtimeTypeName.IndexOf("DynamicMethod", StringComparison.Ordinal) >= 0) { reason = "DynamicMethod"; return false; }

                Type declaring = method.DeclaringType;
                if (declaring == null) { reason = "no declaring type"; return false; }
                if (method.IsAbstract) { reason = "abstract"; return false; }
                if (method.ContainsGenericParameters || method.IsGenericMethodDefinition || declaring.ContainsGenericParameters) { reason = "generic"; return false; }

                MethodImplAttributes impl = method.GetMethodImplementationFlags();
                if ((impl & MethodImplAttributes.InternalCall) != 0 || (impl & MethodImplAttributes.Runtime) != 0 || (impl & MethodImplAttributes.Native) != 0)
                { reason = "extern"; return false; }
                if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0) { reason = "pinvoke"; return false; }

                Assembly asm = declaring.Assembly;
                if (asm == ModRegistry.SelfAssembly) { reason = "RimProfiler itself"; return false; }
                if (asm.IsDynamic) { reason = "dynamic assembly"; return false; }
                if (IsInfrastructureAssembly(asm)) { reason = "infrastructure assembly"; return false; }

                string ns = declaring.Namespace ?? string.Empty;
                if (ns.StartsWith("System", StringComparison.Ordinal) || ns.StartsWith("UnityEngine", StringComparison.Ordinal)
                    || ns.StartsWith("HarmonyLib", StringComparison.Ordinal) || ns.StartsWith("MonoMod", StringComparison.Ordinal)
                    || ns.StartsWith("Mono.", StringComparison.Ordinal) || ns.StartsWith("Microsoft", StringComparison.Ordinal)
                    || ns.StartsWith("RimProfiler", StringComparison.Ordinal))
                { reason = "excluded namespace"; return false; }

                if (declaring == typeof(Log) || (ns == "Verse" && declaring.Name == "Log")) { reason = "Verse.Log"; return false; }

                if (method.GetMethodBody() == null) { reason = "no method body"; return false; }
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.GetType().Name;
                return false;
            }
        }

        internal static bool IsInfrastructureAssembly(Assembly asm)
        {
            if (asm == null) return true;
            if (asm == ModRegistry.SelfAssembly || asm == typeof(Harmony).Assembly) return true;
            string name;
            try { name = asm.GetName().Name ?? string.Empty; }
            catch { return true; }
            return name == "0Harmony" || name.StartsWith("HarmonyMod", StringComparison.Ordinal) || name.StartsWith("MonoMod", StringComparison.Ordinal)
                   || name.StartsWith("Mono.Cecil", StringComparison.Ordinal) || name.StartsWith("System", StringComparison.Ordinal)
                   || name.StartsWith("UnityEngine", StringComparison.Ordinal) || name == "UnityStubs" || name == "mscorlib" || name == "netstandard"
                   || name.StartsWith("Waylith", StringComparison.Ordinal) || name == "RimProfiler";
        }

        private static IEnumerable<Type> SafeGetTypes(Assembly asm)
        {
            try
            {
                return asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(t => t != null).ToArray();
            }
            catch
            {
                return new Type[0];
            }
        }

        private static readonly string[] UiTypeTokens =
        {
            "Window", "Widget", "Gizmo", "Dialog", "Graphic", "Render", "Drawer", "Overlay", "Listing", "Inspect",
            "UIRoot", "GUI", "MainButton", "MainTab", "ITab", "Tooltip", "Camera", "Designator", "Alert", "Readout", "Print", "Mesh", "Material",
        };

        /// <summary>Heuristic category of a Harmony-patched original: Draw*/Update/OnGUI/Window/Widgets/Gizmo -> FPS_UI, otherwise TPS.</summary>
        internal static MethodCategory ClassifyOriginal(MethodBase original)
        {
            if (original == null) return MethodCategory.TPS;
            string name = original.Name ?? string.Empty;

            // Anything explicitly about ticking is simulation, even TickManagerUpdate.
            if (name.IndexOf("Tick", StringComparison.Ordinal) >= 0)
                return MethodCategory.TPS;

            if (name.IndexOf("Draw", StringComparison.Ordinal) >= 0 || name.EndsWith("Update", StringComparison.Ordinal)
                || name.IndexOf("OnGUI", StringComparison.Ordinal) >= 0 || name.IndexOf("Gizmo", StringComparison.Ordinal) >= 0
                || name.IndexOf("Render", StringComparison.Ordinal) >= 0 || name.StartsWith("Print", StringComparison.Ordinal)
                || name == "DoWindowContents" || name.StartsWith("GetInspectString", StringComparison.Ordinal))
                return MethodCategory.FPS_UI;

            Type t = original.DeclaringType;
            while (t != null)
            {
                if (t == typeof(Window))
                    return MethodCategory.FPS_UI;
                t = t.BaseType;
            }

            string typeName = original.DeclaringType?.Name ?? string.Empty;
            for (int i = 0; i < UiTypeTokens.Length; i++)
            {
                if (typeName.IndexOf(UiTypeTokens[i], StringComparison.Ordinal) >= 0)
                    return MethodCategory.FPS_UI;
            }
            if (typeName == "Widgets" || typeName == "Text" || typeName == "GenUI" || typeName == "TooltipHandler")
                return MethodCategory.FPS_UI;

            return MethodCategory.TPS;
        }

        internal static string ShortName(MethodBase m)
        {
            if (m == null) return "?";
            string typeName = m.DeclaringType != null ? NiceTypeName(m.DeclaringType) : "?";
            return typeName + "." + m.Name;
        }

        private static string NiceTypeName(Type t)
        {
            // Nested compiler types (e.g. <>c__DisplayClass) read better with their parent name.
            if (t.IsNested && t.DeclaringType != null && t.Name.StartsWith("<", StringComparison.Ordinal))
                return t.DeclaringType.Name + "+" + t.Name;
            return t.Name;
        }

        private static string SourceLabel(SlotSource s)
        {
            switch (s)
            {
                case SlotSource.HarmonyPrefix: return "Prefix";
                case SlotSource.HarmonyPostfix: return "Postfix";
                case SlotSource.HarmonyFinalizer: return "Finalizer";
                case SlotSource.HarmonyInfix: return "Infix";
                case SlotSource.TranspiledTarget: return "Transpiled";
                default: return "Override";
            }
        }

        private static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            int i = s.IndexOfAny(new[] { '\r', '\n' });
            return i >= 0 ? s.Substring(0, i) : s;
        }
    }
}
