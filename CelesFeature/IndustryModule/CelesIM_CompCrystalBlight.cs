using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // 野生晶种污染机制（独立组件，K9）
    // 状态机（唯一判定）：晶种活性 → 每 expandCheckTicks 扩张 +radiusGrowPerCheck；晶种失活 → 半径冻结（效果持续）
    // [事实] 植物伤害参照原版 DefoliatorShipPart（CompPlantHarmRadius.cs:37-91）：面积频率采样 → 随机点脱叶/击杀
    // [事实] 半径平滑微增量（无每日跳变）；冻结底线 = 晶簇生成判定次数 0/x（晶种失活）
    public class CelesIM_CompProperties_CrystalBlight : CompProperties
    {
        public float startRadius = 10.9f;
        public float radiusGrowPerCheck = 0.5f;
        public int expandCheckTicks = 2500;
        public float maxRadius = 125f;
        public HediffDef pawnHediff;              // XML 可选：不配则无 hediff 功能（cs 不内联默认）
        public float hediffSeverityPerDay = 1.0f;
        public float plantHarmFrequencyPerArea = 0.011f;
        public float leaflessPlantKillChance = 0.05f;
        public bool ignoreSpecialTrees = true;
        public bool messageOnCropDeath = true;

        public CelesIM_CompProperties_CrystalBlight()
        {
            compClass = typeof(CelesIM_CompCrystalBlight);
        }
    }

    public class CelesIM_CompCrystalBlight : ThingComp
    {
        private float currentRadius;
        private int nextExpandTick;
        private float plantHarmTimer;

        [Unsaved] private CelesIM_CompCrystalSeed seedComp;

        public CelesIM_CompProperties_CrystalBlight Props => (CelesIM_CompProperties_CrystalBlight)props;

        public float CurrentRadius => currentRadius;

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            seedComp = parent.GetComp<CelesIM_CompCrystalSeed>();
            if (!respawningAfterLoad)
            {
                currentRadius = Props.startRadius;
                nextExpandTick = Find.TickManager.TicksGame + Props.expandCheckTicks;
            }
        }

        public override void CompTickRare()
        {
            base.CompTickRare();
            if (!parent.Spawned)
                return;
            TryExpand();
            HarmPlants();
            ApplyHediffToPawns();
        }

        // 状态机：唯一判定 = 晶种活性；失活 → 冻结（植物/Hediff 持续生效）
        private void TryExpand()
        {
            if (Find.TickManager.TicksGame < nextExpandTick)
                return;
            nextExpandTick += Props.expandCheckTicks;
            if (seedComp != null && seedComp.IsActive && currentRadius < Props.maxRadius)
                currentRadius = Mathf.Min(currentRadius + Props.radiusGrowPerCheck, Props.maxRadius);
        }

        // [事实] 类同原版 CompPlantHarmRadius（CompPlantHarmRadius.cs:44-66）：倒计时 = 60/(πr²×freq)，rare 粒度换算
        // [设计裁决 2026-10-23] 本 comp 是 CompTickRare（每 250 tick），HarmPlants 每次先减 250，
        // 在树/尘晶柱半径 10.9~22.15 内 interval 约 3.5~14.6 tick，实际被压到约 1 次/250t
        //（10 次/2500t）。这个“偏慢”的植物伤害频率是当前平衡的一部分，不是待修 bug。
        // 不要改成原版逐 tick 的 plantHarmFrequencyPerArea 公式：同参数下约快 17 倍以上，
        // 会破坏现状毒圈体验。父对话不要修。
        private void HarmPlants()
        {
            plantHarmTimer -= 250f;
            if (plantHarmTimer > 0f)
                return;
            float area = Mathf.PI * currentRadius * currentRadius;
            float num = area * Props.plantHarmFrequencyPerArea;
            float interval = 60f / num;
            int hitCount;
            if (interval >= 1f)
            {
                plantHarmTimer = GenMath.RoundRandom(interval);
                hitCount = 1;
            }
            else
            {
                plantHarmTimer = 1f;
                hitCount = GenMath.RoundRandom(1f / interval);
            }
            for (int i = 0; i < hitCount; i++)
                HarmRandomPlant();
        }

        private void HarmRandomPlant()
        {
            IntVec3 c = parent.Position + (Rand.InsideUnitCircleVec3 * currentRadius).ToIntVec3();
            if (!c.InBounds(parent.Map))
                return;
            Plant plant = c.GetPlant(parent.Map);
            if (plant == null || (Props.ignoreSpecialTrees && plant.def.plant.treeCategory == TreeCategory.Super))
                return;
            if (plant.LeaflessNow)
            {
                if (Rand.Value < Props.leaflessPlantKillChance)
                    plant.Kill();
            }
            else
            {
                plant.MakeLeafless(Plant.LeaflessCause.Poison, Props.messageOnCropDeath);
            }
        }

        // Hediff：每 rareTick，排除机械体/星铃；严重度按天累计（250 tick 粒度）
        // [事实] 原版 API：HediffSet.GetFirstHediffOfDef（HediffSet.cs:531）+ AddDirect（HediffSet.cs:310），无 GetOrAddHediff
        // [事实] 遍历快照：AddDirect 触发 CheckForStateChange → 倒地重伤 pawn 死亡 → DeRegisterPawn 修改 AllPawnsSpawned → 直接 foreach 抛
        // "Collection was modified"（实测异常）——ToList 快照 + Destroyed 防御
        // [事实] 抗性减免（用户裁决）：对齐原版施加公式 × max(1−ToxicResistance,0) × max(1−ToxicEnvironmentResistance,0)
        //（ToxicUtility.cs:39-40）——范围来源语义同环境毒素，两 stat 相乘
        private void ApplyHediffToPawns()
        {
            if (Props.pawnHediff == null)
                return;
            foreach (Pawn pawn in parent.Map.mapPawns.AllPawnsSpawned.ToList())
            {
                if (pawn.Destroyed || !pawn.Spawned)
                    continue;
                if (pawn.RaceProps.IsMechanoid || pawn.def == Celes_ThingDefOf.Celes_Race)
                    continue;
                if (!pawn.Position.InHorDistOf(parent.Position, currentRadius))
                    continue;
                float gain = Props.hediffSeverityPerDay * (250f / 60000f)
                    * Mathf.Max(1f - pawn.GetStatValue(StatDefOf.ToxicResistance), 0f)
                    * Mathf.Max(1f - pawn.GetStatValue(StatDefOf.ToxicEnvironmentResistance), 0f);
                if (gain <= 0f)
                    continue;
                Hediff hediff = pawn.health.hediffSet.GetFirstHediffOfDef(Props.pawnHediff);
                if (hediff == null)
                {
                    hediff = HediffMaker.MakeHediff(Props.pawnHediff, pawn);
                    // [事实] 根因：Hediff.PostMake 应用 def.initialSeverity（Hediff.cs:548），默认 0.5（HediffDef.cs:28），
                    // 未覆写 → 新施加即 50%——显式压低从 0 缓慢累积
                    // [事实] 0 会被自动移除（hediff 严重度 0 无法存活）——至少 0.001 保底起步（实测确认）
                    hediff.Severity = 0.001f;
                    pawn.health.hediffSet.AddDirect(hediff);
                }
                hediff.Severity += gain;
            }
        }

        // 渲染：选中显示当前枯萎半径圈（类太阳灯）
        public override void PostDrawExtraSelectionOverlays()
        {
            GenDraw.DrawRadiusRing(parent.Position, currentRadius);
        }

        public override string CompInspectStringExtra()
        {
            string text = base.CompInspectStringExtra();
            // 单位换算为 /天（每判定 +radiusGrowPerCheck，判定周期 expandCheckTicks）：0.5×24 = 12.0/天
            float perDay = Props.radiusGrowPerCheck * (60000f / Props.expandCheckTicks);
            string s = "CelesIM_Keyed_BlightRadius".Translate(currentRadius.ToString("0.0"), perDay.ToString("0.0"));
            return text.NullOrEmpty() ? s : text + "\n" + s;
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref currentRadius, "currentRadius", 0f);
            Scribe_Values.Look(ref nextExpandTick, "nextExpandTick", 0);
            Scribe_Values.Look(ref plantHarmTimer, "plantHarmTimer", 0f);
        }
    }
}
