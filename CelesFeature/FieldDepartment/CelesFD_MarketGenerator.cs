using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    // 市场生成引擎（M4 §4.2 七阶段流水线；M2）
    // 触发：开局（LastMarketRefreshTick==-1）/ 周期（B3 合并规则）/ 手动（GameComponent.TryManualRefresh）
    public static class CelesFD_MarketGenerator
    {
        // filter 展开缓存（§3.4：filter 内容静态——thingDefs/categories 与等级无关，Def 级缓存一次；validLevel 变更不影响展开）
        private static readonly Dictionary<CelesFD_MarketEntry, List<ThingDef>> filterCache = new Dictionary<CelesFD_MarketEntry, List<ThingDef>>();

        // 池结构（每次刷新重建）
        private class MarketPools
        {
            public List<CelesFD_MarketClassDef> open = new List<CelesFD_MarketClassDef>();
            public List<CelesFD_MarketClassDef> internalDefs = new List<CelesFD_MarketClassDef>();
            public List<CelesFD_MarketClassDef> precious = new List<CelesFD_MarketClassDef>();
            // easterEgg 池已删（2026-08-15：彩蛋并入 open 池——前置满足入池）
            public List<CelesFD_MarketClassDef> guaranteed = new List<CelesFD_MarketClassDef>();
            public Dictionary<CelesFD_MarketEntry, int> repeatCount = new Dictionary<CelesFD_MarketEntry, int>();   // maxRepeat 运行期计数（每刷新重建）
            public Dictionary<CelesFD_MarketClassDef, int> remainingByDef = new Dictionary<CelesFD_MarketClassDef, int>();   // 限购：本刷新剩余可生成份数（仅 purchaseLimit>0 的 Def）
        }

        // ═══ 主入口：七阶段流水线（周期/开局/手动刷新共用） ═══
        public static void RefreshMarket(bool isManual = false)
        {
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            if (gc == null) return;
            gc.ShoppingCart.Clear();   // M7-2（用户裁决 2026-08-15）：刷新直接清空购物车且不补充（省去匹配代码）
            // R2/R3（W-3 交叉评审）：仅自动刷新重置每象武备额度（手动刷新不触发——用户裁决 2026-09-04）
            if (!isManual) gc.ResetQuadrumCounters();
            long now = Find.TickManager.TicksGame;

            Phase1Cleanup(gc, now);
            TrimOverflow(gc);   // 防御性上限（v4.7）：超阈值裁剪非特殊/非锁定/非已接取，防读档损坏/异常数据
            int level = Phase2Level(gc);            // 等级上限 LevelCap（Fame/Trade 判定）
            gc.NotifyLevelAcquired(level);          // 首次升级蓝信（§5.3，AcquiredLevels 持久化）
            int effLevel = gc.GetEffectiveLevel();  // 有效等级（负债修正派生——市场内容/槽位基准，v4.7 三概念）
            MarketPools pools = Phase3BuildPools(gc, effLevel);
            Phase4Guaranteed(gc, pools.guaranteed);
            Phase5Fill(gc, pools, effLevel);
            // 手动刷新保留锁定；自然/季度刷新在填充完成后才把保留单恢复为普通单。
            // 注意：必须在 Phase5Fill 之后清锁，否则填充预算会把保留单当成 0 个锁定单。
            if (!isManual) ExpireAllLocks(gc);
            Phase7Sort(gc);   // Phase 6 彩蛋已并入 Open 池（2026-08-15 用户裁决——前置满足入池，无独立 Phase 6）

            gc.LastMarketRefreshTick = now;
            if (!isManual) gc.ManualRefreshCount = 0;   // 自动刷新（开局/周期）归零——草案 §5.5"每象第三日刷新点归零"（2026-08-15 修正）
            gc.RefreshNews();   // M0 挂接点：要闻随市场刷新重随机
            Log.Message($"[CelesFD] Market refreshed at tick {now}: {gc.MarketOrders.Count(o => o.state == CelesFD_OrderState.Available)} available orders");
        }

        // 自然刷新边界：锁定单先保留并参与本轮填充，最后才恢复为普通单。
        private static void ExpireAllLocks(CelesFD_GameComponent gc)
        {
            for (int i = 0; i < gc.MarketOrders.Count; i++)
                gc.MarketOrders[i].IsLocked = false;
        }

        // ═══ Phase 1 清理 ═══
        private static void Phase1Cleanup(CelesFD_GameComponent gc, long now)
        {
            for (int i = gc.MarketOrders.Count - 1; i >= 0; i--)
            {
                CelesFD_Order o = gc.MarketOrders[i];
                CelesFD_MarketClassDef def = o.TemplateDef;

                // 1. 彩蛋过期先行（裁决 2026-08-14：过期优先，锁定不豁免过期）
                if (o.state == CelesFD_OrderState.Available && def != null
                    && def.category == CelesFD_MarketCategory.EasterEgg
                    && o.deadlineTick >= 0 && now >= o.deadlineTick)
                {
                    gc.MarketOrders.RemoveAt(i);
                    continue;
                }

                // 2. 清理：非特殊/非锁定/非已接取 → 删除（v4.4：保底不豁免，每次刷新重置）
                //    TemplateDef null（Def 缺失）→ 视为非特殊可删（无法履约）
                bool isSpecial = def != null && def.isSpecial;
                if (!isSpecial && !o.IsLocked && o.state == CelesFD_OrderState.Available)
                {
                    gc.MarketOrders.RemoveAt(i);
                    continue;
                }
                // 锁定单必须保留到 Phase5 填充完；是否过期由 RefreshMarket 在自然刷新末尾统一处理。
            }
        }

        // 防御性上限（v4.7）：队列超阈值裁剪非特殊/非锁定/非已接取（正常流程 Phase 1 已重置 Available，此为读档损坏/异常数据兜底）
        private const int MaxOrders = 300;

        private static void TrimOverflow(CelesFD_GameComponent gc)
        {
            if (gc.MarketOrders.Count <= MaxOrders) return;
            int removed = gc.MarketOrders.RemoveAll(o =>
                (o.TemplateDef == null || !o.TemplateDef.isSpecial) && !o.IsLocked && o.state == CelesFD_OrderState.Available);
            Log.Warning($"[CelesFD] Market orders exceeded {MaxOrders}, trimmed {removed} non-locked available orders");
        }

        // ═══ Phase 2 等级（v4.7：每次刷新从最高向下重算——升级+降级统一；首项强制兜底） ═══
        private static int Phase2Level(CelesFD_GameComponent gc)
        {
            CelesFD_UnlockLevelConfigDef config = CelesFD_DefOf.CelesFD_UnlockLevelConfigDefault;
            if (config == null || config.unlockLevel == null || config.unlockLevel.Count == 0)
            {
                Log.Error("[CelesFD] UnlockLevelConfig missing or empty");
                return 0;
            }
            // v4.7 修正：每次刷新从最高向下重算（升级+降级统一）——原"当前等级 AND 满足→跳过"使 L0(0/0) 永远满足导致永不升级
            for (int i = config.unlockLevel.Count - 1; i >= 0; i--)
            {
                CelesFD_UnlockLevelDef def = DefDatabase<CelesFD_UnlockLevelDef>.GetNamedSilentFail(config.unlockLevel[i]);
                if (def == null) continue;
                if (def.isBase) { gc.UnlockLevelValue = i; return i; }   // 保底等级由 isBase 声明（2026-09-27 接线；原 i==0 索引假设——配套校验见 UnlockLevelConfigDef.ConfigErrors）
                if (gc.Fame >= def.fameRequire && gc.TradeVolume >= def.tradeRequire)
                {
                    gc.UnlockLevelValue = i;
                    return i;
                }
            }
            gc.UnlockLevelValue = 0;
            return 0;
        }

        // ═══ Phase 3 池构建（分池 + 保底分离 + 特殊需求校验 C5 + repeat 初始化） ═══
        private static MarketPools Phase3BuildPools(CelesFD_GameComponent gc, int level)
        {
            MarketPools pools = new MarketPools();
            CelesFD_UnlockLevelConfigDef config = CelesFD_DefOf.CelesFD_UnlockLevelConfigDefault;
            string levelDefName = (config != null && config.unlockLevel != null && level < config.unlockLevel.Count)
                ? config.unlockLevel[level] : null;

            foreach (CelesFD_MarketClassDef def in DefDatabase<CelesFD_MarketClassDef>.AllDefsListForReading)
            {
                if (def.includeThings == null || def.includeThings.Count == 0) continue;
                if (def.isSpecial) continue;   // B5 预留：未来剧情特殊订单，当前无实例

                // 保底分离（v4.4：不进常规池；validLevel 显式填全部等级为推荐实践，留空=全等级防御）
                if (def.isGuaranteed)
                {
                    if (ValidForLevel(def, levelDefName) && RemainingFor(gc, def) > 0)
                        pools.guaranteed.Add(def);
                    continue;
                }

                if (!ValidForLevel(def, levelDefName)) continue;

                // 特殊需求校验（C5 全文）
                if (def.haveSpecialRequire)
                {
                    CelesFD_UnlockLevelDef lvlDef = levelDefName != null
                        ? DefDatabase<CelesFD_UnlockLevelDef>.GetNamedSilentFail(levelDefName) : null;
                    // 校验1（结构）：special 值须均严格大于当前等级基础值 → 不满足 Error 剔除
                    if (lvlDef == null
                        || def.marketSpecialFameRequire <= lvlDef.fameRequire
                        || def.marketSpecialTradeRequire <= lvlDef.tradeRequire)
                    {
                        Log.Error($"[CelesFD] Def {def.defName} special require ({def.marketSpecialFameRequire}/{def.marketSpecialTradeRequire}) not strictly greater than level {levelDefName} base ({lvlDef?.fameRequire}/{lvlDef?.tradeRequire})");
                        continue;
                    }
                    // 校验2（玩家值）：不满足 → 不报错，仅剔除（每次刷新用玩家当前值）
                    if (gc.Fame < def.marketSpecialFameRequire || gc.TradeVolume < def.marketSpecialTradeRequire)
                        continue;
                }

                // 限购（2026-10-24）：本存档剩余可成交次数；0 → 不入池；>0 时记入本刷新预算
                int remainingLimit = RemainingFor(gc, def);
                if (remainingLimit <= 0) continue;
                if (def.purchaseLimit > 0) pools.remainingByDef[def] = remainingLimit;

                // maxRepeat 运行期计数初始化（v4.7：必须在 HasUsableEntryIn 之前——IsUsable 依赖计数存在）
                foreach (CelesFD_MarketEntry e in def.includeThings)
                    pools.repeatCount[e] = e.thingMaxRepeat;

                // 至少一个 entry 有展开物品（空展开 Def 无效，跳过——XML 自由哲学作者自查）
                if (!HasUsableEntryIn(def, pools)) continue;

                switch (def.category)
                {
                    case CelesFD_MarketCategory.Open: pools.open.Add(def); break;
                    case CelesFD_MarketCategory.Internal: pools.internalDefs.Add(def); break;
                    case CelesFD_MarketCategory.Precious: pools.precious.Add(def); break;
                    case CelesFD_MarketCategory.EasterEgg:
                        // 彩蛋 = 带前置条件的 Open 订单（2026-08-15 用户裁决：满足前置 → 并入 Open 池复用权重/槽位机制；
                        //   不满足 → 不入池；不再独立生成/不占槽语义作废；无独立过期——与普通订单一致）。
                        // FD-G35（2026-09-02 用户裁决"小概率出现"）：前置满足后还需 easterEggChance 概率掷骰才入池——
                        //   原实现前置满足即必入池，测试池小+槽位≥候选数时每次刷新必出（如 L1 三出售槽对三出售候选 = 100%）
                        if (CheckConditionsAgainstGlobals(def.prerequisiteConditions, gc) && Rand.Chance(def.easterEggChance))
                            pools.open.Add(def);
                        break;
                    // Urgent → 模块 D（M6）不池化
                }
            }
            return pools;
        }

        private static bool ValidForLevel(CelesFD_MarketClassDef def, string levelDefName)
        {
            if (def.validLevel == null || def.validLevel.Count == 0) return true;   // 留空=全等级（保底豁免防御；推荐显式填全部等级）
            return levelDefName != null && def.validLevel.Contains(levelDefName);
        }

        // 限购（2026-10-24）：本存档剩余可成交次数（0=不限 → int.MaxValue）
        // 已成交（used）+ 清单内仍在途/锁定单（existing）都占用限购名额，保证市场不会超额出单；
        // 未锁定的 Available 已在 Phase1Cleanup 删除，existing 只剩锁定存活与已接取。
        private static int RemainingFor(CelesFD_GameComponent gc, CelesFD_MarketClassDef def)
        {
            if (def.purchaseLimit <= 0) return int.MaxValue;
            int used = gc.GetMarketPurchaseCount(def.defName);
            int existing = gc.MarketOrders.Count(o => o.templateDefName == def.defName);
            return System.Math.Max(0, def.purchaseLimit - used - existing);
        }

        // 限购：本刷新生成一份后扣减（仅 purchaseLimit>0 的 Def 在 remainingByDef 中有条目）
        private static void ConsumeRemaining(MarketPools pools, CelesFD_MarketClassDef def)
        {
            if (!pools.remainingByDef.TryGetValue(def, out int lim)) return;
            pools.remainingByDef[def] = System.Math.Max(0, lim - 1);
        }

        // ═══ Phase 4 保底（v4.4：每次刷新抽样 guaranteedItemCount 个 entry，每 entry 一份独立订单） ═══
        private static void Phase4Guaranteed(CelesFD_GameComponent gc, List<CelesFD_MarketClassDef> guaranteed)
        {
            foreach (CelesFD_MarketClassDef def in guaranteed)
            {
                // 保底刷新闸（2026-10-24）：该 Def 还有单（锁定存活 / 已接取）→ 本轮不补；
                // 位于 Phase1Cleanup 之后（未锁定的 Available 已删），因此不会把“即将删除”的单误判为存在。
                if (gc.MarketOrders.Any(o => o.templateDefName == def.defName))
                    continue;

                List<CelesFD_MarketEntry> candidates = def.includeThings.Where(e => IsExpandable(e)).ToList();
                if (candidates.Count == 0) continue;

                int n = def.guaranteedItemCount?.RandomInRange ?? 1;
                n = System.Math.Min(n, RemainingFor(gc, def));   // 限购封顶
                if (n <= 0) continue;
                if (n > candidates.Count)
                {
                    Log.Warning($"[CelesFD] {def.defName} guaranteedItemCount {n} exceeds entry count {candidates.Count}, taking all");
                    n = candidates.Count;
                }

                var remaining = new List<CelesFD_MarketEntry>(candidates);
                for (int i = 0; i < n && remaining.Count > 0; i++)
                {
                    if (!remaining.TryRandomElementByWeight(e => e.thingWeight, out CelesFD_MarketEntry entry))
                        break;
                    remaining.Remove(entry);   // 移除式不重复抽样
                    MakeOrderAndAdd(gc, def, entry);
                }
            }
        }

        // ═══ Phase 5 填充（v4.1 槽位 buy/sell 独立 + v4.3 P1 填充扣除锁定单数 + 珍贵随机挤占） ═══
        private static void Phase5Fill(CelesFD_GameComponent gc, MarketPools pools, int level)
        {
            CelesFD_UnlockLevelConfigDef config = CelesFD_DefOf.CelesFD_UnlockLevelConfigDefault;
            if (config == null || config.unlockLevel == null || level >= config.unlockLevel.Count) return;
            CelesFD_UnlockLevelDef lvl = DefDatabase<CelesFD_UnlockLevelDef>.GetNamedSilentFail(config.unlockLevel[level]);
            if (lvl == null) return;

            int openBuy = lvl.openSlots?.buy ?? 0;
            int openSell = lvl.openSlots?.sell ?? 0;
            int internalBuy = lvl.internalSlots?.buy ?? 0;
            int internalSell = lvl.internalSlots?.sell ?? 0;
            int preciousBuy = lvl.preciousSlots?.buy ?? 0;
            int preciousSell = lvl.preciousSlots?.sell ?? 0;

            // 注意：锁定单可以超过类别/方向 slot（珍贵单连续保留是允许语义），
            // 因此不能再断言 locked <= slot。

            // 1. 珍贵固定槽（独立预算；P1：填充数 = max(0, 槽位 - 该方向锁定单数)）
            FillFromPool(gc, pools.precious, true, Max0(preciousBuy - CountLocked(gc, CelesFD_MarketCategory.Precious, true)), pools);
            FillFromPool(gc, pools.precious, false, Max0(preciousSell - CountLocked(gc, CelesFD_MarketCategory.Precious, false)), pools);

            // 2. 珍贵随机（2026-10-28 修复批：marketPreciousChance 按百分数解释 + 单次掷骰）
            //    命中 → 生成一张“额外”Precious 单并挤占对应方向开放槽（须在开放填充前）；
            //    方向无开放槽可挤占 → 跳过（不生成负槽/不触发 CheckOverflow）
            float preciousChance = lvl.marketPreciousChance;
            int extraPreciousBuy = 0, extraPreciousSell = 0;
            if (preciousChance > 0f && pools.precious.Count > 0 && Rand.Chance(preciousChance))
            {
                CelesFD_MarketClassDef def = PickDef(pools.precious, null, pools,
                    d => d.isBuy ? openBuy > 0 : openSell > 0);
                if (def != null)
                {
                    CelesFD_MarketEntry entry = PickEntry(def, pools);
                    if (entry != null)
                    {
                        MakeOrderAndAdd(gc, def, entry);
                        ConsumeRemaining(pools, def);
                        if (def.isBuy) { openBuy--; extraPreciousBuy++; }
                        else { openSell--; extraPreciousSell++; }
                    }
                }
            }

            // 3. 内部池按 internalSlots.buy/sell 分别填满
            FillFromPool(gc, pools.internalDefs, true, Max0(internalBuy - CountLocked(gc, CelesFD_MarketCategory.Internal, true)), pools);
            FillFromPool(gc, pools.internalDefs, false, Max0(internalSell - CountLocked(gc, CelesFD_MarketCategory.Internal, false)), pools);

            // 4. 开放池按 openSlots.buy/sell 分别填满（已扣珍贵随机挤占；池空不互借）
            FillFromPool(gc, pools.open, true, Max0(openBuy - CountLocked(gc, CelesFD_MarketCategory.Open, true)), pools);
            FillFromPool(gc, pools.open, false, Max0(openSell - CountLocked(gc, CelesFD_MarketCategory.Open, false)), pools);

            // CheckOverflow dev 断言：slot 是生成预算，不是市场总容量；
            // 保留锁定单允许超过 slot（珍贵连续保留），断言只检查本轮新增未超预算。
            // 珍贵随机单额外挤占开放槽，断言额度叠加本次随机命中数。
            AssertNotOverflow(gc, CelesFD_MarketCategory.Precious, true, preciousBuy, extraPreciousBuy);
            AssertNotOverflow(gc, CelesFD_MarketCategory.Precious, false, preciousSell, extraPreciousSell);
            AssertNotOverflow(gc, CelesFD_MarketCategory.Internal, true, internalBuy);
            AssertNotOverflow(gc, CelesFD_MarketCategory.Internal, false, internalSell);
            AssertNotOverflow(gc, CelesFD_MarketCategory.Open, true, openBuy);
            AssertNotOverflow(gc, CelesFD_MarketCategory.Open, false, openSell);
        }

        private static int Max0(int v) => v > 0 ? v : 0;

        private static int CountLocked(CelesFD_GameComponent gc, CelesFD_MarketCategory cat, bool isBuy)
            => gc.MarketOrders.Count(o => o.IsLocked && o.state == CelesFD_OrderState.Available
                && o.TemplateDef != null && !o.TemplateDef.isGuaranteed   // 保底不占槽（v4.7）
                && o.TemplateDef.category == cat && o.TemplateDef.isBuy == isBuy);

        // 新语义下 slot 是“本轮生成预算”，不是市场总容量。
        // 保留锁定单可以超过 slot；断言只检查“本轮新增”没有超出预算。
        // allowed = max(slot, retained) + extra：retained 已超过 slot 时剩余预算为 0；
        // extra 是珍贵随机额外单（它额外挤占开放槽，不属于固定珍贵槽）。
        private static void AssertNotOverflow(CelesFD_GameComponent gc, CelesFD_MarketCategory cat, bool isBuy,
            int slots, int extra = 0)
        {
            int retained = CountLocked(gc, cat, isBuy);
            int count = gc.MarketOrders.Count(o => o.state == CelesFD_OrderState.Available
                && o.TemplateDef != null && !o.TemplateDef.isGuaranteed
                && o.TemplateDef.category == cat && o.TemplateDef.isBuy == isBuy);
            int allowed = Mathf.Max(slots, retained) + Mathf.Max(0, extra);
            if (count > allowed)
                Log.Error($"[CelesFD] CheckOverflow: {cat} {isBuy} available {count} > allowed {allowed} " +
                          $"(slot {slots}, retained {retained}, extra {extra}) — fill budget bug");
        }

        // 通用填充：target 为 P1 扣除锁定后的新增额度（循环 target 次；池空不互借；Def 耗尽出池）
        private static void FillFromPool(CelesFD_GameComponent gc, List<CelesFD_MarketClassDef> pool, bool isBuy, int target, MarketPools pools)
        {
            if (target <= 0 || pool.Count == 0) return;
            for (int i = 0; i < target; i++)
            {
                CelesFD_MarketClassDef def = PickDef(pool, isBuy, pools);
                if (def == null) break;
                CelesFD_MarketEntry entry = PickEntry(def, pools);
                if (entry == null)
                {
                    pool.Remove(def);   // 全部 entry 耗尽 → Def 出池
                    i--;
                    continue;
                }
                MakeOrderAndAdd(gc, def, entry);
                ConsumeRemaining(pools, def);
            }
        }

        // ═══ OP_ExtractItem（M4 §4.3 两步定稿）：Def 权重（validLevelWeightFactor）→ entry 权重（thingWeight）→ filter 内等权重 ═══
        private static CelesFD_MarketClassDef PickDef(List<CelesFD_MarketClassDef> pool, bool? isBuy, MarketPools pools,
            System.Func<CelesFD_MarketClassDef, bool> extraFilter = null)
        {
            var candidates = pool.Where(d => (!isBuy.HasValue || d.isBuy == isBuy.Value)
                && (extraFilter == null || extraFilter(d))
                && HasUsableEntryIn(d, pools)
                && (!pools.remainingByDef.TryGetValue(d, out int lim) || lim > 0)).ToList();
            if (candidates.Count == 0) return null;
            return candidates.TryRandomElementByWeight(d => d.validLevelWeightFactor, out var def) ? def : null;
        }

        private static CelesFD_MarketEntry PickEntry(CelesFD_MarketClassDef def, MarketPools pools)
        {
            var usable = def.includeThings.Where(e => IsUsable(e, pools)).ToList();
            if (usable.Count == 0) return null;
            if (!usable.TryRandomElementByWeight(e => e.thingWeight, out CelesFD_MarketEntry entry)) return null;
            pools.repeatCount[entry] = pools.repeatCount[entry] - 1;   // maxRepeat - 1（归零后 IsUsable 排除）
            return entry;
        }

        private static bool HasUsableEntryIn(CelesFD_MarketClassDef def, MarketPools pools)
            => def.includeThings.Any(e => IsUsable(e, pools));

        private static bool IsUsable(CelesFD_MarketEntry e, MarketPools pools)
        {
            if (!IsExpandable(e)) return false;
            return pools.repeatCount.TryGetValue(e, out int r) && r > 0;
        }

        private static bool IsExpandable(CelesFD_MarketEntry e)
        {
            var ex = GetExpand(e);
            return ex != null && ex.Count > 0;
        }

        private static List<ThingDef> GetExpand(CelesFD_MarketEntry entry)
        {
            if (entry.filter == null) return null;
            if (!filterCache.TryGetValue(entry, out var list))
            {
                list = entry.filter.AllowedThingDefs.ToList();
                filterCache[entry] = list;
            }
            return list;
        }

        // ═══ Phase 6 彩蛋（2026-08-15 作废并入 Open 池——前置满足入池权重竞争；letter 迁移至 MakeOrderAndAdd；无独立过期） ═══

        // 彩蛋前置评估器（结构复用 DialogueEngine.CheckConditions 的 Equal/Gte 语义；取值源 = GameComponent 全局量）
        private static bool CheckConditionsAgainstGlobals(List<CelesFD_VarOperationDef> conds, CelesFD_GameComponent gc)
        {
            if (conds == null || conds.Count == 0) return true;
            foreach (CelesFD_VarOperationDef c in conds)
            {
                float val = GetGlobalVariable(c.varName, gc);
                bool pass;
                if (c.Equal.HasValue) pass = val == c.Equal.Value;
                else if (c.Gte.HasValue) pass = val >= c.Gte.Value;
                else { Log.Error($"[CelesFD] Condition on '{c.varName}' has no Equal/Gte"); pass = true; }
                if (!pass) return false;
            }
            return true;
        }

        private static float GetGlobalVariable(string varName, CelesFD_GameComponent gc)
        {
            switch (varName)
            {
                case "Fame": return gc.Fame;
                case "Credit": return gc.Credit;
                case "TradeVolume": return gc.TradeVolume;
                case "QuantumKey": return gc.QuantumKey;
                case "UnlockLevel": return gc.UnlockLevelValue;
                default:
                    Log.Warning($"[CelesFD] Unknown global variable '{varName}' in prerequisite condition");
                    return 0f;
            }
        }

        // ═══ Phase 7 排序（价值降序；UI 展示层序另定：已接取→锁定→突发→价值） ═══
        private static void Phase7Sort(CelesFD_GameComponent gc)
        {
            gc.MarketOrders.Sort((a, b) => b.orderValue.CompareTo(a.orderValue));
        }

        // ═══ M6-6 突发订单生成（v4.3 B1：IncidentWorker 调用；复用 MakeOrderAndAdd + 立即接取） ═══
        // 2026-10-28 两步加权（O1）：先按 Def 抽（validLevelWeightFactor）→ 再按 entry 抽（thingWeight）；
        //   原实现每个 (def, entry) 等权 → entry 多的 Def 概率被放大、thingWeight 不生效。
        // Urgent 类别 + validLevel 含有效等级 → 生成 → 默认已接取（短期限 2 天 + FIFO 序）
        // 计入 maxTradeOrder 上限（满则跳过——防绕过接取限制）；无模板/全 0 权重 → 返回 false（下个 interval 重试）
        public static bool TryGenerateUrgentOrder(CelesFD_GameComponent gc)
        {
            if (gc == null) return false;
            if (gc.MarketOrders.Count(o => o.state == CelesFD_OrderState.Accepted) >= gc.GetMaxTradeOrder())
                return false;
            CelesFD_UnlockLevelConfigDef config = CelesFD_DefOf.CelesFD_UnlockLevelConfigDefault;
            int eff = gc.GetEffectiveLevel();
            string levelDefName = config != null && config.unlockLevel != null
                && eff >= 0 && eff < config.unlockLevel.Count ? config.unlockLevel[eff] : null;
            // ① Def 候选：至少一个可展开且权重 > 0 的 entry
            var defCandidates = new List<CelesFD_MarketClassDef>();
            foreach (CelesFD_MarketClassDef def in DefDatabase<CelesFD_MarketClassDef>.AllDefsListForReading)
            {
                if (def.category != CelesFD_MarketCategory.Urgent || def.includeThings == null) continue;
                if (!ValidForLevel(def, levelDefName)) continue;
                if (!gc.MarketDefHasRemaining(def)) continue;   // 限购已满
                // 限购 Def：已有订单（履约中）时不再生成第二份，防同单多份已接取
                if (def.purchaseLimit > 0 && gc.MarketOrders.Any(o => o.templateDefName == def.defName)) continue;
                if (!def.includeThings.Any(e => e.thingWeight > 0f && (GetExpand(e)?.Count ?? 0) > 0)) continue;
                defCandidates.Add(def);
            }
            if (defCandidates.Count == 0) return false;
            // ② Def 权重（全 0 → TryRandomElementByWeight 返回 false，本次不生成）
            if (!defCandidates.TryRandomElementByWeight(d => d.validLevelWeightFactor, out CelesFD_MarketClassDef selDef))
                return false;
            // ③ 该 Def 内 entry 权重（0 权重跳过）
            List<CelesFD_MarketEntry> entryCandidates = selDef.includeThings
                .Where(e => e.thingWeight > 0f && (GetExpand(e)?.Count ?? 0) > 0).ToList();
            if (!entryCandidates.TryRandomElementByWeight(e => e.thingWeight, out CelesFD_MarketEntry selEntry))
                return false;
            MakeOrderAndAdd(gc, selDef, selEntry);
            CelesFD_Order order = gc.MarketOrders[gc.MarketOrders.Count - 1];
            order.state = CelesFD_OrderState.Accepted;
            order.deadlineTick = Find.TickManager.TicksGame + GenDate.TicksPerDay * 2;   // 突发期限 2 天（"时间极短"建议值，可调）
            order.acceptOrderIndex = gc.NextAcceptOrderIndex;
            gc.NextAcceptOrderIndex++;
            return true;
        }

        // ═══ 订单生成封装（MakeOrder：快照/价值/fame factor；v2 候选集全量快照——"任意此类商品"语义，不再抽单物） ═══
        private static void MakeOrderAndAdd(CelesFD_GameComponent gc, CelesFD_MarketClassDef def, CelesFD_MarketEntry entry)
        {
            List<ThingDef> expand = GetExpand(entry);
            if (expand == null || expand.Count == 0) return;

            CelesFD_Order order = new CelesFD_Order
            {
                templateDefName = def.defName,
                // v2 语义切换（2026-08-15 用户裁决）：出售（isBuy=false）类别单 = 生成时抽一物 × amount（仍单物品交付）；
                //   收购（isBuy=true）类别单 = 候选集全量（任意混合交付）；单物模式两者等价（单元素）
                thingDefNames = !def.isBuy
                    ? new List<string> { expand.RandomElement().defName }
                    : expand.Select(d => d.defName).ToList(),
                entryIndex = def.includeThings != null ? def.includeThings.IndexOf(entry) : -1,
                amount = entry.thingAmount.RandomInRange,
                priceCredit = entry.thingPriceCredit,
                priceKey = entry.thingPriceKey,
                totalPriceCredit = entry.orderTotalPriceCredit,
                totalPriceKey = entry.orderTotalPriceKey,
                thingExtraFameFactor = entry.thingExtraFameFactor,
                state = CelesFD_OrderState.Available
            };
            // 材质/品质快照（2026-08-15 用户裁决：filter 约束内随机；filter 空 → 随机分配，必须分配）
            //   单物品订单（出售抽定 + 收购单物）分配——出售用于发货（修复 madeFromStuff 报错）、收购用于显示/校验；
            //   类别模式（收购多候选混合）不分配——材质/品质经装填/结算 filter.Matches 校验
            if (order.thingDefNames.Count == 1)
                AssignStuffQuality(order, entry);
            order.remaining = order.amount;
            order.orderValue = CalcOrderValue(order);
            gc.MarketOrders.Add(order);

            // 彩蛋 letter（2026-08-15：彩蛋并入 Open 池生成——letter 迁移至此；letterDef 定制或默认 NeutralEvent）
            if (def.category == CelesFD_MarketCategory.EasterEgg)
            {
                LetterDef letterDef = null;
                if (!def.letterDef.NullOrEmpty())
                    letterDef = DefDatabase<LetterDef>.GetNamedSilentFail(def.letterDef);
                if (letterDef == null) letterDef = LetterDefOf.NeutralEvent;
                Find.LetterStack.ReceiveLetter(
                    "CelesFD_Keyed_EasterEggTitle".Translate(),
                    "CelesFD_Keyed_EasterEggDesc".Translate(),
                    letterDef);
            }
        }

        // 材质/品质分配（filter 约束内随机；空约束 → 随机分配）：材质 = def 可用材质 ∩ filter.stuffCategoriesToAllow；
        // 品质 = QualityUtility.AllQualityCategories ∩ filter.allowedQualities（min/max 区间）；非材质/无 CompQuality 物品跳过对应项
        // 注意：stuffCategoriesToAllow/allowedQualities 为 ThingFilter private 字段（ThingFilter.cs:36,69）——反射读取（同 Order.filterCategoriesField 模式）
        private static readonly System.Reflection.FieldInfo filterStuffCatsField =
            HarmonyLib.AccessTools.Field(typeof(ThingFilter), "stuffCategoriesToAllow");
        private static readonly System.Reflection.FieldInfo filterQualitiesField =
            HarmonyLib.AccessTools.Field(typeof(ThingFilter), "allowedQualities");

        private static void AssignStuffQuality(CelesFD_Order order, CelesFD_MarketEntry entry)
        {
            ThingDef td = DefDatabase<ThingDef>.GetNamedSilentFail(order.thingDefNames[0]);
            if (td == null) return;
            // 材质
            List<ThingDef> allowedStuffs = GenStuff.AllowedStuffsFor(td).ToList();   // def 可用材质（含 stuffCategories）
            // 批 2.5 修复（2026-09-24）：类别约束改为读 entry 层字段（原 filter 反射通道废弃——
            //   ResolveReferences :421 会把 stuffCategoriesToAllow 内材质塞进 allowedDefs 污染物品候选集）
            if (entry.stuffCategoriesToAllow != null && entry.stuffCategoriesToAllow.Count > 0)
            {
                var cats = entry.stuffCategoriesToAllow;
                allowedStuffs = allowedStuffs.Where(s => s.stuffProps != null && s.stuffProps.categories != null
                    && s.stuffProps.categories.Any((RimWorld.StuffCategoryDef c) => cats.Contains(c))).ToList();
            }
            // 批 2.5 形态 B：def 级材质白名单收窄（铁/玻璃钢锁定单——与类别通道正交，两者都配时双重收窄）
            if (entry.stuffDefsToAllow != null && entry.stuffDefsToAllow.Count > 0)
            {
                allowedStuffs = allowedStuffs.Where(s => entry.stuffDefsToAllow.Contains(s)).ToList();
            }
            if (allowedStuffs.Count > 0)
                order.stuffDefName = allowedStuffs.RandomElement().defName;   // filter 空 → 全可用材质随机（必须分配）
            // 品质
            if (td.HasComp<CompQuality>())
            {
                var qs = QualityUtility.AllQualityCategories;
                if (entry.filter != null)
                {
                    var range = (QualityRange)filterQualitiesField.GetValue(entry.filter);
                    qs = qs.Where(q => (int)q >= (int)range.min && (int)q <= (int)range.max).ToList();
                }
                if (qs.Count > 0)
                {
                    order.qualityCategory = qs.RandomElement();
                    order.qualitySet = true;
                }
            }
        }

        // 价值（§3.2）：creditPart + keyPart × KeyToCredit（单价制 = price×amount；总价制 = 固定值）
        private static float CalcOrderValue(CelesFD_Order o)
        {
            float creditPart = o.priceCredit.HasValue ? o.priceCredit.Value * o.amount : (o.totalPriceCredit ?? 0f);
            float keyPart = o.priceKey.HasValue ? o.priceKey.Value * o.amount : (o.totalPriceKey ?? 0f);
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            float keyToCredit = gc != null ? gc.KeyToCredit : CelesFD_GameComponent.KeyToCreditDefault;
            return creditPart + keyPart * keyToCredit;
        }
    }
}
