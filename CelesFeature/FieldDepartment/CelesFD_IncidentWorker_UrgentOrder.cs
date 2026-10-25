using RimWorld;
using RimWorld.Planet;
using Verse;

namespace CelesFeature
{
    // M6-6 突发订单（v4.3 B1 定稿：原版 Incident 体系——IncidentDef + 自定义 IncidentWorker；
    // 触发 = 叙事者 StorytellerCompProperties_SingleMTB 随机（Storyteller.xml Patch，mtbDays=20，天然兼容 dev 快进）；
    // Worker 内生成已接取突发单实例（TryGenerateUrgentOrder——计入 maxTradeOrder，满则跳过））
    public class CelesFD_IncidentWorker_UrgentOrder : IncidentWorker
    {
        protected override bool CanFireNowSub(IncidentParms parms)
        {
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            if (gc == null) return false;
            // 2026-09-20 派系门禁（同 OrbitDrop 门禁）：无星铃派系 → 不进池/不产生候选
            if (CelesFD_BeaconUtility.BeaconFaction == null) return false;
            // 2026-10-24 等级门禁：L0/L1 不开放突发订单（给玩家销路的善意机制从 L2 起；null=漏配不拦截）
            CelesFD_UnlockLevelDef lvl = gc.GetLevelDef(gc.GetEffectiveLevel());
            if (lvl != null && !lvl.allowUrgentOrders) return false;
            // 2026-08-29 用户需求：突发订单需"破译星铃频段"研究完成后才触发——
            // CanFireNowSub 拦截（原版语义：事件当前不可发生，SingleMTB 下个 interval 自然重试；研究完成（道歉信解锁或自行研究）后自动恢复）
            ResearchProjectDef proj = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(CelesFD_IncidentWorker_Apology.DecryptFreqProjectDefName);
            if (proj != null && !proj.IsFinished) return false;
            return true;
        }

        protected override bool TryExecuteWorker(IncidentParms parms)
        {
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            if (gc == null) return false;
            if (CelesFD_BeaconUtility.BeaconFaction == null) return false;   // 2026-09-20 直调兜底（绕过 CanFireNow 的路径）
            // 2026-10-24 等级门禁直调兜底（dev Execute incident 等绕过 CanFireNow 的路径）
            CelesFD_UnlockLevelDef lvl = gc.GetLevelDef(gc.GetEffectiveLevel());
            if (lvl != null && !lvl.allowUrgentOrders) return false;
            if (!CelesFD_MarketGenerator.TryGenerateUrgentOrder(gc))
                return false;   // 上限满/无模板 → 本次不触发（下个 interval 重试）
            SendStandardLetter(parms, LookTargets.Invalid);   // 突发单无地图目标（F3 Relocation :74 同款签名：IncidentParms, LookTargets, params NamedArgument[]）
            return true;
        }
    }
}
