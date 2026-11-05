using Verse;
using System.Collections.Generic;

namespace CelesFeature
{
    public class Celes_VerbInfo
    {
        public string iconPath;
        public string defaultLabel;
        public string defaultDesc;
        // A 批（2026-10-30，2026-10-31 修订）：该模式对 AccuracyTouch/Short/Medium/Long 的偏移。
        // 由 Celes_StatPart_MultiVerbAccuracy（XML 补丁挂到 AccuracyBase.parts）按
        // comp.verbIndex 取用：正值=提高、负值=降低（与 XML 同号）；缺省 0 = 不改变。
        // 该 part 位于 StatPart_Quality 之前，最终值 = (base + offset) × quality。
        public float accuracyOffset = 0f;
    }
}