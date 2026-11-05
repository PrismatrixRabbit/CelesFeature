using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // 扇形/圆形爆炸的静态薄封装：
    //  · 只负责 ignoredThings（仅由 excludePrimaryTarget + primaryTarget 生成）、
    //    affectedAngle（半角 center±d）与 GenExplosion 参数落位；
    //  · 中心不后移；不忽略 instigator；direction 固定 null（避免 needLOSToCell 额外限制）。
    //  · 通用爆炸弹丸（ExplodeProj）使用 DoCircular：强制 affectedAngle=null、ignoredThings=null。
    public static class Celes_FanExplosion
    {
        public static void Do(
            Map map,
            IntVec3 center,
            float centerAngle,
            Thing instigator,
            Thing primaryTarget,
            ThingDef weaponDef,
            ThingDef projectileDef,
            Celes_FanExplosionExtension ext)
        {
            if (!CanExplode(map, center, ext))
                return;

            List<Thing> ignoredThings = null;
            if (ext.excludePrimaryTarget && primaryTarget != null)
            {
                ignoredThings = new List<Thing>(1) { primaryTarget };
            }

            float halfAngle = Mathf.Clamp(ext.halfAngleDegrees, 0f, 180f);
            if (halfAngle <= 0f)
            {
                DoExplosion(map, center, instigator, primaryTarget, weaponDef, projectileDef,
                    ext, ignoredThings, null, true, true, 1f);
                return;
            }

            float angle = NormalizeAngle(centerAngle);
            float min = angle - halfAngle;
            float max = angle + halfAngle;

            // DamageWorker.ExplosionCellsToHit 的角度比较不做 ±180 环绕。
            // 跨 ±180 时拆成两段，两段都开视觉（每个 Explosion 的格点爆点只覆盖自己的半扇区，
            // 关掉第二段视觉会让朝西的扇形只剩一半可见）；声音/震屏仍只出一次。
            // 同中心会有两次中心闪光，但完全重叠，实际表现是同一团爆心。
            if (min < -180f)
            {
                DoExplosion(map, center, instigator, primaryTarget, weaponDef, projectileDef,
                    ext, ignoredThings, new FloatRange(min + 360f, 180f), true, true, 1f);
                DoExplosion(map, center, instigator, primaryTarget, weaponDef, projectileDef,
                    ext, ignoredThings, new FloatRange(-180f, max), true, false, 0f);
            }
            else if (max > 180f)
            {
                DoExplosion(map, center, instigator, primaryTarget, weaponDef, projectileDef,
                    ext, ignoredThings, new FloatRange(min, 180f), true, true, 1f);
                DoExplosion(map, center, instigator, primaryTarget, weaponDef, projectileDef,
                    ext, ignoredThings, new FloatRange(-180f, max - 360f), true, false, 0f);
            }
            else
            {
                DoExplosion(map, center, instigator, primaryTarget, weaponDef, projectileDef,
                    ext, ignoredThings, new FloatRange(min, max), true, true, 1f);
            }
        }

        // 通用爆炸弹丸（ExplodeProj）专用：圆形、不忽略任何 Thing（命中物吃直击 + 爆炸）。
        public static void DoCircular(
            Map map,
            IntVec3 center,
            Thing instigator,
            Thing primaryTarget,
            ThingDef weaponDef,
            ThingDef projectileDef,
            Celes_FanExplosionExtension ext)
        {
            if (!CanExplode(map, center, ext))
                return;

            DoExplosion(map, center, instigator, primaryTarget, weaponDef, projectileDef,
                ext, null, null, true, true, 1f);
        }

        private static void DoExplosion(
            Map map,
            IntVec3 center,
            Thing instigator,
            Thing primaryTarget,
            ThingDef weaponDef,
            ThingDef projectileDef,
            Celes_FanExplosionExtension ext,
            List<Thing> ignoredThings,
            FloatRange? affectedAngle,
            bool visuals,
            bool sounds,
            float shakeMultiplier)
        {
            GenExplosion.DoExplosion(
                center,
                map,
                ext.radius,
                ext.damageDef,
                instigator,
                ext.damageAmount,
                ext.armorPenetration,
                ext.explosionSound,
                weaponDef,
                projectileDef,
                primaryTarget,
                null,
                0f,
                1,
                null,
                null,
                255,
                false,
                null,
                0f,
                1,
                0f,
                ext.damageFalloff,
                null,
                ignoredThings,
                affectedAngle,
                ext.doVisualEffects && visuals,
                ext.propagationSpeed,
                0f,
                ext.doSoundEffects && sounds,
                null,
                ext.screenShakeFactor * shakeMultiplier);
        }

        private static bool CanExplode(Map map, IntVec3 center, Celes_FanExplosionExtension ext)
        {
            return map != null
                && ext != null
                && ext.damageDef != null
                && center.IsValid
                && center.InBounds(map);
        }

        private static float NormalizeAngle(float angle)
        {
            if (float.IsNaN(angle) || float.IsInfinity(angle))
                return 0f;
            angle %= 360f;
            if (angle > 180f)
                angle -= 360f;
            else if (angle < -180f)
                angle += 360f;
            return angle;
        }
    }
}
