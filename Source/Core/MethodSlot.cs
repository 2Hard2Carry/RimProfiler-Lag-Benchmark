using System.Reflection;

namespace RimProfiler.Core
{
    /// <summary>Which budget a profiled method mostly spends: simulation ticks, rendering/UI frames, or shared transpiled code.</summary>
    public enum MethodCategory
    {
        TPS = 0,
        FPS_UI = 1,
        TranspilerShared = 2,
    }

    /// <summary>How a method was discovered during the scan phase.</summary>
    public enum SlotSource
    {
        ModOverride,
        HarmonyPrefix,
        HarmonyPostfix,
        HarmonyFinalizer,
        HarmonyInfix,
        TranspiledTarget,
    }

    /// <summary>
    /// Static metadata of one instrumented method. Slots are created once during the scan phase and are
    /// addressed by an integer index from the profiling hot path, so the hot path never allocates.
    /// </summary>
    public sealed class MethodSlot
    {
        public int SlotIndex;
        public int ModIndex;
        public string PackageId;
        public string ModName;
        public string MethodDisplayName;
        public MethodCategory Category;
        public SlotSource Source;

        /// <summary>For transpiler buckets: whether the averaged unit should be "per frame" instead of "per tick".</summary>
        public bool PerFrameUnit;

        /// <summary>Additional human-readable info (patched target, transpiler owners, ...).</summary>
        public string Detail;

        /// <summary>The method that receives the profiling prefix/finalizer. Only referenced during scan/patch.</summary>
        public MethodBase Method;
    }

    /// <summary>A mod (or pseudo-mod bucket) that profiled time is attributed to.</summary>
    public sealed class ModInfo
    {
        public int Index;
        public string Key;
        public string PackageId;
        public string Name;
        public bool IsSharedBucket;
    }
}
