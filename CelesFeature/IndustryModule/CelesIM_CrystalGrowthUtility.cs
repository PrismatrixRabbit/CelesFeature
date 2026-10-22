using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // 判定链共享工具：培育器与晶种共用同一生长算法
    public static class CelesIM_CrystalGrowthUtility
    {
        // 返回本次检测创建晶簇数（DEV 用）
        public static int DoGrowCheck(Map map, IntVec3 center, CelesIM_CompProperties_CrystalGrowth props,
            Func<IntVec3, bool> cellValidator, TerrainAffordanceDef affordanceNeeded, int ownerId)
        {
            // 单次 GenRadial 遍历同时收集：范围内晶簇（削减/生长驱动用）+ 可选生成格
            List<CelesIM_CrystalCluster> clusters = new List<CelesIM_CrystalCluster>();
            List<IntVec3> candidates = new List<IntVec3>();
            foreach (IntVec3 cell in GenRadial.RadialCellsAround(center, props.growRadius, true))
            {
                if (!cell.InBounds(map))
                    continue;
                bool hasCluster = false;
                List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
                for (int i = 0; i < things.Count; i++)
                {
                    if (things[i] is CelesIM_CrystalCluster cluster)
                    {
                        clusters.Add(cluster);
                        hasCluster = true;
                        break;
                    }
                }
                // [事实] 选格收紧：候选格必须无任何 Thing——Standable 不排除非 edifice Building（晶种/晶簇
                // passability=Standable 会逃过检查），GenSpawn.Spawn 默认 WipeMode.Vanish 会 wipe 冲突物（GenSpawn.cs:139-142）
                if (!hasCluster && cell.Standable(map) && cell.GetThingList(map).Count == 0 && cellValidator(cell))
                    candidates.Add(cell);
            }

            // 初始概率：进链前一次性计算，当次新生晶簇不参与削减
            int maxLevel = props.pointToGrow.Count;
            int nonMaxCount = 0;
            for (int i = 0; i < clusters.Count; i++)
            {
                if (clusters[i].Level < maxLevel)
                    nonMaxCount++;
            }
            float currentChance = props.totalGrowChance - props.perDecreaseChance * nonMaxCount;
            if (currentChance <= 0f)
                currentChance = props.minGrowChance;

            // 判定链：无论成败步进减量，数学自限终止
            int spawned = 0;
            while (currentChance > 0f)
            {
                float p = Mathf.Min(currentChance, props.maxGrowChance);
                if (Rand.Value < p && candidates.TryRandomElement(out IntVec3 cell))
                {
                    SpawnCluster(cell, map, props, affordanceNeeded, ownerId);
                    spawned++;
                    candidates.Remove(cell);
                }
                currentChance -= props.growStepDecrement;
            }

            // 源驱动晶簇生长（本次新建的晶簇不参与——clusters 在链前收集）
            for (int i = 0; i < clusters.Count; i++)
            {
                if (Rand.Value < props.chanceToGrow)
                    clusters[i].AddGrowthPoint(1);
            }
            return spawned;
        }

        public static CelesIM_CrystalCluster SpawnCluster(IntVec3 cell, Map map, CelesIM_CompProperties_CrystalGrowth props,
            TerrainAffordanceDef affordanceNeeded, int ownerId)
        {
            // 二次防御：多源同 tick 竞态下格已非空（如另一培育器刚 spawn），放弃避免 wipe 冲突物
            if (cell.GetThingList(map).Count > 0)
                return null;
            // 晶簇位置创建感染地板（layerable 铺层——可逆拆除还原原始地形；不触发地板破坏——protectedTerrains 豁免）
            // F2：当前地板已属可生长表面（terrainToGrow，两模式通用）则跳过铺设——保住玩家的人工晶态表面投资；
            // 野化源在自然地形（∉白名单）上仍铺感染表面（有意表现）；白名单 null（理论配置）保持现行铺设。
            // 所有地形写入统一走 manager.SetCell；manager 内部再按 protectedTerrains 跳过人工晶态表面。
            if (props.spawnTerrain != null)
            {
                TerrainDef current = map.terrainGrid.TerrainAt(cell);
                bool shouldWrite = props.terrainToGrow == null
                    || !props.terrainToGrow.Contains(current)
                    || current == props.spawnTerrain;
                if (shouldWrite)
                    map.GetComponent<CelesIM_CrystalFieldManager>()?.SetCell(cell, ownerId, props.spawnTerrain);
            }
            CelesIM_CrystalCluster cluster = (CelesIM_CrystalCluster)ThingMaker.MakeThing(props.baseGrowDef);
            cluster.InitGrowth(new List<int>(props.pointToGrow),
                props.terrainToGrow != null ? new List<TerrainDef>(props.terrainToGrow) : null,
                affordanceNeeded);
            GenSpawn.Spawn(cluster, cell, map);
            return cluster;
        }
    }
}
