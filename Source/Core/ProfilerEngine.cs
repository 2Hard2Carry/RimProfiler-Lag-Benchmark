using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;

namespace RimProfiler.Core
{
    /// <summary>
    /// High-precision, zero-allocation profiling engine optimized for minimal benchmark slowdown.
    ///
    /// Every instrumented method receives the same Harmony <see cref="Prefix"/> (Priority.First) and
    /// lightweight <see cref="Postfix"/> (Priority.Last). Replacing Harmony Finalizers with Postfixes
    /// avoids injecting try/catch IL blocks into hundreds of hot methods so the JIT can keep optimizing
    /// and inlining normally.
    ///
    /// To stay accurate even if a profiled mod throws an exception (skipping its Postfix):
    ///   * Postfix unwinds downwards if a nested inner frame was abandoned.
    ///   * <see cref="ResetThreadStack"/> and <see cref="ResetThreadStackIfNotInTickManager"/> clear any
    ///     stale frames at frame and tick boundaries.
    ///
    /// Counters are split between main-thread arrays (plain non-atomic writes, zero Interlocked cost)
    /// and worker-thread arrays (Interlocked / CAS fallback for background threads).
    /// </summary>
    public static class ProfilerEngine
    {
        public const int MaxDepth = 64;

        private struct Frame
        {
            public int SlotIndex;
            public long StartTimestamp;
            public long ChildTicks;
        }

        [ThreadStatic] private static Frame[] t_stack;
        [ThreadStatic] private static int t_depth;
        [ThreadStatic] private static int t_overflow;

        private static volatile bool recording;
        private static int mainThreadId;

        // Read-only after Install(); replaced atomically (reference swap) on Install/Clear.
        private static volatile Dictionary<MethodBase, int> slotLookup = new Dictionary<MethodBase, int>();
        private static volatile MethodSlot[] slots = new MethodSlot[0];
        private static volatile bool[] outerTickManagerSlots = new bool[0];

        // Main-thread counters (plain writes when CurrentManagedThreadId == mainThreadId).
        private static volatile long[] mainSelfTicks = new long[0];
        private static volatile long[] mainInclusiveTicks = new long[0];
        private static volatile long[] mainCallCounts = new long[0];
        private static volatile long[] mainMaxCallTicks = new long[0];

        // Worker-thread counters (Interlocked writes when CurrentManagedThreadId != mainThreadId).
        private static volatile long[] workerSelfTicks = new long[0];
        private static volatile long[] workerInclusiveTicks = new long[0];
        private static volatile long[] workerCallCounts = new long[0];
        private static volatile long[] workerMaxCallTicks = new long[0];

        private static long recordingStartTimestamp;
        private static long overflowEvents;

        /// <summary>When false the hooks are a single volatile read + return.</summary>
        public static bool Recording
        {
            get => recording;
            set => recording = value;
        }

        public static MethodSlot[] Slots => slots;
        public static int SlotCount => slots.Length;
        public static long OverflowEvents => Interlocked.Read(ref overflowEvents);

        public static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

        internal static readonly MethodInfo PrefixMethod = typeof(ProfilerEngine).GetMethod(nameof(Prefix), BindingFlags.Public | BindingFlags.Static);
        internal static readonly MethodInfo PostfixMethod = typeof(ProfilerEngine).GetMethod(nameof(Postfix), BindingFlags.Public | BindingFlags.Static);

        /// <summary>Installs the slot table built by the scanner. Must be called before the patches are applied.</summary>
        internal static void Install(List<MethodSlot> slotList, Dictionary<MethodBase, int> lookup)
        {
            recording = false;
            mainThreadId = Environment.CurrentManagedThreadId;

            int n = slotList.Count;
            mainSelfTicks = new long[n];
            mainInclusiveTicks = new long[n];
            mainCallCounts = new long[n];
            mainMaxCallTicks = new long[n];

            workerSelfTicks = new long[n];
            workerInclusiveTicks = new long[n];
            workerCallCounts = new long[n];
            workerMaxCallTicks = new long[n];

            var outerFlags = new bool[n];
            for (int i = 0; i < n; i++)
            {
                MethodSlot slot = slotList[i];
                if (slot != null
                    && slot.Category == MethodCategory.TranspilerShared
                    && !string.IsNullOrEmpty(slot.MethodDisplayName)
                    && slot.MethodDisplayName.IndexOf("TickManager.", StringComparison.Ordinal) >= 0)
                {
                    outerFlags[i] = true;
                }
            }
            outerTickManagerSlots = outerFlags;

            slots = slotList.ToArray();
            slotLookup = lookup;
            Interlocked.Exchange(ref overflowEvents, 0);
            t_depth = 0;
            t_overflow = 0;
        }

        /// <summary>Drops all slot metadata (called after UnpatchAll so nothing keeps MethodBase references alive).</summary>
        internal static void Clear()
        {
            recording = false;
            slotLookup = new Dictionary<MethodBase, int>();
            slots = new MethodSlot[0];
            outerTickManagerSlots = new bool[0];

            mainSelfTicks = new long[0];
            mainInclusiveTicks = new long[0];
            mainCallCounts = new long[0];
            mainMaxCallTicks = new long[0];

            workerSelfTicks = new long[0];
            workerInclusiveTicks = new long[0];
            workerCallCounts = new long[0];
            workerMaxCallTicks = new long[0];

            t_depth = 0;
            t_overflow = 0;
        }

        /// <summary>Zeroes every counter (end of warmup) and stamps the start time to ignore warmup-straddling calls.</summary>
        internal static void ResetCounters()
        {
            long[] ms = mainSelfTicks;
            long[] mi = mainInclusiveTicks;
            long[] mc = mainCallCounts;
            long[] mm = mainMaxCallTicks;
            Array.Clear(ms, 0, ms.Length);
            Array.Clear(mi, 0, mi.Length);
            Array.Clear(mc, 0, mc.Length);
            Array.Clear(mm, 0, mm.Length);

            long[] ws = workerSelfTicks;
            long[] wi = workerInclusiveTicks;
            long[] wc = workerCallCounts;
            long[] wm = workerMaxCallTicks;
            Array.Clear(ws, 0, ws.Length);
            Array.Clear(wi, 0, wi.Length);
            Array.Clear(wc, 0, wc.Length);
            Array.Clear(wm, 0, wm.Length);

            Interlocked.Exchange(ref overflowEvents, 0);
            Volatile.Write(ref recordingStartTimestamp, Stopwatch.GetTimestamp());
            t_depth = 0;
            t_overflow = 0;
        }

        internal static void StartRecording()
        {
            mainThreadId = Environment.CurrentManagedThreadId;
            t_depth = 0;
            t_overflow = 0;
            Volatile.Write(ref recordingStartTimestamp, Stopwatch.GetTimestamp());
            recording = true;
        }

        /// <summary>Lightweight frame-boundary safety net to recover from any exception that skipped a Postfix.</summary>
        public static void ResetThreadStack()
        {
            t_depth = 0;
            t_overflow = 0;
        }

        /// <summary>
        /// Tick-boundary safety net: resets the thread stack if any stale non-TickManager frame is left over
        /// from an exception, while keeping legitimate enclosing TickManager transpiler wrapper frames intact.
        /// </summary>
        public static void ResetThreadStackIfNotInTickManager()
        {
            int depth = t_depth;
            if (depth == 0)
                return;

            Frame[] stack = t_stack;
            bool[] flags = outerTickManagerSlots;
            if (stack == null || flags == null)
            {
                t_depth = 0;
                t_overflow = 0;
                return;
            }

            for (int i = 0; i < depth; i++)
            {
                int slotIdx = stack[i].SlotIndex;
                if ((uint)slotIdx >= (uint)flags.Length || !flags[slotIdx])
                {
                    t_depth = 0;
                    t_overflow = 0;
                    return;
                }
            }
        }

        internal static void ReadCounters(int slot, out long self, out long inclusive, out long calls, out long max)
        {
            long mSelf = mainSelfTicks[slot];
            long mIncl = mainInclusiveTicks[slot];
            long mCalls = mainCallCounts[slot];
            long mMax = mainMaxCallTicks[slot];

            long wSelf = Interlocked.Read(ref workerSelfTicks[slot]);
            long wIncl = Interlocked.Read(ref workerInclusiveTicks[slot]);
            long wCalls = Interlocked.Read(ref workerCallCounts[slot]);
            long wMax = Interlocked.Read(ref workerMaxCallTicks[slot]);

            self = mSelf + wSelf;
            inclusive = mIncl + wIncl;
            calls = mCalls + wCalls;
            max = mMax >= wMax ? mMax : wMax;
        }

        // ------------------------------------------------------------------------------------------
        //  HOT PATH - no allocations (except the one-time per-thread stack), no locks, no try/catch.
        // ------------------------------------------------------------------------------------------

        [HarmonyPriority(Priority.First)]
        public static void Prefix(MethodBase __originalMethod)
        {
            if (!recording || __originalMethod == null)
                return;

            int slot;
            if (!slotLookup.TryGetValue(__originalMethod, out slot))
                return;

            Frame[] stack = t_stack;
            if (stack == null)
            {
                stack = new Frame[MaxDepth];
                t_stack = stack;
            }

            int depth = t_depth;
            if (depth >= MaxDepth)
            {
                // Too deep: do not record this call. The matching postfix consumes the overflow counter.
                t_overflow++;
                Interlocked.Increment(ref overflowEvents);
                return;
            }

            stack[depth].SlotIndex = slot;
            stack[depth].ChildTicks = 0L;
            stack[depth].StartTimestamp = Stopwatch.GetTimestamp();
            t_depth = depth + 1;
        }

        [HarmonyPriority(Priority.Last)]
        public static void Postfix(MethodBase __originalMethod)
        {
            int depth = t_depth;
            if (depth == 0 || __originalMethod == null)
                return;

            long end = Stopwatch.GetTimestamp();

            int slot;
            if (!slotLookup.TryGetValue(__originalMethod, out slot))
                return;

            // Calls skipped because the stack was full are innermost (LIFO) - consume them first.
            if (t_overflow > 0 && depth == MaxDepth)
            {
                t_overflow--;
                return;
            }

            Frame[] stack = t_stack;
            int top = depth - 1;
            if (stack[top].SlotIndex != slot)
            {
                // An inner profiled call likely threw an exception and skipped its Postfix.
                // Unwind to the matching enclosing frame if present; otherwise leave the stack intact.
                int match = -1;
                for (int i = top - 1; i >= 0; i--)
                {
                    if (stack[i].SlotIndex == slot)
                    {
                        match = i;
                        break;
                    }
                }
                if (match < 0)
                    return;
                top = match;
            }

            long start = stack[top].StartTimestamp;
            long inclusive = end - start;
            if (inclusive < 0L) inclusive = 0L;
            long self = inclusive - stack[top].ChildTicks;
            if (self < 0L) self = 0L;

            t_depth = top;
            if (top > 0)
                stack[top - 1].ChildTicks += inclusive;

            // Ignore warmup-straddling frames and post-stop trailing calls, while still popping the stack cleanly.
            if (!recording || start < Volatile.Read(ref recordingStartTimestamp))
                return;

            if (Environment.CurrentManagedThreadId == mainThreadId)
            {
                long[] selfArr = mainSelfTicks;
                long[] inclArr = mainInclusiveTicks;
                long[] callArr = mainCallCounts;
                long[] maxArr = mainMaxCallTicks;
                if ((uint)slot >= (uint)selfArr.Length || (uint)slot >= (uint)maxArr.Length
                    || (uint)slot >= (uint)inclArr.Length || (uint)slot >= (uint)callArr.Length)
                    return;

                selfArr[slot] += self;
                inclArr[slot] += inclusive;
                callArr[slot]++;
                if (self > maxArr[slot])
                    maxArr[slot] = self;
            }
            else
            {
                long[] selfArr = workerSelfTicks;
                long[] inclArr = workerInclusiveTicks;
                long[] callArr = workerCallCounts;
                long[] maxArr = workerMaxCallTicks;
                if ((uint)slot >= (uint)selfArr.Length || (uint)slot >= (uint)maxArr.Length
                    || (uint)slot >= (uint)inclArr.Length || (uint)slot >= (uint)callArr.Length)
                    return;

                Interlocked.Add(ref selfArr[slot], self);
                Interlocked.Add(ref inclArr[slot], inclusive);
                Interlocked.Increment(ref callArr[slot]);

                long current = Volatile.Read(ref maxArr[slot]);
                while (self > current)
                {
                    long previous = Interlocked.CompareExchange(ref maxArr[slot], self, current);
                    if (previous == current)
                        break;
                    current = previous;
                }
            }
        }
    }
}
