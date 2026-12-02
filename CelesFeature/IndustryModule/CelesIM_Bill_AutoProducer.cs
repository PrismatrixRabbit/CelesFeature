using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace CelesFeature
{
    // ════════════════════════════════════════════════════════════════
    //  批 5 二类生产：自主生产单（U1 单元 · 2026-09-29）
    //  · 母本：Bill_Mech.cs:147-177 抄改（多周期回环+周期显示）——不继承 Bill_Mech
    //    （剥 mechanitor/带宽/Gestator 硬 cast，D2 裁决）
    //  · 速度乘数（D5）：建筑 recipe.workTableSpeedStat（默认 WorkTableWorkSpeedFactor，
    //    RecipeDef.cs:484-490 零配置）——批 4 postfix 链天然接管（预热/依赖 floor/环境 StatPart）
    //  · 实例化布线：CelesIM_Patch_BillUtility（MakeNewBill postfix+启动期注册表）——
    //    原版工厂无 XML 通道（BillUtility.cs:36-55 硬编码决策树）
    //  · 显式无参构造必须（Clone 走 Activator.CreateInstance(GetType())，Bill.cs:462）
    //  · cycles 语义：配方省略 gestationCycles（=0）= 单周期（1>=0 首周期即完成）
    //
    //  ── IM 修复批次一（CELES-IM-FIX-01）改造摘要 ──
    //  S1：机械体单（ProducesPawn）不论 bindOperator 原值，都与首位开工机械师独占绑定；
    //      开始/续工/取出三时点共用同一资格判据（CelesIM_BandwidthUtility.CanStartAsMechanitor
    //      / HasMechanitorQualification）；死亡、Suspended、失链硬冻结并保留进度与绑定。
    //      普通物品配方不套用机械师门。
    //  S2/S3：带宽不再自算余量，改走 CelesIM_BandwidthUtility 的「原版单 ∪ IM 单」合并位置仲裁；
    //      共享 Bill.suspended 承载带宽挂起；另有独立的 bandwidthHold 防「玩家手动解除暂停后
    //      超预算单继续推进」。原 BindingBroken 软门作为工作判据已废弃。
    // ════════════════════════════════════════════════════════════════
    public class CelesIM_Bill_AutoProducer : Bill_Autonomous
    {
        private int cyclesDone;   // 已完成周期数（母本 Bill_Mech.gestationCycles 同位）

        public CelesIM_Bill_AutoProducer()
        {
        }

        public CelesIM_Bill_AutoProducer(RecipeDef recipe, Precept_ThingStyle precept = null)
            : base(recipe, precept)
        {
        }

        private CelesIM_Building_AutoProducer Producer => (CelesIM_Building_AutoProducer)billStack.billGiver;

        private float WorkSpeedMultiplier => Producer.GetStatValue(recipe.workTableSpeedStat);

        // ═══ U2：b 模型（Pawn 产出，2026-10-02）═══
        // 判别器单点（D12+F5-31⑵ 单点纪律）：本覆写与提取路由 patch（Patch_GenRecipe）两消费方共用。
        // category 比较用 ThingCategory.Pawn 枚举（原版惯例 Building_Door.cs:175）——
        // ThingCategoryDefOf 系物品分类树 DefOf，与 Thing.category 无关且无 Pawn 字段。
        public static bool ProducesPawn(RecipeDef r)
        {
            return r.ProducedThingDef?.category == ThingCategory.Pawn;
        }

        // 母本 Bill_ProductionMech.CreateProducts（:20-27）抄改：
        // ①BoundPawn.Faction → Producer.Faction（我方无绑定者，D2 剥 mechanitor；billGiver 为
        //   IBillGiver 接口无 Faction——经 Producer 属性转 Building 取 Thing.Faction）；
        // ②Overseer 绑定行 D34（10-02）恢复——D2 时代剥除，D32（b 模型=Biotech+机械师全链）翻转时
        //   漏枚举此第五消费点（红线⑥实例：裁决翻转须全枚举消费点），用户游戏内捕获"产出 mech 不绑
        //   机械师"补齐：绑 boundPawn（恒绑后必为做单机械师；守卫死亡——Cleaner 无死亡冻结可能
        //   死绑到达，跳过=该 mech 无监督出生，报备行为）。
        // PawnGenerationRequest 具名传参（母本位置参数冗余值=构造器默认可省，PawnGenerationRequest.cs:151）：
        // developmentalStages 默认 Adult 须显式覆盖 Newborn（机械体新生儿）；allowDowned 默认 false 须显式 true（母本同）。
        // 未命中判别器 → null（a 模型：提取时 MakeRecipeProducts 现做，原路径不动）。
        //
        // S2 的 C1 交接点（恰好计费一次）：
        //   调用本方法时 BillTick 已把 state 置为 Formed，因此在制口径（State != Formed）此刻
        //   已经让位；产物 Pawn 经下面的监督关系进入 UsedBandwidthFromSubjects 口径。
        //   两段同处一个同步调用链，中间没有可观察的重入窗口，因此不存在漏计/双计；
        //   若未来有人把监督关系改成延迟建立，必须回到这里重新评估交接顺序。
        public override Thing CreateProducts()
        {
            if (!ProducesPawn(recipe))
            {
                return null;
            }
            PawnKindDef kind = DefDatabase<PawnKindDef>.AllDefs.Where((PawnKindDef pk) => pk.race == recipe.ProducedThingDef).First();
            Pawn pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, Producer.Faction,
                PawnGenerationContext.NonPlayer, allowDowned: true, developmentalStages: DevelopmentalStage.Newborn));
            if (boundPawn != null && !boundPawn.Dead)
            {
                boundPawn.relations.AddDirectRelation(PawnRelationDefOf.Overseer, pawn);
            }
            return pawn;
        }

        // ═══ U2 增补（2026-10-02）：操作者绑定 ═══
        // 消费点：Notify_DoBillStarted 绑定 / PawnAllowedToStartAnew 拒绝+灰显 / Reset 复位 /
        // Building.CanWork 资格冻结 / AppendInspectionData 提示行。
        // S1 起：机械体单**恒绑**（不再受 bindOperator 开关支配），开关降为历史配置字段。
        private Pawn boundPawn;   // 绑定操作者（母本 Bill_Mech.boundPawn 同位 :12/Scribe :182）

        public Pawn BoundPawn => boundPawn;

        // S3：单序键。原版 StartedTick = Bill_Autonomous.startedTick，随每次进入开始/续工 job 更新，
        // **不是首次开工时间**；合并仲裁（CelesIM_BandwidthUtility）按它与原版同 tick 排序。
        public int StartedTick => startedTick;

        // S3：与 Bill_ProductionMech.BandwidthCost 同式（同一取价函数）
        public float BandwidthCost => CelesIM_BandwidthUtility.CostOf(this);

        // ═══ 批 6 D36：星铃调频（2026-10-03）═══
        // 操作 pawn=星铃 race → 本订单尘构机效率 ×1.2（bill 生命周期内有效，取出/终止即 Reset 消失）。
        // 落点（D40）：不走 WorkSpeedMultiplier 直乘——旗标由此处单点维护，乘法在
        // CelesIM_StatPart_CelestiaSync（Celes_ThreadLinkEfficiency parts），速度/ETA/InfoCard 全链自动跟随。
        private bool celestiaSync;

        public const float CelestiaSyncFactor = 1.2f;   // 临时修订常量（替代挂起的 U3 门准入；正式化时 XML 化）

        public bool CelestiaSyncActive => celestiaSync;   // StatPart_CelestiaSync 消费（经建筑 ActiveBill）

        // ═══ S1 · 机械师资格与独占绑定 ═══

        // 「本单是否机械体单」——S1 全部门只对机械体单生效（普通物品配方零扰动）
        public bool IsMechBill => ProducesPawn(recipe);

        // 续工/取出判据（硬门）：绑定者存在、未死、未 Suspended、仍持 mechlink。
        // 注意这是**独立工作条件**，不写进共享 Bill.suspended —— 带宽重算不得清除它（S1 边界）。
        public bool OperatorGateBlocked
        {
            get
            {
                if (!IsMechBill)
                {
                    return false;
                }
                return !CelesIM_BandwidthUtility.HasMechanitorQualification(boundPawn);
            }
        }

        // 开工准入判据（沿用原版 MechanitorUtility.IsMechanitor 资格判定）
        public static bool CanStartMechBill(Pawn p)
        {
            return CelesIM_BandwidthUtility.CanStartAsMechanitor(p);
        }

        // S3：带宽挂起结果缓存（随档）。存在的唯一理由——玩家手动解除 suspended 时，
        // 超预算单仍不得推进（01 §6.2「容量不足时玩家解除暂停也不得使超预算单推进」）。
        // 由 CelesIM_Patch_CheckAvailableBandwidthForBills 在每次原版重算时同步刷新。
        private bool bandwidthHold;

        public int FormingCyclesDone => cyclesDone;

        // 原版重算入口写回（单点）——共享 suspended 承载带宽挂起，bandwidthHold 承载「不得推进」
        public void Notify_BandwidthRecomputed(bool hasBandwidth)
        {
            suspended = !hasBandwidth;
            bandwidthHold = !hasBandwidth;
        }

        // 母本 :125-132 同款：谁来做就绑谁——**恒绑**（机械体单无条件独占首位开工机械师）。
        // S1 修订：绑定不再受 bindOperator 支配；开工人必须是合格机械师（由 PawnAllowedToStartAnew
        // 在 job 创建时已经拦下，此处不再重复判据）。绑定期间他人不能接手（见 PawnAllowedToStartAnew）。
        public override void Notify_DoBillStarted(Pawn billDoer)
        {
            base.Notify_DoBillStarted(billDoer);   // 含 startedTick 更新（Bill_Autonomous:78）
            if (boundPawn != billDoer)
            {
                boundPawn = billDoer;
            }
            // D36 星铃调频：仅置位不清（生命周期语义——非星铃操作者接手不撤销，唯 Reset 消失）
            if (billDoer != null && billDoer.def == CelesIM_DefOf.Celes_Race)
            {
                celestiaSync = true;
            }
            // 开工即改变在制集合 → 让原版走一次统一重算（位置仲裁可能因此挤掉后续单）
            if (IsMechBill)
            {
                CelesIM_BandwidthUtility.RecheckFor(boundPawn);
            }
        }

        // 母本 Bill_Mech.ShouldDoNow（:92-99）同构：绑定者带宽不足 → 拒做（bill 不进工作分配）。
        // S1 起不再以 bindOperator 为条件；判据换成与原版共享的合并位置仲裁（S3）。
        public override bool ShouldDoNow()
        {
            if (IsMechBill && boundPawn?.mechanitor != null
                && !CelesIM_BandwidthUtility.HasBandwidthForBill(boundPawn, this))
            {
                JobFailReason.Is("CelesIM_Keyed_NotEnoughBandwidth".Translate());
                return false;
            }
            return base.ShouldDoNow();
        }

        // 母本 Bill_Mech.PawnAllowedToStartAnew（:103-115）同构，三闸顺序对齐：
        //   ① base（含原版 mechanitorOnlyRecipe / 工人限制——注意它对 pawnRestriction 提前返回，
        //      因此下面的资格闸不能省：指定工人不能绕过）
        //   ② 独占绑定 + 机械师资格：未绑定＝新单，要求原版 IsMechanitor（玩家阵营 + 有 mechlink）；
        //      已绑定＝续工/取出，只要求「绑定者仍持资格」（死亡 / Suspended / 失链冻结，
        //      而征召、被俘、远行、倒地不冻结——01 §4.6.1 矩阵）。两者刻意不同源：
        //      被俘会经 PawnComponentsUtility 摘掉 tracker 并失去玩家阵营，若把 IsMechanitor
        //      也用在续工上，就会与「被俘不冻结」的裁决冲突。
        //   ③ 带宽：走原版共享的位置仲裁（不依赖 bindOperator）
        // 「取出」也走本方法（WorkGiver_DoBill:194 对 Formed 单同样先过 ShouldDoNow + 本闸），
        // 因此非绑定者/失去资格者无法取出成品——三个时点共用同一判据。
        public override bool PawnAllowedToStartAnew(Pawn p)
        {
            if (!base.PawnAllowedToStartAnew(p))
            {
                return false;
            }
            if (!IsMechBill)
            {
                return true;   // 普通物品配方：不套用机械师独占或机械师资格门
            }
            if (boundPawn == null)
            {
                if (!CanStartMechBill(p))
                {
                    JobFailReason.Is("CelesIM_Keyed_NotAMechanitor".Translate());
                    return false;
                }
            }
            else if (boundPawn != p)
            {
                JobFailReason.Is("CelesIM_Keyed_AlreadyAssigned".Translate(boundPawn.LabelShort));
                return false;
            }
            else if (!CelesIM_BandwidthUtility.HasMechanitorQualification(p))
            {
                JobFailReason.Is("CelesIM_Keyed_NotAMechanitor".Translate());
                return false;
            }
            if (!CelesIM_BandwidthUtility.HasBandwidthForBill(p, this))
            {
                JobFailReason.Is("CelesIM_Keyed_NotEnoughBandwidth".Translate());
                return false;
            }
            return true;
        }

        // 母本 :139-143 同款：DEV 全周期一步完成（Building GetGizmos 消费——cyclesDone=总周期+
        // formingTicks=0 → 下一 BillTick 即完成；单周期配方效果=立即 Formed）
        public void ForceCompleteAllCycles()
        {
            cyclesDone = recipe.gestationCycles;
            formingTicks = 0f;
        }

        // 母本 :147-168 逐行抄改（乘数换源：绑定者 stat → 建筑 stat）
        // S3 追加：除共享 suspended 外，bandwidthHold 也拦推进——玩家手动解除暂停不能绕过统一仲裁。
        public override void BillTick()
        {
            if (suspended || bandwidthHold || state != FormingState.Forming)
            {
                return;
            }
            formingTicks -= 1f * WorkSpeedMultiplier;
            if (formingTicks <= 0f)
            {
                cyclesDone++;
                if (cyclesDone >= recipe.gestationCycles)
                {
                    state = FormingState.Formed;
                    Producer.Notify_FormingCompleted();
                    // 成型后本单退出在制口径（产物改由 UsedBandwidthFromSubjects 计），需要一次重算
                    if (IsMechBill)
                    {
                        CelesIM_BandwidthUtility.RecheckFor(boundPawn);
                    }
                }
                else
                {
                    formingTicks = recipe.formingTicks;
                    state = FormingState.Preparing;   // 多周期回环：等待下一轮工作段（原料全程在容器，非再装料）
                }
            }
        }

        // 母本 :133-138 同位抄改：迭代复位单点（Notify_IterationCompleted/Destroy/EjectContents 三入口共用）
        // S1：绑定位一并清（母本 Reset boundPawn=null 同款——新一轮重新绑首个开工机械师）；
        //     清绑定前后都要让原版重算一次带宽（释放本单在制占用）。
        public override void Reset()
        {
            Pawn previous = boundPawn;
            base.Reset();
            cyclesDone = 0;
            boundPawn = null;
            celestiaSync = false;   // D36：订单取出（Notify_IterationCompleted→Reset）/终止→乘数消失
            bandwidthHold = false;
            if (previous != null && IsMechBill)
            {
                CelesIM_BandwidthUtility.RecheckFor(previous);
            }
        }

        // 母本 Bill_ProductionMech.AppendInspectionData（:29-51）结构；S1 起提示行不再受 bindOperator 支配。
        // 行结构（全自建键+D27 锻造术语）：
        //   Gathering：装料计数（基类，共用不变）
        //   Preparing（仅多周期 b 配方可达）：「正在锻造{产物}」+绑定提示行+周期两行
        //   Forming：b 配方加「正在锻造{产物}」行（a 保持现状=零回归）
        //   Formed：b 绑定有效=「已锻造{产物}（需要{绑定者}来完成）」，否则 Finished
        public override void AppendInspectionData(StringBuilder sb)
        {
            if (State == FormingState.Gathering)
            {
                AppendCurrentIngredientCount(sb);
            }
            else if (State == FormingState.Preparing)
            {
                sb.AppendLine("CelesIM_Keyed_Forging".Translate(recipe.ProducedThingDef.LabelCap));
                if (IsMechBill)
                {
                    if (boundPawn != null)
                    {
                        sb.AppendLine("CelesIM_Keyed_NeedsOperatorToContinue".Translate(boundPawn.LabelShort));
                    }
                    else
                    {
                        sb.AppendLine("CelesIM_Keyed_NeedsOperationToContinue".Translate());
                    }
                }
                else
                {
                    sb.AppendLine("CelesIM_Keyed_NeedsOperationToContinue".Translate());
                }
                AppendForgeCycles(sb);
            }
            else if (State == FormingState.Forming)
            {
                if (IsMechBill)
                {
                    sb.AppendLine("CelesIM_Keyed_Forging".Translate(recipe.ProducedThingDef.LabelCap));
                }
                AppendForgeCycles(sb);
            }
            else if (State == FormingState.Formed)
            {
                if (IsMechBill && boundPawn != null)
                {
                    sb.AppendLine("CelesIM_Keyed_ForgedMech".Translate(
                        recipe.ProducedThingDef.LabelCap, boundPawn.LabelShort));
                }
                else
                {
                    sb.AppendLine("Finished".Translate());
                }
            }
        }

        // 周期两行（原 Forming||Preparing 分支体提取——时间串预格式化，星铃规范一；D27 锻造术语；
        // 周期总数 Max(1,·)：cycles=0 显示「共 1」单周期语义）
        private void AppendForgeCycles(StringBuilder sb)
        {
            sb.AppendLine("CelesIM_Keyed_CurrentForgeCycle".Translate(
                ((int)(formingTicks * (1f / WorkSpeedMultiplier))).ToStringTicksToPeriod()));
            int total = Mathf.Max(1, recipe.gestationCycles);
            sb.AppendLine("CelesIM_Keyed_RemainingForgeCycles".Translate(total - cyclesDone, total));
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref cyclesDone, "cyclesDone", 0);
            Scribe_References.Look(ref boundPawn, "boundPawn");   // 母本 :182 同款
            Scribe_Values.Look(ref celestiaSync, "celestiaSync", false);   // D36：存档保持
            Scribe_Values.Look(ref bandwidthHold, "bandwidthHold", false);  // S3：带宽挂起随档（防手动解暂停绕过）
        }
    }

    // ═══ U2 增补：Pawn 产物配方行为开关（2026-10-02，D31）═══
    // **S1 起降级为历史配置字段**：机械体单的独占绑定、资格门与失链冻结已改为无条件行为，
    // 不再读取本字段（XML 侧亦无任何 def 携带它）。类型保留仅为止损——删除会让任何仍写着
    // <li Class="CelesFeature.CelesIM_PawnProductExt"> 的外部补丁在加载期报类找不到。
    public class CelesIM_PawnProductExt : DefModExtension
    {
        public bool bindOperator = false;
    }
}
