using System.Collections.Generic;
using Verse;

namespace CelesFeature
{
    // 切割枪 tag 倍率：用自定义 DamageWorker 取代 ApplySpecialEffectsToPart 前缀补丁（零新增 Harmony）。
    // XML：damageDef 的 <workerClass> 指向 CelesFeature.Celes_DamageWorker_Cutting。
    // 在 base.ApplySpecialEffectsToPart（内部 ReduceDamageToPreserveOutsideParts）之前乘倍率，
    // 与 overkillPctToDestroyPart 协同；多 tag 取最大、不连乘。
    public class Celes_DamageWorker_Cutting : DamageWorker_AddInjury
    {
        protected override void ApplySpecialEffectsToPart(Pawn pawn, float totalDamage,
            DamageInfo dinfo, DamageWorker.DamageResult result)
        {
            totalDamage = ApplyBodyPartTagMultiplier(totalDamage, dinfo);
            base.ApplySpecialEffectsToPart(pawn, totalDamage, dinfo, result);
        }

        private static float ApplyBodyPartTagMultiplier(float totalDamage, DamageInfo dinfo)
        {
            if (totalDamage <= 0f || dinfo.Def == null || dinfo.HitPart?.def == null)
                return totalDamage;

            Celes_BodyPartTagDamageMultiplierExtension ext =
                dinfo.Def.GetModExtension<Celes_BodyPartTagDamageMultiplierExtension>();
            if (ext == null || ext.entries == null || ext.entries.Count == 0)
                return totalDamage;

            List<BodyPartTagDef> partTags = dinfo.HitPart.def.tags;
            if (partTags == null || partTags.Count == 0)
                return totalDamage;

            float best = 1f;
            bool found = false;
            for (int i = 0; i < ext.entries.Count; i++)
            {
                Celes_BodyPartTagMultiplier entry = ext.entries[i];
                if (entry == null || entry.tag == null
                    || float.IsNaN(entry.multiplier) || entry.multiplier < 0f)
                {
                    continue;
                }

                if (!partTags.Contains(entry.tag))
                    continue;

                if (!found || entry.multiplier > best)
                {
                    best = entry.multiplier;
                    found = true;
                }
            }

            return found ? totalDamage * best : totalDamage;
        }
    }
}
