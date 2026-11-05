using System.Collections.Generic;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // ────────────────────────────────────────────────────────────────
    // 星铃武器线 · 批B：云技能效果 comp（标点放云）—— 原版最小子类
    //
    // 口径（用户修订）：不自己写 spawn / 不自己写 Valid，全部复用原版：
    //   Celes_CompProperties_AbilitySpawnCloud : CompProperties_AbilitySpawn
    //       只改 compClass（指向本文件的 comp）；sendSkipSignal=false 写在 XML。
    //   Celes_CompAbilityEffect_SpawnCloud : CompAbilityEffect_Spawn
    //       只覆写 Apply：记录 target.Cell 的 Thing 列表 before → base.Apply（原版 spawn）
    //       → 找新增的 Celes_NanoCloud → 写 CasterFaction = parent.pawn.Faction。
    //
    // 原版链（1.6 反编译核对）：
    //   CompProperties_AbilitySpawn { ThingDef thingDef; bool allowOnBuildings=true;
    //                                 bool sendSkipSignal=true; compClass=CompAbilityEffect_Spawn }
    //   CompAbilityEffect_Spawn.Apply = base.Apply（声音/消息/clamor/shake）
    //                                 + GenSpawn.Spawn(Props.thingDef, target.Cell, parent.pawn.Map)
    //                                 + (sendSkipSignal ? SendSkipUsedSignal : 无)
    //   CompAbilityEffect_Spawn.Valid = !target.Cell.Filled(map) &&
    //                                   (allowOnBuildings || target.Cell.GetEdifice(map) == null)
    //       注意 Filled() 只对 FillCategory.Full 的建筑（墙/门）为真 ⇒ 墙/门格不可放云；
    //       家具（Partial）、pawn 站位、植物、空地仍可放（"允许占用格"保留在这个范围内）。
    //
    // GenSpawn.Spawn(ThingDef, ...) 返回 void，所以用 before/after 引用差异拿实例。
    // ────────────────────────────────────────────────────────────────
    public class Celes_CompProperties_AbilitySpawnCloud : CompProperties_AbilitySpawn
    {
        public Celes_CompProperties_AbilitySpawnCloud()
        {
            compClass = typeof(Celes_CompAbilityEffect_SpawnCloud);
        }

        public override IEnumerable<string> ConfigErrors(AbilityDef parentDef)
        {
            foreach (string error in base.ConfigErrors(parentDef))
            {
                yield return error;
            }
            if (thingDef == null)
            {
                yield return parentDef.defName +
                             " 的 Celes_CompProperties_AbilitySpawnCloud 未指定 thingDef（原版字段名就是 thingDef）。";
            }
            else if (!typeof(Celes_NanoCloud).IsAssignableFrom(thingDef.thingClass))
            {
                yield return parentDef.defName + " 的 thingDef(" + thingDef.defName +
                             ") 的 thingClass 不是 Celes_NanoCloud，施法后拿不到 Celes_CompNanoCloud，云不会做任何事。";
            }
            if (parentDef.verbProperties == null || !parentDef.verbProperties.targetParams.canTargetLocations)
            {
                yield return parentDef.defName + " 需要在 verbProperties.targetParams 里开 canTargetLocations=true（标点施法）。";
            }
        }
    }

    public class Celes_CompAbilityEffect_SpawnCloud : CompAbilityEffect_Spawn
    {
        public new Celes_CompProperties_AbilitySpawnCloud Props => (Celes_CompProperties_AbilitySpawnCloud)props;

        public override void Apply(LocalTargetInfo target, LocalTargetInfo dest)
        {
            Pawn caster = parent.pawn;
            Map map = caster?.Map;

            // before：目标格现有 Thing 的引用快照（原版 spawn 会把云追加进同一个 cell 列表）
            List<Thing> before = null;
            if (map != null)
            {
                List<Thing> existing = target.Cell.GetThingList(map);
                before = new List<Thing>(existing.Count);
                for (int i = 0; i < existing.Count; i++)
                {
                    before.Add(existing[i]);
                }
            }

            // 原版：CompAbilityEffect.Apply（声音/消息）+ 生成 thingDef + 按 sendSkipSignal 决定是否发 skip 信号
            base.Apply(target, dest);

            if (map == null)
            {
                return;
            }

            // after：找"新增的"云（引用比较，避免与同格旧云混淆）
            List<Thing> after = target.Cell.GetThingList(map);
            for (int i = 0; i < after.Count; i++)
            {
                if (!(after[i] is Celes_NanoCloud cloud))
                {
                    continue;
                }
                if (ContainsReference(before, cloud))
                {
                    continue;
                }
                // NPC 施法同样按施法者阵营；CasterFaction=null 时云按"对所有人生效"处理（见 Celes_CompNanoCloud）。
                cloud.CasterFaction = caster.Faction;
            }
        }

        private static bool ContainsReference(List<Thing> list, Thing thing)
        {
            if (list == null)
            {
                return false;
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], thing))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
