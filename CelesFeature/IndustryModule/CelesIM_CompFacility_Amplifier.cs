using System.Collections.Generic;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // ════════════════════════════════════════════════════════════════
    // 批 6：增幅器 facility 族（2026-10-03 · 审计批准版）
    //
    // ── IM 修复批次二后的定位（CELES-IM-FIX-02 §6.4）──
    // 场地侧（增幅器 / 协调器 / 平衡器）已**不再挂载**本族：
    //   · 增幅器的绑定/接入/开关改由 CelesIM_CompAmplifierDevice 表达（R3）
    //   · 协调器改由 CelesIM_CompAmplifierField 表达（R3/R5）
    // 本类的现役消费者只剩**锻炉侧**，也是它必须保留的原因：
    //   · Celes_NanoForgeCabinet 显式 compClass = CelesIM_CompFacility_Threaded
    //   · Celes_Overclocker 不写 compClass，走 props 默认值 = CelesIM_CompFacility_Amplifier
    // 删任何一个都会让锻炉侧在加载期报「类找不到」——与「保留锻炉侧」直接冲突。
    //
    // 连接上限两轴（原注释保留）：
    //   轴 1「最大连接数」= 原版 maxSimultaneous（受影响侧计数截断）
    //   轴 2「最大可连接对象」= 本族自建 maxLinkedTargets + CanLink 覆写
    //   R2 只改「上限」语义的归属：场地侧不再有数量上限（由场地面积约束），
    //   协调器上限改由塔的 CelesIM_CompProperties_AmplifierField.maxCoordinator 表达；
    //   锻炉侧的 maxSimultaneous（Cabinet 6 / Overclocker 1）保持原样。
    // ════════════════════════════════════════════════════════════════
    public class CelesIM_CompProperties_AmplifierFacility : CompProperties_Facility
    {
        public int maxLinkedTargets = -1;   // 轴 2：每台设施最多服务目标数；-1=不限制（默认）

        public CelesIM_CompProperties_AmplifierFacility()
        {
            compClass = typeof(CelesIM_CompFacility_Amplifier);
        }
    }

    public class CelesIM_CompFacility_Amplifier : CompFacility
    {
        public CelesIM_CompProperties_AmplifierFacility AmpProps =>
            (CelesIM_CompProperties_AmplifierFacility)props;

        public override bool CanLink()
        {
            if (!base.CanLink())
            {
                return false;
            }
            return AmpProps.maxLinkedTargets < 0 || LinkedBuildings.Count < AmpProps.maxLinkedTargets;
        }

        // ── 批 7 P2：设备连接状态行（族基一体——锻炉侧设施共用；复用线程网络同款键）──
        // 形态：未连接 / 已连接: {目标} / 已连接: {N} 台（多目标 A 柜）；链接在但 !CanBeActive → 「（无效）」
        public override string CompInspectStringExtra()
        {
            int count = LinkedBuildings.Count;
            string status;
            if (count == 0)
            {
                status = "CelesIM_Keyed_StatusNotConnected".Translate();
            }
            else if (count == 1)
            {
                status = "CelesIM_Keyed_StatusConnected".Translate(LinkedBuildings[0].LabelCap);
            }
            else
            {
                status = "CelesIM_Keyed_DeviceLinkMulti".Translate(count);
            }
            if (count > 0 && !CanBeActive)
            {
                status += "CelesIM_Keyed_DeviceInactive".Translate();
            }
            return "CelesIM_Keyed_DeviceLinkStatus".Translate(status);
        }

        // ── 批 7 P3：占用×生效同门同步（60t 节流；无消费者直接返回）──
        // 消费者按线程网络自行接入、与设施链接互不知情 → 未连/失效仍占线程。本同步令
        // 「占用 ⟺ 生效路线在」：路线死→归还线程；路线活∧开关开→重接（TryConnect 自带手动开关守卫）。
        // 无循环依赖：路线活性读对端（中枢在线/协调器活性链），不读自身消费者。
        //
        // R1/R3：power 联动已剥离——原 RefreshLinkedProducerPower() 的调用点随
        // CelesIM_CompProducerPower 整类注释一并移除（见 02 §4.3 引用表）。
        // R3：`this as CelesIM_CompFacility_ProducerDevice` 的开关分支随该类停用而移除；
        // 现役只剩锻炉侧设施（Cabinet/Overclocker），无自带开关。
        public override void CompTick()
        {
            base.CompTick();
            if (!parent.IsHashIntervalTick(60))
            {
                return;
            }
            CelesIM_CompThreadConsumer consumer = parent.GetComp<CelesIM_CompThreadConsumer>();
            if (consumer == null)
            {
                return;
            }
            bool shouldConsume = RouteLiveAndLinked();
            if (shouldConsume && !consumer.IsConnected)
            {
                consumer.TryConnect();
            }
            else if (!shouldConsume && consumer.IsConnected)
            {
                consumer.Disconnect();
            }
        }

        // 生效路线：有链接 ∧ 任一路线活
        private bool RouteLiveAndLinked()
        {
            if (LinkedBuildings.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < LinkedBuildings.Count; i++)
            {
                if (RouteLive(LinkedBuildings[i]))
                {
                    return true;
                }
            }
            return false;
        }

        // 路线活判据：中枢→在线 / 协调器→自身活性∧其直连中枢在线 / 终端侧目标→链接存在于即活
        private static bool RouteLive(Thing target)
        {
            CelesIM_CompThreadProducer producer = target.TryGetComp<CelesIM_CompThreadProducer>();
            if (producer != null)
            {
                return producer.IsOnline;
            }
            CompFacility route = target.TryGetComp<CompFacility>();
            if (route != null)
            {
                // 协调器（被视作中枢）：自身活性（断电）∧ 其直连中枢在线
                if (!route.CanBeActive)
                {
                    return false;
                }
                for (int j = 0; j < route.LinkedBuildings.Count; j++)
                {
                    CelesIM_CompThreadProducer hub =
                        route.LinkedBuildings[j].TryGetComp<CelesIM_CompThreadProducer>();
                    if (hub != null && hub.IsOnline)
                    {
                        return true;
                    }
                }
                return false;
            }
            return true;   // 终端侧目标（A 柜/D 链终端）：无在线概念
        }

        // R4：协调器的「设备接纳半径圆环」已清除——场地侧改用方形场边线
        //（CelesIM_CompAmplifierField.PostDrawExtraSelectionOverlays / CelesIM_PlaceWorker_AmplifierField）。
        // 本类现役只剩锻炉侧设施，基类连线链照旧保留。
        public override void PostDrawExtraSelectionOverlays()
        {
            base.PostDrawExtraSelectionOverlays();
        }
    }

    // ════════════════════════════════════════════════════════════════
    // 批 6 A：工具柜型增幅器（「需线程不耗电」· D37/D42）
    // 原版 CanBeActive 唯一失活条件=CompPowerTrader 断电（无电力 comp 恒 active）——
    // 本子类补线程条件：挂 ThreadConsumer 且依赖型未连接=失活（statOffsets 即不注入）。
    // 现役：Celes_NanoForgeCabinet（锻炉侧）。
    // ════════════════════════════════════════════════════════════════
    public class CelesIM_CompFacility_Threaded : CelesIM_CompFacility_Amplifier
    {
        public override bool CanBeActive
        {
            get
            {
                if (!base.CanBeActive)
                {
                    return false;
                }
                CelesIM_CompThreadConsumer consumer = parent?.GetComp<CelesIM_CompThreadConsumer>();
                return consumer == null || !consumer.CannotWorkUnconnected;
            }
        }
    }

    // ════════════════════════════════════════════════════════════════
    // 批 6：增幅器通用薄 ext（def 携带——字段按需组合，零值=该轴不生效）
    //   B 中枢增幅器：boostPerUnit（每台增中枢线程产出——非 stat，TotalCapacity 现算直显）
    //   C 超频器：unlockOverclock（链接即解锁终端超频 Toggle）
    //   D 解锁增幅器：unlockRecipeTags（⊇ 配方 lockedTags 方可显示/挂单）
    //   producerPowerOffset / producerPowerFactor：电力解耦（R1）后**变死字段**，
    //     按 02 §4.3「保留不动」不删字段、仅不再参与任何判定。
    // ════════════════════════════════════════════════════════════════
    public class CelesIM_AmplifierExt : DefModExtension
    {
        public int boostPerUnit = 0;
        // 批 7：中枢电力负载（D46 先加后乘）——R1 电力解耦后为死字段
        public float producerPowerOffset = 0f;
        public float producerPowerFactor = 1f;
        public bool unlockOverclock = false;
        public List<string> unlockRecipeTags = null;
    }
}
