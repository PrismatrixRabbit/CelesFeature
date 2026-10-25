using RimWorld;
using Verse;

namespace CelesFeature
{
    // 晶化树：固定成熟，不参与生长/衰老/缺光死亡；落叶/污染检查由免疫基类跳过。
    public class CelesIM_CrystalPlant : CelesIM_LeaflessImmunePlant
    {
        public override void SpawnSetup(Map map, bool respawningAfterLoad)
        {
            base.SpawnSetup(map, respawningAfterLoad);
            Growth = 1f;
        }

        public override void TickLong()
        {
        }
    }

    // 开花树实体：保留原 Celes_CrystalSeedThing 的 active/inactive 贴图切换。
    public class Celes_CrystalTreeThing : CelesIM_CrystalPlant
    {
        public override Graphic Graphic
        {
            get
            {
                CelesIM_CompCrystalSeed comp = this.TryGetComp<CelesIM_CompCrystalSeed>();
                if (comp != null && comp.IsActive && comp.ActiveGraphic != null)
                    return comp.ActiveGraphic;
                return base.Graphic;
            }
        }

        // 继续使用原 Building 的 Graphic.Print 渲染路径，避免 Plant.Print 的
        // atlas/风色/visualSizeRange 路径把这个自定义树贴图画丢。
        public override void Print(SectionLayer layer)
        {
            if (!def.dontPrint)
                Graphic.Print(layer, this, 0f);
        }
    }
}
