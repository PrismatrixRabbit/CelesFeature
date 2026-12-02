using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // ═══════════════════════════════════════════════════════════════════════════
    // CelesIM_BandwidthUtility — 原版与 IM 共享容量 / 位置仲裁（S3）
    //
    // 事实底座（原版反编译实证）：
    //   Pawn_MechanitorTracker.UsedBandwidth = UsedBandwidthFromSubjects + UsedBandwidthFromGestation
    //   UsedBandwidthFromSubjects  = 名下且不在孕育中的机械体 BandwidthCost 之和
    //   ActiveMechBills            = 各图上 ThingRequestGroup.MechGestator 里 BoundPawn==该机械师
    //                                的 Bill_Mech，按 StartedTick 升序（每次访问重建的共享列表）
    //   HasBandwidthForBill(bill)  = 以 UsedBandwidthFromSubjects 为基线，沿 ActiveMechBills 顺序
    //                                逐单累加，命中断言位置则放行
    //   Bill_ProductionMech.BandwidthCost = recipe.ProducedThingDef.GetStatValueAbstract(BandwidthCost)
    //
    // 本类的做法是**照抄那套算法**，只把有序列表换成「原版单 ∪ IM 在制单」，因此：
    //   · 两侧共用一个 TotalBandwidth 与一个位置仲裁；
    //   · 单序键保持原版 StartedTick 语义（每次进入开始/续工 job 时更新，不是首次开工时间）；
    //   · 同 tick 用 Bill.loadID（原版存档字段，构造时分配、随档）决胜 —— 原版没有这一项，
    //     这是本模块补的确定性项，保证跨读档可重现。
    // 取价函数与 Bill_ProductionMech 完全同式（CostOf），不做第二套口径。
    // ═══════════════════════════════════════════════════════════════════════════
    public static class CelesIM_BandwidthUtility
    {
        // 原版 Bill.loadID 为 private，无公开访问器；同 tick 决胜需要一个稳定、跨读档可重现的裸标识
        private static FieldInfo loadIdField;
        private static bool loadIdFieldResolved;

        private static int LoadIdOf(Bill bill)
        {
            if (!loadIdFieldResolved)
            {
                loadIdField = AccessTools.Field(typeof(Bill), "loadID");
                loadIdFieldResolved = true;
            }
            if (loadIdField == null || bill == null)
            {
                return 0;   // 字段缺失时退化为纯 StartedTick 序（仍可运行，仅丢同 tick 决胜）
            }
            object value = loadIdField.GetValue(bill);
            return value is int id ? id : 0;
        }

        // 与 Bill_ProductionMech.BandwidthCost 同式（同一取价函数，不另立口径）
        public static float CostOf(Bill bill)
        {
            if (bill == null || bill.recipe?.ProducedThingDef == null)
            {
                return 0f;
            }
            return bill.recipe.ProducedThingDef.GetStatValueAbstract(StatDefOf.BandwidthCost);
        }

        // 有序单视图：原版在制 + IM 在制，按 (StartedTick, loadID) 全序
        public struct BillEntry
        {
            public Bill bill;
            public float cost;
            public int startedTick;
            public int loadId;
        }

        public static List<BillEntry> OrderedBills(Pawn mechanitor)
        {
            var list = new List<BillEntry>();
            Pawn_MechanitorTracker tracker = mechanitor?.mechanitor;
            if (tracker == null)
            {
                return list;
            }
            // 原版列表是每次访问重建的共享 List——立刻复制成本地快照，绝不保留引用
            // （S3：不能把 ActiveMechBills 当持久注册表）
            List<Bill_Mech> vanilla = tracker.ActiveMechBills;
            for (int i = 0; i < vanilla.Count; i++)
            {
                Bill_Mech b = vanilla[i];
                if (b == null)
                {
                    continue;
                }
                list.Add(new BillEntry { bill = b, cost = b.BandwidthCost, startedTick = b.StartedTick, loadId = LoadIdOf(b) });
            }
            List<CelesIM_Bill_AutoProducer> auto = CelesIM_AutoProducerRegistry.InProgressMechBillsFor(mechanitor);
            for (int i = 0; i < auto.Count; i++)
            {
                CelesIM_Bill_AutoProducer b = auto[i];
                if (b == null)
                {
                    continue;
                }
                list.Add(new BillEntry { bill = b, cost = CostOf(b), startedTick = b.StartedTick, loadId = LoadIdOf(b) });
            }
            list.Sort(CompareEntries);
            return list;
        }

        // 全序：startedTick → loadID（loadID 全局唯一，所以比较结果是确定且可重现的）
        private static int CompareEntries(BillEntry a, BillEntry b)
        {
            if (a.startedTick != b.startedTick)
            {
                return a.startedTick.CompareTo(b.startedTick);
            }
            return a.loadId.CompareTo(b.loadId);
        }

        // 与 Pawn_MechanitorTracker.HasBandwidthForBill 逐行同构，只是列表换成合并视图。
        // candidate 可以不在在制列表中（新单准入）——此时走末行口径。
        public static bool HasBandwidthForBill(Pawn mechanitor, Bill candidate)
        {
            Pawn_MechanitorTracker tracker = mechanitor?.mechanitor;
            if (tracker == null)
            {
                return true;   // 无 mechanitor 体系（非 Biotech / 非机械师）不拦
            }
            int total = tracker.TotalBandwidth;
            int baseline = tracker.UsedBandwidthFromSubjects;
            float candidateCost = CostOf(candidate);
            if ((float)total < candidateCost + (float)baseline)
            {
                return false;
            }
            List<BillEntry> ordered = OrderedBills(mechanitor);
            int num = baseline;
            for (int i = 0; i < ordered.Count; i++)
            {
                num += (int)ordered[i].cost;
                if (ReferenceEquals(ordered[i].bill, candidate) && num <= total)
                {
                    return true;
                }
                if (num >= total)
                {
                    return false;
                }
            }
            return (float)num + candidateCost <= (float)total;
        }

        // 容量/绑定变化后的统一重算入口：走原版 CheckAvailableBandwidthForBills，
        // 其 postfix（CelesIM_Patch_CheckAvailableBandwidthForBills）再把 IM 在制单一并处理，
        // 保证「同一个口进」——不在本模块另造一条重算路径。
        public static void RecheckFor(Pawn mechanitor)
        {
            mechanitor?.mechanitor?.CheckAvailableBandwidthForBills();
        }

        // 机械师是否具备「可支配的机械师资格」——S1 续工/取出硬门的判据。
        // 覆盖面（01 §4.6.1 矩阵）：死亡 / Suspended / 失去 mechlink。
        // 刻意不读 Faction：被俘、征召、远行、倒地都在覆盖之外（原版既有形态）。
        // 不判 mechanitor 组件是否为 null —— 被俘会经 PawnComponentsUtility 摘掉 tracker，
        // 若按 tracker 判定就会与「被俘不冻结」的裁决冲突。
        public static bool HasMechanitorQualification(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || pawn.Suspended)
            {
                return false;
            }
            if (!ModsConfig.BiotechActive || pawn.health?.hediffSet == null)
            {
                return false;
            }
            return pawn.health.hediffSet.HasHediff(HediffDefOf.MechlinkImplant);
        }

        // 开工准入用的资格判据：在续工判据之上再加原版 MechanitorUtility.IsMechanitor
        //（含「玩家阵营 + 有 mechlink + tracker 存在」），即沿用原版挂单/派工层的机械师判据。
        public static bool CanStartAsMechanitor(Pawn pawn)
        {
            return pawn != null && HasMechanitorQualification(pawn) && MechanitorUtility.IsMechanitor(pawn);
        }
    }
}
