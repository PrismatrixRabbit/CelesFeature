using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // ═══════════════════════════════════════════════════════════════════════════
    // R3 · 方形场（数据层）—— 管理器（照 CelesIM_ThreadNetworkManager 范式）
    //
    // 职责：
    //   · 两个 [Unsaved] 登记表（全部场组件 / 全部设备组件）——它们是**扫描器的替代品**，
    //     没有它们每次重绑都要 listerBuildings 全图过滤；不入存档，靠最终初始化重建。
    //   · deviceToProducer（设备 → 当前场）——由形状派生，读档重建，不作为持久绑定表。
    //   · 已并入选择的重建与补位（唯一写入方）。
    //
    // 纪律（02 §6.5）：
    //   · RebindAll 遍历全图建筑，只允许在低频事件（协调器增删、塔增减、读档、core 切换）调用，
    //     **禁止放进任何 CompTick**。
    //   · 不依赖 Map.FillComponents 的组件初始化顺序——本管理器自己有惰性重建（EnsureRegistries），
    //     真正的一次性绑定由线程管理器 FinalizeInit 完成后显式调用 OnMapLoaded 驱动。
    //   · 场重建只重建形状与绑定：**不得复位设备开关**，也不得改写线程侧手动关闭或超载断链状态。
    // ═══════════════════════════════════════════════════════════════════════════
    public class CelesIM_AmplifierFieldManager : MapComponent
    {
        public CelesIM_AmplifierFieldManager(Map map) : base(map) { }

        public static CelesIM_AmplifierFieldManager For(Map map)
        {
            if (map == null)
            {
                return null;
            }
            CelesIM_AmplifierFieldManager m = map.GetComponent<CelesIM_AmplifierFieldManager>();
            if (m == null)
            {
                m = new CelesIM_AmplifierFieldManager(map);
                map.components.Add(m);
            }
            return m;
        }

        // ── 登记表（[Unsaved]——Spawn/Despawn 同步维护；EnsureRegistries 全量重建兜底）──
        [Unsaved] private readonly List<CelesIM_CompAmplifierField> fields = new List<CelesIM_CompAmplifierField>();
        [Unsaved] private readonly List<CelesIM_CompAmplifierDevice> devices = new List<CelesIM_CompAmplifierDevice>();

        // 设备 → 当前场（键=设备 Thing，值=生产者 Thing）。派生量，不存档。
        [Unsaved] private Dictionary<Thing, Thing> deviceToProducer = new Dictionary<Thing, Thing>();

        [Unsaved] private bool registriesDirty = true;
        [Unsaved] private bool initialized;
        [Unsaved] private CelesIM_CompAmplifierField lastActiveField;

        public List<CelesIM_CompAmplifierField> FieldsForReading => fields;
        public List<CelesIM_CompAmplifierDevice> DevicesForReading => devices;

        // ── 生产者派生（唯一真相源仍是线程管理器的 ActiveCore）──

        public CelesIM_CompAmplifierField ActiveField
        {
            get
            {
                CelesIM_ThreadNetworkManager threads = map != null ? CelesIM_ThreadNetworkManager.For(map) : null;
                CelesIM_CompThreadProducer core = threads?.ActiveCore;
                return core?.parent?.TryGetComp<CelesIM_CompAmplifierField>();
            }
        }

        public Thing ActiveProducerThing => ActiveField?.parent;

        public Thing ProducerOf(CelesIM_CompAmplifierDevice device)
        {
            if (device?.parent == null || deviceToProducer == null)
            {
                return null;
            }
            return deviceToProducer.TryGetValue(device.parent, out Thing producer) ? producer : null;
        }

        public bool IsBound(CelesIM_CompAmplifierDevice device) => ProducerOf(device) != null;

        // ── 登记表维护 ──

        private void EnsureRegistries()
        {
            if (!registriesDirty)
            {
                return;
            }
            fields.Clear();
            devices.Clear();
            if (map != null)
            {
                List<Building> buildings = map.listerBuildings.allBuildingsColonist;
                for (int i = 0; i < buildings.Count; i++)
                {
                    CelesIM_CompAmplifierField field = buildings[i].TryGetComp<CelesIM_CompAmplifierField>();
                    if (field != null)
                    {
                        fields.Add(field);
                    }
                    CelesIM_CompAmplifierDevice device = buildings[i].TryGetComp<CelesIM_CompAmplifierDevice>();
                    if (device != null)
                    {
                        devices.Add(device);
                    }
                }
            }
            registriesDirty = false;
        }

        public void Notify_FieldSpawned(CelesIM_CompAmplifierField field)
        {
            if (field == null || !field.parent.Spawned)
            {
                return;
            }
            EnsureRegistries();
            if (!fields.Contains(field))
            {
                fields.Add(field);
            }
            if (!initialized)
            {
                return;   // 读档期的事件一律让位给 OnMapLoaded 的一次性重建
            }
            if (field.IsCoordinator)
            {
                field.MarkCellsDirty();
                TryAdoptCoordinator(field.parent);
                return;
            }
            // 塔：可能成为新 core
            OnActiveCoreMayHaveChanged();
        }

        public void Notify_FieldDespawned(CelesIM_CompAmplifierField field)
        {
            if (field == null)
            {
                return;
            }
            EnsureRegistries();
            fields.Remove(field);
            // 协调器拆除：必须遍历**所有**生产者的列表移除它（不能只从当前 core 移——
            // 旧 core 的列表会留下已销毁条目）
            if (field.IsCoordinator)
            {
                for (int i = 0; i < fields.Count; i++)
                {
                    fields[i]?.RemoveCoordinator(field.parent);
                }
            }
            if (!initialized)
            {
                return;
            }
            if (field.IsCoordinator)
            {
                RebuildSelection(ActiveField, null);
                RebindAll();
            }
            // 塔的拆除：core 切换由线程管理器 RecalcInterference 之后调 OnMapLoaded/核心变更处理
        }

        public void Notify_DeviceSpawned(CelesIM_CompAmplifierDevice device)
        {
            if (device == null || !device.parent.Spawned)
            {
                return;
            }
            EnsureRegistries();
            if (!devices.Contains(device))
            {
                devices.Add(device);
            }
            if (!initialized)
            {
                return;
            }
            Bind(device);
        }

        public void Notify_DeviceDespawned(CelesIM_CompAmplifierDevice device)
        {
            if (device == null)
            {
                return;
            }
            EnsureRegistries();
            devices.Remove(device);
            deviceToProducer.Remove(device.parent);
        }

        // ── 读档/初始化收尾 ──

        // 读档/初始化收尾。
        // 注意时序：本组件可能是**在这次 FinalizeInit 迭代中被追加创建**的
        //（线程管理器 FinalizeInit → For(map) 新建 → 随后本方法被同一次循环补调）。
        // 那种情况下 OnMapLoaded 已经跑过，绝不能再把已建好的绑定清掉，
        // 因此已初始化即直接返回。
        public override void FinalizeInit()
        {
            base.FinalizeInit();
            if (initialized)
            {
                return;
            }
            registriesDirty = true;
            lastActiveField = null;
            deviceToProducer = new Dictionary<Thing, Thing>();
        }

        // 线程管理器 FinalizeInit（RecalcInterference 之后）显式调用——
        // 不依赖 Map.FillComponents 的组件顺序。
        public void OnMapLoaded()
        {
            EnsureRegistries();
            deviceToProducer.Clear();
            for (int i = 0; i < fields.Count; i++)
            {
                fields[i]?.MarkCellsDirty();
            }
            RebuildSelection(ActiveField, null);
            initialized = true;
            RebindAll();
        }

        public override void MapComponentTick()
        {
            if (initialized || map == null)
            {
                return;
            }
            // 兜底：若线程管理器当前没有生产者，OnMapLoaded 也可能已经跑过；
            // 这里只在「从未初始化」时补一次，避免漏初始化留下一张不绑定的图。
            if (Find.TickManager == null || Find.TickManager.TicksGame % 250 != 0)
            {
                return;
            }
            CelesIM_ThreadNetworkManager threads = CelesIM_ThreadNetworkManager.For(map);
            if (threads == null)
            {
                return;
            }
            OnMapLoaded();
        }

        // ── core 变更（由线程管理器在 RecalcInterference 之后调用）──

        public void OnActiveCoreMayHaveChanged()
        {
            EnsureRegistries();
            if (!initialized)
            {
                // 读档期一律让位给线程管理器 FinalizeInit 尾部的权威初始化
                //（此前生产者登记表尚未重建完，提前重算会把已并入选择算出错）。
                if (Scribe.mode != LoadSaveMode.Inactive)
                {
                    return;
                }
                // 非读档路径（本组件在游戏中才被创建）：直接走一次权威初始化
                OnMapLoaded();
                return;
            }
            CelesIM_CompAmplifierField active = ActiveField;
            CelesIM_CompAmplifierField prior = lastActiveField;
            if (active == prior)
            {
                return;
            }
            RebuildSelection(active, prior);
            RebindAll();
        }

        // ── 已并入选择的重建（唯一写入方）──
        // 规则：已并入者优先保留（旧 core 的列表优先于其它列表），第三台不顶替任何已并入者；
        // 空位由完整落在基座方形内的合格候选按稳定顺序（thingIDNumber 升序，跨读档可重现）补位。
        private void RebuildSelection(CelesIM_CompAmplifierField active, CelesIM_CompAmplifierField priorActive)
        {
            lastActiveField = active;
            if (active == null || active.parent == null || !active.parent.Spawned)
            {
                return;
            }
            int max = Mathf.Max(0, active.MaxCoordinator);
            var candidates = new List<Thing>();
            for (int i = 0; i < fields.Count; i++)
            {
                CelesIM_CompAmplifierField f = fields[i];
                if (f == null || !f.IsCoordinator || f.parent == null || !f.parent.Spawned)
                {
                    continue;
                }
                if (!active.AcceptsCoordinator(f.parent))
                {
                    continue;
                }
                candidates.Add(f.parent);
            }
            var chosen = new List<Thing>();
            AppendKept(chosen, priorActive, candidates, max);
            AppendKept(chosen, active, candidates, max);
            var rest = new List<Thing>();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (!chosen.Contains(candidates[i]))
                {
                    rest.Add(candidates[i]);
                }
            }
            rest.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            for (int i = 0; i < rest.Count && chosen.Count < max; i++)
            {
                chosen.Add(rest[i]);
            }
            active.SetCoordinators(chosen);
            // 唯一性：同一协调器不得同时被两座塔当成已并入
            for (int i = 0; i < fields.Count; i++)
            {
                CelesIM_CompAmplifierField f = fields[i];
                if (f == null || f == active || !f.IsProducer)
                {
                    continue;
                }
                for (int j = 0; j < chosen.Count; j++)
                {
                    f.RemoveCoordinator(chosen[j]);
                }
            }
        }

        private static void AppendKept(List<Thing> chosen, CelesIM_CompAmplifierField source, List<Thing> candidates, int max)
        {
            if (source == null || chosen.Count >= max)
            {
                return;
            }
            var ordered = new List<Thing>();
            List<Thing> saved = source.CoordinatorsForReading;
            for (int i = 0; i < saved.Count; i++)
            {
                if (saved[i] != null && candidates.Contains(saved[i]) && !chosen.Contains(saved[i]))
                {
                    ordered.Add(saved[i]);
                }
            }
            ordered.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            for (int i = 0; i < ordered.Count && chosen.Count < max; i++)
            {
                chosen.Add(ordered[i]);
            }
        }

        // 协调器新增时的并入尝试（唯一校验点：AcceptsCoordinator + 名额）
        private void TryAdoptCoordinator(Thing coordinator)
        {
            CelesIM_CompAmplifierField active = ActiveField;
            if (active == null || coordinator == null || !coordinator.Spawned)
            {
                return;
            }
            if (active.HasCoordinator(coordinator))
            {
                return;
            }
            if (active.CoordinatorCount >= Mathf.Max(0, active.MaxCoordinator))
            {
                return;   // 满额：可放置、不扩地、不顶替已并入者
            }
            if (!active.AcceptsCoordinator(coordinator))
            {
                return;   // 越出基座方形：可放置、不并入
            }
            active.AddCoordinator(coordinator);
            for (int i = 0; i < fields.Count; i++)
            {
                CelesIM_CompAmplifierField f = fields[i];
                if (f != null && f != active && f.IsProducer)
                {
                    f.RemoveCoordinator(coordinator);
                }
            }
            active.MarkCellsDirty();
            RebindAll();
        }

        // ── 绑定（形状派生）──

        public void Bind(CelesIM_CompAmplifierDevice device)
        {
            if (device?.parent == null || !device.parent.Spawned)
            {
                return;
            }
            CelesIM_CompAmplifierField active = ActiveField;
            if (active != null && active.Contains(device.parent.OccupiedRect()))
            {
                deviceToProducer[device.parent] = active.parent;
            }
            else
            {
                deviceToProducer.Remove(device.parent);
            }
        }

        public void Unbind(CelesIM_CompAmplifierDevice device)
        {
            if (device?.parent == null)
            {
                return;
            }
            deviceToProducer.Remove(device.parent);
        }

        // 设备是否完整落在当前并集内（形状判据的实时版本，用于接入判定）
        public bool InsideField(CelesIM_CompAmplifierDevice device)
        {
            CelesIM_CompAmplifierField active = ActiveField;
            return device?.parent != null && active != null && active.Contains(device.parent.OccupiedRect());
        }

        // 手动换绑（设备「重置线程连接」Gizmo）。
        // 不变量（02 §6.6.1）：非 core 的塔从来不是生产者，Bind 只会绑到 core——
        // 因此候选集**只有当前 ActiveField**，环序退化为一台（单候选=回连它，保留重置手感）。
        public Thing Rebind(CelesIM_CompAmplifierDevice device, Thing preferred = null)
        {
            if (device?.parent == null || !device.parent.Spawned)
            {
                return null;
            }
            CelesIM_CompAmplifierField active = ActiveField;
            if (active == null)
            {
                deviceToProducer.Remove(device.parent);
                return null;
            }
            if (active.Contains(device.parent.OccupiedRect()))
            {
                deviceToProducer[device.parent] = active.parent;
                return active.parent;
            }
            deviceToProducer.Remove(device.parent);
            return preferred;
        }

        // 重绑全部设备（低频事件专用）
        public void RebindAll()
        {
            EnsureRegistries();
            deviceToProducer.Clear();
            CelesIM_CompAmplifierField active = ActiveField;
            for (int i = 0; i < fields.Count; i++)
            {
                fields[i]?.MarkCellsDirty();
            }
            if (active == null)
            {
                return;
            }
            for (int i = 0; i < devices.Count; i++)
            {
                CelesIM_CompAmplifierDevice device = devices[i];
                if (device?.parent == null || !device.parent.Spawned)
                {
                    continue;
                }
                if (active.Contains(device.parent.OccupiedRect()))
                {
                    deviceToProducer[device.parent] = active.parent;
                }
            }
        }

        // ── 聚合读取（取代原版设施列表遍历）──

        public IEnumerable<CelesIM_CompAmplifierDevice> ActiveDevicesOf(Thing producer)
        {
            if (producer == null)
            {
                yield break;
            }
            EnsureRegistries();
            for (int i = 0; i < devices.Count; i++)
            {
                CelesIM_CompAmplifierDevice device = devices[i];
                if (device?.parent == null || !device.parent.Spawned)
                {
                    continue;
                }
                if (ProducerOf(device) != producer)
                {
                    continue;
                }
                if (!device.CanBeActive)
                {
                    continue;
                }
                yield return device;
            }
        }

        public int ActiveCoordinatorCountOf(Thing producer)
        {
            if (producer == null)
            {
                return 0;
            }
            CelesIM_CompAmplifierField field = producer.TryGetComp<CelesIM_CompAmplifierField>();
            return field?.CoordinatorCount ?? 0;
        }
    }
}
