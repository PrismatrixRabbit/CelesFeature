using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace CelesFeature
{
    // 场 manager 的只读视图：转化系统只能读场状态，不写 owner/terrain/tips。
    public interface ICelesCrystalFieldView
    {
        Map CurrentMap { get; }
        int CurrentCheck { get; }
        IEnumerable<int> FrontierCells { get; }
        CelesIM_CompProperties_CrystalTerrainSpread Settings { get; }
        int OwnerAt(int idx);
        bool IsFieldTerrain(TerrainDef terrain);
        bool IsProtectedTerrain(TerrainDef terrain);
        bool IsActiveSource(int sourceId);
        bool TryGetSource(int sourceId, out ICelesCrystalSource source);
        event Action BeforeFieldOps;
    }
}
