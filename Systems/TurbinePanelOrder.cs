using System;
using System.Collections.Generic;

namespace DynamicWindSolar.Systems
{
    internal static class TurbinePanelOrder
    {
        internal static bool MoveAppendedBefore<T>(List<T> sections, T added, Func<T, bool> follows) where T : class
        {
            if (sections == null || sections.Count == 0 || sections[sections.Count - 1] != added)
                return false;

            int index = sections.FindIndex(section => follows(section));
            if (index < 0)
                return false;

            sections.Insert(index, added);
            sections.RemoveAt(sections.Count - 1);
            return true;
        }
    }
}
