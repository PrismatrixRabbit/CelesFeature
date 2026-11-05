using RimWorld;
using Verse;

namespace CelesFeature
{
    // ════════════════════════════════════════════════════════════════
    //  A 批：Celes_CompMultiVerb「当前模式精度偏移」接入（原版 StatPart 路径）
    //  · 注册：1.6/Patches/Core/Stats/Celes_Stats_MultiVerbAccuracy.xml
    //    用 PatchOperationAdd(order=Prepend) 把本 part 挂到
    //    Defs/StatDef[@Name="AccuracyBase"]/parts；四个 Accuracy 子 Def 继承
    //    （与 StatPart_Quality 的继承方式相同）。
    //  · 位置：Prepend 到 parts 最前 ⇒ 先于 StatPart_Quality 执行
    //    ⇒ 最终值 = (base + offset) × quality；随后由原版 FinalizeValue
    //    按 AccuracyBase 的 minValue=0.01 / maxValue=1 夹取（StatWorker.cs:793-825）。
    //  · 语义：val += offset，与 XML 同号（+0.1 = 提高、-0.1 = 降低）。
    //  · 作用域：仅当 req.Thing 带 Celes_CompMultiVerb 且当前 verbIndex 的
    //    accuracyOffset 非 0 时生效；其余 Thing 数值不变、解释行返回 null。
    //  · 本类不做任何运行时 Def 修改；Accuracy 自带 parts ⇒ 非 immutable，
    //    不会进 immutableStatCache（StatDef.cs:418-421），切模式即时生效。
    // ════════════════════════════════════════════════════════════════
    public class Celes_StatPart_MultiVerbAccuracy : StatPart
    {
        public override void TransformValue(StatRequest req, ref float val)
        {
            if (TryGetOffset(req.Thing, out float offset))
            {
                val += offset;
            }
        }

        public override string ExplanationPart(StatRequest req)
        {
            if (!TryGetOffset(req.Thing, out float offset))
            {
                return null;
            }
            // 原版 GenText 扩展：+10% / -10%
            return "模式精度偏移: " + offset.ToStringPercentSigned();
        }

        private static bool TryGetOffset(Thing thing, out float offset)
        {
            offset = 0f;
            if (thing == null)
            {
                return false;
            }
            Celes_CompMultiVerb comp = thing.TryGetComp<Celes_CompMultiVerb>();
            if (comp == null)
            {
                return false;
            }
            Celes_CompProperties_MultiVerb props = comp.Props;
            if (props == null || props.verbInfos.NullOrEmpty())
            {
                return false;
            }
            int index = comp.verbIndex;
            if (index < 0 || index >= props.verbInfos.Count)
            {
                return false;
            }
            Celes_VerbInfo info = props.verbInfos[index];
            if (info == null)
            {
                return false;
            }
            float value = info.accuracyOffset;
            if (value == 0f || float.IsNaN(value))
            {
                return false;
            }
            offset = value;
            return true;
        }
    }

    // ════════════════════════════════════════════════════════════════
    //  只读启动校验：XML 补丁没生效时打一次明确红字（不修改任何 Def，
    //  因此不存在运行时注入的时序/重载问题）。若补丁正常，本类零副作用。
    // ════════════════════════════════════════════════════════════════
    [StaticConstructorOnStartup]
    public static class Celes_MultiVerbAccuracyPatchCheck
    {
        static Celes_MultiVerbAccuracyPatchCheck()
        {
            Check(StatDefOf.AccuracyTouch);
            Check(StatDefOf.AccuracyShort);
            Check(StatDefOf.AccuracyMedium);
            Check(StatDefOf.AccuracyLong);
        }

        private static void Check(StatDef stat)
        {
            if (stat == null)
            {
                Log.Error("[Celes] Accuracy StatDef 缺失，Celes_Stats_MultiVerbAccuracy.xml 无法校验。");
                return;
            }
            if (stat.parts == null)
            {
                Log.Error("[Celes] " + stat.defName + " 没有 parts：Celes_Stats_MultiVerbAccuracy.xml 未生效。");
                return;
            }
            for (int i = 0; i < stat.parts.Count; i++)
            {
                if (stat.parts[i] is Celes_StatPart_MultiVerbAccuracy)
                {
                    return;
                }
            }
            Log.Error("[Celes] " + stat.defName + " 缺 Celes_StatPart_MultiVerbAccuracy：Celes_Stats_MultiVerbAccuracy.xml 未生效。");
        }
    }
}
