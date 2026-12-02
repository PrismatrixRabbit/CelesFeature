using HarmonyLib;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // ═══════════════════════════════════════════════════════════════════════════
    // S2 + S3 的原版消费面桥接（Harmony）
    //
    // 三处挂点，各管一件事，互不重叠：
    //   ① HasBandwidthForBill     —— 准入/位置仲裁：整体替换为「原版单 ∪ IM 单」的合并视图，
    //                                原版新单因此看得见 IM 在制占用（S3 的不超卖根因）
    //   ② CheckAvailableBandwidthForBills —— 容量重算：原版处理完自己的单后，把 IM 在制单
    //                                按同一仲裁写进共享 Bill.suspended（S3 的唯一重算入口）
    //   ③ get_UsedBandwidthFromGestation —— 占用视图：把 IM 在制成本加进原版孕育口径，
    //                                UsedBandwidth / 带宽 Gizmo / 面板随之自动跟随（S2）
    //
    // 不桥接 UsedBandwidthFromSubjects：那是「已存机械体」口径，由原版机械体监督关系
    // 自然覆盖（IM 产物放在 CelesIM_Building_AutoProducer 容器内，IsGestating=false，
    // 一出生即计入——这就是 C1 里「交接期间不得双计」的那一半，另一半由在制口径的
    // State != Formed 条件负责）。
    // ═══════════════════════════════════════════════════════════════════════════

    // ① 准入 / 位置仲裁：跳过原方法，返回合并视图的结果
    [HarmonyPatch(typeof(Pawn_MechanitorTracker), nameof(Pawn_MechanitorTracker.HasBandwidthForBill))]
    public static class CelesIM_Patch_HasBandwidthForBill
    {
        public static bool Prefix(Pawn_MechanitorTracker __instance, Bill_Mech bill, ref bool __result)
        {
            if (!ModsConfig.BiotechActive || __instance == null)
            {
                return true;   // 无 Biotech 时原方法仍应照常执行（其内部无 DLC 依赖，保留默认行为）
            }
            __result = CelesIM_BandwidthUtility.HasBandwidthForBill(__instance.Pawn, bill);
            return false;
        }
    }

    // ② 容量重算：原版段跑完后，按同一仲裁处理 IM 在制单
    [HarmonyPatch(typeof(Pawn_MechanitorTracker), nameof(Pawn_MechanitorTracker.CheckAvailableBandwidthForBills))]
    public static class CelesIM_Patch_CheckAvailableBandwidthForBills
    {
        public static void Postfix(Pawn_MechanitorTracker __instance)
        {
            if (!ModsConfig.BiotechActive || __instance?.Pawn == null)
            {
                return;
            }
            Pawn pawn = __instance.Pawn;
            var bills = CelesIM_AutoProducerRegistry.InProgressMechBillsFor(pawn);
            for (int i = 0; i < bills.Count; i++)
            {
                bills[i].Notify_BandwidthRecomputed(CelesIM_BandwidthUtility.HasBandwidthForBill(pawn, bills[i]));
            }
        }
    }

    // ③ 占用视图：IM 在制成本并入原版「孕育中」口径
    [HarmonyPatch(typeof(Pawn_MechanitorTracker), nameof(Pawn_MechanitorTracker.UsedBandwidthFromGestation), MethodType.Getter)]
    public static class CelesIM_Patch_UsedBandwidthFromGestation
    {
        public static void Postfix(Pawn_MechanitorTracker __instance, ref int __result)
        {
            if (!ModsConfig.BiotechActive || __instance?.Pawn == null)
            {
                return;
            }
            __result += CelesIM_AutoProducerRegistry.InProgressBandwidthFor(__instance.Pawn);
        }
    }
}
