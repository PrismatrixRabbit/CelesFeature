using System;
using System.Collections.Generic;
using UnityEngine;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // 晶域源注册接口：manager 只认此接口，不直接引用 Seed/Seeder/Blight/Cluster。
    public interface ICelesCrystalSource
    {
        int SourceId { get; }
        IntVec3 Position { get; }
        bool IsActive { get; }
        TerrainDef FieldTerrain { get; }
        CelesIM_CompProperties_CrystalTerrainSpread SpreadProps { get; }
    }

    // 地图级晶域（sparse24_th3_age15）：
    // - 每张地图一个 MapComponent；2500 tick 全局检查一次，每次 spreadPerCheck 个操作。
    // - 唯一地形写入口 SetCell；TerrainGrid.SetTerrain 只在本类 WriteTerrain 内出现。
    // - owner/birth 每格持久化；tips/fieldCheck 持久化；frontier/fillCandidates/union-find 由
    //   owner + 地形重建（Map.floodFiller 用于旧档归属）。
    public class CelesIM_CrystalFieldManager : MapComponent
    {
        private const int EmptyOwner = -1;    // 非晶体格
        private const int UnknownOwner = 0;   // 晶体格但无已知/活跃源（静态格、旧档无源分量）
        private const int CurrentSaveVersion = 1;

        private sealed class SourceState
        {
            public int Id;
            public ICelesCrystalSource Source;
            public bool Active;
            public bool InitialTipsGranted;
        }

        private struct TreeCandidate
        {
            public int CellIndex;
            public ThingDef TreeDef;
            public CelesIM_CompProperties_CrystalTerrainSpread Props;
        }

        // ---- 持久化 ----
        private readonly int[] owner;
        private readonly int[] birth;
        private int fieldCheck;
        private int saveVersion;
        private List<Celes_GrowthTip> tips = new List<Celes_GrowthTip>();

        // ---- 派生状态 ----
        private readonly HashSet<int> frontier = new HashSet<int>();
        private readonly HashSet<int> fillCandidates = new HashSet<int>();
        private readonly int[] ufParent;
        private readonly int[] ufRank;
        private readonly Dictionary<int, HashSet<int>> componentActiveSources =
            new Dictionary<int, HashSet<int>>();
        private readonly Dictionary<int, SourceState> sources = new Dictionary<int, SourceState>();
        private readonly List<SourceState> sourceList = new List<SourceState>();
        private readonly HashSet<TerrainDef> fieldTerrains = new HashSet<TerrainDef>();
        private readonly HashSet<TerrainDef> protectedTerrains = new HashSet<TerrainDef>();

        private CelesIM_CompProperties_CrystalTerrainSpread settings;
        private bool initialized;
        private bool componentsDirty = true;
        private bool suppressTerrainChanged;
        private readonly bool mapWasLoaded;
        private int activeSourceCount;

        // ---- 复用 scratch（避免每次 check 分配）----
        private readonly List<int> fillScratch = new List<int>();
        private readonly List<float> fillWeightScratch = new List<float>();
        private readonly List<int> fillOwnerScratch = new List<int>();
        private readonly List<int> tipScratch = new List<int>();
        private readonly List<float> tipWeightScratch = new List<float>();
        private readonly int[] deadDistance;
        private readonly Queue<int> bfsQueue = new Queue<int>();
        private bool deadHasAny;
        private readonly HashSet<int> treeCandidateCells = new HashSet<int>();
        private readonly List<TreeCandidate> treeCandidates = new List<TreeCandidate>();

        public CelesIM_CrystalFieldManager(Map map) : base(map)
        {
            int cells = map.cellIndices.NumGridCells;
            owner = new int[cells];
            birth = new int[cells];
            ufParent = new int[cells];
            ufRank = new int[cells];
            deadDistance = new int[cells];
            for (int i = 0; i < cells; i++)
            {
                owner[i] = EmptyOwner;
                birth[i] = -1;
                ufParent[i] = -1;
                deadDistance[i] = -1;
            }
            // 新生成地图为 Inactive；旧档补建/读档为 LoadingVars/PostLoadInit。
            mapWasLoaded = Scribe.mode != LoadSaveMode.Inactive;
        }

        public override void ExposeData()
        {
            base.ExposeData();
            if (Scribe.mode == LoadSaveMode.Saving)
                saveVersion = CurrentSaveVersion;
            Scribe_Values.Look(ref saveVersion, "saveVersion", 0);
            if (saveVersion > 0)
            {
                MapExposeUtility.ExposeInt(map,
                    c => owner[map.cellIndices.CellToIndex(c)],
                    (c, v) => { owner[map.cellIndices.CellToIndex(c)] = v; },
                    "crystalOwner");
                MapExposeUtility.ExposeInt(map,
                    c => birth[map.cellIndices.CellToIndex(c)],
                    (c, v) => { birth[map.cellIndices.CellToIndex(c)] = v; },
                    "crystalBirth");
                Scribe_Values.Look(ref fieldCheck, "fieldCheck", 0);
                Scribe_Collections.Look(ref tips, "tips", LookMode.Deep);
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit && tips == null)
                tips = new List<Celes_GrowthTip>();
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            if (initialized)
                return;

            if (tips == null)
                tips = new List<Celes_GrowthTip>();

            SubscribeTerrainChanged();
            RegisterAllSources(grantInitialTips: !mapWasLoaded, writeSourceCell: !mapWasLoaded);

            if (saveVersion > 0)
                RecoverSavedField();
            else if (mapWasLoaded)
                MigrateLegacyField();
            else
                AdoptUnownedFieldCells();

            RebuildAll();
            initialized = true;
            SyncSourceActivity();
            ValidateTips();
        }

        public override void MapRemoved()
        {
            base.MapRemoved();
            UnsubscribeTerrainChanged();
        }

        public override void MapComponentTick()
        {
            base.MapComponentTick();
            if (!initialized || sourceList.Count == 0)
                return;

            // 每 tick 只同步注册源活性（数量为源建筑量级），不做全图遍历。
            SyncSourceActivity();
            if (activeSourceCount == 0 || settings == null)
                return;

            int interval = settings.checkIntervalTicks;
            if (interval < 1)
                interval = 1;
            if (Verse.Find.TickManager.TicksGame % interval != 0)
                return;

            DoFieldCheck();
        }

        // ---------------- 源注册 ----------------

        public void RegisterSource(ICelesCrystalSource source, bool grantInitialTips, bool writeSourceCell)
        {
            if (source == null)
                return;
            int id = source.SourceId;
            TerrainDef terrain = source.FieldTerrain;
            if (id <= 0 || terrain == null)
                return;

            bool hadSettings = settings != null;
            if (!hadSettings)
                settings = source.SpreadProps;
            AddProtectedTerrains(source.SpreadProps);
            // 即使源格本身是人工晶态表面（SetCell 会拒绝覆盖），也必须把它的场地形登记进
            // fieldTerrains，否则读档重建/旧档迁移无法识别周围已有 surface。
            AddFieldTerrain(terrain);

            bool activeNow = source.IsActive;
            if (sources.TryGetValue(id, out SourceState existing))
            {
                existing.Source = source;
                if (existing.Active != activeNow)
                {
                    existing.Active = activeNow;
                    if (activeNow)
                        activeSourceCount++;
                    else
                    {
                        activeSourceCount--;
                        RemoveTipsForOwner(id);
                    }
                    componentsDirty = true;
                }
                if (writeSourceCell)
                    SetCell(source.Position, id, terrain);
                else
                    AdoptCell(source.Position, id, terrain);
                if (grantInitialTips && activeNow && !existing.InitialTipsGranted)
                {
                    AddInitialTips(existing);
                    existing.InitialTipsGranted = true;
                }
                if (!activeNow)
                    RemoveTipsForOwner(id);
                componentsDirty = true;
                if (activeSourceCount < 0)
                    activeSourceCount = 0;
                return;
            }

            SourceState state = new SourceState
            {
                Id = id,
                Source = source,
                Active = activeNow
            };
            sources[id] = state;
            sourceList.Add(state);
            if (activeNow)
                activeSourceCount++;

            if (writeSourceCell)
                SetCell(source.Position, id, terrain);
            else
                AdoptCell(source.Position, id, terrain);
            if (grantInitialTips && activeNow && !state.InitialTipsGranted)
            {
                AddInitialTips(state);
                state.InitialTipsGranted = true;
            }
            if (!activeNow)
                RemoveTipsForOwner(id);

            // 注册源可能连接/分裂出多个分量；下次检查前做一次重建，保证活跃源集合覆盖所有
            // 含该源格子的分量（例如旧场中与源格断开的小岛）。
            componentsDirty = true;

            if (!hadSettings)
                RebuildFillCandidates();
        }

        public void UnregisterSource(int sourceId)
        {
            if (!sources.TryGetValue(sourceId, out SourceState state))
                return;
            sources.Remove(sourceId);
            sourceList.Remove(state);
            if (state.Active)
                activeSourceCount--;
            if (activeSourceCount < 0)
                activeSourceCount = 0;
            RemoveTipsForOwner(sourceId);
            componentsDirty = true;
            if (sourceList.Count == 0)
            {
                settings = null;
                fillCandidates.Clear();
                activeSourceCount = 0;
            }
            // 地形格保留（死源格），不再移除。
        }

        private void AddProtectedTerrains(CelesIM_CompProperties_CrystalTerrainSpread props)
        {
            if (props?.protectedTerrains == null)
                return;
            for (int i = 0; i < props.protectedTerrains.Count; i++)
            {
                if (props.protectedTerrains[i] != null)
                    protectedTerrains.Add(props.protectedTerrains[i]);
            }
        }

        private void AddInitialTips(SourceState state)
        {
            if (settings == null || settings.initialTips <= 0)
                return;
            if (tips == null)
                tips = new List<Celes_GrowthTip>();
            IntVec3 pos = state.Source.Position;
            if (!pos.InBounds(map))
                return;
            int count = settings.initialTips;
            for (int i = 0; i < count; i++)
            {
                tips.Add(new Celes_GrowthTip
                {
                    position = pos,
                    direction = GenAdj.CardinalDirections[i % GenAdj.CardinalDirections.Length],
                    length = 0,
                    owner = state.Id
                });
            }
        }

        private void RegisterAllSources(bool grantInitialTips, bool writeSourceCell)
        {
            List<Thing> allThings = map.listerThings.AllThings;
            for (int i = 0; i < allThings.Count; i++)
            {
                if (!(allThings[i] is ThingWithComps twc))
                    continue;
                foreach (ICelesCrystalSource source in twc.GetComps<ICelesCrystalSource>())
                    RegisterSource(source, grantInitialTips, writeSourceCell);
            }
        }

        // 每 tick 活性同步：失活即移除该源尖端；激活/失活标脏，下一次 check 重建分量活跃集。
        private void SyncSourceActivity()
        {
            if (sourceList.Count == 0)
            {
                activeSourceCount = 0;
                return;
            }
            for (int i = 0; i < sourceList.Count; i++)
            {
                SourceState state = sourceList[i];
                if (state.Source == null)
                    continue;
                bool active = state.Source.IsActive;
                if (active == state.Active)
                    continue;
                state.Active = active;
                if (active)
                    activeSourceCount++;
                else
                {
                    activeSourceCount--;
                    RemoveTipsForOwner(state.Id);
                }
                componentsDirty = true;
            }
            if (activeSourceCount < 0)
                activeSourceCount = 0;
        }

        // ---------------- 唯一地形写入口 ----------------

        // 返回是否真的新写了地形（用于判断是否发放初始尖端）。
        public bool SetCell(IntVec3 cell, int ownerId, TerrainDef terrain)
        {
            if (terrain == null || !cell.InBounds(map))
                return false;
            if (IsProtected(terrain))
                return false;

            TerrainDef current = map.terrainGrid.TerrainAt(cell);
            if (IsProtected(current))
                return false;

            int idx = map.cellIndices.CellToIndex(cell);
            bool isGrowthSource = sources.ContainsKey(ownerId);

            if (owner[idx] >= 0 && !IsFieldTerrain(current))
                ClearCell(idx);

            AddFieldTerrain(terrain);

            bool created = false;
            if (current != terrain)
            {
                WriteTerrain(cell, terrain);
                created = true;
            }

            if (ownerId < 0)
                ownerId = UnknownOwner;

            if (owner[idx] < 0)
            {
                AddCell(idx, ownerId);
            }
            else if (ownerId > UnknownOwner && (owner[idx] == UnknownOwner || isGrowthSource))
            {
                SetOwner(idx, ownerId);
            }
            return created;
        }

        private void WriteTerrain(IntVec3 cell, TerrainDef terrain)
        {
            suppressTerrainChanged = true;
            try
            {
                map.terrainGrid.SetTerrain(cell, terrain);
            }
            finally
            {
                suppressTerrainChanged = false;
            }
        }

        // 只登记/接管已存在的场地形格，不写地形。读档时用于源格（避免把玩家拆掉的地板重新铺回）。
        public bool AdoptCell(IntVec3 cell, int ownerId, TerrainDef terrain)
        {
            if (terrain == null || !cell.InBounds(map) || IsProtected(terrain))
                return false;
            if (map.terrainGrid.TerrainAt(cell) != terrain)
                return false;
            AddFieldTerrain(terrain);
            int idx = map.cellIndices.CellToIndex(cell);
            if (owner[idx] < 0)
                AddCell(idx, ownerId < 0 ? UnknownOwner : ownerId);
            else if (ownerId > 0)
                SetOwner(idx, ownerId);
            return true;
        }

        private void AddFieldTerrain(TerrainDef terrain)
        {
            if (terrain == null || IsProtected(terrain))
                return;
            if (!fieldTerrains.Add(terrain))
                return;
            if (!initialized && mapWasLoaded)
                return;
            // 新地图生成期 / 运行期首次识别到该场地形：把地图上已存在但未登记的同类格收养为静态格。
            // 旧档/新档读档阶段交给 MigrateLegacyField / RecoverSavedField 统一处理。
            // 已有场地形视为“旧格”，birth 提前 fillMinAge，避免收养后 15 check 内无法填充。
            int minAge = settings != null ? settings.fillMinAge : 0;
            int cells = map.cellIndices.NumGridCells;
            for (int i = 0; i < cells; i++)
            {
                if (owner[i] >= 0)
                    continue;
                IntVec3 c = map.cellIndices.IndexToCell(i);
                if (map.terrainGrid.TerrainAt(c) == terrain)
                {
                    AddCell(i, UnknownOwner);
                    birth[i] = fieldCheck - minAge;
                }
            }
        }

        // ---------------- 场检查 ----------------

        public void ForceFieldCheck()
        {
            if (!initialized || settings == null)
                return;
            SyncSourceActivity();
            if (activeSourceCount == 0)
                return;
            DoFieldCheck();
        }

        private void DoFieldCheck()
        {
            if (settings == null)
                return;
            fieldCheck++;
            if (componentsDirty)
                RebuildAll();
            ValidateTips();
            TryConvertBoundaryTrees();

            int ops = settings.spreadPerCheck;
            for (int i = 0; i < ops; i++)
            {
                if (tips.Count > 0 && Rand.Value < settings.pExtend)
                    ExtendTip();
                else
                    FillOne();
            }
            MaintainTips();
        }

        // ---------------- 开晶树转化 ----------------

        // 每 check 在 ops 之前判定：只取当前 frontier 外侧的树，按局部密度给概率。
        private void TryConvertBoundaryTrees()
        {
            if (settings == null)
                return;
            int maxPerCheck = settings.treeConvertMaxPerCheck;
            if (maxPerCheck <= 0)
                return;

            treeCandidateCells.Clear();
            treeCandidates.Clear();

            foreach (int idx in frontier)
            {
                int sourceId = owner[idx];
                if (!IsActiveSource(sourceId))
                    continue;
                if (!sources.TryGetValue(sourceId, out SourceState state) || state.Source == null)
                    continue;
                CelesIM_CompProperties_CrystalTerrainSpread props = state.Source.SpreadProps;
                if (props == null || !props.canSpawnCrystalTrees || props.crystalTreeDef == null)
                    continue;

                IntVec3 cell = map.cellIndices.IndexToCell(idx);
                int searchRadius = Mathf.Max(1, props.treeConvertRadius);
                foreach (IntVec3 n in GenRadial.RadialCellsAround(cell, searchRadius, false))
                {
                    if (!n.InBounds(map))
                        continue;
                    int ni = map.cellIndices.CellToIndex(n);
                    if (owner[ni] >= 0)
                        continue;
                    if (!treeCandidateCells.Add(ni))
                        continue;
                    TerrainDef terrain = map.terrainGrid.TerrainAt(n);
                    if (IsFieldTerrain(terrain) || IsProtected(terrain))
                        continue;
                    Plant plant = n.GetPlant(map);
                    if (!IsConvertibleTree(plant, props))
                        continue;
                    if (CountOpenNeighbors(ni) < props.treeMinOpenNeighbors)
                        continue;
                    treeCandidates.Add(new TreeCandidate
                    {
                        CellIndex = ni,
                        TreeDef = props.crystalTreeDef,
                        Props = props
                    });
                }
            }

            if (treeCandidates.Count == 0)
                return;

            int converted = 0;
            for (int i = 0; i < treeCandidates.Count && converted < maxPerCheck; i++)
            {
                TreeCandidate candidate = treeCandidates[i];
                CelesIM_CompProperties_CrystalTerrainSpread props = candidate.Props;
                ThingDef treeDef = candidate.TreeDef;
                if (props == null || treeDef == null)
                    continue;
                if (props.maxCrystalTreesOnMap > 0
                    && map.listerThings.ThingsOfDef(treeDef).Count >= props.maxCrystalTreesOnMap)
                    continue;

                IntVec3 cell = map.cellIndices.IndexToCell(candidate.CellIndex);
                float localTrees = CountConvertibleTreesAround(cell, props.treeDensityRadius, props);
                float norm = props.treeDensityFullCount > 0
                    ? Mathf.Clamp01(localTrees / (float)props.treeDensityFullCount)
                    : 0f;
                float chance = Mathf.Clamp01(props.treeConvertChance
                    * (1f + props.treeDensityWeight * norm));
                if (chance <= 0f || Rand.Value >= chance)
                    continue;
                if (ConvertTree(candidate))
                    converted++;
            }
        }

        private static bool IsConvertibleTree(Plant plant, CelesIM_CompProperties_CrystalTerrainSpread props)
        {
            if (props == null || plant == null || plant.Destroyed || plant.def == null
                || plant.def.plant == null)
                return false;
            if (!plant.def.plant.IsTree)
                return false;
            if (props.ignoreSuperTrees && plant.def.plant.treeCategory == TreeCategory.Super)
                return false;
            if (props.treeBlacklist != null && props.treeBlacklist.Contains(plant.def))
                return false;
            return true;
        }

        private int CountOpenNeighbors(int idx)
        {
            IntVec3 cell = map.cellIndices.IndexToCell(idx);
            int count = 0;
            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = cell + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                int ni = map.cellIndices.CellToIndex(n);
                if (owner[ni] >= 0)
                    continue;
                TerrainDef terrain = map.terrainGrid.TerrainAt(n);
                if (IsFieldTerrain(terrain) || IsProtected(terrain))
                    continue;
                count++;
            }
            return count;
        }

        private int CountConvertibleTreesAround(IntVec3 center, int radius,
            CelesIM_CompProperties_CrystalTerrainSpread props)
        {
            int count = 0;
            foreach (IntVec3 cell in GenRadial.RadialCellsAround(center, radius, true))
            {
                if (!cell.InBounds(map))
                    continue;
                Plant plant = cell.GetPlant(map);
                if (IsConvertibleTree(plant, props))
                    count++;
            }
            return count;
        }

        private bool ConvertTree(TreeCandidate candidate)
        {
            IntVec3 cell = map.cellIndices.IndexToCell(candidate.CellIndex);
            if (!cell.InBounds(map))
                return false;
            Plant plant = cell.GetPlant(map);
            if (!IsConvertibleTree(plant, candidate.Props))
                return false;
            if (CountOpenNeighbors(candidate.CellIndex) < candidate.Props.treeMinOpenNeighbors)
                return false;
            if (cell.GetEdifice(map) != null)
                return false;

            List<Thing> things = cell.GetThingList(map);
            for (int i = 0; i < things.Count; i++)
            {
                Thing thing = things[i];
                if (thing == null || thing == plant)
                    continue;
                if (thing.def.IsBlueprint || thing.def.IsFrame)
                    return false;
            }

            Thing tree = ThingMaker.MakeThing(candidate.TreeDef);
            if (tree == null)
                return false;
            plant.Destroy(DestroyMode.Vanish);
            GenSpawn.Spawn(tree, cell, map, WipeMode.Vanish);
            return tree.Spawned;
        }

        // ---------------- Extend ----------------

        private void ExtendTip()
        {
            if (tips.Count == 0 || settings == null)
                return;
            int index = Rand.Range(0, tips.Count);
            Celes_GrowthTip tip = tips[index];
            if (tip == null || !IsActiveSource(tip.owner) || !IsCardinal(tip.direction))
            {
                tips.RemoveAt(index);
                return;
            }

            IntVec3 target = tip.position + tip.direction;
            if (!CanPlace(target))
            {
                tips.RemoveAt(index);
                return;
            }

            TerrainDef terrain = TerrainForSource(tip.owner);
            if (terrain == null)
            {
                tips.RemoveAt(index);
                return;
            }

            SetCell(target, tip.owner, terrain);
            if (owner[map.cellIndices.CellToIndex(target)] < 0)
            {
                tips.RemoveAt(index);
                return;
            }

            tip.position = target;
            tip.length++;

            if (Rand.Value < settings.turnChance)
                tip.direction = Turn90(tip.direction, Rand.Value < 0.5f);

            int branchCap = Mathf.Min(settings.maxTips, TargetTipCount() * 2);
            if (Rand.Value < settings.branchChance && tips.Count < branchCap)
            {
                tips.Add(new Celes_GrowthTip
                {
                    position = target,
                    direction = Turn90(tip.direction, Rand.Value < 0.5f),
                    length = 0,
                    owner = tip.owner
                });
            }

            if (tip.length >= settings.maxTipLen)
                tips.Remove(tip);
        }

        private static IntVec3 Turn90(IntVec3 dir, bool clockwise)
        {
            if (clockwise)
                return new IntVec3(dir.z, 0, -dir.x);
            return new IntVec3(-dir.z, 0, dir.x);
        }

        private TerrainDef TerrainForSource(int sourceId)
        {
            if (sources.TryGetValue(sourceId, out SourceState state) && state.Source != null
                && state.Source.FieldTerrain != null)
                return state.Source.FieldTerrain;
            return settings != null ? settings.spreadTerrain : null;
        }

        // ---------------- Fill ----------------

        private void FillOne()
        {
            if (settings == null || fillCandidates.Count == 0)
                return;

            fillScratch.Clear();
            fillWeightScratch.Clear();
            fillOwnerScratch.Clear();

            int threshold = settings.fillThreshold;
            int minAge = settings.fillMinAge;
            float total = 0f;

            foreach (int idx in fillCandidates)
            {
                IntVec3 cell = map.cellIndices.IndexToCell(idx);
                if (!CanPlace(cell))
                    continue;

                int neighborCount = 0;
                int oldestBirth = int.MaxValue;
                for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
                {
                    IntVec3 n = cell + GenAdj.AdjacentCells[d];
                    if (!n.InBounds(map))
                        continue;
                    int ni = map.cellIndices.CellToIndex(n);
                    if (owner[ni] < 0)
                        continue;
                    neighborCount++;
                    if (birth[ni] < oldestBirth)
                        oldestBirth = birth[ni];
                }

                if (neighborCount < threshold || oldestBirth == int.MaxValue)
                    continue;
                int age = fieldCheck - oldestBirth;
                if (age < minAge)
                    continue;

                if (!ChooseFillOwner(cell, out int fillOwner))
                    continue;

                float ageNorm = 0f;
                if (oldestBirth < fieldCheck)
                    ageNorm = Mathf.Clamp01((float)age / Mathf.Max(1, fieldCheck));
                float weight = settings.fillWeightBase
                    + settings.ageWeight * settings.ageNormScale * ageNorm
                    + settings.concavityWeight * neighborCount;
                if (weight <= 0f)
                    continue;

                fillScratch.Add(idx);
                fillWeightScratch.Add(weight);
                fillOwnerScratch.Add(fillOwner);
                total += weight;
            }

            if (fillScratch.Count == 0 || total <= 0f)
                return;

            float roll = Rand.Value * total;
            int chosenIndex = fillScratch.Count - 1;
            for (int i = 0; i < fillScratch.Count; i++)
            {
                roll -= fillWeightScratch[i];
                if (roll <= 0f)
                {
                    chosenIndex = i;
                    break;
                }
            }

            int chosenCell = fillScratch[chosenIndex];
            int chosenOwner = fillOwnerScratch[chosenIndex];
            if (!sources.TryGetValue(chosenOwner, out SourceState state) || state.Source == null)
                return;
            TerrainDef terrain = state.Source.FieldTerrain;
            if (terrain == null)
                terrain = settings.spreadTerrain;
            if (terrain == null)
                return;

            SetCell(map.cellIndices.IndexToCell(chosenCell), chosenOwner, terrain);
        }

        private bool ChooseFillOwner(IntVec3 cell, out int ownerId)
        {
            ownerId = -1;
            int bestBirth = int.MaxValue;
            int bestRoot = -1;

            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = cell + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                int ni = map.cellIndices.CellToIndex(n);
                if (owner[ni] < 0)
                    continue;
                int root = FindRoot(ni);
                if (root < 0)
                    continue;
                if (!componentActiveSources.TryGetValue(root, out HashSet<int> active)
                    || active == null || active.Count == 0)
                    continue;
                if (birth[ni] < bestBirth)
                {
                    bestBirth = birth[ni];
                    bestRoot = root;
                }
            }

            if (bestRoot < 0)
                return false;

            int bestDist = int.MaxValue;
            foreach (int sourceId in componentActiveSources[bestRoot])
            {
                if (!sources.TryGetValue(sourceId, out SourceState state)
                    || state.Source == null || !state.Active)
                    continue;
                IntVec3 pos = state.Source.Position;
                int dist = Math.Abs(cell.x - pos.x) + Math.Abs(cell.z - pos.z);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    ownerId = sourceId;
                }
            }
            return ownerId > 0;
        }

        // ---------------- 尖端维持 ----------------

        private int TargetTipCount()
        {
            if (settings == null)
                return 0;
            int target;
            if (settings.tipSpacing > 0)
                target = Mathf.Max(settings.minTipsTarget, frontier.Count / settings.tipSpacing);
            else
                target = settings.maxTips;
            if (target > settings.maxTips)
                target = settings.maxTips;
            return target;
        }

        private void MaintainTips()
        {
            if (settings == null)
                return;
            int target = TargetTipCount();
            if (tips.Count >= target || settings.spawnPerCycle <= 0)
                return;

            tipScratch.Clear();
            tipWeightScratch.Clear();

            bool useAttraction = settings.frozenAttractionK > 0f;
            if (useAttraction)
                PrepareDeadDistance();

            float total = 0f;
            foreach (int idx in frontier)
            {
                int cellOwner = owner[idx];
                if (cellOwner <= 0 || !IsActiveSource(cellOwner))
                    continue;
                IntVec3 cell = map.cellIndices.IndexToCell(idx);
                if (!HasPlaceableNeighbor(cell))
                    continue;

                float weight = 1f;
                if (useAttraction && deadHasAny)
                {
                    int dist = deadDistance[idx];
                    if (dist >= 0)
                        weight = 1f + settings.frozenAttractionK / (1f + dist);
                }
                tipScratch.Add(idx);
                tipWeightScratch.Add(weight);
                total += weight;
            }

            if (tipScratch.Count == 0 || total <= 0f)
                return;

            int spawn = settings.spawnPerCycle;
            for (int i = 0; i < spawn && tips.Count < target; i++)
            {
                int chosen = PickWeighted(tipScratch, tipWeightScratch, total);
                if (chosen < 0)
                    break;
                IntVec3 cell = map.cellIndices.IndexToCell(chosen);
                IntVec3 dir = PickValidDirection(cell);
                if (dir == IntVec3.Invalid)
                    continue;
                tips.Add(new Celes_GrowthTip
                {
                    position = cell,
                    direction = dir,
                    length = 0,
                    owner = owner[chosen]
                });
            }
        }

        private bool HasPlaceableNeighbor(IntVec3 cell)
        {
            for (int i = 0; i < GenAdj.CardinalDirections.Length; i++)
            {
                if (CanPlace(cell + GenAdj.CardinalDirections[i]))
                    return true;
            }
            return false;
        }

        private IntVec3 PickValidDirection(IntVec3 cell)
        {
            int count = 0;
            for (int i = 0; i < GenAdj.CardinalDirections.Length; i++)
            {
                if (CanPlace(cell + GenAdj.CardinalDirections[i]))
                    count++;
            }
            if (count == 0)
                return IntVec3.Invalid;
            int pick = Rand.Range(0, count);
            for (int i = 0; i < GenAdj.CardinalDirections.Length; i++)
            {
                if (!CanPlace(cell + GenAdj.CardinalDirections[i]))
                    continue;
                if (pick == 0)
                    return GenAdj.CardinalDirections[i];
                pick--;
            }
            return IntVec3.Invalid;
        }

        private static int PickWeighted(List<int> cells, List<float> weights, float total)
        {
            if (cells.Count == 0 || total <= 0f)
                return -1;
            float roll = Rand.Value * total;
            for (int i = 0; i < cells.Count; i++)
            {
                roll -= weights[i];
                if (roll <= 0f)
                    return cells[i];
            }
            return cells[cells.Count - 1];
        }

        // 多源吸引：死格（非活跃源/静态格）到当前格的距离；只在存在死格时启用。
        // 距离按地图格 BFS（不要求同晶域连通），让分离的活场也能朝死区发芽。
        private void PrepareDeadDistance()
        {
            deadHasAny = false;
            int cells = map.cellIndices.NumGridCells;
            for (int i = 0; i < cells; i++)
                deadDistance[i] = -1;
            bfsQueue.Clear();

            for (int i = 0; i < cells; i++)
            {
                if (owner[i] < 0)
                    continue;
                if (IsActiveSource(owner[i]))
                    continue;
                deadDistance[i] = 0;
                bfsQueue.Enqueue(i);
                deadHasAny = true;
            }
            if (!deadHasAny)
                return;

            while (bfsQueue.Count > 0)
            {
                int idx = bfsQueue.Dequeue();
                IntVec3 cell = map.cellIndices.IndexToCell(idx);
                int next = deadDistance[idx] + 1;
                for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
                {
                    IntVec3 n = cell + GenAdj.AdjacentCells[d];
                    if (!n.InBounds(map))
                        continue;
                    int ni = map.cellIndices.CellToIndex(n);
                    if (deadDistance[ni] >= 0)
                        continue;
                    deadDistance[ni] = next;
                    bfsQueue.Enqueue(ni);
                }
            }
        }

        // ---------------- 格状态 ----------------

        private bool CanPlace(IntVec3 cell)
        {
            if (!cell.InBounds(map))
                return false;
            int idx = map.cellIndices.CellToIndex(cell);
            if (owner[idx] >= 0)
                return false;
            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (IsFieldTerrain(terrain) || IsProtected(terrain))
                return false;
            if (cell.GetEdifice(map) != null)
                return false;
            if (!cell.Walkable(map))
                return false;
            if (settings != null && settings.neededAffordance != null
                && !cell.GetAffordances(map).Contains(settings.neededAffordance))
                return false;
            return true;
        }

        private void AddCell(int idx, int ownerId)
        {
            owner[idx] = ownerId;
            birth[idx] = fieldCheck;
            ufParent[idx] = idx;
            ufRank[idx] = 0;

            IntVec3 cell = map.cellIndices.IndexToCell(idx);
            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = cell + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                int ni = map.cellIndices.CellToIndex(n);
                if (owner[ni] >= 0)
                    Union(idx, ni);
            }

            if (IsActiveSource(ownerId))
            {
                int root = FindRoot(idx);
                if (root >= 0)
                    AddActiveSource(root, ownerId);
            }

            UpdateFrontier(idx);
            fillCandidates.Remove(idx);
            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = cell + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                int ni = map.cellIndices.CellToIndex(n);
                UpdateFrontier(ni);
                UpdateFillCandidate(ni);
            }
        }

        private void SetOwner(int idx, int newOwner)
        {
            int oldOwner = owner[idx];
            if (oldOwner == newOwner)
                return;
            // 不在此处从分量活跃集移除旧源：同一分量可能仍有旧源的其他格子。
            // 标脏后由下一次 check 的全量重建校正活跃集。
            owner[idx] = newOwner;
            if (IsActiveSource(newOwner))
            {
                int root = FindRoot(idx);
                if (root >= 0)
                    AddActiveSource(root, newOwner);
            }
            if (oldOwner > 0 && sources.ContainsKey(oldOwner))
                componentsDirty = true;
            else if (newOwner > 0 && sources.ContainsKey(newOwner))
                componentsDirty = true;
        }

        private void ClearCell(int idx)
        {
            if (idx < 0 || idx >= owner.Length || owner[idx] < 0)
                return;
            owner[idx] = EmptyOwner;
            birth[idx] = -1;
            frontier.Remove(idx);
            fillCandidates.Remove(idx);
            RemoveTipsAt(idx);

            IntVec3 cell = map.cellIndices.IndexToCell(idx);
            UpdateFillCandidate(idx);
            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = cell + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                int ni = map.cellIndices.CellToIndex(n);
                UpdateFrontier(ni);
                UpdateFillCandidate(ni);
            }
            // union-find 不在此处拆链；下一次 check 的全量重建会回收。
            componentsDirty = true;
        }

        private void UpdateFrontier(int idx)
        {
            if (idx < 0 || owner[idx] < 0)
            {
                if (idx >= 0)
                    frontier.Remove(idx);
                return;
            }
            IntVec3 cell = map.cellIndices.IndexToCell(idx);
            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = cell + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                int ni = map.cellIndices.CellToIndex(n);
                if (owner[ni] >= 0)
                    continue;
                TerrainDef terrain = map.terrainGrid.TerrainAt(n);
                if (!IsFieldTerrain(terrain) && !IsProtected(terrain))
                {
                    frontier.Add(idx);
                    return;
                }
            }
            frontier.Remove(idx);
        }

        private void UpdateFillCandidate(int idx)
        {
            if (idx < 0 || owner[idx] >= 0)
            {
                if (idx >= 0)
                    fillCandidates.Remove(idx);
                return;
            }
            if (settings == null)
            {
                fillCandidates.Remove(idx);
                return;
            }
            IntVec3 cell = map.cellIndices.IndexToCell(idx);
            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (IsFieldTerrain(terrain) || IsProtected(terrain))
            {
                fillCandidates.Remove(idx);
                return;
            }
            if (CrystalNeighborCount(idx) >= settings.fillThreshold)
                fillCandidates.Add(idx);
            else
                fillCandidates.Remove(idx);
        }

        private int CrystalNeighborCount(int idx)
        {
            IntVec3 cell = map.cellIndices.IndexToCell(idx);
            int count = 0;
            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = cell + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                if (owner[map.cellIndices.CellToIndex(n)] >= 0)
                    count++;
            }
            return count;
        }

        private bool IsFieldTerrain(TerrainDef terrain)
        {
            return terrain != null && fieldTerrains.Contains(terrain);
        }

        private bool IsProtected(TerrainDef terrain)
        {
            return terrain != null && protectedTerrains.Contains(terrain);
        }

        private bool IsActiveSource(int sourceId)
        {
            return sourceId > 0 && sources.TryGetValue(sourceId, out SourceState state)
                && state.Active;
        }

        private static bool IsCardinal(IntVec3 dir)
        {
            return (dir.x == 0 && (dir.z == 1 || dir.z == -1))
                || (dir.z == 0 && (dir.x == 1 || dir.x == -1));
        }

        // ---------------- union-find ----------------

        private int FindRoot(int idx)
        {
            if (idx < 0 || idx >= ufParent.Length || ufParent[idx] < 0)
                return -1;
            int root = idx;
            while (ufParent[root] != root)
            {
                if (ufParent[root] < 0)
                    return -1;
                root = ufParent[root];
            }
            while (ufParent[idx] != idx)
            {
                int next = ufParent[idx];
                ufParent[idx] = root;
                idx = next;
            }
            return root;
        }

        private void Union(int a, int b)
        {
            int ra = FindRoot(a);
            int rb = FindRoot(b);
            if (ra < 0 || rb < 0 || ra == rb)
                return;
            if (ufRank[ra] < ufRank[rb])
            {
                int tmp = ra;
                ra = rb;
                rb = tmp;
            }
            ufParent[rb] = ra;
            if (ufRank[ra] == ufRank[rb])
                ufRank[ra]++;

            if (componentActiveSources.TryGetValue(rb, out HashSet<int> sb))
            {
                if (componentActiveSources.TryGetValue(ra, out HashSet<int> sa))
                    sa.UnionWith(sb);
                else
                    componentActiveSources[ra] = sb;
                componentActiveSources.Remove(rb);
            }
        }

        private void AddActiveSource(int root, int sourceId)
        {
            if (root < 0)
                return;
            if (!componentActiveSources.TryGetValue(root, out HashSet<int> set))
            {
                set = new HashSet<int>();
                componentActiveSources[root] = set;
            }
            set.Add(sourceId);
        }

        // ---------------- 重建 ----------------

        private void RebuildAll()
        {
            frontier.Clear();
            fillCandidates.Clear();
            componentActiveSources.Clear();
            int cells = map.cellIndices.NumGridCells;
            for (int i = 0; i < cells; i++)
            {
                ufParent[i] = -1;
                ufRank[i] = 0;
            }

            for (int i = 0; i < cells; i++)
            {
                if (owner[i] >= 0)
                    ufParent[i] = i;
            }

            for (int i = 0; i < cells; i++)
            {
                if (owner[i] < 0)
                    continue;
                IntVec3 cell = map.cellIndices.IndexToCell(i);
                for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
                {
                    IntVec3 n = cell + GenAdj.AdjacentCells[d];
                    if (!n.InBounds(map))
                        continue;
                    int ni = map.cellIndices.CellToIndex(n);
                    if (owner[ni] >= 0)
                        Union(i, ni);
                }
            }

            // 活跃源加入其所有晶格分量（含与源格断开的小岛）。
            for (int i = 0; i < cells; i++)
            {
                int cellOwner = owner[i];
                if (cellOwner <= 0 || !IsActiveSource(cellOwner))
                    continue;
                int root = FindRoot(i);
                if (root >= 0)
                    AddActiveSource(root, cellOwner);
            }

            for (int i = 0; i < cells; i++)
            {
                if (owner[i] < 0)
                    continue;
                UpdateFrontier(i);
            }
            RebuildFillCandidates();
            componentsDirty = false;
        }

        private void RebuildFillCandidates()
        {
            fillCandidates.Clear();
            if (settings == null)
                return;
            int threshold = settings.fillThreshold;
            foreach (int idx in frontier)
            {
                IntVec3 cell = map.cellIndices.IndexToCell(idx);
                for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
                {
                    IntVec3 n = cell + GenAdj.AdjacentCells[d];
                    if (!n.InBounds(map))
                        continue;
                    int ni = map.cellIndices.CellToIndex(n);
                    if (owner[ni] >= 0)
                        continue;
                    TerrainDef terrain = map.terrainGrid.TerrainAt(n);
                    if (IsFieldTerrain(terrain) || IsProtected(terrain))
                        continue;
                    if (CrystalNeighborCount(ni) >= threshold)
                        fillCandidates.Add(ni);
                }
            }
        }

        // 新地图：把生成期/注册后出现的未登记场地形格收养为静态格（旧格年龄）。
        private void AdoptUnownedFieldCells()
        {
            if (fieldTerrains.Count == 0)
                return;
            int minAge = settings != null ? settings.fillMinAge : 0;
            int cells = map.cellIndices.NumGridCells;
            for (int i = 0; i < cells; i++)
            {
                if (owner[i] >= 0)
                    continue;
                IntVec3 cell = map.cellIndices.IndexToCell(i);
                if (!IsFieldTerrain(map.terrainGrid.TerrainAt(cell)))
                    continue;
                AddCell(i, UnknownOwner);
                birth[i] = fieldCheck - minAge;
            }
        }

        private void RecoverSavedField()
        {
            int cells = map.cellIndices.NumGridCells;
            for (int i = 0; i < cells; i++)
            {
                IntVec3 cell = map.cellIndices.IndexToCell(i);
                bool isField = IsFieldTerrain(map.terrainGrid.TerrainAt(cell));
                if (!isField)
                {
                    owner[i] = EmptyOwner;
                    birth[i] = -1;
                }
                else if (owner[i] < 0)
                {
                    // 外部放置/旧版本残留的场地形：收养为静态格。
                    owner[i] = UnknownOwner;
                    birth[i] = fieldCheck;
                }
            }
        }

        // 旧档：现有 surface 格无 owner/birth。按源连通分量归属，birth=now-fillMinAge。
        private void MigrateLegacyField()
        {
            if (fieldTerrains.Count == 0)
                return;
            int minAge = settings != null ? settings.fillMinAge : 0;
            int cells = map.cellIndices.NumGridCells;

            for (int i = 0; i < cells; i++)
            {
                IntVec3 cell = map.cellIndices.IndexToCell(i);
                if (IsFieldTerrain(map.terrainGrid.TerrainAt(cell)))
                    birth[i] = fieldCheck - minAge;
            }

            for (int i = 0; i < sourceList.Count; i++)
                FloodOwnerFromSource(sourceList[i]);

            for (int i = 0; i < cells; i++)
            {
                IntVec3 cell = map.cellIndices.IndexToCell(i);
                if (owner[i] < 0 && IsFieldTerrain(map.terrainGrid.TerrainAt(cell)))
                    owner[i] = UnknownOwner;
            }
        }

        private void FloodOwnerFromSource(SourceState state)
        {
            if (state.Source == null)
                return;
            IntVec3 pos = state.Source.Position;
            if (!pos.InBounds(map))
                return;
            int idx = map.cellIndices.CellToIndex(pos);
            if (owner[idx] < 0 && IsFieldTerrain(map.terrainGrid.TerrainAt(pos)))
                owner[idx] = state.Id;

            // 复用 Map.floodFiller：以源格周围未归属场格为 extraRoots，按 4 邻域认领连通分量。
            List<IntVec3> roots = new List<IntVec3>();
            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = pos + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                int ni = map.cellIndices.CellToIndex(n);
                if (owner[ni] < 0 && IsFieldTerrain(map.terrainGrid.TerrainAt(n)))
                    roots.Add(n);
            }
            if (roots.Count == 0)
                return;

            map.floodFiller.FloodFill(
                IntVec3.Invalid,
                c => c.InBounds(map) && IsFieldTerrain(map.terrainGrid.TerrainAt(c))
                    && owner[map.cellIndices.CellToIndex(c)] < 0,
                c => { owner[map.cellIndices.CellToIndex(c)] = state.Id; },
                int.MaxValue,
                false,
                roots);
        }

        // ---------------- 尖端清理 ----------------

        private void RemoveTipsForOwner(int sourceId)
        {
            if (tips == null)
                return;
            for (int i = tips.Count - 1; i >= 0; i--)
            {
                if (tips[i] == null || tips[i].owner == sourceId)
                    tips.RemoveAt(i);
            }
        }

        private void RemoveTipsAt(int idx)
        {
            if (tips == null)
                return;
            IntVec3 cell = map.cellIndices.IndexToCell(idx);
            for (int i = tips.Count - 1; i >= 0; i--)
            {
                if (tips[i] == null || tips[i].position == cell)
                    tips.RemoveAt(i);
            }
        }

        private void ValidateTips()
        {
            for (int i = tips.Count - 1; i >= 0; i--)
            {
                Celes_GrowthTip tip = tips[i];
                if (tip == null || !tip.position.InBounds(map) || !IsCardinal(tip.direction))
                {
                    tips.RemoveAt(i);
                    continue;
                }
                if (!sources.ContainsKey(tip.owner))
                {
                    tips.RemoveAt(i);
                    continue;
                }
                // 尖端位置应是场地形格；源格在人工晶态表面上时允许停留在源位。
                int idx = map.cellIndices.CellToIndex(tip.position);
                if (owner[idx] < 0 && FindSourceAt(tip.position) <= 0)
                    tips.RemoveAt(i);
            }
        }

        // ---------------- 外部地形变化 ----------------

        private void SubscribeTerrainChanged()
        {
            map.events.TerrainChanged -= OnTerrainChanged;
            map.events.TerrainChanged += OnTerrainChanged;
        }

        private void UnsubscribeTerrainChanged()
        {
            if (map.events != null)
                map.events.TerrainChanged -= OnTerrainChanged;
        }

        private void OnTerrainChanged(IntVec3 cell)
        {
            if (!initialized || suppressTerrainChanged || !cell.InBounds(map))
                return;
            int idx = map.cellIndices.CellToIndex(cell);
            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (IsFieldTerrain(terrain))
            {
                if (owner[idx] < 0)
                {
                    AddCell(idx, UnknownOwner);
                    int sourceAtCell = FindSourceAt(cell);
                    if (sourceAtCell > 0)
                        SetOwner(idx, sourceAtCell);
                }
                return;
            }
            if (owner[idx] >= 0)
                ClearCell(idx);
        }

        private int FindSourceAt(IntVec3 cell)
        {
            for (int i = 0; i < sourceList.Count; i++)
            {
                SourceState state = sourceList[i];
                if (state.Source != null && state.Source.Position == cell)
                    return state.Id;
            }
            return -1;
        }

        // ---------------- DEV 统计 ----------------

        public int FieldCellCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < owner.Length; i++)
                {
                    if (owner[i] >= 0)
                        count++;
                }
                return count;
            }
        }

        public int FrontierCount => frontier.Count;
        public int TipCount => tips != null ? tips.Count : 0;
        public int CurrentCheck => fieldCheck;
        public int ActiveSourceCount => activeSourceCount;
    }
}
