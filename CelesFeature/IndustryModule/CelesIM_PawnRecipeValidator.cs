using RimWorld;
using Verse;

namespace CelesFeature
{
    // ═══════════════════════════════════════════════════════════════════════════
    // S4 · 配方配置校验（启动期，只告警不改运行时行为）
    //
    // 扫描范围复用现成注册表 CelesIM_Patch_BillUtility.AutoProducerRecipes——
    // 它收集的正是「thingClass 为 CelesIM_Building_AutoProducer 的所有 def.recipes」，
    // 与运行期「哪些配方会被实例化成 CelesIM_Bill_AutoProducer」是同一个集合，
    // 因此不会出现「校验扫了一批、实际产出的是另一批」，也不需要按 Mod 来源过滤。
    //
    // 告警不等于安全门：S1 的运行时资格门独立生效，缺标签时非机械师仍不能开工
    // （缺口只是原版挂单/派工层少了一层机械师约束）。01 §7.6。
    // ═══════════════════════════════════════════════════════════════════════════
    [StaticConstructorOnStartup]
    public static class CelesIM_PawnRecipeValidator
    {
        static CelesIM_PawnRecipeValidator()
        {
            int missing = 0;
            foreach (RecipeDef recipe in CelesIM_Patch_BillUtility.AutoProducerRecipes)
            {
                if (recipe == null || !CelesIM_Bill_AutoProducer.ProducesPawn(recipe))
                {
                    continue;
                }
                if (recipe.mechanitorOnlyRecipe)
                {
                    continue;
                }
                missing++;
                Log.Warning("[CelesIM] 产出机械体的自动配方缺少 mechanitorOnlyRecipe 标签（原版挂单/派工层的机械师约束缺失，运行时资格门仍在）: "
                            + recipe.defName);
            }
            if (missing == 0)
            {
                Log.Message("[CelesIM] 机械体自动配方配置校验通过（全部带 mechanitorOnlyRecipe）。");
            }
        }
    }
}
