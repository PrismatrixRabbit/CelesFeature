using System.Collections.Generic;
using Verse;

namespace CelesFeature
{
    public class Celes_BodyPartTagMultiplier
    {
        public BodyPartTagDef tag;
        public float multiplier = 1f;
    }

    // 按命中部位的 BodyPartTag 乘伤害倍率。
    // 多条命中时取最大倍率（不连乘）；倍率在 ReduceDamageToPreserveOutsideParts 之前生效，
    // 以便与 DamageDef.overkillPctToDestroyPart（断肢/毁部位判定）协同。
    public class Celes_BodyPartTagDamageMultiplierExtension : DefModExtension
    {
        public List<Celes_BodyPartTagMultiplier> entries = new List<Celes_BodyPartTagMultiplier>();
    }
}
