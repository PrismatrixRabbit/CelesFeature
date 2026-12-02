using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace CelesFeature
{
    // ═══════════════════════════════════════════════════════════════════════════
    // R3 · 方形场（数据层）—— 设备组件
    //
    // 取代原版设施侧的 CelesIM_CompFacility_Amplifier（增幅器）与
    // CelesIM_CompFacility_ProducerDevice（开关/换绑），把三件事收进一个组件：
    //   · 绑定：manager.Bind / Unbind（形状派生，不看在线）
    //   · 接入：ShouldConnect（绑定 + 形状 + 场生效 + 开关）驱动 TryConnect/Disconnect
    //   · 活性：CanBeActive（ShouldConnect + 消费者可工作）驱动聚合过滤
    //
    // 两个判据**必须分开**（02 §6.6.2）：拿 ShouldConnect 去做聚合过滤会让「线程未连接的
    // 增幅器」仍算进 TotalBoost；拿 CanBeActive 去驱动连接会与消费者自身的
    // CannotWorkUnconnected 循环依赖。
    //
    // 开关并入本组件（hasSwitch + switchOn，存档）。场重建、core 切换、读档都不得复位它，
    // 也不得改写线程侧手动关闭或超载断链状态。
    // ═══════════════════════════════════════════════════════════════════════════
    public class CelesIM_CompProperties_AmplifierDevice : CompProperties
    {
        // 本机是否自带开关按钮。true 时 CelesIM_CompThreadConsumer 让渡自己的开关 Gizmo
        //（两边必须成对改：只让渡不给按钮，设备上就一个开关都没有）。
        public bool hasSwitch = true;

        public CelesIM_CompProperties_AmplifierDevice()
        {
            compClass = typeof(CelesIM_CompAmplifierDevice);
        }
    }

    public class CelesIM_CompAmplifierDevice : ThingComp
    {
        public CelesIM_CompProperties_AmplifierDevice Props => (CelesIM_CompProperties_AmplifierDevice)props;

        private bool switchOn = true;

        public bool SwitchOn => !Props.hasSwitch || switchOn;

        private CelesIM_AmplifierFieldManager Manager =>
            parent == null || parent.Map == null ? null : CelesIM_AmplifierFieldManager.For(parent.Map);

        private CelesIM_CompThreadConsumer Consumer => parent?.GetComp<CelesIM_CompThreadConsumer>();

        // 驱动 TryConnect / Disconnect 的唯一判据
        public bool ShouldConnect
        {
            get
            {
                if (parent == null || !parent.Spawned)
                {
                    return false;
                }
                CelesIM_AmplifierFieldManager mgr = Manager;
                Thing producer = mgr?.ProducerOf(this);
                if (producer == null)
                {
                    return false;
                }
                CelesIM_CompAmplifierField field = producer.TryGetComp<CelesIM_CompAmplifierField>();
                if (field == null || !field.IsActive)
                {
                    return false;
                }
                if (!field.Contains(parent.OccupiedRect()))
                {
                    return false;
                }
                return SwitchOn;
            }
        }

        // 驱动聚合过滤（失活设备不计加成）
        public bool CanBeActive
        {
            get
            {
                if (!ShouldConnect)
                {
                    return false;
                }
                CelesIM_CompThreadConsumer consumer = Consumer;
                return consumer == null || !consumer.CannotWorkUnconnected;
            }
        }

        public bool IsBound => Manager?.IsBound(this) == true;

        public Thing BoundProducer => Manager?.ProducerOf(this);

        // ── 生命周期 ──

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            Manager?.Notify_DeviceSpawned(this);
        }

        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
        {
            CelesIM_AmplifierFieldManager mgr = map != null ? CelesIM_AmplifierFieldManager.For(map) : null;
            mgr?.Notify_DeviceDespawned(this);
            base.PostDeSpawn(map, mode);
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref switchOn, "switchOn", true);
        }

        // ── 对账（60t；与原版设施系统同频）──
        // active = 绑定 ∧ 形状 ∧ 场生效 ∧ 开关
        //   active 且未连接 → TryConnect()
        //  !active 且已连接 → Disconnect()
        // 聚合层（TotalBoost / ActiveDevicesOf）是按需计算、无缓存，因此不需要任何失效通知。
        public override void CompTick()
        {
            base.CompTick();
            if (parent == null || !parent.IsHashIntervalTick(60))
            {
                return;
            }
            CelesIM_CompThreadConsumer consumer = Consumer;
            if (consumer == null)
            {
                return;
            }
            bool should = ShouldConnect;
            if (should && !consumer.IsConnected)
            {
                consumer.TryConnect();
            }
            else if (!should && consumer.IsConnected)
            {
                consumer.Disconnect();
            }
        }

        // ── 开关与换绑 Gizmo ──

        public void SetSwitch(bool on)
        {
            if (!Props.hasSwitch || switchOn == on)
            {
                return;
            }
            switchOn = on;
            Consumer?.SetSwitch(on);   // 与消费者的手动开关守卫联动（单一咽喉）
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            foreach (Gizmo g in base.CompGetGizmosExtra())
            {
                yield return g;
            }
            if (Props.hasSwitch)
            {
                yield return new Command_Toggle
                {
                    defaultLabel = "CelesIM_Keyed_ThreadSwitchLabel".Translate(),
                    defaultDesc = "CelesIM_Keyed_ThreadSwitchDesc".Translate(),
                    icon = ContentFinder<Texture2D>.Get("Celes/UI/Icons/ThreadConnect"),
                    isActive = () => switchOn,
                    toggleAction = delegate { SetSwitch(!switchOn); }
                };
            }
            // 换绑入口沿用既有键（02 §6.4 迁移表：保留、改调 manager.Rebind）
            yield return new Command_Action
            {
                defaultLabel = "CelesIM_Keyed_ResetConnection".Translate(),
                defaultDesc = "CelesIM_Keyed_ResetConnectionDescTerminal".Translate(),
                icon = ContentFinder<Texture2D>.Get("Celes/UI/Icons/TryThreadConnect"),
                action = delegate
                {
                    CelesIM_AmplifierFieldManager mgr = Manager;
                    Thing target = mgr?.Rebind(this);
                    if (target == null)
                    {
                        return;
                    }
                    SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                    for (int i = 0; i < 5; i++)
                    {
                        FleckMaker.ThrowMetaPuff(target.DrawPos, parent.Map);
                    }
                }
            };
        }

        // ── Inspect：连接状态（与 Cabinet 同键同式，保住原有可读性）──
        public override string CompInspectStringExtra()
        {
            Thing producer = BoundProducer;
            string status = producer == null
                ? "CelesIM_Keyed_StatusNotConnected".Translate()
                : "CelesIM_Keyed_StatusConnected".Translate(producer.LabelCap);
            if (producer != null && !CanBeActive)
            {
                status += "CelesIM_Keyed_DeviceInactive".Translate();
            }
            return "CelesIM_Keyed_DeviceLinkStatus".Translate(status);
        }

        // ── R4：选中显示（增幅器身上没有场组件，挂在这里）──
        // 选中增幅器 → 其挂载那座塔的场（白）
        public override void PostDrawExtraSelectionOverlays()
        {
            base.PostDrawExtraSelectionOverlays();
            if (parent == null || !parent.Spawned)
            {
                return;
            }
            Thing producer = BoundProducer;
            CelesIM_CompAmplifierField field = producer?.TryGetComp<CelesIM_CompAmplifierField>();
            if (field != null)
            {
                GenDraw.DrawFieldEdges(field.CellList(), Color.white);
            }
        }
    }
}
