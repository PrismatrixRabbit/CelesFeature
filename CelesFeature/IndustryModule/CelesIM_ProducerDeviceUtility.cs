using System.Collections.Generic;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // ════════════════════════════════════════════════════════════════
    //  中枢设备聚合遍历（单源 helper · D45/D46）
    //
    //  ── IM 修复批次二（R1/R3/R5）后的数据源变更 ──
    //  R1 剥离电力后，本 helper 的电力出口（TotalPowerOffset / TotalPowerFactor）
    //  与配套的 StatPart 一并注释；R3 把场地侧从原版设施系统搬到自建链接层后，
    //  枚举来源由「CompAffectedByFacilities.LinkedFacilitiesListForReading」
    //  改为「CelesIM_AmplifierFieldManager 的绑定表」；R5 删掉「经协调器托管的一层」
    //  ——协调器不再托管任何设备，现场只有一层。
    //
    //  活跃 = CelesIM_CompAmplifierDevice.CanBeActive 单门（形状∧场生效∧开关∧消费者可工作），
    //  与设备侧 60t 对账用的是同一判据（CanBeActive 与 ShouldConnect 的分工见 02 §6.6.2）。
    //
    //  消费方：Producer.ProducerBuffOffset（线程加成）→ CelesIM_CompThreadProducer.TotalCapacity。
    //  显示与实算同源（显示同步红线）。
    // ════════════════════════════════════════════════════════════════
    public static class CelesIM_ProducerDeviceUtility
    {
        public static IEnumerable<Thing> ActiveDevicesOf(Thing producer)
        {
            if (producer == null || producer.Map == null)
            {
                yield break;
            }
            CelesIM_AmplifierFieldManager mgr = CelesIM_AmplifierFieldManager.For(producer.Map);
            if (mgr == null)
            {
                yield break;
            }
            foreach (CelesIM_CompAmplifierDevice device in mgr.ActiveDevicesOf(producer))
            {
                if (device?.parent != null)
                {
                    yield return device.parent;
                }
            }
        }

        public static CelesIM_AmplifierExt ExtOf(Thing thing)
        {
            return thing?.def?.GetModExtension<CelesIM_AmplifierExt>();
        }

        // 线程加成合计（Producer.TotalCapacity 消费）
        public static int TotalBoost(Thing producer)
        {
            int sum = 0;
            foreach (Thing device in ActiveDevicesOf(producer))
            {
                CelesIM_AmplifierExt ext = ExtOf(device);
                if (ext != null)
                {
                    sum += ext.boostPerUnit;
                }
            }
            return sum;
        }
    }
}
