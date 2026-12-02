using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // ═══════════════════════════════════════════════════════════════════════════
    // R4 · 方形场（表现层）—— 放置预览（PlaceWorker.DrawGhost）
    //
    // 三个 def 各挂一次本 worker：中枢 / 协调器 / 增幅器。
    // 几何一律取自 R3 提供的判定入口，本文件**不自算几何**：
    //   · 拟建物的占用矩形        —— GenAdj.OccupiedRect(center, rot, size)
    //   · 中枢自身的方形           —— 中心 ± n（props.n）
    //   · 当前并集                —— CelesIM_CompAmplifierField.CellList()
    //   · 完整落入判定            —— OwnSquareContains（协调器）/ Contains（增幅器）
    //
    // 合法性判据三者不同（02 §7.3）：
    //   中枢：自身即根，不做判定
    //   协调器：占用格必须完整落在**塔自身的 9×9** 内（用基座方形，不能用并集——
    //           否则拟建物自己的方形会被算进并集，1×1 必然落在自己方形内，判据恒真）
    //   增幅器：占用格必须完整落在**当前并集**内
    //
    // 预览只表达「当前快照下假设即时建成」的预测，不承诺建成时世界状态不变或线程可接入。
    // ═══════════════════════════════════════════════════════════════════════════
    public class CelesIM_PlaceWorker_AmplifierField : PlaceWorker
    {
        private static readonly Color LegalColor = Color.white;
        private static readonly Color IllegalColor = new Color(1f, 0.25f, 0.2f);

        public override void DrawGhost(ThingDef def, IntVec3 center, Rot4 rot, Color ghostCol, Thing thing = null)
        {
            Map map = Find.CurrentMap;
            if (map == null)
            {
                return;
            }
            // Designator_Place.DrawPlaceWorkers 传的是 null（Designator_Place.cs:188），
            // 真实 def 只能从当前放置指示器取。
            ThingDef placing = def ?? ResolvePlacingDef();
            if (placing == null)
            {
                return;
            }
            CelesIM_CompProperties_AmplifierField fieldProps = placing.GetCompProperties<CelesIM_CompProperties_AmplifierField>();
            CelesIM_CompProperties_AmplifierDevice deviceProps = placing.GetCompProperties<CelesIM_CompProperties_AmplifierDevice>();
            if (fieldProps == null && deviceProps == null)
            {
                return;
            }
            CelesIM_AmplifierFieldManager mgr = CelesIM_AmplifierFieldManager.For(map);
            CelesIM_CompAmplifierField active = mgr?.ActiveField;
            CellRect planned = GenAdj.OccupiedRect(center, rot, placing.size);
            bool isProducer = placing.HasComp(typeof(CelesIM_CompThreadProducer));

            if (isProducer)
            {
                // 拟建塔自身的 9×9（白）
                DrawSquare(planned.CenterCell, fieldProps?.n ?? 4, LegalColor);
                return;
            }

            if (fieldProps != null && !isProducer)
            {
                // 协调器：合法 → 当前并集 + 拟建协调器方形（白）；非法 → 当前并集（红）
                bool legal = active != null && active.OwnSquareContains(planned);
                var cells = new HashSet<IntVec3>();
                if (active != null)
                {
                    cells.UnionWith(active.Cells());
                }
                if (legal)
                {
                    AddSquare(cells, planned.CenterCell, fieldProps.n);
                }
                Draw(cells, legal ? LegalColor : IllegalColor);
                return;
            }

            // 增幅器：当前并集；合法白 / 非法红
            bool ampLegal = active != null && active.Contains(planned);
            if (active == null)
            {
                return;
            }
            Draw(active.Cells(), ampLegal ? LegalColor : IllegalColor);
        }

        private static ThingDef ResolvePlacingDef()
        {
            return (Find.DesignatorManager?.SelectedDesignator as Designator_Place)?.PlacingDef as ThingDef;
        }

        private static void DrawSquare(IntVec3 center, int n, Color color)
        {
            var cells = new HashSet<IntVec3>();
            AddSquare(cells, center, n);
            Draw(cells, color);
        }

        private static void AddSquare(HashSet<IntVec3> cells, IntVec3 center, int n)
        {
            CellRect square = CellRect.CenteredOn(center, n);
            for (int x = square.minX; x <= square.maxX; x++)
            {
                for (int z = square.minZ; z <= square.maxZ; z++)
                {
                    cells.Add(new IntVec3(x, 0, z));
                }
            }
        }

        // GenDraw.DrawFieldEdges 只接受 List<IntVec3>，绘制外轮廓——
        // 并集因此天然得到一条连续边线（02 §7.4）。
        private static void Draw(HashSet<IntVec3> cells, Color color)
        {
            if (cells == null || cells.Count == 0)
            {
                return;
            }
            var list = new List<IntVec3>(cells.Count);
            foreach (IntVec3 cell in cells)
            {
                list.Add(cell);
            }
            GenDraw.DrawFieldEdges(list, color);
        }
    }
}
