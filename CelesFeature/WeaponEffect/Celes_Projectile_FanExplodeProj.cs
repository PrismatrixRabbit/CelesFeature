using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // 扇形爆炸弹丸（原 FanAP）：
    //  · base.Impact 单发高伤（def.projectile.damageDef = Celes_APDirect）；
    //  · 命中格 impactCell：pawn 等用其当前格（移动目标也跟随）；建筑取最近占位格；
    //    不用 base.Position；
    //  · 弹丸 def 上 Celes_FanExplosionExtension 存在时，以 impactCell 为中心、朝 origin->destination
    //    方向做扇形；excludePrimaryTarget=true 时命中物只吃直击（ignoredThings，不含 instigator）；
    //  · 1 格墙：中心=墙格，原版 skipFirstCell 让墙后扩散；2 格+：第二格阻挡（不做穿透）。
    public class Celes_Projectile_FanExplodeProj : Bullet
    {
        protected override void Impact(Thing hitThing, bool blockedByShield = false)
        {
            Map map = base.Map;
            IntVec3 impactCell = ResolveImpactCell(hitThing, map);
            float centerAngle = TravelAngle();
            Celes_FanExplosionExtension ext = def.GetModExtension<Celes_FanExplosionExtension>();

            // base.Impact 负责直击、命中特效与 Destroy；参数先捕获，避免 Destroy 后取状态。
            Thing instigator = launcher;
            ThingDef weaponDef = equipmentDef;
            ThingDef projectileDef = def;

            base.Impact(hitThing, blockedByShield);

            if (ext != null && map != null)
            {
                Celes_FanExplosion.Do(map, impactCell, centerAngle, instigator, hitThing,
                    weaponDef, projectileDef, ext);
            }

            if (!Destroyed)
            {
                Destroy();
            }
        }

        private IntVec3 ResolveImpactCell(Thing hitThing, Map map)
        {
            if (hitThing == null)
                return ExactPosition.ToIntVec3();

            // pawn 等非建筑用命中物当前格：弹丸要飞几十 tick，目标可能已移动；
            // ExactPosition 是发射时算出的落点，会落在目标身后一格。
            // 建筑仍取离弹丸最近的占位格（多格墙的迎弹面）。
            IntVec3 cell = hitThing is Building
                ? hitThing.OccupiedRect().ClosestCellTo(ExactPosition.ToIntVec3())
                : hitThing.Position;
            if (cell.IsValid && (map == null || cell.InBounds(map)))
                return cell;
            return ExactPosition.ToIntVec3();
        }

        private float TravelAngle()
        {
            Vector3 delta = destination - origin;
            if (delta.sqrMagnitude < 0.0001f)
                return 0f;
            return Mathf.Atan2(-delta.z, delta.x) * Mathf.Rad2Deg;
        }
    }
}
