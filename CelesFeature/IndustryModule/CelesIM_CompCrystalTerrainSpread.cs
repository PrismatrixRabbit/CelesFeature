using System.Collections.Generic;
using Verse;

namespace CelesFeature
{
    // 晶化表面扩散参数。算法定稿：sparse24_th3_age15（每图 2500t × 3 ops）。
    // 旧字段 minTips/thickenChance 仅保留 XML/旧补丁兼容，新算法不使用。
    public class CelesIM_CompProperties_CrystalTerrainSpread : CompProperties
    {
        public TerrainDef spreadTerrain;              // 晶化表面（场地形）
        public int spreadPerCheck = 3;                // 每 check 操作数（每次 check 全场共享）
        public int checkIntervalTicks = 2500;         // check 间隔（tick）

        // Fill：阈值 + 年龄门 + 权重
        public int fillThreshold = 3;                 // 8 邻域晶体邻居数下限
        public int fillMinAge = 15;                   // 最老晶体邻居的最小年龄（check 数）
        public float fillWeightBase = 1f;
        public float ageWeight = 0.5f;
        public float ageNormScale = 10f;
        public float concavityWeight = 0.5f;

        // Extend / 尖端维持
        public float pExtend = 0.5f;
        public int tipSpacing = 24;
        public int minTipsTarget = 4;
        public int initialTips = 4;
        public int spawnPerCycle = 3;
        public int maxTipLen = 36;
        public float turnChance = 0.1f;
        public float branchChance = 0.08f;
        public int maxTips = 120;
        public float frozenAttractionK = 3f;          // 多源时间死区吸引；单源无死格时恒 1

        public TerrainAffordanceDef neededAffordance; // 可感染支撑（Light）
        public List<TerrainDef> protectedTerrains;    // 不替换的地形（人工晶态表面）

        // 开晶树转化
        public bool canSpawnCrystalTrees;             // 本源的场是否允许转化边界树
        public ThingDef crystalTreeDef;               // 转化目标（开晶树）
        public List<ThingDef> treeBlacklist;          // 不吞的特殊树
        public float treeConvertChance = 0.003f;      // 每边界候选每 check 基准概率
        public int treeDensityRadius = 2;             // 局部密度统计半径
        public int treeDensityFullCount = 6;          // 密度归一化满值
        public float treeDensityWeight = 1f;          // 密度权重
        public int treeConvertRadius = 3;             // 从 frontier 搜索树的半径（1=仅 8 邻域）
        public int treeMinOpenNeighbors = 1;          // 外侧最少空邻数（排除 1 格树洞）
        public int treeConvertMaxPerCheck = 1;        // 每 check 最多转化数；0 关闭
        public int maxCrystalTreesOnMap = 20;         // 地图上限；<=0 不限
        public bool ignoreSuperTrees = true;          // 兜底跳过 TreeCategory.Super

        // legacy
        public int minTips = 3;
        public float thickenChance = 0.6f;

        public CelesIM_CompProperties_CrystalTerrainSpread()
        {
            compClass = typeof(CelesIM_CompCrystalTerrainSpread);
        }
    }

    // 生长尖端（菌丝端点：位置 + 方向 + 已生长长度 + 所属源）
    public class Celes_GrowthTip : IExposable
    {
        public IntVec3 position;
        public IntVec3 direction;
        public int length;
        public int owner = -1;

        public void ExposeData()
        {
            Scribe_Values.Look(ref position, "position");
            Scribe_Values.Look(ref direction, "direction");
            Scribe_Values.Look(ref length, "length", 0);
            Scribe_Values.Look(ref owner, "owner", -1);
        }
    }

    // 源 comp：只注册/注销源并暴露活性；场状态全部在 CelesIM_CrystalFieldManager。
    public class CelesIM_CompCrystalTerrainSpread : ThingComp, ICelesCrystalSource
    {
        [Unsaved] private CelesIM_CompCrystalSeed seedComp;

        // 旧档 Scribe 标签保留：旧 tips/nextSpreadTick 读入后丢弃，不影响新 manager。
        private int nextSpreadTick;
        private List<Celes_GrowthTip> legacyTips = new List<Celes_GrowthTip>();

        public CelesIM_CompProperties_CrystalTerrainSpread Props =>
            (CelesIM_CompProperties_CrystalTerrainSpread)props;

        public int SourceId => parent.thingIDNumber;
        public IntVec3 Position => parent.Position;
        public CelesIM_CompProperties_CrystalTerrainSpread SpreadProps => Props;
        public TerrainDef FieldTerrain => Props.spreadTerrain;

        public bool IsActive
        {
            get
            {
                if (!parent.Spawned)
                    return false;
                if (seedComp == null)
                    seedComp = parent.GetComp<CelesIM_CompCrystalSeed>();
                return seedComp != null && seedComp.IsActive;
            }
        }

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            seedComp = parent.GetComp<CelesIM_CompCrystalSeed>();
            if (parent.Map == null)
                return;
            CelesIM_CrystalFieldManager manager = parent.Map.GetComponent<CelesIM_CrystalFieldManager>();
            if (manager != null)
                manager.RegisterSource(this, !respawningAfterLoad, !respawningAfterLoad);
        }

        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
        {
            base.PostDeSpawn(map, mode);
            if (map != null)
                map.GetComponent<CelesIM_CrystalFieldManager>()?.UnregisterSource(parent.thingIDNumber);
        }

        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            base.PostDestroy(mode, previousMap);
            if (previousMap != null)
                previousMap.GetComponent<CelesIM_CrystalFieldManager>()?.UnregisterSource(parent.thingIDNumber);
        }

        // DEV：立即执行一次场检查
        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (!DebugSettings.ShowDevGizmos)
                yield break;
            yield return new Command_Action
            {
                defaultLabel = "DEV: 立即扩散",
                action = delegate
                {
                    parent.Map?.GetComponent<CelesIM_CrystalFieldManager>()?.ForceFieldCheck();
                }
            };
        }

        // DEV：场统计（玩家不可见，硬编码豁免）
        public override string CompInspectStringExtra()
        {
            string text = base.CompInspectStringExtra();
            if (!Prefs.DevMode || parent.Map == null)
                return text;
            CelesIM_CrystalFieldManager manager = parent.Map.GetComponent<CelesIM_CrystalFieldManager>();
            if (manager == null)
                return text;
            string s = "DEV: 场格 " + manager.FieldCellCount
                + " / 边界 " + manager.FrontierCount
                + " / 尖端 " + manager.TipCount
                + " / check " + manager.CurrentCheck;
            return text.NullOrEmpty() ? s : text + "\n" + s;
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref nextSpreadTick, "nextSpreadTick", 0);
            Scribe_Collections.Look(ref legacyTips, "tips", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                nextSpreadTick = 0;
                legacyTips = null;
            }
        }
    }
}
