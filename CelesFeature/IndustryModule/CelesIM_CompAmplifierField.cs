using System.Collections.Generic;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // ═══════════════════════════════════════════════════════════════════════════
    // R3 · 方形场（数据层）—— 场组件
    //
    // 单场模型（CELES-IM-FIX-02 §6.3）：**场只有一个，属于塔**。
    //   · 生产者 = 当前 ActiveCore（CelesIM_ThreadNetworkManager 选出；干扰关机者不是生产者）
    //   · 协调器不是场的成员，是场的**形状参数**——它把自己的一块方形并进塔的场
    //   · 场 = 塔的方形 ∪ 各已并入协调器的方形
    //   · 判定只有一句：某个占地矩形是否**每一格**都落在场里
    //
    // 本组件由塔与协调器**共用同一个类**（02 §6.4「场源单类」）：
    //   · 塔：IsProducer（def 上有 CelesIM_CompThreadProducer）→ 持有 coordinators 已并入选择
    //   · 协调器：IsProducer == false → 只是形状参数，自己那份 coordinators 永远为空
    // 身份不靠标记位，靠「有没有 ThreadProducer 组件」判定（02 §6.5 不变量）。
    //
    // 快照失效由事件驱动（登记/注销/并入/退出），不按 TicksGame；
    // 在线状态翻转只改 IsActive，不置脏（形状与在线无关，02 §6.6.1）。
    // ═══════════════════════════════════════════════════════════════════════════
    public class CelesIM_CompProperties_AmplifierField : CompProperties
    {
        // 方形场半边长（向下取整）——边长 = 2n+1。草案 n=4 → 9×9。
        // 这是本方案新增字段，不是原版任何 props 的复用（02 §6.3「n 的落点」）。
        public int n = 4;

        // 每座塔最多并入几座协调器。挂在**塔**的场组件上（协调器那份不读该字段）。
        // R2：上限语义从此由本字段表达，不再是原版 CompProperties_Facility.maxSimultaneous。
        public int maxCoordinator = 2;

        public CelesIM_CompProperties_AmplifierField()
        {
            compClass = typeof(CelesIM_CompAmplifierField);
        }
    }

    public class CelesIM_CompAmplifierField : ThingComp
    {
        public CelesIM_CompProperties_AmplifierField Props => (CelesIM_CompProperties_AmplifierField)props;

        // 已并入选择（只有当前 ActiveCore 的那份是生效集合；随存档保存，读档校验后恢复）
        private List<Thing> coordinators = new List<Thing>();

        // 并集格集缓存（脏标记失效——不按 TicksGame，暂停期同样能感知）
        [Unsaved] private HashSet<IntVec3> cachedCells;
        [Unsaved] private List<IntVec3> cachedCellList;
        [Unsaved] private bool cellsDirty = true;

        [Unsaved] private CelesIM_CompThreadProducer producerComp;
        [Unsaved] private bool producerCompResolved;

        public int HalfSize => Props.n;

        // 身份：有 ThreadProducer 组件就是塔/生产者候选；否则是协调器（形状参数）
        public bool IsProducer => parent != null && parent.def.HasComp(typeof(CelesIM_CompThreadProducer));

        public bool IsCoordinator => parent != null && !IsProducer;

        public int MaxCoordinator => Props.maxCoordinator;

        public List<Thing> CoordinatorsForReading => coordinators;

        public bool HasCoordinator(Thing thing)
        {
            return coordinators.Contains(thing);
        }

        public int CoordinatorCount
        {
            get
            {
                PruneCoordinators();
                return coordinators.Count;
            }
        }

        private CelesIM_CompThreadProducer ProducerComp
        {
            get
            {
                if (!producerCompResolved)
                {
                    producerComp = parent?.GetComp<CelesIM_CompThreadProducer>();
                    producerCompResolved = true;
                }
                return producerComp;
            }
        }

        // 场是否生效：塔已生成 ∧ 塔的 ThreadProducer 在线。
        // 形状与在线无关——core 因故障离线时仍是 core、场仍在原处，只是不生效（02 §6.6.1）。
        public bool IsActive
        {
            get
            {
                CelesIM_CompThreadProducer producer = ProducerComp;
                return parent != null && parent.Spawned && producer != null && producer.IsOnline;
            }
        }

        // ── 几何 ──

        // 自身那块方形：以建筑占用矩形中心为心、半边 n 的切比雪夫球
        public CellRect OwnSquare => CellRect.CenteredOn(OwnCenter, Props.n);

        public IntVec3 OwnCenter => parent.OccupiedRect().CenterCell;

        public static CellRect SquareOf(Thing thing, int n)
        {
            return CellRect.CenteredOn(thing.OccupiedRect().CenterCell, n);
        }

        // 协调器并入判定用**基座方形**（不是并集）——否则放在场外的协调器会用自己的扩展
        // 把自己包进去，判据自证成立（02 §6.3「协调器的前置条件」）。
        public bool OwnSquareContains(CellRect rect)
        {
            CellRect own = OwnSquare;
            for (int x = rect.minX; x <= rect.maxX; x++)
            {
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    if (x < own.minX || x > own.maxX || z < own.minZ || z > own.maxZ)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        public void MarkCellsDirty()
        {
            cellsDirty = true;
        }

        // 并集格集（塔自身方形 ∪ 各已并入协调器方形）
        public HashSet<IntVec3> Cells()
        {
            if (!cellsDirty && cachedCells != null)
            {
                return cachedCells;
            }
            var cells = new HashSet<IntVec3>();
            AddSquare(cells, OwnSquare);
            PruneCoordinators();
            for (int i = 0; i < coordinators.Count; i++)
            {
                Thing coordinator = coordinators[i];
                if (coordinator == null || !coordinator.Spawned)
                {
                    continue;
                }
                AddSquare(cells, SquareOf(coordinator, Props.n));
            }
            cachedCells = cells;
            cachedCellList = null;
            cellsDirty = false;
            return cells;
        }

        // 绘制用（GenDraw.DrawFieldEdges 只接受 List<IntVec3>）——与 Cells() 同源缓存
        public List<IntVec3> CellList()
        {
            HashSet<IntVec3> cells = Cells();
            if (cachedCellList == null)
            {
                cachedCellList = new List<IntVec3>(cells.Count);
                foreach (IntVec3 cell in cells)
                {
                    cachedCellList.Add(cell);
                }
            }
            return cachedCellList;
        }

        private static void AddSquare(HashSet<IntVec3> cells, CellRect rect)
        {
            for (int x = rect.minX; x <= rect.maxX; x++)
            {
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    cells.Add(new IntVec3(x, 0, z));
                }
            }
        }

        // 判定：占用矩形**每一格**都在并集内（不是中心点在内）
        public bool Contains(CellRect rect)
        {
            HashSet<IntVec3> cells = Cells();
            for (int x = rect.minX; x <= rect.maxX; x++)
            {
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    if (!cells.Contains(new IntVec3(x, 0, z)))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        // 协调器是否合格并入本塔：已生成 ∧ 占用格完整落在本塔基座方形内
        public bool AcceptsCoordinator(Thing coordinator)
        {
            if (coordinator == null || !coordinator.Spawned || !IsProducer)
            {
                return false;
            }
            return OwnSquareContains(coordinator.OccupiedRect());
        }

        // ── 已并入选择（唯一写入方是 manager）──

        internal void SetCoordinators(List<Thing> selected)
        {
            coordinators.Clear();
            if (selected != null)
            {
                for (int i = 0; i < selected.Count; i++)
                {
                    if (selected[i] != null && !coordinators.Contains(selected[i]))
                    {
                        coordinators.Add(selected[i]);
                    }
                }
            }
            PruneCoordinators();
            MarkCellsDirty();
        }

        internal void AddCoordinator(Thing coordinator)
        {
            if (coordinator == null || coordinators.Contains(coordinator))
            {
                return;
            }
            coordinators.Add(coordinator);
            MarkCellsDirty();
        }

        internal void RemoveCoordinator(Thing coordinator)
        {
            if (coordinators.Remove(coordinator))
            {
                MarkCellsDirty();
            }
        }

        internal void ClearCoordinators()
        {
            if (coordinators.Count > 0)
            {
                coordinators.Clear();
                MarkCellsDirty();
            }
        }

        private void PruneCoordinators()
        {
            for (int i = coordinators.Count - 1; i >= 0; i--)
            {
                Thing t = coordinators[i];
                if (t == null || t.Destroyed || !t.Spawned)
                {
                    coordinators.RemoveAt(i);
                    MarkCellsDirty();
                }
            }
        }

        // ── 生命周期 ──

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            producerCompResolved = false;
            MarkCellsDirty();
            CelesIM_AmplifierFieldManager mgr = parent.Map != null ? CelesIM_AmplifierFieldManager.For(parent.Map) : null;
            mgr?.Notify_FieldSpawned(this);
        }

        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
        {
            CelesIM_AmplifierFieldManager mgr = map != null ? CelesIM_AmplifierFieldManager.For(map) : null;
            mgr?.Notify_FieldDespawned(this);
            base.PostDeSpawn(map, mode);
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            // 已并入选择随存档保存；读档后由 manager 校验新场并剔除不合格者、再按稳定顺序补位
            Scribe_Collections.Look(ref coordinators, "coordinators", LookMode.Reference);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (coordinators == null)
                {
                    coordinators = new List<Thing>();
                }
                coordinators.RemoveAll(t => t == null || t.Destroyed);
                MarkCellsDirty();
            }
        }

        // ── R4：选中叠加（塔与协调器都挂场组件）──
        // 选中显示**当前场**：塔画自己的并集；协调器画它所属（当前 ActiveCore）的并集。
        public override void PostDrawExtraSelectionOverlays()
        {
            base.PostDrawExtraSelectionOverlays();
            if (parent == null || !parent.Spawned || parent.Map == null)
            {
                return;
            }
            if (IsProducer)
            {
                GenDraw.DrawFieldEdges(CellList(), UnityEngine.Color.white);
                return;
            }
            CelesIM_AmplifierFieldManager mgr = CelesIM_AmplifierFieldManager.For(parent.Map);
            CelesIM_CompAmplifierField active = mgr?.ActiveField;
            if (active != null)
            {
                GenDraw.DrawFieldEdges(active.CellList(), UnityEngine.Color.white);
            }
        }
    }
}
