using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // 通用爆炸弹丸（原 FragTwoStage，测试用破片两段）：
    //  · 直击 def = def.projectile.damageDef（Celes_FragDirect），amount/AP 取 projectile；
    //    仅 hitThing != null && !blockedByShield 才结算，SetApplyAllDamage(true) 走多部位枪伤；
    //  · 爆炸 def = 弹丸 def 上 Celes_FanExplosionExtension.damageDef（Celes_FragExplosion），
    //    固定圆形（DoCircular：affectedAngle=null、ignoredThings=null）；
    //  · 中心：命中不可通行/满填充墙 -> 墙前格；命中 pawn/其他建筑 -> 命中物当前格；未命中 -> 落点。
    //    pawn 用当前格而不是发射落点，保证移动目标仍以自身格为圆心。
    //    破片不启用墙后扩散，绝不把爆炸中心放到墙体格。
    public class Celes_Projectile_ExplodeProj : Bullet
    {
        protected override void Impact(Thing hitThing, bool blockedByShield = false)
        {
            Map map = base.Map;
            IntVec3 center = ResolveExplosionCenter(hitThing, map);
            Celes_FanExplosionExtension ext = def.GetModExtension<Celes_FanExplosionExtension>();

            if (hitThing != null && !blockedByShield)
            {
                ApplyDirectDamage(hitThing);
            }

            if (ext != null)
            {
                if (map != null)
                {
                    Celes_FanExplosion.DoCircular(map, center, launcher, hitThing,
                        equipmentDef, def, ext);
                }
            }
            else
            {
                Log.WarningOnce(
                    "[Celes] " + def.defName + " 缺少 Celes_FanExplosionExtension，破片爆炸未触发。",
                    def.shortHash);
            }

            if (!Destroyed)
            {
                Destroy();
            }
        }

        private void ApplyDirectDamage(Thing hitThing)
        {
            DamageDef directDef = def.projectile.damageDef;
            if (directDef == null)
                return;

            bool instigatorGuilty = !(launcher is Pawn pawn) || !pawn.Drafted;
            DamageInfo dinfo = new DamageInfo(
                directDef,
                DamageAmount,
                ArmorPenetration,
                TravelAngle(),
                launcher,
                null,
                equipmentDef,
                DamageInfo.SourceCategory.ThingOrUnknown,
                intendedTarget.Thing,
                instigatorGuilty);
            // 破片直击：多部位枪伤（DamageWorker_AddInjury 的 ApplyAllDamage 分支）。
            dinfo.SetApplyAllDamage(true);
            dinfo.SetWeaponQuality(equipmentQuality);

            BattleLogEntry_RangedImpact log = new BattleLogEntry_RangedImpact(
                launcher, hitThing, intendedTarget.Thing, equipmentDef, def, targetCoverDef);
            Find.BattleLog.Add(log);
            hitThing.TakeDamage(dinfo).AssociateWithLog(log);
            (hitThing as Pawn)?.stances?.stagger.Notify_BulletImpact(this);
        }

        private IntVec3 ResolveExplosionCenter(Thing hitThing, Map map)
        {
            if (hitThing == null || map == null)
                return ExactPosition.ToIntVec3();

            // pawn 等非建筑用命中物当前格：弹丸飞行期间目标可能移动，
            // 用发射落点会让爆炸中心落在目标身后一格。
            if (!(hitThing is Building building))
            {
                IntVec3 hitCellNow = hitThing.Position;
                return hitCellNow.IsValid && hitCellNow.InBounds(map)
                    ? hitCellNow
                    : ExactPosition.ToIntVec3();
            }

            IntVec3 hitCell = building.OccupiedRect().ClosestCellTo(ExactPosition.ToIntVec3());
            if (!hitCell.IsValid || !hitCell.InBounds(map))
                hitCell = building.Position;

            // 只有不可通行或满填充建筑（墙、关闭的门）才改为墙前格；沙袋等低填充可通行建筑走命中格。
            if (building.def.passability != Traversability.Impassable
                && building.def.Fillage != FillCategory.Full)
            {
                return hitCell;
            }

            Vector3 dir = (destination - origin).Yto0();
            dir = dir.sqrMagnitude > 0.0001f ? dir.normalized : Vector3.zero;

            IntVec3 wallFront = (hitCell.ToVector3() - dir).ToIntVec3();
            if (wallFront.IsValid && wallFront.InBounds(map) && !IsWallCell(wallFront, map))
                return wallFront;

            // 出界/墙前格仍是墙：退回弹丸命中前所在格（拦截路径的 base.Position = 墙前一格）。
            if (base.Position.IsValid && base.Position.InBounds(map))
                return base.Position;

            return hitCell;
        }

        private static bool IsWallCell(IntVec3 cell, Map map)
        {
            Building edifice = cell.GetEdifice(map);
            return edifice != null
                && (edifice.def.passability == Traversability.Impassable
                    || edifice.def.Fillage == FillCategory.Full);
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
