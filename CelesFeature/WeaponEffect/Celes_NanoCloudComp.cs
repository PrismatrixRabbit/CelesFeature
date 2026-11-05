using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // ────────────────────────────────────────────────────────────────
    // 星铃武器线 · 批B：纳米云逻辑 comp
    //
    // 每 tickInterval（默认 60 ticks）扫一次半径内格子：
    //   · 友方（可选）建筑：按 buildingRepairPerDay 回 HitPoints（照原版 JobDriver_Repair 的做法：
    //     HitPoints++ 后 clamp 到 MaxHitPoints，再 Notify_BuildingRepaired 刷新可修理列表）；
    //   · pawn：按 Celes_NanoCloudHediffEntry 的条件 GetOrAdd hediff，并按
    //     severityPerDayInCloud 递增严重度；同时对该 hediff 的 Celes_HediffComp_NanoCloud
    //     调 NotifyInCloud()（离云衰减用的"最后一次在云内"时间戳）。
    //   · 多云不叠加：同一 hediff 每 tickInterval 只允许一朵云真正加严重度，
    //     两朵同类型云重叠时增速仍是 1 倍（时间戳存在 hediff 侧，键是 pawn × hediffDef，
    //     所以维护云与电磁云作用的不同 hediff 互不影响）。建筑回血目前仍会随云数叠加。
    //
    // 生命期：remainingTicks 由 CompTick 递减，<=0 时 Destroy 自己。
    //   remainingTicks / casterFaction 由 PostExposeData 存档（requirements §3）。
    // 阵营：只认 CasterFaction（由 Celes_CompAbilityEffect_SpawnCloud 在施法后写入）。
    //   CasterFaction == null ⇒ 按"对所有人生效"处理：建筑不看阵营、hediff 条目不筛友/敌
    //   （机械体/非机械体条件仍生效）。
    // 占位：云由原版 CompAbilityEffect_Spawn 生成（GenSpawn.Spawn(ThingDef,...)），
    //   其 Valid() 会拒绝 FillCategory.Full 的建筑格（墙/门）；家具格、pawn 站位、植物、空地可放。
    // ────────────────────────────────────────────────────────────────
    public class Celes_CompProperties_NanoCloud : CompProperties
    {
        public float radius = 3.5f;
        public int durationTicks = 2500;              // 2500 ticks = 1 游戏小时
        public int tickInterval = 60;                 // 扫描间隔（tick）；同时是"每日"量的换算基准，
                                                     // 也是多云去重窗口：同一 hediff 每 tickInterval 只让一朵云加重度

        public float buildingRepairPerDay = 0f;       // 每次扫描按 tickInterval/60000（游戏日）折算
        public bool buildingRepairOnlyFriendly = true;

        public List<Celes_NanoCloudHediffEntry> hediffEntries = new List<Celes_NanoCloudHediffEntry>();

        public Celes_CompProperties_NanoCloud()
        {
            compClass = typeof(Celes_CompNanoCloud);
        }

        public override IEnumerable<string> ConfigErrors(ThingDef parentDef)
        {
            foreach (string error in base.ConfigErrors(parentDef))
            {
                yield return error;
            }
            if (radius <= 0f)
            {
                yield return parentDef.defName + " 的 Celes_CompProperties_NanoCloud.radius 必须 > 0。";
            }
            if (durationTicks <= 0)
            {
                yield return parentDef.defName + " 的 Celes_CompProperties_NanoCloud.durationTicks 必须 > 0。";
            }
            if (tickInterval <= 0)
            {
                yield return parentDef.defName + " 的 Celes_CompProperties_NanoCloud.tickInterval 必须 > 0。";
            }
            if (hediffEntries != null)
            {
                for (int i = 0; i < hediffEntries.Count; i++)
                {
                    string error = hediffEntries[i]?.ConfigError();
                    if (error != null)
                    {
                        yield return parentDef.defName + " 的 hediffEntries[" + i + "]: " + error;
                    }
                }
            }
        }
    }

    public class Celes_CompNanoCloud : ThingComp
    {
        private int remainingTicks = -1;
        private Faction casterFaction;

        public Celes_CompProperties_NanoCloud Props => (Celes_CompProperties_NanoCloud)props;

        // 施法者阵营：由 Celes_CompAbilityEffect_SpawnCloud 在 base.Apply（原版 spawn）之后写入，
        // 存档走 PostExposeData 的 Scribe_References。
        // null = 施法者无阵营 ⇒ 按"对所有人生效"处理（建筑不看阵营、hediff 不筛友/敌）。
        public Faction CasterFaction
        {
            get => casterFaction;
            set => casterFaction = value;
        }

        public int RemainingTicks => remainingTicks;

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            if (!respawningAfterLoad)
            {
                remainingTicks = Props.durationTicks;
            }
            else if (remainingTicks < 0)
            {
                // 兼容旧档 / 缺字段：给一个完整时长，避免读档后立刻消失。
                remainingTicks = Props.durationTicks;
            }
        }

        public override void CompTick()
        {
            base.CompTick();
            if (remainingTicks > 0)
            {
                remainingTicks--;
            }
            if (remainingTicks <= 0)
            {
                if (!parent.Destroyed)
                {
                    parent.Destroy(DestroyMode.Vanish);
                }
                return;
            }
            if (!parent.Spawned || parent.Map == null)
            {
                return;
            }
            if (!parent.IsHashIntervalTick(Mathf.Max(1, Props.tickInterval)))
            {
                return;
            }
            ScanCloud();
        }

        // ThingComp 的存档钩子是 PostExposeData()（HediffComp 才是 CompExposeData()）。
        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref remainingTicks, "remainingTicks", -1);
            Scribe_References.Look(ref casterFaction, "casterFaction");
        }

        private void ScanCloud()
        {
            Map map = parent.Map;
            Celes_CompProperties_NanoCloud p = Props;
            float daysDelta = Mathf.Max(1, p.tickInterval) / 60000f;
            float repairPerScan = p.buildingRepairPerDay * daysDelta;
            IntVec3 center = parent.Position;

            // 先收集再处理：给 pawn 加 hediff 会走 CheckForStateChange，
            // 不可以在遍历 cell.GetThingList(map)（活列表）的同时做其它改动。
            HashSet<Pawn> pawns = new HashSet<Pawn>();
            HashSet<Building> buildings = new HashSet<Building>();
            int numCells = GenRadial.NumCellsInRadius(p.radius);
            for (int i = 0; i < numCells; i++)
            {
                IntVec3 cell = center + GenRadial.RadialPattern[i];
                if (!cell.InBounds(map))
                {
                    continue;
                }
                List<Thing> things = cell.GetThingList(map);
                for (int j = 0; j < things.Count; j++)
                {
                    if (things[j] is Pawn pawn)
                    {
                        if (!pawn.Dead)
                        {
                            pawns.Add(pawn);
                        }
                    }
                    else if (things[j] is Building building)
                    {
                        if (!building.Destroyed)
                        {
                            buildings.Add(building);   // 多格建筑会被多次加入，HashSet 去重
                        }
                    }
                }
            }

            if (pawns.Count > 0)
            {
                foreach (Pawn pawn in pawns)
                {
                    ApplyHediffEntries(pawn, daysDelta);
                }
            }
            if (buildings.Count > 0 && repairPerScan > 0f)
            {
                foreach (Building building in buildings)
                {
                    TryRepairBuilding(building, repairPerScan);
                }
            }
        }

        private void ApplyHediffEntries(Pawn pawn, float daysDelta)
        {
            List<Celes_NanoCloudHediffEntry> entries = Props.hediffEntries;
            if (entries.NullOrEmpty() || pawn?.health?.hediffSet == null)
            {
                return;
            }
            for (int i = 0; i < entries.Count; i++)
            {
                Celes_NanoCloudHediffEntry entry = entries[i];
                if (entry == null || entry.hediffDef == null)
                {
                    continue;
                }
                if (!entry.Matches(pawn, casterFaction))
                {
                    continue;
                }
                Hediff hediff = pawn.health.hediffSet.GetFirstHediffOfDef(entry.hediffDef);
                if (hediff == null)
                {
                    hediff = HediffMaker.MakeHediff(entry.hediffDef, pawn);
                    if (hediff == null)
                    {
                        continue;
                    }
                    pawn.health.AddHediff(hediff);
                    // AddHediff 可能触发合并/替换；统一回查一次，避免拿着已不在 hediffSet 里的实例改严重度。
                    hediff = pawn.health.hediffSet.GetFirstHediffOfDef(entry.hediffDef);
                    if (hediff == null)
                    {
                        continue;
                    }
                }
                Celes_HediffComp_NanoCloud cloudComp = hediff.TryGetComp<Celes_HediffComp_NanoCloud>();
                // 只要还有任何一朵云罩着就刷新"在云内"，离云衰减从最后一朵云离开才开始。
                cloudComp?.NotifyInCloud();

                if (entry.severityPerDayInCloud != 0f)
                {
                    // 同一个 hediff 在一个扫描窗口内只允许一朵云真正加严重度：
                    // 两朵同类型云重叠时增速仍是 1 倍。时间戳在 hediff 侧，所以
                    // 维护云（SelfRecovery/MechAssist）与电磁云（EMSuppression）互不影响。
                    if (cloudComp != null && !cloudComp.CanGrowNow(Mathf.Max(1, Props.tickInterval)))
                    {
                        continue;
                    }
                    float target = hediff.Severity + entry.severityPerDayInCloud * daysDelta;
                    if (entry.maxSeverity > 0f)
                    {
                        target = Mathf.Min(target, entry.maxSeverity);
                    }
                    // Severity setter 自身会 clamp 到 [def.minSeverity, def.maxSeverity]；
                    // 归零后由 CompShouldRemove / 原版 ShouldRemove 负责移除。
                    hediff.Severity = target;
                    cloudComp?.NotifySeverityApplied();
                }
            }
        }

        private void TryRepairBuilding(Building building, float amountPerScan)
        {
            if (building == null || building.Destroyed || !building.Spawned)
            {
                return;
            }
            if (!building.def.useHitPoints || building.HitPoints >= building.MaxHitPoints)
            {
                return;
            }
            // CasterFaction == null ⇒ 按"对所有人生效"处理，不筛阵营。
            if (Props.buildingRepairOnlyFriendly && casterFaction != null && building.Faction != casterFaction)
            {
                return;
            }
            // 至少回 1 点：否则 buildingRepairPerDay 折算到单次扫描后 < 1 时四舍五入会永远是 0。
            int heal = Mathf.Max(1, Mathf.RoundToInt(amountPerScan));
            building.HitPoints = Mathf.Min(building.MaxHitPoints, building.HitPoints + heal);
            building.Map?.listerBuildingsRepairable.Notify_BuildingRepaired(building);
        }
    }
}
