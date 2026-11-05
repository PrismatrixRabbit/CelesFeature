using UnityEngine;
using Verse;

namespace CelesFeature
{
    // ────────────────────────────────────────────────────────────────
    // 星铃武器线 · 批B 视觉 B 方案：多 puff 低 alpha 叠加的纳米云
    //
    // 原版气体是「每个格子一个 quad + SectionLayer」在网格上累积密度；
    // 这里没有 GasGrid，所以用「单个 Thing + 多张相互重叠的低 alpha 贴图」
    // 近似同样的观感：中心重叠多 → 浓，边缘重叠少 → 淡。
    //
    // 基类 Graphic_Gas 每帧只画 1 张 quad（随机偏移/缩放），这里覆写成
    // 50 张：12 张大 puff + 38 张小 puff，位置在 comp radius 内中心偏置。
    //
    // 随机性全部来自 thing.thingIDNumber（Rand.PushState + Seed），
    // 同一朵云每帧拿到的序列完全一致，因此不会闪烁；
    // 只有整体缓慢旋转用了实时时钟（常量可关）。
    //
    // 不触碰 GasGrid / GasType，也不注册任何原版气体效果。
    // ────────────────────────────────────────────────────────────────
    public class Celes_Graphic_NanoCloud : Graphic_Gas
    {
        // ── 层次与尺寸（单位 = 格；MeshPool.plane10 是 1×1）──
        // 初版参数：12 张大 puff（2.5~3.5 格）铺底 + 38 张小 puff（1.2~2.2 格）补絮，
        // 合计 50 张，配合 XML 里 0.1 的单 puff alpha——这是 B 方案第一次真正被渲染，
        // 后续调整以这组为基线。
        // 验证时确认看到的是本类画的多 puff（边缘一层层絮状），而不是 live 云
        // （Graphic_Gas 单张 7.4 格 quad，看起来就是一个软 blob）。
        private const int LargePuffCount = 12;
        private const int SmallPuffCount = 38;
        private const float LargeScaleMin = 2.5f;
        private const float LargeScaleMax = 3.5f;
        private const float SmallScaleMin = 1.2f;
        private const float SmallScaleMax = 2.2f;

        // ── 分布：u^1.35 把位置往圆心压，边缘自然稀疏 ──
        private const float RadialExponent = 1.35f;
        private const float RadialFill = 0.9f;
        private const float PositionJitter = 0.18f;

        // ── 整体漂移：极慢，仅为了不显得像一张静态贴图 ──
        private const float DriftRadiansPerSecond = 0.03f;
        private const float DriftSpinDegreesPerSecond = 1.5f;

        // 单 puff 的 alpha 来自 XML <color> 的 alpha，由 MatSingle 带出。
        // 当前回到初版 0.1 取样；原版毒气（同贴图）密集处实测峰值约 0.43，作为后续标尺。
        public override void DrawWorker(Vector3 loc, Rot4 rot, ThingDef thingDef, Thing thing, float extraRotation)
        {
            if (thing == null)
            {
                // 图标 / Def 预览没有 thing 上下文，退化为单张平面，避免基类那样直接解引用 thing。
                DrawPuff(loc, drawSize.x, 0f);
                return;
            }

            float radius = ResolveRadius(thing);
            if (radius <= 0f)
            {
                return;
            }

            float driftAngle = RealTime.LastRealTime * DriftRadiansPerSecond;
            float driftSpin = RealTime.LastRealTime * DriftSpinDegreesPerSecond;

            Rand.PushState();
            try
            {
                // 同一 Thing 的 id 固定 ⇒ 每帧生成的位置/尺寸/自转完全一致（无闪烁）。
                // 每轮固定取 6 次随机数，调用顺序不变，序列才对得上。
                Rand.Seed = thing.thingIDNumber;
                for (int i = 0; i < LargePuffCount + SmallPuffCount; i++)
                {
                    bool large = i < LargePuffCount;
                    float scale = large
                        ? Rand.Range(LargeScaleMin, LargeScaleMax)
                        : Rand.Range(SmallScaleMin, SmallScaleMax);
                    float distance = Mathf.Pow(Rand.Value, RadialExponent) * radius * RadialFill;
                    float angle = Rand.Value * Mathf.PI * 2f;
                    float jitterX = Rand.Range(-PositionJitter, PositionJitter);
                    float jitterZ = Rand.Range(-PositionJitter, PositionJitter);
                    float spin = Rand.Range(0f, 360f);

                    // 小 puff 的角速度略高，让两层之间产生极轻的错流，而不是整块刚性旋转。
                    float driftFactor = large ? 1f : 1.15f;
                    float a = angle + driftAngle * driftFactor;
                    Vector3 pos = new Vector3(
                        loc.x + Mathf.Cos(a) * distance + jitterX,
                        loc.y,
                        loc.z + Mathf.Sin(a) * distance + jitterZ);
                    DrawPuff(pos, scale, spin + driftSpin * driftFactor);
                }
            }
            finally
            {
                Rand.PopState();
            }
        }

        // 逻辑半径取 comp 的 radius（3.5）；drawSize 只在没有云 comp 时兜底。
        private float ResolveRadius(Thing thing)
        {
            float radius = (thing as Celes_NanoCloud)?.Radius ?? 0f;
            if (radius > 0f)
            {
                return radius;
            }
            return drawSize.x * 0.5f;
        }

        private void DrawPuff(Vector3 pos, float scale, float angleDegrees)
        {
            Matrix4x4 matrix = default;
            matrix.SetTRS(pos, Quaternion.AngleAxis(angleDegrees, Vector3.up), new Vector3(scale, 1f, scale));
            Graphics.DrawMesh(MeshPool.plane10, matrix, MatSingle, 0);
        }
    }
}
