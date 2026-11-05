using System.Collections.Generic;
using Verse;

namespace CelesFeature
{
    // ────────────────────────────────────────────────────────────────
    // 星铃武器线 · 批B「魔杖」：装备时挂隐藏 Hediff（技能载体）
    //
    // 口径（用户裁决）：不用 CompProperties_EquippableAbility，不 patch Pawn_AbilityTracker。
    //   1) 技能写在 HediffDef.abilities 列表里，一个隐藏 Hediff 携带两个技能。
    //   2) 原版 Pawn_AbilityTracker.AllAbilitiesForReading 会遍历 pawn.health.hediffSet.hediffs，
    //      把 !def.abilities.NullOrEmpty() 的 hediff.AllAbilitiesForReading 并进技能栏
    //      （RimWorld/Pawn_AbilityTracker.cs:29-35）。
    //   3) Hediff.PostAdd / PostRemoved 对 def.abilities 非空的 hediff 调用
    //      pawn.abilities?.Notify_TemporaryAbilitiesChanged()（Verse/Hediff.cs:572-575 / 619-622），
    //      所以加/减 hediff 会自动刷新 gizmo，无需手工 patch。
    //   4) Ability 实例与冷却由 Hediff.ExposeData 深存：
    //      Scribe_Collections.Look(ref abilities, "abilities", LookMode.Deep)（Verse/Hediff.cs:417），
    //      读档 PostLoadInit 还会补 ability.pawn / ability.verb.caster（Verse/Hediff.cs:418-425）。
    //      ⇒ 本 ThingComp 不 scribe 任何自身状态，隐藏 Hediff 随 pawn 存档。
    //   5) Hediff 上的 Verb 由 VerbTracker 创建并设 caster（Verse/VerbTracker.cs InitVerb），
    //      Ability 的 IVerbOwner.ConstantCaster = pawn，因此不需要手工设 caster。
    // ────────────────────────────────────────────────────────────────
    public class Celes_CompProperties_EquippableHediff : CompProperties
    {
        // 装备后挂在持有者身上的 Hediff（其 def.abilities 提供技能 gizmo）。
        public HediffDef hediffDef;

        public Celes_CompProperties_EquippableHediff()
        {
            compClass = typeof(Celes_CompEquippableHediff);
        }

        public override IEnumerable<string> ConfigErrors(ThingDef parentDef)
        {
            foreach (string error in base.ConfigErrors(parentDef))
            {
                yield return error;
            }
            if (hediffDef == null)
            {
                yield return parentDef.defName +
                             " 的 Celes_CompProperties_EquippableHediff 未指定 hediffDef（装备后不会挂任何技能载体）。";
            }
            else if (hediffDef.abilities.NullOrEmpty())
            {
                yield return parentDef.defName + " 的 Celes_CompProperties_EquippableHediff 指向的 " +
                             hediffDef.defName + " 的 abilities 列表为空（不会出现任何技能 gizmo）。";
            }
        }
    }

    public class Celes_CompEquippableHediff : ThingComp
    {
        public Celes_CompProperties_EquippableHediff Props => (Celes_CompProperties_EquippableHediff)props;

        public override void Notify_Equipped(Pawn pawn)
        {
            base.Notify_Equipped(pawn);
            AddHediffIfMissing(pawn);
        }

        public override void Notify_Unequipped(Pawn pawn)
        {
            base.Notify_Unequipped(pawn);
            RemoveHediff(pawn);
        }

        // 幂等：已经挂着（例如换装途中重复通知、或同一 hediff 由别处给过）就什么都不做，
        // 避免出现两份 TerminalAbilities（会叠出两套 gizmo / 两套独立冷却）。
        private void AddHediffIfMissing(Pawn pawn)
        {
            HediffDef hediffDef = Props?.hediffDef;
            if (hediffDef == null || pawn?.health?.hediffSet == null)
            {
                return;
            }
            if (pawn.health.hediffSet.GetFirstHediffOfDef(hediffDef) != null)
            {
                return;
            }
            Hediff hediff = HediffMaker.MakeHediff(hediffDef, pawn);
            if (hediff == null)
            {
                return;
            }
            pawn.health.AddHediff(hediff);
            // 主动触发一次懒创建（Hediff.AllAbilitiesForReading 第一次读时才建 Ability 实例）：
            // 这样即使玩家从未选中过该 pawn，Hediff.ExposeData 也能把 abilities 列表
            // （含 inCooldown / cooldownEndTick）深存进档，读档后冷却不丢。
            int abilityCount = hediff.AllAbilitiesForReading.Count;
            if (abilityCount <= 0)
            {
                Log.Warning("[Celes] " + hediffDef.defName + " 的 abilities 列表为空，" +
                            "装备后不会出现任何技能 gizmo。");
            }
        }

        private void RemoveHediff(Pawn pawn)
        {
            HediffDef hediffDef = Props?.hediffDef;
            if (hediffDef == null || pawn?.health?.hediffSet == null)
            {
                return;
            }
            // 逐个摘掉（正常只会有一份；多份时一并清干净，避免残留技能）。
            for (int guard = 0; guard < 8; guard++)
            {
                Hediff hediff = pawn.health.hediffSet.GetFirstHediffOfDef(hediffDef);
                if (hediff == null)
                {
                    return;
                }
                pawn.health.RemoveHediff(hediff);
            }
        }
    }
}
