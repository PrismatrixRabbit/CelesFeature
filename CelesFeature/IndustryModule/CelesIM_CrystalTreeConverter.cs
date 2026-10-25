using System.Collections.Generic;
using UnityEngine;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // 边界树转化：独立于场生长。只在 manager 的 pre-ops 钩子内同步执行，
    // 保持原实现的候选顺序、RNG 时机、概率/密度/blacklist 与 125 cap。
    public class CelesIM_CrystalTreeConverter : MapComponent
    {
        private struct TreeCandidate
        {
            public int CellIndex;
            public ThingDef TreeDef;
            public CelesIM_CompProperties_CrystalTerrainSpread Props;
        }

        private ICelesCrystalFieldView view;
        private readonly HashSet<int> treeCandidateCells = new HashSet<int>();
        private readonly List<TreeCandidate> treeCandidates = new List<TreeCandidate>();

        public CelesIM_CrystalTreeConverter(Map map) : base(map)
        {
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            view = map.GetComponent<CelesIM_CrystalFieldManager>();
            if (view == null)
                return;
            view.BeforeFieldOps -= ConvertBoundaryTreesBeforeOps;
            view.BeforeFieldOps += ConvertBoundaryTreesBeforeOps;
        }

        public override void MapRemoved()
        {
            if (view != null)
                view.BeforeFieldOps -= ConvertBoundaryTreesBeforeOps;
            base.MapRemoved();
        }

        private void ConvertBoundaryTreesBeforeOps()
        {
            if (view == null || view.Settings == null)
                return;
            int maxPerCheck = view.Settings.treeConvertMaxPerCheck;
            if (maxPerCheck <= 0)
                return;

            treeCandidateCells.Clear();
            treeCandidates.Clear();

            Map map = view.CurrentMap;
            foreach (int idx in view.FrontierCells)
            {
                int sourceId = view.OwnerAt(idx);
                if (!view.IsActiveSource(sourceId))
                    continue;
                if (!view.TryGetSource(sourceId, out ICelesCrystalSource source) || source == null)
                    continue;
                CelesIM_CompProperties_CrystalTerrainSpread props = source.SpreadProps;
                if (props == null || !props.canSpawnCrystalTrees || props.crystalTreeDef == null)
                    continue;

                IntVec3 cell = map.cellIndices.IndexToCell(idx);
                int searchRadius = Mathf.Max(1, props.treeConvertRadius);
                foreach (IntVec3 n in GenRadial.RadialCellsAround(cell, searchRadius, false))
                {
                    if (!n.InBounds(map))
                        continue;
                    int ni = map.cellIndices.CellToIndex(n);
                    if (view.OwnerAt(ni) >= 0)
                        continue;
                    if (!treeCandidateCells.Add(ni))
                        continue;
                    TerrainDef terrain = map.terrainGrid.TerrainAt(n);
                    if (view.IsFieldTerrain(terrain) || view.IsProtectedTerrain(terrain))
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
            Map map = view.CurrentMap;
            IntVec3 cell = map.cellIndices.IndexToCell(idx);
            int count = 0;
            for (int d = 0; d < GenAdj.AdjacentCells.Length; d++)
            {
                IntVec3 n = cell + GenAdj.AdjacentCells[d];
                if (!n.InBounds(map))
                    continue;
                int ni = map.cellIndices.CellToIndex(n);
                if (view.OwnerAt(ni) >= 0)
                    continue;
                TerrainDef terrain = map.terrainGrid.TerrainAt(n);
                if (view.IsFieldTerrain(terrain) || view.IsProtectedTerrain(terrain))
                    continue;
                count++;
            }
            return count;
        }

        private int CountConvertibleTreesAround(IntVec3 center, int radius,
            CelesIM_CompProperties_CrystalTerrainSpread props)
        {
            Map map = view.CurrentMap;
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
            Map map = view.CurrentMap;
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
    }
}
