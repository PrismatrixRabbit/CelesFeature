using System.Collections.Generic;
using UnityEngine;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // U7 定稿：terrain 筛选（TerrainList）与仅看支撑（Affordance）互斥双模式
    public enum CelesIM_CrystalTerrainCheckMode
    {
        TerrainList,
        Affordance
    }

    public enum CelesIM_CrystalConsumeRadiusMode
    {
        GrowRadius,
        BlightRadius
    }

    public class CelesIM_CompProperties_CrystalSeed : CelesIM_CompProperties_CrystalGrowth
    {
        public int attemptsLimit = 30;
        public CelesIM_CrystalTerrainCheckMode terrainCheckMode = CelesIM_CrystalTerrainCheckMode.TerrainList;
        public GraphicData activeGraphicData;

        // 吞噬回增：范围内石块/尸体/Filth → 概率吞掉并补 attempts（可超 attemptsLimit）
        public bool consumeEnabled;
        public CelesIM_CrystalConsumeRadiusMode consumeRadiusMode = CelesIM_CrystalConsumeRadiusMode.GrowRadius;
        public float consumeChance = 0.1f;
        public ThingCategoryDef stoneChunkCategory;
        public int stoneChunkGain = 15;
        public int freshCorpseGain = 125;
        public int rottingCorpseGain = 75;
        public int dessicatedCorpseGain = 15;
        public int mechanoidCorpseGain = 15;
        public int filthGain = 1;
        public List<ThingDef> corpseBlacklist;

        public CelesIM_CompProperties_CrystalSeed()
        {
            compClass = typeof(CelesIM_CompCrystalSeed);
        }
    }

    public class CelesIM_CompCrystalSeed : ThingComp
    {
        private int attemptsRemaining;
        private int nextGrowTick;

        [Unsaved] private Graphic activeGraphic;

        private sealed class ConsumeCandidate
        {
            public Thing Thing;
            public int Gain;
        }

        [Unsaved] private readonly List<ConsumeCandidate> consumeCandidates = new List<ConsumeCandidate>();

        public CelesIM_CompProperties_CrystalSeed Props => (CelesIM_CompProperties_CrystalSeed)props;

        public bool IsActive => attemptsRemaining > 0;

        public Graphic ActiveGraphic
        {
            get
            {
                if (Props.activeGraphicData == null)
                    return null;
                if (activeGraphic == null)
                    activeGraphic = Props.activeGraphicData.Graphic;
                return activeGraphic;
            }
        }

        // XML 继承会把父 comps 排在子 comps 前；源活性必须在任何 PostSpawnSetup 之前就绪，
        // 否则 spread comp 注册源时会误判失活并跳过初始尖端。读档不调用此钩子，仍用存档值。
        public override void PostPostMake()
        {
            base.PostPostMake();
            attemptsRemaining = Props.attemptsLimit;
        }

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            if (!respawningAfterLoad)
            {
                attemptsRemaining = Props.attemptsLimit;
                nextGrowTick = Find.TickManager.TicksGame + Props.ticksToGrow;
            }
        }

        public override void CompTickRare()
        {
            base.CompTickRare();
            if (!parent.Spawned || !IsActive)
                return;
            if (Find.TickManager.TicksGame < nextGrowTick)
                return;
            nextGrowTick = Find.TickManager.TicksGame + Props.ticksToGrow;
            DoGrowCheckNow();
        }

        // 单次生长检测（自动路径与 DEV 共用；U3：每次检测扣 1，先扣后判，耗尽当次不检测）
        // 失活时贴图切换需 MapMeshDirty（[事实] MapMeshOnly 需显式重建，Thing.cs:1341-1345；Plant.cs:617 范式）
        public void DoGrowCheckNow()
        {
            if (!parent.Spawned || !IsActive)
                return;
            TryConsumeNearby();
            attemptsRemaining--;
            if (attemptsRemaining <= 0)
            {
                attemptsRemaining = 0;
                DirtyMapMesh();
                return;
            }
            TerrainAffordanceDef affordance = null;
            if (Props.terrainCheckMode == CelesIM_CrystalTerrainCheckMode.Affordance)
                affordance = parent.def.terrainAffordanceNeeded;
            CelesIM_CrystalGrowthUtility.DoGrowCheck(parent.Map, parent.Position, Props, CellValidator, affordance,
                parent.thingIDNumber);
        }

        private void DirtyMapMesh()
        {
            if (parent.Spawned)
                parent.Map.mapDrawer.MapMeshDirty(parent.Position, MapMeshFlagDefOf.Things);
        }

        // 吞噬：无合格目标不 roll；有目标只 roll 一次 10%；命中后吞回增最高的一个。
        private void TryConsumeNearby()
        {
            if (!Props.consumeEnabled)
                return;
            Map map = parent.Map;
            if (map == null)
                return;

            // 吸收半径可选跟随毒圈当前半径；无 blight comp 或尚未初始化时回退到 growRadius。
            float radius = Props.growRadius;
            if (Props.consumeRadiusMode == CelesIM_CrystalConsumeRadiusMode.BlightRadius)
            {
                CelesIM_CompCrystalBlight blight = parent.GetComp<CelesIM_CompCrystalBlight>();
                if (blight != null && blight.CurrentRadius > 0f)
                    radius = Mathf.Max(Props.growRadius, blight.CurrentRadius);
            }

            consumeCandidates.Clear();
            foreach (IntVec3 cell in GenRadial.RadialCellsAround(parent.Position, radius, true))
            {
                if (!cell.InBounds(map))
                    continue;
                List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
                for (int i = 0; i < things.Count; i++)
                {
                    Thing thing = things[i];
                    int gain = GainForConsumable(thing);
                    if (gain > 0)
                    {
                        consumeCandidates.Add(new ConsumeCandidate
                        {
                            Thing = thing,
                            Gain = gain
                        });
                    }
                }
            }

            if (consumeCandidates.Count == 0)
                return;
            if (Rand.Value >= Props.consumeChance)
                return;

            while (true)
            {
                int maxGain = 0;
                int maxCount = 0;
                for (int i = 0; i < consumeCandidates.Count; i++)
                {
                    ConsumeCandidate candidate = consumeCandidates[i];
                    if (!IsConsumableAlive(candidate.Thing))
                        continue;
                    if (candidate.Gain > maxGain)
                    {
                        maxGain = candidate.Gain;
                        maxCount = 1;
                    }
                    else if (candidate.Gain == maxGain)
                    {
                        maxCount++;
                    }
                }
                if (maxGain <= 0 || maxCount <= 0)
                    return;

                int pick = Rand.Range(0, maxCount);
                for (int i = 0; i < consumeCandidates.Count; i++)
                {
                    ConsumeCandidate candidate = consumeCandidates[i];
                    if (!IsConsumableAlive(candidate.Thing) || candidate.Gain != maxGain)
                        continue;
                    if (pick == 0)
                    {
                        candidate.Thing.Destroy(DestroyMode.Vanish);
                        attemptsRemaining += candidate.Gain;
                        return;
                    }
                    pick--;
                }
            }
        }

        private int GainForConsumable(Thing thing)
        {
            if (thing == null || thing.Destroyed || !thing.Spawned)
                return 0;

            Corpse corpse = thing as Corpse;
            if (corpse != null)
            {
                Pawn inner = corpse.InnerPawn;
                if (inner == null)
                    return 0;
                if (IsBlacklistedCorpse(corpse, inner))
                    return 0;
                // 机械体先判：没有 CompRottable 时 GetRotStage() 会返回 Fresh，不能给新鲜档。
                if (inner.RaceProps.IsMechanoid)
                    return Props.mechanoidCorpseGain;
                switch (corpse.GetRotStage())
                {
                    case RotStage.Fresh:
                        return Props.freshCorpseGain;
                    case RotStage.Rotting:
                        return Props.rottingCorpseGain;
                    case RotStage.Dessicated:
                        return Props.dessicatedCorpseGain;
                    default:
                        return 0;
                }
            }

            if (Props.stoneChunkCategory != null && thing.def.IsWithinCategory(Props.stoneChunkCategory))
                return Props.stoneChunkGain;
            if (thing.def.category == ThingCategory.Filth)
                return Props.filthGain;
            return 0;
        }

        private bool IsBlacklistedCorpse(Corpse corpse, Pawn inner)
        {
            if (Props.corpseBlacklist == null || Props.corpseBlacklist.Count == 0)
                return false;
            if (corpse.def != null && Props.corpseBlacklist.Contains(corpse.def))
                return true;
            return inner.def != null && Props.corpseBlacklist.Contains(inner.def);
        }

        private static bool IsConsumableAlive(Thing thing)
        {
            return thing != null && !thing.Destroyed && thing.Spawned;
        }

        private bool CellValidator(IntVec3 cell)
        {
            if (Props.terrainCheckMode == CelesIM_CrystalTerrainCheckMode.Affordance)
            {
                // [事实] 复用 def 自带字段 terrainAffordanceNeeded（BuildableDef.cs:52）
                TerrainAffordanceDef need = parent.def.terrainAffordanceNeeded;
                return need != null && cell.GetAffordances(parent.Map).Contains(need);
            }
            return Props.terrainToGrow != null && Props.terrainToGrow.Contains(parent.Map.terrainGrid.TerrainAt(cell));
        }

        // U4 定稿：重置活性接口预留，MVP 仅 DEV gizmo 使用（互动 Job/Work 不注册）
        // 失活→活跃贴图切换需 MapMeshDirty 刷新
        public void ResetSeed()
        {
            attemptsRemaining = System.Math.Max(attemptsRemaining, Props.attemptsLimit);
            nextGrowTick = Find.TickManager.TicksGame + Props.ticksToGrow;
            DirtyMapMesh();
        }

        // 选中圈：显示 growRadius 生效范围（类太阳灯，放置 ghost 见 CelesIM_PlaceWorker_CrystalGrowRadius）
        public override void PostDrawExtraSelectionOverlays()
        {
            GenDraw.DrawRadiusRing(parent.Position, Props.growRadius);
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (!DebugSettings.ShowDevGizmos)
                yield break;
            yield return new Command_Action
            {
                defaultLabel = "DEV: 重置判定次数",
                action = delegate { ResetSeed(); }
            };
            yield return new Command_Action
            {
                defaultLabel = "DEV: 立即检测",
                // 同步直调（不依赖下一 tick 调度，必然生效）；失活时无效（重置活性是另一个 DEV 按钮的职责）
                action = delegate { DoGrowCheckNow(); }
            };
        }

        public override string CompInspectStringExtra()
        {
            string text = base.CompInspectStringExtra();
            string s = "CelesIM_Keyed_CrystalSeedStatus".Translate(
                IsActive ? "CelesIM_Keyed_CrystalSeedActive".Translate() : "CelesIM_Keyed_CrystalSeedInactive".Translate());
            if (!text.NullOrEmpty())
                s = text + "\n" + s;
            // U7b 定稿：剩余次数玩家不可见，dev 可见
            if (Prefs.DevMode)
                s += "\nDEV: 剩余判定次数 " + attemptsRemaining + "/" + Props.attemptsLimit;
            return s;
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref attemptsRemaining, "attemptsRemaining", 0);
            Scribe_Values.Look(ref nextGrowTick, "nextGrowTick", 0);
        }
    }

    // [事实] 活跃/失活双贴图：覆写 Graphic（Plant.cs:470 范式）；XML graphicData = 失活态贴图
    public class Celes_CrystalSeedThing : Mineable
    {
        public override Graphic Graphic
        {
            get
            {
                CelesIM_CompCrystalSeed comp = this.TryGetComp<CelesIM_CompCrystalSeed>();
                if (comp != null && comp.IsActive && comp.ActiveGraphic != null)
                    return comp.ActiveGraphic;
                return base.Graphic;
            }
        }
    }
}
