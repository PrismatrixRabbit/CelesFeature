using RimWorld;
using Verse;

namespace CelesFeature
{
    // ────────────────────────────────────────────────────────────────
    // 星铃武器线 · 批B：纳米云实体
    //
    // 口径：原版 GasType 是硬编码 enum（RimWorld/GasType 不可通过 XML 扩展），
    // 所以「云」不做成原版气体，而是一个自定义 Thing：
    //   thingClass = Celes_NanoCloud : ThingWithComps
    //   tickerType = Normal（靠 CompNanoCloud.CompTick 驱动）
    //   altitudeLayer = Gas / drawerType = MapMeshAndRealTime / graphicClass = Graphic_Gas
    // 这样既能在 AltitudeLayer.Gas 层画出云雾，又完全绕开 GasType。
    //
    // 逻辑全部在 Celes_CompNanoCloud 里，本类只做「可读入口 + 类型身份」。
    // ────────────────────────────────────────────────────────────────
    public class Celes_NanoCloud : ThingWithComps
    {
        public Celes_CompNanoCloud CloudComp => GetComp<Celes_CompNanoCloud>();

        // 施法者阵营：由 Celes_CompAbilityEffect_SpawnCloud 在 base.Apply 之后写入；
        // 存档由 Celes_CompNanoCloud.PostExposeData 的 Scribe_References 负责。
        // null = 施法者无阵营 ⇒ 按"对所有人生效"处理（不做友/敌过滤）。
        public Faction CasterFaction
        {
            get => CloudComp?.CasterFaction;
            set
            {
                Celes_CompNanoCloud comp = CloudComp;
                if (comp != null)
                {
                    comp.CasterFaction = value;
                }
            }
        }

        public int RemainingTicks => CloudComp?.RemainingTicks ?? 0;

        public float Radius => CloudComp?.Props?.radius ?? 0f;
    }

    // ────────────────────────────────────────────────────────────────
    // 云的一条 hediff 作用规则（XML 里的一个 <li>）。
    // 条件可组合：friendly/hostile、mechanoid/non-mechanoid 互相独立判定。
    // 若两个阵营条件都不写 ⇒ 对半径内所有非死亡 pawn 生效（中立也吃）。
    // ────────────────────────────────────────────────────────────────
    public class Celes_NanoCloudHediffEntry
    {
        public HediffDef hediffDef;

        // 每游戏日（60000t）增加的严重度；负数即"云内也在消退"。
        public float severityPerDayInCloud;

        // >0 时封顶（同样受 hediffDef.maxSeverity 限制）；<=0 表示不额外封顶。
        public float maxSeverity;

        public bool requireFriendly;      // 必须是施法者阵营
        public bool requireHostile;       // 必须敌对施法者阵营
        public bool requireMechanoid;     // 必须是机械体
        public bool requireNonMechanoid;  // 必须不是机械体

        public bool Matches(Pawn pawn, Faction casterFaction)
        {
            if (pawn == null || pawn.Dead || pawn.health?.hediffSet == null)
            {
                return false;
            }
            RaceProperties race = pawn.RaceProps;
            if (race == null)
            {
                return false;
            }
            if (requireMechanoid && !race.IsMechanoid)
            {
                return false;
            }
            if (requireNonMechanoid && race.IsMechanoid)
            {
                return false;
            }
            // 施法者无阵营（CasterFaction == null）⇒ 不做友/敌过滤，按"对所有人生效"处理（用户裁决）。
            // 机械体/非机械体条件与阵营无关，仍然生效。
            if (casterFaction != null)
            {
                bool friendly = pawn.Faction == casterFaction;
                bool hostile = pawn.HostileTo(casterFaction);
                if (requireFriendly && !friendly)
                {
                    return false;
                }
                if (requireHostile && !hostile)
                {
                    return false;
                }
            }
            return true;
        }

        public string ConfigError()
        {
            if (hediffDef == null)
            {
                return "Celes_NanoCloudHediffEntry 缺少 hediffDef。";
            }
            if (requireFriendly && requireHostile)
            {
                return "Celes_NanoCloudHediffEntry(" + hediffDef.defName +
                       ") 同时要求 requireFriendly 与 requireHostile：施法者有阵营时永远不会命中任何目标" +
                       "（只有 CasterFaction==null 时才会被当作「不过滤」放行）。";
            }
            if (requireMechanoid && requireNonMechanoid)
            {
                return "Celes_NanoCloudHediffEntry(" + hediffDef.defName +
                       ") 同时要求 requireMechanoid 与 requireNonMechanoid，永远不会命中任何目标。";
            }
            return null;
        }
    }
}
