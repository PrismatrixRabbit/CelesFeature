using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // ────────────────────────────────────────────────────────────────
    // 星铃武器线 · 批B：自我恢复（维护云给友方非机械体挂的 hediff comp）
    //
    // 五个功能全部实现（止血 / 慢愈 / 治疤 / 补肢 / 清负面），
    // XML 里后三个开关默认 false（需要时开），代码路径常驻可用。
    //
    // 计时：全部走 CompPostTickInterval(ref severityAdjustment, int delta)，
    //   每个计时器按 delta 递减（1.6 的 delta = 距上次 interval tick 的真实 tick 数，
    //   受镜头速度影响为 1~15，所以必须按 delta 递减而不是"每次 interval 减一"）。
    //   计时器在 CompPostMake 初始化为完整间隔 ⇒ 第一次处理发生在满间隔之后；
    //   每次到期只随机挑一条符合条件的 Hediff_Injury 处理（与原版自然愈合的 RandomElement 一致）。
    //
    // 参照（原版路径）：
    //   · 止血：Hediff_Injury.Tended(1f, 1f, 1) → HediffWithComps.Tended → HediffComp_TendDuration.CompTended
    //     （Verse/HediffWithComps.cs:257-263；Verse/HediffComp_TendDuration.cs:175-193）
    //   · 慢愈：Hediff_Injury.Heal(amount)（Verse/Hediff_Injury.cs:201-211）
    //   · 治疤：IsPermanent() || def.chronic → HealthUtility.Cure（Verse/HealthUtility.cs:804-828；
    //     同 HediffComp_HealPermanentWounds 的做法）
    //   · 补肢：Pawn_HealthTracker.RestorePart（Verse/Pawn_HealthTracker.cs:447-478）
    //   · 清负面：def.isBad → HealthUtility.Cure
    // ────────────────────────────────────────────────────────────────
    public class Celes_HediffCompProperties_SelfRecovery : HediffCompProperties
    {
        // —— 止血（每个间隔一条流血伤）——
        public bool stopBleeding = true;
        public int bleedStopIntervalTicks = 600;

        // —— 慢愈（每个间隔一条非永久外伤）——
        public bool healInjuries = true;
        public int healIntervalTicks = 120;
        public float healAmount = 1.0f;

        // —— 治疤 / 慢性病（默认关）——
        public bool healScars;
        public int healScarsIntervalTicks = 2500;

        // —— 补肢（默认关）——
        public bool restoreMissingLimbs;
        public int restoreMissingLimbsIntervalTicks = 5000;

        // —— 清负面 hediff（默认关）——
        public bool removeBadHediffs;
        public int badHediffIntervalTicks = 2500;

        public Celes_HediffCompProperties_SelfRecovery()
        {
            compClass = typeof(Celes_HediffComp_SelfRecovery);
        }

        public override IEnumerable<string> ConfigErrors(HediffDef parentDef)
        {
            foreach (string error in base.ConfigErrors(parentDef))
            {
                yield return error;
            }
            if (stopBleeding && bleedStopIntervalTicks <= 0)
            {
                yield return parentDef.defName + ": bleedStopIntervalTicks 必须 > 0。";
            }
            if (healInjuries && healIntervalTicks <= 0)
            {
                yield return parentDef.defName + ": healIntervalTicks 必须 > 0。";
            }
            if (healInjuries && healAmount <= 0f)
            {
                yield return parentDef.defName + ": healAmount 必须 > 0。";
            }
            if (healScars && healScarsIntervalTicks <= 0)
            {
                yield return parentDef.defName + ": healScarsIntervalTicks 必须 > 0。";
            }
            if (restoreMissingLimbs && restoreMissingLimbsIntervalTicks <= 0)
            {
                yield return parentDef.defName + ": restoreMissingLimbsIntervalTicks 必须 > 0。";
            }
            if (removeBadHediffs && badHediffIntervalTicks <= 0)
            {
                yield return parentDef.defName + ": badHediffIntervalTicks 必须 > 0。";
            }
        }
    }

    public class Celes_HediffComp_SelfRecovery : HediffComp
    {
        private int bleedStopTimer;
        private int healTimer;
        private int healScarsTimer;
        private int restoreLimbsTimer;
        private int badHediffTimer;

        // 每次到期复用的筛选结果；GetHediffs 会先 Clear，不会跨次累积。
        // 注意不能加 readonly：GetHediffs 的签名是 ref List<T>，readonly 字段不能按 ref 传递。
        private List<Hediff_Injury> tmpInjuries = new List<Hediff_Injury>();

        public Celes_HediffCompProperties_SelfRecovery Props => (Celes_HediffCompProperties_SelfRecovery)props;

        public override void CompPostMake()
        {
            base.CompPostMake();
            Celes_HediffCompProperties_SelfRecovery p = Props;
            bleedStopTimer = p.bleedStopIntervalTicks;
            healTimer = p.healIntervalTicks;
            healScarsTimer = p.healScarsIntervalTicks;
            restoreLimbsTimer = p.restoreMissingLimbsIntervalTicks;
            badHediffTimer = p.badHediffIntervalTicks;
        }

        public override void CompPostTickInterval(ref float severityAdjustment, int delta)
        {
            base.CompPostTickInterval(ref severityAdjustment, delta);
            Pawn pawn = Pawn;
            if (pawn == null || pawn.Dead || pawn.health?.hediffSet == null)
            {
                return;
            }
            if (parent.Severity <= 0f)
            {
                return;
            }
            Celes_HediffCompProperties_SelfRecovery p = Props;

            if (p.stopBleeding && IntervalElapsed(ref bleedStopTimer, p.bleedStopIntervalTicks, delta))
            {
                StopBleeding(pawn);
            }
            if (p.healInjuries && IntervalElapsed(ref healTimer, p.healIntervalTicks, delta))
            {
                HealInjuries(pawn, p.healAmount);
            }
            if (p.healScars && IntervalElapsed(ref healScarsTimer, p.healScarsIntervalTicks, delta))
            {
                TryCureScar(pawn);
            }
            if (p.restoreMissingLimbs && IntervalElapsed(ref restoreLimbsTimer, p.restoreMissingLimbsIntervalTicks, delta))
            {
                TryRestoreMissingLimb(pawn);
            }
            if (p.removeBadHediffs && IntervalElapsed(ref badHediffTimer, p.badHediffIntervalTicks, delta))
            {
                TryCureBadHediff(pawn);
            }
        }

        public override void CompExposeData()
        {
            base.CompExposeData();
            Scribe_Values.Look(ref bleedStopTimer, "bleedStopTimer", 0);
            Scribe_Values.Look(ref healTimer, "healTimer", 0);
            Scribe_Values.Look(ref healScarsTimer, "healScarsTimer", 0);
            Scribe_Values.Look(ref restoreLimbsTimer, "restoreLimbsTimer", 0);
            Scribe_Values.Look(ref badHediffTimer, "badHediffTimer", 0);
        }

        public override string CompDebugString()
        {
            Celes_HediffCompProperties_SelfRecovery p = Props;
            return "stopBleeding=" + p.stopBleeding + "(" + bleedStopTimer + ")" +
                   " heal=" + p.healInjuries + "(" + healTimer + ")" +
                   " scars=" + p.healScars + "(" + healScarsTimer + ")" +
                   " limbs=" + p.restoreMissingLimbs + "(" + restoreLimbsTimer + ")" +
                   " bad=" + p.removeBadHediffs + "(" + badHediffTimer + ")";
        }

        // 计时器到期判定：按 delta 递减；到期时重置为 interval 并返回 true。
        private static bool IntervalElapsed(ref int timer, int interval, int delta)
        {
            if (interval <= 0)
            {
                return false;
            }
            timer -= delta;
            if (timer > 0)
            {
                return false;
            }
            timer = interval;
            return true;
        }

        // —— 止血：每个间隔随机挑一条仍在流血且可包扎的外伤，满质量包扎一条 ——
        //   batchPosition=1 抑制原版 CompTended 的 "Tended" 文本提示，避免自动修复场刷屏；
        //   普通外伤的 TendIsPermanent 默认 true，所以这条伤口会永久止血，不会下一次再被选中。
        private void StopBleeding(Pawn pawn)
        {
            pawn.health.hediffSet.GetHediffs(
                ref tmpInjuries,
                h => h.BleedRate > 0f && h.TendableNow(ignoreTimer: true));
            if (tmpInjuries.Count == 0)
            {
                return;
            }
            tmpInjuries.RandomElement().Tended(1f, 1f, 1);
        }

        // —— 慢愈：每个间隔随机挑一条非永久外伤，按 healAmount 掉严重度 ——
        private void HealInjuries(Pawn pawn, float amount)
        {
            if (amount <= 0f)
            {
                return;
            }
            pawn.health.hediffSet.GetHediffs(
                ref tmpInjuries,
                h => h.Severity > 0f && !h.IsPermanent());
            if (tmpInjuries.Count == 0)
            {
                return;
            }
            tmpInjuries.RandomElement().Heal(amount);
        }

        // —— 治疤：IsPermanent() || def.chronic，跳过缺失肢体；每次 interval 治一个 ——
        private static void TryCureScar(Pawn pawn)
        {
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff hediff = hediffs[i];
                if (hediff == null || hediff is Hediff_MissingPart)
                {
                    continue;
                }
                if (!hediff.IsPermanent() && !hediff.def.chronic)
                {
                    continue;
                }
                HealthUtility.Cure(hediff);
                return;
            }
        }

        // —— 补肢：Hediff_MissingPart 且 part.def.tags 含 MovingLimb* / ManipulationLimb* ——
        //   只补"父部位还在"的那一节，避免父肢缺失时把子部位单独接回来。
        private static void TryRestoreMissingLimb(Pawn pawn)
        {
            HediffSet hediffSet = pawn.health.hediffSet;
            List<Hediff> hediffs = hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                if (!(hediffs[i] is Hediff_MissingPart missingPart))
                {
                    continue;
                }
                BodyPartRecord part = missingPart.Part;
                if (part == null || !IsLimbPart(part.def))
                {
                    continue;
                }
                if (part.parent != null && hediffSet.PartIsMissing(part.parent))
                {
                    continue;
                }
                pawn.health.RestorePart(part);
                return;
            }
        }

        // —— 清负面：def.isBad，排除缺失肢体与外伤；每次 interval 清一个 ——
        private void TryCureBadHediff(Pawn pawn)
        {
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff hediff = hediffs[i];
                if (hediff == null || hediff == parent)
                {
                    continue;
                }
                if (!hediff.def.isBad || hediff is Hediff_MissingPart || hediff is Hediff_Injury)
                {
                    continue;
                }
                HealthUtility.Cure(hediff);
                return;
            }
        }

        private static bool IsLimbPart(BodyPartDef def)
        {
            if (def?.tags == null)
            {
                return false;
            }
            for (int i = 0; i < def.tags.Count; i++)
            {
                string tagName = def.tags[i]?.defName;
                if (tagName == null)
                {
                    continue;
                }
                // 原版限肢 tag：MovingLimbArm / MovingLimbLeg / MovingLimbCore /
                //              ManipulationLimbCore / ManipulationLimbSegment / ManipulationLimbDigit
                if (tagName.StartsWith("MovingLimb") || tagName.StartsWith("ManipulationLimb"))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
