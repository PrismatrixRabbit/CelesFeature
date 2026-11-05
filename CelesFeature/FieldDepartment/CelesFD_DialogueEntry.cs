using Verse;

namespace CelesFeature
{
    public class CelesFD_DialogueEntry : IExposable
    {
        public bool IsPlayer;
        public string Text;
        public string NodeDefName;   // 节点文本来源；玩家选项/系统消息为 null（旧档也为 null）

        public void ExposeData()
        {
            Scribe_Values.Look(ref IsPlayer, "isPlayer", false);
            Scribe_Values.Look(ref Text, "text", "");
            Scribe_Values.Look(ref NodeDefName, "nodeDefName", null);
        }
    }
}