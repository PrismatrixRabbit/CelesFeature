using Verse;

namespace CelesFeature
{
    // ────────────────────────────────────────────────────────────────
    // 星铃武器线 · 批B：离云衰减
    //
    // 云（Celes_CompNanoCloud）每次扫描会对命中的 hediff 调 NotifyInCloud() 打时间戳。
    // 它同时是「多云不叠加」的锁：云侧加严重度前先问 CanGrowNow(扫描间隔)，
    // 窗口内只有第一朵云能通过，其余云只刷新在云内时间戳，因此增速保持单朵。
    // 本 comp 在 CompPostTickInterval 里检查"距上次在云内"是否超过 graceTicks：
    //   · 未超过 → 什么都不做（云内在涨）；
    //   · 超过   → severityAdjustment += severityPerDayOutside 折算到 delta 的份额。
    // 归零后 CompShouldRemove = true，由原版 HealthTickInterval 的清理循环移除。
    //
    // 用 delta 折算（而不是写死 /60000）是因为 1.6 的 hediff 走
    // Pawn.TickInterval(delta) → Pawn_HealthTracker.HealthTickInterval(delta)，
    // delta = 距上次 interval tick 的真实 tick 数（受镜头速度影响，1~15），
    // 只有 severityPerDayOutside * delta / 60000f 才与"每游戏日"口径一致（2500t=1小时，60000t=1天）。
    // ────────────────────────────────────────────────────────────────
    public class Celes_HediffCompProperties_NanoCloud : HediffCompProperties
    {
        public float severityPerDayOutside = -24f;      // 负数 = 离云后每游戏日衰减（2500t=1小时，60000t=1天）
        public int graceTicks = 60;                      // 离云宽限（60t）；期间不衰减

        public Celes_HediffCompProperties_NanoCloud()
        {
            compClass = typeof(Celes_HediffComp_NanoCloud);
        }
    }

    public class Celes_HediffComp_NanoCloud : HediffComp
    {
        private int lastInCloudTick = -99999;

        // 多云去重的键在这个 hediff 上，而不是 pawn 上：
        // 时间戳是 (pawn, hediffDef) 粒度，所以维护云加 SelfRecovery 与电磁云加
        // EMSuppression 互不干扰；只有作用在同一个 hediff 上的多朵云才会合并成单倍速率。
        private int lastSeverityTick = -99999;

        public Celes_HediffCompProperties_NanoCloud Props => (Celes_HediffCompProperties_NanoCloud)props;

        public override void CompPostMake()
        {
            base.CompPostMake();
            lastInCloudTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
        }

        // 由云调用：刷新"最后一次在云内"的时间戳。
        public void NotifyInCloud()
        {
            if (Find.TickManager != null)
            {
                lastInCloudTick = Find.TickManager.TicksGame;
            }
        }

        // 由云调用：本窗口内是否允许再涨一次严重度。
        // 多朵云重叠时窗口内只有第一朵能通过，其余只刷新"在云内"，速率因此保持单朵。
        public bool CanGrowNow(int windowTicks)
        {
            return Find.TickManager == null
                || Find.TickManager.TicksGame - lastSeverityTick >= windowTicks;
        }

        // 由云调用：记录本次真正加过严重度。
        public void NotifySeverityApplied()
        {
            if (Find.TickManager != null)
            {
                lastSeverityTick = Find.TickManager.TicksGame;
            }
        }

        public override void CompPostTickInterval(ref float severityAdjustment, int delta)
        {
            base.CompPostTickInterval(ref severityAdjustment, delta);
            if (parent.Severity <= 0f)
            {
                return;
            }
            if (Find.TickManager == null)
            {
                return;
            }
            if (Find.TickManager.TicksGame - lastInCloudTick <= Props.graceTicks)
            {
                return;
            }
            severityAdjustment += Props.severityPerDayOutside * (delta / 60000f);
        }

        public override bool CompShouldRemove => parent.Severity <= 0f;

        public override void CompExposeData()
        {
            base.CompExposeData();
            Scribe_Values.Look(ref lastInCloudTick, "lastInCloudTick", -99999);
            Scribe_Values.Look(ref lastSeverityTick, "lastSeverityTick", -99999);
        }

        public override string CompDebugString()
        {
            int age = Find.TickManager != null ? Find.TickManager.TicksGame - lastInCloudTick : -1;
            int growAge = Find.TickManager != null ? Find.TickManager.TicksGame - lastSeverityTick : -1;
            return "lastInCloudTick=" + lastInCloudTick + " (ticksSince=" + age + ", grace=" + Props.graceTicks + ")"
                + "; lastSeverityTick=" + lastSeverityTick + " (ticksSince=" + growAge + ")";
        }
    }
}
