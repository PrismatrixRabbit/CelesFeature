using System.Collections.Generic;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // ═══════════════════════════════════════════════════════════════════════════
    // CelesIM_AutoProducerRegistry — IM 自动生产建筑的跨地图登记表（S2 计费前移前置）
    //
    // 为什么不用 bill 级登记表：账单对象会在删单/重置/迭代完成时离开 billStack，
    // 需要一个与之等价的注销点才能不泄漏；而「建筑 → ActiveBill」是原版现成的、
    // 生命周期天然闭合的通道（Building_WorkTableAutonomous.ActiveBill）。
    // 因此本表只登记**建筑**，在制单按需从 ActiveBill 派生。
    //
    // 跨地图：「按绑定机械师跨 Find.Maps 汇总」——本表是进程级（不分地图），
    // 建筑自身 Spawned/Map 表达归属，天然覆盖已加载的全部地图。
    //
    // [Unsaved] 语义：本表不入存档；建筑 PostSpawnSetup（含读档 respawn=true）登记、
    // PostDeSpawn 注销，另有 Prune() 惰性兜底（换图/异常销毁等不经注销的路径）。
    // ═══════════════════════════════════════════════════════════════════════════
    public static class CelesIM_AutoProducerRegistry
    {
        private static readonly List<CelesIM_Building_AutoProducer> Producers =
            new List<CelesIM_Building_AutoProducer>();

        public static void Register(CelesIM_Building_AutoProducer building)
        {
            if (building == null || Producers.Contains(building))
            {
                return;
            }
            Producers.Add(building);
        }

        public static void Unregister(CelesIM_Building_AutoProducer building)
        {
            if (building == null)
            {
                return;
            }
            Producers.Remove(building);
        }

        // 惰性兜底：清掉已销毁/未生成的条目（读档换图不经 PostDeSpawn 时不会漏）
        private static void Prune()
        {
            for (int i = Producers.Count - 1; i >= 0; i--)
            {
                CelesIM_Building_AutoProducer b = Producers[i];
                if (b == null || b.Destroyed || !b.Spawned)
                {
                    Producers.RemoveAt(i);
                }
            }
        }

        // 该机械师名下、仍处于在制（未成型）的 IM **机械体**单。
        // 命中条件与 S2 §派生条件一致：绑定者 == 该机械师 ∧ 状态 != Formed
        // （不看绑定者是否存活——机械师死亡时在制占用不释放，见 01 §8.3）。
        //
        // 必须显式排除普通物品配方：Notify_DoBillStarted 对一切配方都会写 boundPawn
        // （历史行为，星铃调频与 Inspect 都要它），若不过滤，一条炼钢单就会被当成
        // 「占用带宽的机械体单」，进而被 Notify_BandwidthRecomputed 置 suspended 冻结。
        public static List<CelesIM_Bill_AutoProducer> InProgressMechBillsFor(Pawn mechanitor)
        {
            var result = new List<CelesIM_Bill_AutoProducer>();
            if (mechanitor == null)
            {
                return result;
            }
            Prune();
            for (int i = 0; i < Producers.Count; i++)
            {
                CelesIM_Building_AutoProducer building = Producers[i];
                CelesIM_Bill_AutoProducer bill = building.ActiveBill as CelesIM_Bill_AutoProducer;
                if (bill == null || !bill.IsMechBill || bill.BoundPawn != mechanitor || bill.State == FormingState.Formed)
                {
                    continue;
                }
                result.Add(bill);
            }
            return result;
        }

        // IM 在制占用的带宽合计（喂 UsedBandwidthFromGestation 消费面）
        public static int InProgressBandwidthFor(Pawn mechanitor)
        {
            List<CelesIM_Bill_AutoProducer> bills = InProgressMechBillsFor(mechanitor);
            float sum = 0f;
            for (int i = 0; i < bills.Count; i++)
            {
                sum += CelesIM_BandwidthUtility.CostOf(bills[i]);
            }
            return (int)sum;
        }
    }
}
