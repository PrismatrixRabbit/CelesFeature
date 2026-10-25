using RimWorld;
using Verse;

namespace CelesFeature
{
    // 仅免疫落叶/枯叶路径，保留 Plant 的正常生长、年龄、收获与死亡逻辑。
    // 用于需要正常生长但不吃毒圈 MakeLeafless 的作物。
    public class CelesIM_LeaflessImmunePlant : Plant
    {
        protected override void CheckMakeLeafless()
        {
        }

        public override void MakeLeafless(Plant.LeaflessCause cause, bool sendMessage = true)
        {
        }
    }
}
