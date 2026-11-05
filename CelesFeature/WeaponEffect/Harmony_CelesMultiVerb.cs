using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    [StaticConstructorOnStartup]
    public static class Harmony_CelesMultiVerb
    {
        // [事实] 参照 AzWeaponLib verbPriorities（Patch_ThingDef 反编译段）
        private static readonly HashSet<int> verbPriorities = new HashSet<int>
        {
            3555, // WarmupTime
            5500, // Damage
            5450, // ExtraDamage
            5400, // ArmorPenetration
            5410, // BuildingDamageFactor
            5430, // BuildingDamageFactorPassable
            5420, // BuildingDamageFactorImpassable
            5402, // StoppingPower
            5391, // BurstShotCount
            5395, // BurstShotFireRate
            5390, // Range
        };
        // ── Patch 挂载（2026-08-15 起：Prefix 替代 Transpiler——IL 零改动，多 Mod 组合安全；FD-G06 清理过期标题）──
        static Harmony_CelesMultiVerb()
        {
            Harmony harmony = new Harmony("CelesFeature.MultiVerb");
            // 2026-08-15 鲁棒性修正：Transpiler → Prefix——Transpiler 修改 IL 使其他 Mod 的 Transpiler 基础改变（多 Mod 顺序组合必然敏感）；
            //   Prefix 不碰 IL，其他 Mod 的 Transpiler/Postfix 不受影响（多 Prefix 短路链敏感度远低于 IL 组合）
            harmony.Patch(
                AccessTools.PropertyGetter(typeof(VerbTracker), nameof(VerbTracker.PrimaryVerb)),
                prefix: new HarmonyMethod(typeof(Harmony_CelesMultiVerb), nameof(Prefix_PrimaryVerb))
            );
            // [事实] 1D: Postfix ThingDef.SpecialDisplayStats
            harmony.Patch(
                AccessTools.Method(typeof(ThingDef), nameof(ThingDef.SpecialDisplayStats)),
                postfix: new HarmonyMethod(typeof(Harmony_CelesMultiVerb), nameof(Postfix_SpecialDisplayStats))
            );
            // [事实] AzWeaponLib Patch ②：拦截 CreateVerbTargetCommand（private 方法，需传参类型）
            harmony.Patch(
                AccessTools.Method(typeof(VerbTracker), "CreateVerbTargetCommand",
                    new[] { typeof(Thing), typeof(Verb) }),
                postfix: new HarmonyMethod(typeof(Harmony_CelesMultiVerb), nameof(Postfix_CreateVerbTargetCommand))
            );
        }
        // Prefix 短路（2026-08-15 替代 Transpiler）：多武器时返回我们指定的 verb，否则走原 getter
        public static bool Prefix_PrimaryVerb(VerbTracker __instance, ref Verb __result)
        {
            Verb verb = GetMultiVerbPrimaryVerb(__instance);
            if (verb == null) return true;   // 走原逻辑
            __result = verb;
            return false;
        }
        private static Verb GetMultiVerbPrimaryVerb(VerbTracker tracker)
        {
            if (tracker.directOwner is CompEquippable ce)
            {
                var comp = ce.parent.TryGetComp<Celes_CompMultiVerb>();
                if (comp != null)
                {
                    var verbs = tracker.AllVerbs;
                    int idx = comp.verbIndex;
                    if (idx >= 0 && idx < verbs.Count)
                        return verbs[idx];
                }
            }
            return null;
        }
        // ── 1D: Stats Postfix ──
        public static IEnumerable<StatDrawEntry> Postfix_SpecialDisplayStats(
            IEnumerable<StatDrawEntry> entries, ThingDef __instance, StatRequest req)
        {
            List<StatDrawEntry> list = new List<StatDrawEntry>(entries);
            List<VerbProperties> verbs = __instance.Verbs;
            if (verbs == null || verbs.Count != 2)
                return list;
            Celes_CompProperties_MultiVerb compProps = __instance.GetCompProperties<Celes_CompProperties_MultiVerb>();
            if (compProps == null || compProps.verbInfos == null || compProps.verbInfos.Count < 2)
                return list;
            VerbProperties verbA = verbs[0];
            VerbProperties verbB = verbs[1];
            ProjectileProperties projA = verbA.defaultProjectile?.projectile;
            ProjectileProperties projB = verbB.defaultProjectile?.projectile;
            // [事实] ThingDef.md 第2103行: Pawn→PawnCombat, 其他→Weapon_Ranged
            StatCategoryDef cat = (__instance.category == ThingCategory.Pawn)
                ? StatCategoryDefOf.PawnCombat
                : StatCategoryDefOf.Weapon_Ranged;
            // ① 移除原版 Verb 相关条目
            list.RemoveAll(e => e.category == cat
                && verbPriorities.Contains(e.DisplayPriorityWithinCategory));
            // ② 计算所有属性值
            float warmupA = verbA.warmupTime;
            float warmupB = verbB.warmupTime;
            float dmgA = projA?.GetDamageAmount(req.Thing, null) ?? 0f;
            float dmgB = projB?.GetDamageAmount(req.Thing, null) ?? 0f;
            float extA = ExtraDamageTotal(projA);
            float extB = ExtraDamageTotal(projB);
            float armorA = projA?.GetArmorPenetration(req.Thing, null) ?? 0f;
            float armorB = projB?.GetArmorPenetration(req.Thing, null) ?? 0f;
            float spA = projA?.stoppingPower ?? 0f;
            float spB = projB?.stoppingPower ?? 0f;
            if (req.HasThing && req.Thing.TryGetComp(out CompUniqueWeapon uw))
            {
                spA += uw.TraitsListForReading.Sum(t => t.additionalStoppingPower);
                spB += uw.TraitsListForReading.Sum(t => t.additionalStoppingPower);
            }
            float rangeA = verbA.range;
            float rangeB = verbB.range;
            int burstA = verbA.burstShotCount;
            int burstB = verbB.burstShotCount;
            float rateA = burstA > 1
                ? (verbA.ticksBetweenBurstShots > 0
                    ? 60f / verbA.ticksBetweenBurstShots.TicksToSeconds()
                    : float.PositiveInfinity)
                : 0f;
            float rateB = burstB > 1
                ? (verbB.ticksBetweenBurstShots > 0
                    ? 60f / verbB.ticksBetweenBurstShots.TicksToSeconds()
                    : float.PositiveInfinity)
                : 0f;
            float bldA = projA?.damageDef?.buildingDamageFactor ?? 1f;
            float bldB = projB?.damageDef?.buildingDamageFactor ?? 1f;
            float bldPassA = projA?.damageDef?.buildingDamageFactorPassable ?? 1f;
            float bldPassB = projB?.damageDef?.buildingDamageFactorPassable ?? 1f;
            float bldImpA = projA?.damageDef?.buildingDamageFactorImpassable ?? 1f;
            float bldImpB = projB?.damageDef?.buildingDamageFactorImpassable ?? 1f;
                        // ③ 构建模式 A / B / 共同条目
            List<StatDrawEntry> entriesA = new List<StatDrawEntry>();
            List<StatDrawEntry> entriesB = new List<StatDrawEntry>();
            List<StatDrawEntry> commonEntries = new List<StatDrawEntry>();

            int priA = 5509;
            int priB = 5489;
            int priCommon = 5388;

            // 相同值进共同区；不同值进 A/B；null 表示该侧不存在此 stat。
            void AddPair(
                Func<int, StatDrawEntry> makeA,
                Func<int, StatDrawEntry> makeB,
                bool sameValue,
                bool commonWhenEqual)
            {
                if (makeA == null && makeB == null)
                    return;

                if (makeA == null)
                {
                    entriesB.Add(makeB(priB--));
                    return;
                }

                if (makeB == null)
                {
                    entriesA.Add(makeA(priA--));
                    return;
                }

                if (sameValue && commonWhenEqual)
                {
                    // 共同条目必须用 priCommon；5388 < 分隔线 5389
                    commonEntries.Add(makeA(priCommon--));
                    return;
                }

                entriesA.Add(makeA(priA--));
                entriesB.Add(makeB(priB--));
            }

            // 伤害 — 保持 A/B 两份
            AddPair(
                p => DamageEntry(cat, dmgA, projA, req, p),
                p => DamageEntry(cat, dmgB, projB, req, p),
                sameValue: false,
                commonWhenEqual: false);

            // 额外伤害 — 只有存在侧显示；签名相同才合并
            string extSigA = ExtraDamageSignature(projA);
            string extSigB = ExtraDamageSignature(projB);
            Func<int, StatDrawEntry> makeExtA = null;
            Func<int, StatDrawEntry> makeExtB = null;
            if (extSigA != "")
                makeExtA = p => ExtraDamageEntry(cat, projA, extA, p);
            if (extSigB != "")
                makeExtB = p => ExtraDamageEntry(cat, projB, extB, p);

            AddPair(
                makeExtA,
                makeExtB,
                sameValue: extSigA == extSigB,
                commonWhenEqual: true);

            // 建筑伤害 — 相同非 1 才合并；不同只显示非 1 侧
            void AddBuildingStat(float a, float b, string label, string explanationKey)
            {
                bool hasA = !Mathf.Approximately(a, 1f);
                bool hasB = !Mathf.Approximately(b, 1f);

                Func<int, StatDrawEntry> makeA = null;
                Func<int, StatDrawEntry> makeB = null;
                if (hasA)
                    makeA = p => BuildingDmgEntry(cat, label, explanationKey, a, p);
                if (hasB)
                    makeB = p => BuildingDmgEntry(cat, label, explanationKey, b, p);

                AddPair(
                    makeA,
                    makeB,
                    sameValue: Mathf.Approximately(a, b),
                    commonWhenEqual: true);
            }

            AddBuildingStat(bldA, bldB,
                "BuildingDamageFactor".Translate(),
                "BuildingDamageFactorExplanation".Translate());
            AddBuildingStat(bldPassA, bldPassB,
                "BuildingDamageFactorPassable".Translate(),
                "BuildingDamageFactorPassableExplanation".Translate());
            AddBuildingStat(bldImpA, bldImpB,
                "BuildingDamageFactorImpassable".Translate(),
                "BuildingDamageFactorImpassableExplanation".Translate());

            // 抑止能力
            AddPair(
                p => StoppingPowerEntry(cat, spA, req, p),
                p => StoppingPowerEntry(cat, spB, req, p),
                sameValue: Mathf.Approximately(spA, spB),
                commonWhenEqual: true);

            // 护甲穿透
            AddPair(
                p => ArmorPenEntry(cat, projA, armorA, req, p),
                p => ArmorPenEntry(cat, projB, armorB, req, p),
                sameValue: Mathf.Approximately(armorA, armorB),
                commonWhenEqual: true);

            // Burst 捆绑规则（射速在前、连射次数在后）
            bool hasBurstA = burstA > 1;
            bool hasBurstB = burstB > 1;
            bool sameBurst = hasBurstA && hasBurstB
                && burstA == burstB
                && (rateA == rateB || Mathf.Approximately(rateA, rateB));

            if (sameBurst)
            {
                commonEntries.Add(BurstRateEntry(cat, verbA, rateA, req, priCommon--));
                commonEntries.Add(BurstCountEntry(cat, verbA, burstA, req, priCommon--));
            }
            else
            {
                if (hasBurstA)
                {
                    entriesA.Add(BurstRateEntry(cat, verbA, rateA, req, priA--));
                    entriesA.Add(BurstCountEntry(cat, verbA, burstA, req, priA--));
                }
                if (hasBurstB)
                {
                    entriesB.Add(BurstRateEntry(cat, verbB, rateB, req, priB--));
                    entriesB.Add(BurstCountEntry(cat, verbB, burstB, req, priB--));
                }
            }

            // 射程
            AddPair(
                p => RangeEntry(cat, rangeA, req, p),
                p => RangeEntry(cat, rangeB, req, p),
                sameValue: Mathf.Approximately(rangeA, rangeB),
                commonWhenEqual: true);

            // 瞄准时间
            AddPair(
                p => WarmupEntry(cat, warmupA, req, p),
                p => WarmupEntry(cat, warmupB, req, p),
                sameValue: Mathf.Approximately(warmupA, warmupB),
                commonWhenEqual: true);

            // ④ 拼接
            bool hasModeEntries = entriesA.Count > 0 || entriesB.Count > 0;
            if (hasModeEntries)
            {
                list.Add(new StatDrawEntry(cat,
                    "----- " + compProps.verbInfos[0].defaultLabel + " -----",
                    "", compProps.verbInfos[0].defaultDesc, 5510));
                list.AddRange(entriesA);
                list.Add(new StatDrawEntry(cat,
                    "----- " + compProps.verbInfos[1].defaultLabel + " -----",
                    "", compProps.verbInfos[1].defaultDesc, 5490));
                list.AddRange(entriesB);
                list.Add(new StatDrawEntry(cat,
                    "----------",
                    "", "", 5389));
            }

            // 共同区：5388 起，必然排在分隔线下方
            list.AddRange(commonEntries);
            return list;
        }

        // ── 值计算辅助方法 ──
        private static float ExtraDamageTotal(ProjectileProperties proj)
        {
            var ext = proj?.damageDef?.GetModExtension<Celes_DamageExtension_ExtraDamages>();
            if (ext?.extraDamages == null) return 0f;
            float total = 0f;
            foreach (Celes_ExtraDamageEntry ed in ext.extraDamages)
                total += ed.amount * ed.chance;
            return total;
        }
        // ── StatDrawEntry 工厂方法 ──
        // [事实] 所有 description 构建逻辑参照 ThingDef.md 对应行号

        private static string ExtraDamageSignature(ProjectileProperties proj)
        {
            var ext = proj?.damageDef?.GetModExtension<Celes_DamageExtension_ExtraDamages>();
            if (ext?.extraDamages == null || ext.extraDamages.Count == 0)
                return "";

            return string.Join("|", ext.extraDamages.Select(e =>
                (e.def?.defName ?? "") + ":" + e.amount + ":" + e.chance + ":" + e.armorPenetration));
        }

        // [事实] ThingDef.md:2129-2133
        private static StatDrawEntry DamageEntry(StatCategoryDef cat, float val,
            ProjectileProperties proj, StatRequest req, int priority)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Stat_Thing_Damage_Desc".Translate());
            sb.AppendLine();
            float finalVal = proj?.GetDamageAmount(req.Thing, sb) ?? val;
            return new StatDrawEntry(cat, "Damage".Translate(), finalVal.ToString("F0"),
                sb.ToString(), priority);
        }

        // [事实] 复用功能三 BuildDescription 逻辑
        private static StatDrawEntry ExtraDamageEntry(StatCategoryDef cat,
            ProjectileProperties proj, float val, int priority)
        {
            var ext = proj?.damageDef?.GetModExtension<Celes_DamageExtension_ExtraDamages>();
            if (ext?.extraDamages == null)
                return null;
            string description = Celes_CompProperties_ExtraDamageStats.BuildDescription(ext.extraDamages);
            return new StatDrawEntry(cat, "Celes_Keyed_ExtraDamageStatLabel".Translate(),
                val.ToString("F0"), description, priority);
        }

        // [事实] ThingDef.md:2136-2143
        private static StatDrawEntry ArmorPenEntry(StatCategoryDef cat,
            ProjectileProperties proj, float val, StatRequest req, int priority)
        {
            StringBuilder sb = new StringBuilder();
            float finalVal = proj?.GetArmorPenetration(req.Thing, sb) ?? val;
            TaggedString desc = "ArmorPenetrationExplanation".Translate();
            if (sb.Length > 0)
                desc += "\n\n" + sb;
            return new StatDrawEntry(cat, "ArmorPenetration".Translate(),
                finalVal.ToStringPercent(), desc, priority);
        }

        // [事实] ThingDef.md:2180-2230
        private static StatDrawEntry StoppingPowerEntry(StatCategoryDef cat, float val,
            StatRequest req, int priority)
        {
            StringBuilder sb = new StringBuilder("StoppingPowerExplanation".Translate());
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("StatsReport_BaseValue".Translate() + ": " + val.ToString("F1"));
            if (req.HasThing && req.Thing.TryGetComp(out CompUniqueWeapon uw))
            {
                foreach (WeaponTraitDef t in uw.TraitsListForReading)
                {
                    if (!Mathf.Approximately(t.additionalStoppingPower, 0f))
                        sb.AppendLine("    " + t.LabelCap + ": " + t.additionalStoppingPower);
                }
            }
            sb.AppendLine();
            sb.AppendLine("StatsReport_FinalValue".Translate() + ": " + val.ToString("F1"));
            return new StatDrawEntry(cat, "StoppingPower".Translate(),
                val.ToString("F1"), sb.ToString(), priority);
        }

        // [事实] ThingDef.md:2242-2272
        private static StatDrawEntry RangeEntry(StatCategoryDef cat, float val,
            StatRequest req, int priority)
        {
            StringBuilder sb = new StringBuilder("Stat_Thing_Weapon_Range_Desc".Translate());
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("StatsReport_BaseValue".Translate() + ": " + val.ToString("F0"));
            if (req.HasThing)
            {
                float mult = req.Thing.GetStatValue(StatDefOf.RangedWeapon_RangeMultiplier);
                val *= mult;
                if (!Mathf.Approximately(mult, 1f))
                {
                    sb.AppendLine();
                    sb.AppendLine("Stat_Thing_Weapon_Range_Multiplier".Translate() + ": x" + mult.ToStringPercent());
                    sb.Append(StatUtility.GetOffsetsAndFactorsFor(StatDefOf.RangedWeapon_RangeMultiplier, req.Thing));
                }
            }
            sb.AppendLine();
            sb.AppendLine("StatsReport_FinalValue".Translate() + ": " + val.ToString("F0"));
            return new StatDrawEntry(cat, "Range".Translate(),
                val.ToString("F0"), sb.ToString(), priority);
        }

        // [事实] ThingDef.md:2105-2124
        private static StatDrawEntry WarmupEntry(StatCategoryDef cat, float val,
            StatRequest req, int priority)
        {
            StringBuilder sb = new StringBuilder("Stat_Thing_Weapon_RangedWarmupTime_Desc".Translate());
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("StatsReport_BaseValue".Translate() + ": " + val.ToString("0.##")
                + " " + "LetterSecond".Translate());
            if (req.HasThing)
            {
                float mult = req.Thing.GetStatValue(StatDefOf.RangedWeapon_WarmupMultiplier);
                val *= mult;
                if (!Mathf.Approximately(mult, 1f))
                {
                    sb.AppendLine();
                    sb.AppendLine("Stat_Thing_Weapon_WarmupTime_Multiplier".Translate() + ": x" + mult.ToStringPercent());
                    sb.Append(StatUtility.GetOffsetsAndFactorsFor(StatDefOf.RangedWeapon_WarmupMultiplier, req.Thing));
                }
            }
            sb.AppendLine();
            sb.AppendLine("StatsReport_FinalValue".Translate() + ": " + val.ToString("0.##")
                + " " + "LetterSecond".Translate());
            return new StatDrawEntry(cat, "RangedWarmupTime".Translate(),
                val.ToString("0.##") + " " + "LetterSecond".Translate(), sb.ToString(), priority);
        }

        // [事实] ThingDef.md:2170-2225
        private static StatDrawEntry BurstCountEntry(StatCategoryDef cat, VerbProperties verb,
            int val, StatRequest req, int priority)
        {
            StringBuilder sb = new StringBuilder("Stat_Thing_Weapon_BurstShotCount_Desc".Translate());
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("StatsReport_BaseValue".Translate() + ": " + val.ToString());
            int finalVal = val;
            if (req.HasThing && req.Thing.TryGetComp(out CompUniqueWeapon uw))
            {
                foreach (WeaponTraitDef t in uw.TraitsListForReading)
                {
                    if (!Mathf.Approximately(t.burstShotCountMultiplier, 1f))
                    {
                        finalVal = (int)(finalVal * t.burstShotCountMultiplier);
                        sb.AppendLine("    " + t.LabelCap + ": " + (t.burstShotCountMultiplier - 1f).ToStringPercent());
                    }
                }
            }
            sb.AppendLine();
            sb.AppendLine("StatsReport_FinalValue".Translate() + ": " + Mathf.CeilToInt(finalVal).ToString());
            return new StatDrawEntry(cat, "BurstShotCount".Translate(),
                Mathf.CeilToInt(finalVal).ToString(), sb.ToString(), priority);
        }

        // [事实] ThingDef.md:2175-2228
        private static StatDrawEntry BurstRateEntry(StatCategoryDef cat, VerbProperties verb,
            float val, StatRequest req, int priority)
        {
            StringBuilder sb = new StringBuilder("Stat_Thing_Weapon_BurstShotFireRate_Desc".Translate());
            sb.AppendLine();
            sb.AppendLine();
            string valStrA = float.IsInfinity(val) ? "Infinity" : val.ToString("0.##");
            sb.AppendLine("StatsReport_BaseValue".Translate() + ": " + valStrA + " rpm");
            float finalVal = val;
            if (req.HasThing && req.Thing.TryGetComp(out CompUniqueWeapon uw))
            {
                foreach (WeaponTraitDef t in uw.TraitsListForReading)
                {
                    if (!Mathf.Approximately(t.burstShotSpeedMultiplier, 1f))
                    {
                        finalVal /= t.burstShotSpeedMultiplier;
                        sb.AppendLine("    " + t.LabelCap + ": " + (1f / t.burstShotSpeedMultiplier).ToStringPercent());
                    }
                }
            }
            string valStrB = float.IsInfinity(finalVal) ? "Infinity" : finalVal.ToString("0.##");
            sb.AppendLine();
            sb.AppendLine("StatsReport_FinalValue".Translate() + ": " + valStrB + " rpm");
            return new StatDrawEntry(cat, "BurstShotFireRate".Translate(),
                valStrB + " rpm", sb.ToString(), priority);
        }

        // [事实] ThingDef.md:2148-2158
        private static StatDrawEntry BuildingDmgEntry(StatCategoryDef cat, string label,
            string explanationKey, float val, int priority)
        {
            return new StatDrawEntry(cat, label,
                val.ToStringPercent(), explanationKey.Translate(), priority);
        }
        
        // ── 1E: CreateVerbTargetCommand Postfix ──
        // [事实] 参照 AzWeaponLib Patch_VerbTracker.Postfix_CreateVerbTargetCommand
        public static void Postfix_CreateVerbTargetCommand(
            Thing ownerThing, Verb verb, VerbTracker __instance, ref Command_VerbTarget __result)
        {
            if (!(__instance.directOwner is CompEquippable ce))
                return;
            var comp = ce.parent.TryGetComp<Celes_CompMultiVerb>();
            if (comp == null)
                return;
            // [修复 2026-10-11] 与 Prefix 同口径越界守卫（原为直索引；verb 初始化异常时 AllVerbs 短于预期会越界）
            List<Verb> allVerbs = __instance.AllVerbs;
            int idx = comp.verbIndex;
            if (idx < 0 || idx >= allVerbs.Count)
                return;
            if (verb != allVerbs[idx])
            {
                __result = new Command_VerbTargetInvisible
                {
                    defaultDesc = ownerThing.LabelCap + ": " + ownerThing.def.description.CapitalizeFirst(),
                    verb = verb,
                    drawRadius = false
                };
            }
        }
        // [事实] 参照 AzWeaponLib Command_VerbTargetInvisible
        private class Command_VerbTargetInvisible : Command_VerbTarget
        {
            public override bool Visible => false;
            public override bool GroupsWith(Gizmo other) => false;
            public override void GizmoUpdateOnMouseover() { }
        }
    }
}