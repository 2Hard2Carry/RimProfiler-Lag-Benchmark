using System;
using System.Collections.Generic;

namespace RimProfiler.Core
{
    /// <summary>
    /// Informational notes for well-known frameworks and performance mods whose CPU time is often
    /// misunderstood as a single-mod bug. Displayed beneath matching mods when real CPU share exceeds 1.5%.
    /// </summary>
    public static class KnownModNotes
    {
        public const double DisplayThresholdPercent = 1.5;

        private static readonly Dictionary<string, string> Notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            {
                "oskarpotocki.vanillafactionsexpandedcore",
                "Vanilla Expanded Framework executes shared code for all VE mods; high usage is expected with large VE modlists and does not mean a single item is broken."
            },
            {
                "erdelf.humanoidalienraces",
                "Humanoid Alien Races (HAR) handles custom race rendering, apparel, and pawn logic across alien pawns."
            },
            {
                "brrainz.harmony",
                "Reflects Harmony patching overhead when many mods hook the same base methods."
            },
            {
                "dubwise.dubsperformanceanalyzer",
                "Profiling another active performance analyzer can introduce measurement overhead or false positives."
            },
            {
                "krkr.rocketman",
                "RocketMan alters tick scheduling and caching, which can shift raw tick timings."
            },
            {
                "bs.performance",
                "Performance Fish optimizes/replaces vanilla hot paths via transpilers; high time under its transpiled methods often reflects base-game work running through its optimized path."
            },
            {
                "edb.preparecarefully",
                "Known to replace vanilla pawn generation and cause progressive save bloat and TPS/FPS degradation in long colonies."
            },
        };

        public static bool TryGetNote(string packageId, out string note)
        {
            note = null;
            if (string.IsNullOrEmpty(packageId))
                return false;

            string key = packageId.Trim();
            if (Notes.TryGetValue(key, out note))
                return true;

            if (key.EndsWith("_steam", StringComparison.OrdinalIgnoreCase))
            {
                key = key.Substring(0, key.Length - 6);
                if (Notes.TryGetValue(key, out note))
                    return true;
            }

            return false;
        }
    }
}
