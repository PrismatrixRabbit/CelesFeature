using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace CelesFeature
{
    public class CelesFD_Page_Welcome : CelesFD_IPage, CelesFD_ISubPage
    {
        private const float StartupDuration = 9f;   // 最短展示时间；实际以完整日志打完为准
        private const int ProgressBarCells = 18;
        private const float CharInterval = 0.01f;
        private const float ReplyCharInterval = 0.03f;   // 系统输出逐字间隔（启动日志保持 0.01）
        private const float TickerHeight = 40f;
        private const float DialogueFraction = 0.4f;
        private const float TickerGap = 3f;
        private const float PrepDuration = 1f;   // 预备段：_ 闪烁两次（0.5s × 2）
        
        private enum DialogueState { AwaitingChoice, ReplyTyping }
        private DialogueState dialogueState = DialogueState.AwaitingChoice;
        private string replyText;
        private int replyShownChars;
        private float replyCharAccum;
        private float lastReplyTick;
        private float replyStartTime;
        private CelesFD_DialogueEntry typingEntry;   // 当前正在逐字显示的历史条目（进入节点时已写入完整文本）
        private bool rootMissing;                    // 没有根树/当前节点为空：显示空态，不解引用 CurrentNode
        private static readonly Color RewardColor = new Color(1f, 0.84f, 0f, 1f);   // Reward 选项金色
        
        private static readonly Color StartupColor = new Color(0f, 0.667f, 0f, 1f); // #00AA00

        private static readonly string PortraitAscii = @"
  *#-.     .-**=-.              
  =@@%+: :*%@#:                 
   *@@@@##%%=                   
   .%@@@@@%#-                   
    :@@@@@@@@%+:                
     #@@@@@@@@@@#=.             
    *%%@@@@@@@@@@@%*-           
   :@@#@@@@@@@@@@@@@@%+:        
   *@@%#@@@@@@@@#%%%@@@@=       
  :%@@%#%@@@@@@@+**=:-==:       
  =@@%%%+@@@@@@#*=-:            
  *@@%%%.+@@@%*+*=              
  #@@%%#. %@@@**:=*.            
  #@@%%%. :@@@#*- =*.           
  %@@%%%-  +@@%==  =*:          
  #@@%%%+   #@@=:   =*.         
  #@@%%%#   .%@#     ++         
  +@@@%%%-   -@@:     *=        
  -@@@%%%#    +@+     .*:       
   %@@%%%%+    *%      -+       
   +@@@%%%%=    -       +:      
   .%@@%%%%%=           -+      
    -@@@%%%%%*.          +:     
     +@@@%%%%%%+:        =+     
      +@@@%%%%%%%#+====+##=     
       =@@@%%%%%%%%%%%%@*.=     
        :*@@@@%%%%%%%%%=  =.    
          :*#%@@@@@%*=-=:==     
             :-==-:.   .--.     
                                "; // 原文不变（Tiny 字号）
        private static readonly string BootLogPart1 = @"
MAGPIE_OS Rev 1.3 BOOT SEQUENCE ... OK
CPU @ 4MHZ
TESTING 0x0000 - 0x3FFF ... OK
CMOS ... 99%
RTC CPU TIME SYNC ... OK
IRQ0 - IRQ8 ... OK

-RUN COMM_CORE.MOS ... OK
-RUN NETSTACK.MOS ... OK
-RUN FREQ_HOPPER.MOS ... OK

ATTEMPTING LINK TO ""AURORA"" ... FAIL
ATTEMPTING LINK TO CELESTIA SATELLITE PROTOCOL ... FAIL
CONNECTING TO LOCAL NETWORK PROTOCOL ... OK
WARNING: CHANNEL UNSTABLE, SIGNAL STRENGTH WEAK
RELAY: UNAUTHORIZED NODE
SYSTEM NOT ACTIVATED

NETWORK TIME SYNC ... OK
";

        private static readonly string BootLogPart2 = @"
LOCAL KEY VERIFICATION
-PINGING LOCAL NETWORK CREDENTIALS...
CLEARANCE LEVEL: {CLEARANCE}

LOADING COMMUNICATION PROTOCOLS:
-LOAD PACKET_HANDLER.BIN... OK
-LOAD ENCRYPT_BOOTES.DRV... KEY EXPIRED
-WARN: USING FALLBACK XOR CIPHER. SECURITY LOW.

BANDWIDTH BUDGET: 300 BYTES (LIMITED BY RELAY CACHE)
CHANNEL OPEN. READY FOR UPLINK.";        // 原文不变

        private class TickerEntry
        {
            public string Text;
            public float Width;
            public float EnterTime;
        }

        private bool startupDone;
        private bool startupInterrupted;
        private float startupStartTime;
        private Texture2D portraitTex;
        private string bootLogFull;
        private Vector2 dialogueScrollPos;
        private Vector2 optionScrollPos;
        private Vector2 newsScrollPos;
        private Vector2 bootTextScrollPos;
        private bool bootTextPinnedToBottom = true;
        private bool dialoguePinnedToBottom = true;

        // FD 小收尾（2026-09-25）：跑马灯改走 RulePack 纯列表——tickerDef 已删除，防重文本对比替代 index
        private readonly List<TickerEntry> tickerEntries = new List<TickerEntry>();
        private string lastTickerText1;
        private string lastTickerText2;
        private float nextAppendTime;

        public string Title => "CelesFD_Keyed_Tab_Welcome".Translate();

        public CelesFD_Page_Welcome()
        {
            startupStartTime = Time.realtimeSinceStartup;
            BuildBootLog();
        }

        private void BuildBootLog()
        {
            if (Find.CurrentMap == null)
            {
                bootLogFull = ComposeBootLog("LOCAL TIME: --:--\nCOORDINATES: --\n");
                return;
            }

            PlanetTile tile = Find.CurrentMap.Tile;
            Vector2 longLat = Find.WorldGrid.LongLatOf(tile);
            float lon = longLat.x;
            float lat = longLat.y;

            long absTick = Find.TickManager.TicksAbs;
            int hour = GenDate.HourOfDay(absTick, lon);
            int minute = (int)((GenDate.DayTick(absTick, lon) % 2500f) / 2500f * 60f);
            int day = GenDate.DayOfQuadrum(absTick, lon) + 1;   // DayOfQuadrum 返回 0-based，需 +1
            string quadrum = GenDate.Quadrum(absTick, lon).ToString().ToUpper();
            int year = GenDate.Year(absTick, lon);

            string timeLine = $"LOCAL TIME: {hour:00}:{minute:00}, {day:00} {quadrum}, {year}";
            string coordLine = $"COORDINATES: {Mathf.Abs(lat):0.#}°{(lat >= 0 ? "N" : "S")} {Mathf.Abs(lon):0.#}°{(lon >= 0 ? "E" : "W")}";

            bootLogFull = ComposeBootLog(timeLine + "\n" + coordLine + "\n");
        }

        // 等级化适配（2026-09-27）：CLEARANCE LEVEL 行随当前有效等级 title 动态化（L1=GUEST 与旧静态一致；def 缺失回退 GUEST）
        private static string ComposeBootLog(string timeAndCoord)
        {
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            CelesFD_UnlockLevelDef lvlDef = gc?.GetLevelDef(gc.GetEffectiveLevel());
            string clearance = lvlDef != null && !lvlDef.title.NullOrEmpty() ? lvlDef.title : "GUEST";
            return BootLogPart1 + timeAndCoord + BootLogPart2.Replace("{CLEARANCE}", clearance);
        }

        public void Notify_Deactivated()
        {
            if (!startupDone) startupInterrupted = true;
        }

        // 正上子页：本季度要闻（M0；每象随市场刷新重随机由 M2 刷新点调用 RefreshNews）
        public void DrawSubPage(Rect rect)
        {
            Widgets.DrawMenuSection(rect);
            if (!startupDone) return;   // 启动动画（9s 启动字）期间不显示要闻（裁决 D3）

            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            if (gc == null) return;

            if (gc.CurrentNewsText.NullOrEmpty())
                gc.RefreshNews();   // 懒初始化（读档保留已选文本，不重随机）
            string news = gc.CurrentNewsText;
            if (news.NullOrEmpty()) return;

            // R-06：要闻也走统一详情面板（标题 + 实测高度 + 滚动）。
            CelesFD_UIConfig.DrawDetailPanel(rect, "CelesFD_Keyed_QuarterlyNews".Translate(), news, ref newsScrollPos);
        }

        // 启动收尾（自然完成 / 切页打断两处触发共用此流程）：进入根树对话 + 启动跑马灯。
        // interrupted=true：被切页打断，不插入 Greeting 占位消息；
        // interrupted=false：自然完成，历史为空时插入启动第一条占位消息（CelesFD_Keyed_Greeting_Placeholder）。
        private void FinishStartup(bool interrupted)
        {
            startupDone = true;
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            if (gc == null) return;
            if (!interrupted && gc.DialogueHistory.Count == 0)
                gc.AddDialogue(false, "CelesFD_Keyed_Greeting_Placeholder".Translate());
            gc.RefreshDialogueVars();   // 开局任务链：根树 conditions 依赖变量刷新（等级/关系/过期）

            CelesFD_DialogueEngine engine = gc.DialogueEngine;
            rootMissing = false;
            bool resumed = engine.CurrentNode != null && engine.CurrentNode.resumeOnOpen;
            if (resumed)
            {
                // 特殊节点恢复：只重建动态选项/字符串变量，不重跑一次性 entryComps。
                engine.RefreshDynamicOptionsForRestore();
            }
            else if (!engine.StartRootTree(preserveCurrentIfSameNode: true))
            {
                rootMissing = true;
                return;
            }

            StartTypingNodeText(engine, suppressIfAlreadyShown: true);
            StartTicker(Time.realtimeSinceStartup);
        }

        public void Draw(Rect inRect)
        {
            float now = Time.realtimeSinceStartup;
            if (!startupDone && startupInterrupted)
                FinishStartup(true);   // 切页打断启动：直接进入对话（不插入占位消息）

            Rect tickerBarRect = inRect.BottomPartPixels(TickerHeight);
            Rect restRect = inRect; restRect.yMax -= TickerHeight;
            float dialogueHeight = restRect.height * DialogueFraction;
            Rect dialogueRect = restRect.BottomPartPixels(dialogueHeight);
            Rect topRect = restRect; topRect.yMax -= dialogueHeight;
            // R-05：立绘不再无条件占满 topRect 高度；窄屏给正文至少留 60% 宽。
            float portraitSize = Mathf.Min(topRect.height, topRect.width * 0.4f);
            Rect portraitRect = new Rect(topRect.x, topRect.y, portraitSize, portraitSize);
            Rect textRect = topRect;
            textRect.xMin = portraitRect.xMax;   // 对话区从立绘右缘开始

            Widgets.DrawMenuSection(dialogueRect);

            if (!startupDone)
            {
                float elapsed = now - startupStartTime;
                DrawPortraitStartup(portraitRect, elapsed);
                DrawBootText(textRect, elapsed);
                if (elapsed >= BootRevealDuration)
                    FinishStartup(false);   // 自然完成：完整日志打完后再进入对话
            }
            else
            {
                DrawPortrait(portraitRect);
                UpdateDialogue(now, inRect);
                DrawDialogue(textRect, now);
                DrawDialogueArea(dialogueRect, now);
            }

            DrawTickerBar(tickerBarRect, now);
        }
        
        private void UpdateDialogue(float now, Rect inRect)
        {
            if (dialogueState != DialogueState.ReplyTyping || replyText == null) return;

            float prepElapsed = now - replyStartTime;
            bool prepDone = prepElapsed >= PrepDuration;

            if (prepDone)
            {
                replyCharAccum += (now - lastReplyTick) / ReplyCharInterval;
                replyShownChars = Mathf.Min((int)replyCharAccum, replyText.Length);
            }
            lastReplyTick = now;   // 预备段与逐字段都更新，避免转段突跳

            if (Event.current.type == EventType.MouseDown && Mouse.IsOver(inRect))
            {
                if (!prepDone)
                {
                    replyStartTime = now - PrepDuration;   // 跳过预备 → 直接逐字
                    replyCharAccum = 0f;
                    lastReplyTick = now;
                }
                else
                {
                    int idx = replyText.IndexOf('\n', replyShownChars);
                    replyShownChars = (idx == -1) ? replyText.Length : idx + 1;
                    replyCharAccum = replyShownChars;   // 同步累加器，防下帧回退
                }
            }

            if (replyShownChars >= replyText.Length)
            {
                // 完整文本已在 StartTypingNodeText 进入节点时写入历史；这里只结束逐字状态。
                replyText = null;
                typingEntry = null;
                dialogueState = DialogueState.AwaitingChoice;
            }
        }
        
        private void DrawDialogueArea(Rect rect, float now)
        {
            // 背景框由 Draw() 统一绘制（启动/完成阶段一致），此处不再重复画框
            if (rootMissing || dialogueState != DialogueState.AwaitingChoice) return;

            CelesFD_DialogueEngine engine = CelesFD_GameComponent.Instance?.DialogueEngine;
            if (engine?.CurrentNode == null) return;

            var opts = engine.GetVisibleOptions();
            float contentW = Mathf.Max(1f, rect.width - 20f);
            bool showBack = engine.CurrentTree == null || !engine.CurrentTree.isRoot;

            float contentH = 10f;
            bool prevWrap = Text.WordWrap;
            Text.WordWrap = true;
            foreach (var o in opts)
                contentH += Text.CalcHeight(o.Label, contentW) + 4f;
            if (showBack) contentH += 38f;

            // R-05：选项区独立滚动；点击后不能直接 return/break 跳过 EndScrollView。
            Widgets.BeginScrollView(rect, ref optionScrollPos, new Rect(0f, 0f, rect.width - 16f, contentH));
            float curY = 10f;
            bool picked = false;
            foreach (var o in opts)
            {
                float h = Text.CalcHeight(o.Label, contentW);
                Rect optRect = new Rect(10f, curY, contentW, h);
                Color baseC = o.IsReward ? RewardColor : Widgets.NormalOptionColor;
                Color c = Mouse.IsOver(optRect) ? Color.yellow : baseC;   // 悬停变黄
                GUI.color = c;
                GUI.Label(optRect, o.Label, Text.CurFontStyle);   // 多行渲染（换行）
                GUI.color = Color.white;
                if (!picked && Widgets.ButtonInvisible(optRect))
                {
                    OnOptionPicked(engine, o);
                    picked = true;
                }
                curY += h + 4f;
            }

            if (!picked && showBack)   // 非 root 树才显示返回
            {
                Rect backRect = new Rect(10f, curY + 4f, contentW, 30f);
                Color backC = Mouse.IsOver(backRect) ? Color.yellow : Widgets.NormalOptionColor;
                GUI.color = backC;
                GUI.Label(backRect, "CelesFD_Keyed_ReturnToRoot".Translate(), Text.CurFontStyle);
                GUI.color = Color.white;
                if (Widgets.ButtonInvisible(backRect)) OnReturnToRoot();
            }
            Widgets.EndScrollView();
            Text.WordWrap = prevWrap;   // 恢复原值，避免帧末 WordWrap=false 报错
        }

        private void OnOptionPicked(CelesFD_DialogueEngine engine, CelesFD_ResolvedOption o)
        {
            CelesFD_GameComponent.Instance.AddDialogue(true, engine.ResolveRecordText(o));
            if (!engine.ApplyOption(o))
            {
                // 动作失败：跳 failNode（带 comps 选项已校验必填；未设时 Log.Error + 停留原节点）
                if (o.FailNode.NullOrEmpty())
                    Log.Error($"[CelesFD] Option '{o.Label}' failed but has no failNode");
                else
                {
                    engine.GotoNode(o.FailNode);
                    StartTypingNodeText(engine, suppressIfAlreadyShown: false);
                }
                return;
            }
            // 发布清理（2026-08-25）：高频日志——Log.Message($"[CelesFD] Pick '{o.Label}' → next '{(o.EnterTree.NullOrEmpty() ? o.Next : o.EnterTree)}'");
            if (!o.EnterTree.NullOrEmpty())
                engine.EnterTree(o.EnterTree);   // 跨树进入：恢复进度或从 startNode 开始
            else
                engine.GotoNode(o.Next);
            StartTypingNodeText(engine, suppressIfAlreadyShown: false);
        }

        private void OnReturnToRoot()
        {
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            if (gc == null) return;
            CelesFD_DialogueEngine engine = gc.DialogueEngine;
            if (engine.CurrentTree != null && !engine.CurrentTree.isRoot && engine.CurrentNode != null)
                engine.SavedGameNode = engine.CurrentNode.defName;   // 保存 game 进度
            gc.RefreshDialogueVars();         // 开局任务链：回根树前刷新（同打开时——根树 conditions 依赖）
            if (!engine.StartRootTree())       // 进入 root 树（已 GotoNode startNode）
            {
                rootMissing = true;
                return;
            }
            gc.AddDialogue(true, "CelesFD_Keyed_Return_Record".Translate());
            StartTypingNodeText(engine, suppressIfAlreadyShown: false);   // 玩家主动返回：正常逐字
        }

        private void StartTypingNodeText(CelesFD_DialogueEngine engine, bool suppressIfAlreadyShown)
        {
            CelesFD_DialogueNodeDef node = engine.CurrentNode;
            if (node == null)
            {
                rootMissing = true;
                replyText = null;
                typingEntry = null;
                dialogueState = DialogueState.AwaitingChoice;
                return;
            }

            string text = engine.ResolveNodeText(node.nodeText);   // {varName} 插值
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            if (gc == null)
            {
                replyText = null;
                typingEntry = null;
                dialogueState = DialogueState.AwaitingChoice;
                return;
            }

            // 只在开窗/读档/恢复路径去重；玩家主动选项/failNode/返回主页传 false，正常循环仍逐字。
            if (suppressIfAlreadyShown && gc.HasPresentedNodeText(node.defName, text))
            {
                rootMissing = false;
                replyText = null;
                typingEntry = null;
                dialogueState = DialogueState.AwaitingChoice;
                optionScrollPos = Vector2.zero;
                return;
            }

            if (text.NullOrEmpty())
            {
                rootMissing = false;
                replyText = null;
                typingEntry = null;
                dialogueState = DialogueState.AwaitingChoice;
                return;
            }

            // 进入节点即写入完整历史；逐字动画只控制这最后一条的显示长度。
            gc.AddDialogue(false, text, node.defName);
            typingEntry = gc.DialogueHistory.Count > 0
                ? gc.DialogueHistory[gc.DialogueHistory.Count - 1]
                : null;
            replyText = text;
            replyShownChars = 0;
            replyCharAccum = 0f;
            replyStartTime = Time.realtimeSinceStartup;
            lastReplyTick = Time.realtimeSinceStartup;
            rootMissing = false;
            optionScrollPos = Vector2.zero;
            dialogueState = DialogueState.ReplyTyping;
        }

        // 启动日志完整打完所需时间；9s 只是最短展示时间。
        // 用户裁决：日志打完后再额外停留 0.2s，不取 0.5s。
        private float BootRevealDuration =>
            bootLogFull == null ? StartupDuration
            : Mathf.Max(StartupDuration, bootLogFull.Length * CharInterval + 0.2f);

        private void DrawPortraitStartup(Rect rect, float elapsed)
        {
            Widgets.DrawMenuSection(rect);
            Rect inner = rect.ContractedBy(10f);
            Text.Font = GameFont.Small;
            float barH = Text.LineHeightOf(GameFont.Small);   // 原版实测行高缓存（修复 2026-08-15：固定 20f 与行高贴线）
            Rect asciiRect = inner;
            asciiRect.yMax -= barH + 6f;

            // R-14 修复：不能在整个 GUI 里改用绝对 GUI.matrix（会把 ASCII 画到屏幕原点/框外）。
            // 改为在 BeginGroup 内按字号适配，坐标仍相对立绘框。
            GUIStyle baseStyle = GetScaledDownStyle(1f);
            baseStyle.wordWrap = false;
            float baseW = baseStyle.CalcSize(new GUIContent(PortraitAscii)).x;
            float baseH = baseStyle.CalcHeight(new GUIContent(PortraitAscii), 9999f);
            float fit = Mathf.Min(1f, Mathf.Min(
                asciiRect.width / Mathf.Max(1f, baseW),
                asciiRect.height / Mathf.Max(1f, baseH)));
            int fontSize = Mathf.Clamp(Mathf.FloorToInt(13f * fit), 4, 13);
            GUIStyle style = CelesFD_UIConfig.GetScaledStyle(fontSize);
            while (fontSize > 4
                && (style.CalcSize(new GUIContent(PortraitAscii)).x > asciiRect.width
                    || style.CalcHeight(new GUIContent(PortraitAscii), 9999f) > asciiRect.height))
            {
                fontSize--;
                style = CelesFD_UIConfig.GetScaledStyle(fontSize);
            }

            GUI.color = StartupColor;
            GUI.BeginGroup(asciiRect);
            GUI.Label(new Rect(0f, 0f, asciiRect.width, asciiRect.height), PortraitAscii, style);
            GUI.EndGroup();

            int filled = Mathf.Clamp(Mathf.CeilToInt(elapsed / BootRevealDuration * ProgressBarCells), 0, ProgressBarCells);
            string bar = "";
            for (int i = 0; i < ProgressBarCells; i++)
                bar += (i < filled) ? "█" : "░";
            Widgets.Label(new Rect(inner.x, inner.yMax - barH, inner.width, barH), bar);
            GUI.color = Color.white;
        }

        private void DrawBootText(Rect rect, float elapsed)
        {
            Widgets.DrawMenuSection(rect);
            int charCount = Mathf.Min((int)(elapsed / CharInterval), bootLogFull.Length);
            string shown = bootLogFull.Substring(0, charCount);

            Rect scrollRect = rect.ContractedBy(10f);
            GUIStyle style = GetScaledDownStyle(0.9f); //启动日志字号
            float contentHeight = style.CalcHeight(new GUIContent(shown), scrollRect.width - 24f);

            if (bootTextPinnedToBottom)   // 贴底时自动滚到底
                bootTextScrollPos.y = Mathf.Max(0f, contentHeight - scrollRect.height);

            Widgets.BeginScrollView(scrollRect, ref bootTextScrollPos,
                new Rect(0f, 0f, scrollRect.width - 16f, contentHeight), showScrollbars: true);
            GUI.color = StartupColor;
            GUI.Label(new Rect(0f, 0f, scrollRect.width - 24f, contentHeight), shown, style);
            Widgets.EndScrollView();
            GUI.color = Color.white;

            // 基于滚动位置判断（Unity 滚轮已在 BeginScrollView 内更新 scrollPos）
            if (bootTextScrollPos.y < contentHeight - scrollRect.height - 2f)
                bootTextPinnedToBottom = false;
            else
                bootTextPinnedToBottom = true;
        }

        private void DrawPortrait(Rect rect)
        {
            Widgets.DrawMenuSection(rect);
            if (portraitTex == null)
                portraitTex = ContentFinder<Texture2D>.Get("Celes/UI/CelesFD_UI/CelesFD_portrait0");
            Rect inner = rect.ContractedBy(10f);
            float size = Mathf.Min(inner.width, inner.height);
            Rect drawRect = new Rect(inner.x, inner.y, size, size);   // 靠左显示
            Widgets.DrawTextureFitted(drawRect, portraitTex, 1f);
        }
        
        private void DrawDialogue(Rect rect, float now)
        {
            Widgets.DrawMenuSection(rect);
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            if (gc == null) return;

            Text.Font = GameFont.Small;

            bool typingPrep = typingEntry != null
                && dialogueState == DialogueState.ReplyTyping
                && now - replyStartTime < PrepDuration;
            string typingDisplay = null;
            if (typingEntry != null && dialogueState == DialogueState.ReplyTyping && !typingPrep)
                typingDisplay = replyText != null ? replyText.Substring(0, replyShownChars) : "";

            string bottomLine = null;
            if (typingPrep)
            {
                bool cursor = ((int)(now * 2f)) % 2 == 0;
                bottomLine = cursor ? "_" : " ";       // 预备段：裸 _ 闪烁
            }
            else if (dialogueState == DialogueState.AwaitingChoice)
            {
                bool cursor = ((int)(now * 2f)) % 2 == 0;
                bottomLine = "> " + (cursor ? "_" : " ");
            }

            Rect scrollRect = rect.ContractedBy(4f);
            float textWidth = scrollRect.width - 24f;

            // 进入节点时完整文本已写入历史；当前打字条目只画显示前缀，避免“历史全文 + 逐字”重复。
            float contentHeight = 0f;
            foreach (var e in gc.DialogueHistory)
            {
                string line = DialogueLineForDraw(e, typingDisplay, typingPrep);
                if (line == null) continue;
                contentHeight += Text.CalcHeight(line, textWidth) + 2f;   // 与渲染间距一致
            }
            float bottomHeight = bottomLine != null ? Text.CalcHeight(bottomLine, textWidth) : 0f;
            contentHeight += bottomHeight;
            float viewHeight = scrollRect.height;

            if (dialoguePinnedToBottom)
                dialogueScrollPos.y = Mathf.Max(0f, contentHeight - viewHeight);

            Widgets.BeginScrollView(scrollRect, ref dialogueScrollPos,
                new Rect(0f, 0f, scrollRect.width - 16f, contentHeight), showScrollbars: true);
            float curY = 0f;
            foreach (var e in gc.DialogueHistory)
            {
                string line = DialogueLineForDraw(e, typingDisplay, typingPrep);
                if (line == null) continue;
                float h = Text.CalcHeight(line, textWidth);
                Widgets.Label(new Rect(4f, curY, textWidth, h), line);
                curY += h + 2f;
            }
            if (bottomLine != null)
            {
                Widgets.Label(new Rect(4f, curY, textWidth, bottomHeight), bottomLine);
                curY += bottomHeight;
            }
            Widgets.EndScrollView();

            if (dialogueScrollPos.y < contentHeight - viewHeight - 2f)
                dialoguePinnedToBottom = false;
            else
                dialoguePinnedToBottom = true;
        }

        // 打字条目在历史中已存在完整 Text；渲染时只显示前缀；预备段则暂不画该条（只显示游标）。
        private string DialogueLineForDraw(CelesFD_DialogueEntry e, string typingDisplay, bool typingPrep)
        {
            if (e == null) return null;
            if (e == typingEntry && dialogueState == DialogueState.ReplyTyping)
            {
                if (typingPrep) return null;
                return typingDisplay ?? "";
            }
            return e.IsPlayer ? "> " + e.Text : e.Text;
        }

        private void DrawTickerBar(Rect rect, float now)
        {
            Widgets.DrawMenuSection(rect);
            UpdateTickerFlow(rect, now);
        }

        private void UpdateTickerFlow(Rect rect, float now)
        {
            float speed = rect.width / 10f;

            if (tickerEntries.Count == 0 || now >= nextAppendTime)
                AppendTicker(rect, now, speed);

            Widgets.BeginGroup(rect);
            Text.Font = GameFont.Small;
            foreach (TickerEntry e in tickerEntries)
            {
                float d = speed * (now - e.EnterTime);
                float leftEdge = rect.width - d;
                float rightEdge = leftEdge + e.Width;
                if (rightEdge < 0f || leftEdge > rect.width) continue;
                Widgets.Label(new Rect(leftEdge, 2f, e.Width, rect.height - 4f), e.Text);
            }
            Widgets.EndGroup();

            tickerEntries.RemoveAll(e => speed * (now - e.EnterTime) > rect.width + e.Width);
        }

        private void AppendTicker(Rect rect, float now, float speed)
        {
            string text = PickRandomTicker();
            if (text.NullOrEmpty()) return;
            Text.Font = GameFont.Small;
            float width = Text.CalcSize(text).x;
            tickerEntries.Add(new TickerEntry { Text = text, Width = width, EnterTime = now });
            nextAppendTime = now + width / speed + TickerGap;
            lastTickerText2 = lastTickerText1;
            lastTickerText1 = text;
        }

        private void StartTicker(float now)
        {
            tickerEntries.Clear();
            lastTickerText1 = null;
            lastTickerText2 = null;
            nextAppendTime = now;
        }

        // 跑马灯随机选（FD 小收尾 2026-09-25：条件 RulePack + 文本对比防重——用户裁决 C# 侧保留）
        // 走 ResolveConditional（Constants 注入对话变量）——ConstantConstraint 规则按等级/事件状态条件过滤；
        // 无条件规则作为兜底始终参与候选（原 GetRuleStrings 平铺列表的行为在无条件规则上等价）
        private string PickRandomTicker()
        {
            CelesFD_GameComponent gc = CelesFD_GameComponent.Instance;
            var constants = new System.Collections.Generic.Dictionary<string, string>();
            if (gc != null)
            {
                constants["Level"] = gc.GetEffectiveLevel().ToString();
                constants["ApologyTriggered"] = gc.ApologyTriggered ? "1" : "0";
            }
            string pick;
            int safety = 0;
            do
            {
                pick = CelesFD_FlavorTextUtility.ResolveConditional("CelesFD_WelcomeTexts", "r_welcome_ticker", constants);
                if (pick.NullOrEmpty()) return null;
            }
            while ((pick == lastTickerText1 || pick == lastTickerText2) && ++safety < 10);   // 防重 + 安全上限（候选极少时避免死循环）
            return pick;
        }

        private static GUIStyle GetScaledDownStyle(float scale)
        {
            GUIStyle style = new GUIStyle(Text.CurFontStyle);
            style.fontSize = Mathf.Max(4, Mathf.FloorToInt(13f * scale));   // 13 = Small 基准字号（CurFontStyle.fontSize 为 0 不可用）
            return style;
        }
    }
}