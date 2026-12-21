using RimProfiler.UI;
using RimWorld;
using UnityEngine;

namespace RimProfiler
{
    /// <summary>Bottom-bar Main Tab window ("Profiler").</summary>
    public sealed class MainTabWindow_Profiler : MainTabWindow
    {
        public override Vector2 RequestedTabSize => new Vector2(540f, 580f);

        public override void DoWindowContents(Rect inRect)
        {
            ProfilerControlPanel.Draw(inRect, false);
        }
    }
}
