using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // 重力锤近战扇形：用自定义 Verb 取代 DamageWorker_AddInjury.Apply Postfix（零新增 Harmony）。
    // XML：ManeuverDef Celes_MaulSmash 的 verb.verbClass 指向本类，
    //      verb.meleeDamageDef = Celes_MaulBlunt（扩展挂在 DamageDef 上）。
    // 流程：base 直击 → 读 verbProps.meleeDamageDef 的 Celes_FanExplosionExtension →
    //      Celes_FanExplosion.Do(center=目标格, angle=Atan2(-(z),x), excludePrimaryTarget 由 XML 给)。
    // 注意：base 可能摧毁目标，中心/地图/朝向必须在 base 前捕获。
    public class Celes_Verb_MeleeAreaDamage : Verb_MeleeAttackDamage
    {
        protected override DamageWorker.DamageResult ApplyMeleeDamageToTarget(LocalTargetInfo target)
        {
            Thing targetThing = target.Thing;
            Pawn casterPawn = CasterPawn;
            Map map = casterPawn?.MapHeld ?? targetThing?.Map;
            IntVec3 center = targetThing?.Position ?? target.Cell;
            ThingDef weaponDef = EquipmentSource?.def;

            float centerAngle = 0f;
            if (casterPawn != null && center.IsValid)
            {
                centerAngle = Mathf.Atan2(
                    -(center.z - casterPawn.Position.z),
                    center.x - casterPawn.Position.x) * Mathf.Rad2Deg;
            }

            // 先结算原版直击（Celes_MaulBlunt / DamageWorker_Blunt）。
            DamageWorker.DamageResult result = base.ApplyMeleeDamageToTarget(target);

            Celes_FanExplosionExtension ext =
                verbProps.meleeDamageDef?.GetModExtension<Celes_FanExplosionExtension>();
            if (ext == null || map == null || targetThing == null || casterPawn == null)
                return result;

            Celes_FanExplosion.Do(map, center, centerAngle, casterPawn, targetThing, weaponDef, null, ext);
            return result;
        }
    }
}
