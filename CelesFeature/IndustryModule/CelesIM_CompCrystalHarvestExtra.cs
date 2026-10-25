using System.Collections.Generic;
using Verse;

namespace CelesFeature
{
    public class CelesIM_CompProperties_CrystalHarvestExtra : CompProperties
    {
        public ThingDef extraYieldDef;
        public int extraYieldCount;

        public CelesIM_CompProperties_CrystalHarvestExtra()
        {
            compClass = typeof(CelesIM_CompCrystalHarvestExtra);
        }
    }

    // 收获时追加固定产出（不受技能/难度影响）；主产出仍走原版 Plant 收获链。
    public class CelesIM_CompCrystalHarvestExtra : ThingComp
    {
        public CelesIM_CompProperties_CrystalHarvestExtra Props =>
            (CelesIM_CompProperties_CrystalHarvestExtra)props;

        public override IEnumerable<ThingDefCountClass> GetAdditionalHarvestYield()
        {
            if (Props.extraYieldDef == null || Props.extraYieldCount <= 0)
                yield break;
            yield return new ThingDefCountClass(Props.extraYieldDef, Props.extraYieldCount);
        }
    }
}
