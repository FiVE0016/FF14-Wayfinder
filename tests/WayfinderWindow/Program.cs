using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Dalamud.Bindings.ImGui;

internal static unsafe class Program
{
    // Persist only in memory. Exercising Save must never reach a live profile.
    public class ConfigStore : DispatchProxy
    {
        public object? Saved;
        public int Saves;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != "SavePluginConfig") throw new NotSupportedException(method?.Name);
            Saves++;
            Saved = args!.Single();
            return null;
        }
    }

    static void Main(string[] args)
    {
        var home = Environment.GetEnvironmentVariable("DALAMUD_HOME")!;
        var loader = AssemblyLoadContext.Default;
        loader.Resolving += (c, n) => File.Exists(Path.Combine(home, n.Name + ".dll"))
            ? c.LoadFromAssemblyPath(Path.Combine(home, n.Name + ".dll")) : null;
        var dal = loader.LoadFromAssemblyPath(Path.Combine(home, "Dalamud.dll"));
        var assembly = loader.LoadFromAssemblyPath(Path.GetFullPath(args.Single()));
        const BindingFlags all = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        Type T(string name) => assembly.GetType("Wayfinder." + name, true)!;
        var gate = dal.GetType("Dalamud.Interface.Windowing.WindowSystem", true)!.GetProperty("ShouldInhibitAtkCollisions", all)!;
        var finish = T("WindowCapture").GetMethod("Finish", all)!.CreateDelegate<Func<bool>>();
        var plugin = RuntimeHelpers.GetUninitializedObject(T("Plugin"));
        void Set(string name, object obj) => T("Plugin").GetField(name, all)!.SetValue(plugin, obj);
        // This test bypasses the real plugin constructor. Supply the closed
        // preset editor without pulling the live game's saved configuration.
        var presetType = T("Plugin").GetField("recommended", all)!.FieldType;
        var presetCtor = presetType.GetConstructors(all).Single(c => !c.IsStatic);
        var entryType = presetCtor.GetParameters()[0].ParameterType.GetElementType()!;
        Set("recommended", presetCtor.Invoke([Array.CreateInstance(entryType, 0)]));
        var options = Activator.CreateInstance(T("Settings"))!;
        T("Settings").GetProperty("Diagnostics", all)!.SetValue(options, false);
        var expedition = Activator.CreateInstance(T("Expedition"))!;
        Set("recovery", Activator.CreateInstance(T("RecoveryPolicy"))!);
        Set("acceptance", Activator.CreateInstance(T("AcceptanceWatch"))!);
        // Synthetic quest IDs below 0x10000 never access game sheets.
        Set("reader", Activator.CreateInstance(T("QuestReader"), all, null, [null, null], null)!);
        Set("handIns", Activator.CreateInstance(T("HandInWatch"))!);
        Set("options", options); Set("run", expedition); Set("history", new Queue<string>());
        Set("alias", true);
        Set("filter", ""); Set("journal", Array.CreateInstance(T("QuestEntry"), 0));
        Set("goals", Array.CreateInstance(T("Objective"), 0)); Set("context", "");
        var button = T("Plugin").GetMethod("RunButton", all)!;
        var modes = Enum.GetValues(T("RouteMode"));
        int checks = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
        object Get(string name) => T("Plugin").GetField(name, all)!.GetValue(plugin)!;
        object Read(object setting, string name) => T("Settings").GetProperty(name, all)!.GetValue(setting)!;
        void Write(object setting, string name, object value) => setting.GetType().GetProperty(name, all)!.SetValue(setting, value);
        void Upgrade(object setting) => T("Settings").GetMethod("Upgrade", all)!.Invoke(setting, null);
        object Copy(object setting) => T("Settings").GetMethod("Copy", all)!.Invoke(setting, null)!;
        Dictionary<string, uint> Colors(object setting) => (Dictionary<string, uint>)Read(setting, "UiColors");
        var previous = Copy(options);
        Write(previous, "UiColors", null!);
        Upgrade(previous);
        Check(Colors(previous).Count == 0, "旧设置没有界面配色时保留默认主题");
        Colors(previous).Add("0.Panel", 0);
        var colorsCopy = Copy(previous);
        Colors(colorsCopy)["0.Panel"] = 0x78432156;
        Check(Colors(previous)["0.Panel"] == 0 && Colors(options).Count == 0, "界面配色深拷贝并保留全透明");
        string[] catalogOptions = ["AllScroll", "MapScroll", "AllSortById", "MapSortById"];
        Check(catalogOptions.All(key => Read(options, key) is false), "两个任务目录默认分页、按等级排序");
        for (int mask = 0; mask < 16; ++mask)
        {
            var prefs = Copy(options);
            bool Enabled(int i) => (mask & (1 << i)) != 0;
            for (int i = 0; i < catalogOptions.Length; ++i) Write(prefs, catalogOptions[i], Enabled(i));
            Upgrade(prefs);
            var saved = Copy(prefs);
            Upgrade(saved);
            Check(catalogOptions.Select((key, i) => Read(saved, key).Equals(Enabled(i))).All(x => x),
                $"两个目录的浏览方式和排序独立保留 {mask}");
        }
        foreach (var advance in new[] { false, true })
        {
            var legacy = Activator.CreateInstance(T("Settings"))!;
            Write(legacy, "Version", 2);
            Write(legacy, "Advance", advance);
            Write(legacy, "SelectOptions", !advance);
            Write(legacy, "Fare", 1);
            Write(legacy, "Flight", false);
            Write(legacy, "Teleport", false);
            Upgrade(legacy);
            Check(Read(legacy, "Version") is int v && v >= 3 &&
                Read(legacy, "Advance").Equals(advance) && Read(legacy, "SelectOptions").Equals(advance),
                $"旧版自动选择继承原对话状态 {advance}");
            Check(catalogOptions.All(key => Read(legacy, key) is false), "旧配置默认分页和按等级排序");
            Check(Read(legacy, "StartOnAccept") is true, "旧配置默认在接取后连续执行");
            Check(Read(legacy, "SkipOnAccept") is false && Read(legacy, "AdvanceOnAccept") is true, "旧版升级默认正常翻页，不强开跳过");
            Check(Read(legacy, "SkipDialogue") is false && Read(legacy, "SkipCutscenes") is false &&
                Read(legacy, "Fare") is 1 && Read(legacy, "Teleport") is false && Read(legacy, "Flight") is false,
                "旧版不自动开启跳过，原费用和飞行偏好不变");
            Check(Read(legacy, "AutoPayFares") is true, "旧版保留自动付费默认，费用策略不变");
            Check(Read(legacy, "RecoverHudInput") is true, "旧配置默认检查原生界面残留");
            Write(legacy, "RecoverHudInput", false);
            Check(Read(legacy, "AutoHandleScenes") is true && Read(legacy, "KeepRunningWhenHidden") is true,
                "旧版缺少新配置时默认处理剧情，关闭窗口继续执行");
            Check(Read(legacy, "FreeAdvance") is false && Read(legacy, "FreeChoices") is false,
                "旧配置不替玩家接管任务外的日常对话");
            Check(Read(legacy, "ReadingSpeed") is 8, "旧配置未指定阅读速度时默认每秒八字");
            Write(legacy, "FreeAdvance", !advance);
            Write(legacy, "FreeChoices", advance);
            Write(legacy, "AutoHandleScenes", false);
            Check(Read(legacy, "PluginStopOnly") is false, "默认沿用关窗设置，WASD 只暂让移动");
            Write(legacy, "PluginStopOnly", true);
            Write(legacy, "KeepRunningWhenHidden", false);
            Check(Read(legacy, "ContinueChain") is true, "连续执行默认接取后续");
            Check(Read(legacy, "FollowManualHandIns") is true, "待命时交付默认接续同系列");
            Check(Read(legacy, "AutoEncounter") is true && Read(legacy, "AutoFieldCombat") is true &&
                Read(legacy, "RestoreRotation") is true, "未保存过的三个野外战斗选项默认开启");
            Write(legacy, "AutoEncounter", false);
            Write(legacy, "AutoFieldCombat", advance);
            Write(legacy, "RestoreRotation", !advance);
            Write(legacy, "FollowManualHandIns", false);
            Write(legacy, "ContinueChain", false);
            Write(legacy, "StartOnAccept", false);
            Write(legacy, "SkipOnAccept", true);
            Write(legacy, "AdvanceOnAccept", false);
            Write(legacy, "AutoPayFares", false);
            Write(legacy, "SelectOptions", !advance);
            Write(legacy, "SkipDialogue", !advance);
            Write(legacy, "SkipCutscenes", advance);
            Write(legacy, "AnswerStyle", 2);
            Upgrade(legacy);
            var updated = Copy(legacy);
            Upgrade(updated);
            Check(Read(updated, "AutoHandleScenes") is false && Read(updated, "KeepRunningWhenHidden") is false,
                "关闭自动处理或关窗继续后升级仍保留");
            Check(Read(updated, "PluginStopOnly") is true && Read(updated, "KeepRunningWhenHidden") is false,
                "仅从插件停止独立保留原关窗偏好");
            Check(Read(updated, "AutoEncounter") is false && Read(updated, "AutoFieldCombat").Equals(advance) &&
                Read(updated, "RestoreRotation").Equals(!advance), "野外三个开关可独立保存");
            Check(Read(updated, "FollowManualHandIns") is false, "保留待命时交付的开关");
            Check(Read(updated, "RecoverHudInput") is false, "保留独立关闭界面恢复的选择");
            Check(Read(updated, "ContinueChain") is false, "后续任务开关可单独关闭并保留");
            Check(Read(updated, "StartOnAccept") is false, "关闭接取后启动后升级与复制仍保留");
            Check(Read(updated, "SkipOnAccept") is true && Read(updated, "AdvanceOnAccept") is false, "接取时跳过与正常推进独立保存");
            Check(Read(updated, "SelectOptions").Equals(!advance) && Read(updated, "Advance").Equals(advance) &&
                Read(updated, "SkipDialogue").Equals(!advance) && Read(updated, "SkipCutscenes").Equals(advance) &&
                Read(updated, "AnswerStyle") is 2 && Read(updated, "AutoPayFares") is false, "新版各对话开关与偏好独立持久化");
            Check(Read(updated, "FreeAdvance").Equals(!advance) && Read(updated, "FreeChoices").Equals(advance) &&
                Read(updated, "FreeEnabled") is true, "日常翻页与剧情选项可独立开启并保存");
            Write(updated, "AnswerStyle", advance ? 3 : -1);
            Upgrade(updated);
            Check(Read(updated, "AnswerStyle") is 0 && Read(legacy, "AnswerStyle") is 2,
                "回复偏好越界回退，不修改原对象");
        }
        Upgrade(options);
        foreach (var (speed, expected) in new[] { (int.MinValue, 2), (2, 2), (13, 13), (30, 30), (int.MaxValue, 30) })
        {
            var reading = Copy(options);
            Write(reading, "ReadingSpeed", speed);
            Upgrade(reading);
            Check(Read(Copy(reading), "ReadingSpeed").Equals(expected) && Read(options, "ReadingSpeed") is 8,
                $"阅读速度按范围修正并独立保存 {speed}");
        }
        Check(Read(options, "StartOnAccept") is true && Read(options, "SkipOnAccept") is false,
            "默认自动开始真正新接到的任务，剧情跳过独立控制");
        var mount = Copy(options);
        Check(Read(mount, "MountId") is 0u && Read(mount, "UseRoulette") is false, "默认跟随导航坐骑");
        Write(mount, "UseRoulette", true);
        Upgrade(mount);
        Check(Read(mount, "UseRoulette") is true && Read(mount, "MountId") is 0u, "随机坐骑独立保存");
        Write(mount, "MountId", 236u);
        Upgrade(mount);
        Check(Read(mount, "MountId") is 236u && Read(mount, "UseRoulette") is false &&
            Read(options, "MountId") is 0u, "指定坐骑优先于随机坐骑，独立于原配置");
        var ctx = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.DisplaySize = new(3440, 1080);
            io.DeltaTime = 1f/60;
            io.IniFilename = null;
            io.Fonts.AddFontDefault();
            io.Fonts.Build();
            var centers = new Vector2[3];
            var popup = false;
            var close = false;
            bool Frame(bool another = false)
            {
                gate.SetValue(null, another);
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new(5, 5));
                ImGui.SetNextWindowSize(new(3430, 520));
                ImGui.Begin("Wayfinder Test");
                try
                {
                    ImGui.BeginChild("journal", new(450, 300), true);
                    ImGui.BeginChild("inner", new(300, 200));
                    ImGui.Button("hold", new(220, 120));
                    ImGui.EndChild();
                    ImGui.EndChild();
                    for (int i=0; i<3; i++)
                    {
                        if (i > 0) ImGui.SameLine();
                        button.Invoke(plugin, [modes.GetValue(i), 1100f, ImGui.GetFontSize()]);
                        centers[i] = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * .5f;
                    }
                    ImGui.SetNextWindowPos(new(40, 700), ImGuiCond.Always);
                    popup = ImGui.BeginPopup("##pickQuest");
                    if (popup)
                    {
                        ImGui.Dummy(new(180, 120));
                        if (close) ImGui.CloseCurrentPopup();
                        ImGui.EndPopup();
                    }
                    finish();
                    return (bool)gate.GetValue(null)!;
                }
                finally { ImGui.End(); ImGui.EndFrame(); }
            }
            io.AddMousePosEvent(90,90);
            Frame(); Frame();
            Check(Frame() && io.WantCaptureMouse, "列表及嵌套控件");
            io.AddMouseButtonEvent(0, true); Frame();
            io.AddMousePosEvent(2050, 840); Frame();
            Check(Frame(), "拖出窗口后的按住阶段");
            io.AddMouseButtonEvent(0, false); Frame(); Frame();
            Check(!Frame() && Frame(true), "窗口之外和其他插件");
            io.AddMousePosEvent(2400, 470); Frame();
            Check(Frame(), "空白区域");
            foreach (int i in new[] { 0, 1, 2 })
            {
                io.AddMousePosEvent(centers[i].X, centers[i].Y); Frame(); Frame();
                Check(Frame(), "按钮覆盖 "+i);
                io.AddMouseButtonEvent(0,true); Frame();
                io.AddMouseButtonEvent(0,false); Frame();
                Check(popup, "未选任务时打开选择器 "+i);
                io.AddMousePosEvent(120,760); Frame(); Frame();
                Check(Frame() && popup, "面板外的下拉列表 "+i);
                Check(T("Expedition").GetProperty("Active",all)!.GetValue(expedition) is false, "不可自动执行 "+i);
                close = true; Frame(); close = false; Frame(); Frame();
            }
            // Exercise the complete window. Real clicks must change the
            // visible page, rather than merely modifying a private enum.
            Set("saveIssue", ""); Set("mountFilter", ""); Set("hint", ""); Set("lastEvent", "");
            Set("places", new Dictionary<ushort,string>());
            // Use populated catalogues too. Loading text alone does not
            // exercise filters, summaries or the scrollable result rows.
            var book = Activator.CreateInstance(T("QuestCatalog"))!;
            var sample = Array.CreateInstance(T("CatalogQuest"), 2);
            for (int i = 0; i < 2; i++)
                sample.SetValue(Activator.CreateInstance(T("CatalogQuest"), all, null,
                    [(uint)(66101 + i), i == 0 ? "本地样例" : "跨区样例", (ushort)(41 + i), 15, 1000000u,
                    "发放人", Vector3.One, i == 1, false, false, i == 0, "", "支线任务"], null), i);
            Write(book, "Rows", sample);
            Write(book, "Ready", true);
            Write(book, "Version", 1);
            Set("catalog", book);
            Set("catalogOwner", 5UL);
            Set("catalogArea", (ushort)41);
            var filters = T("Plugin").GetNestedType("CatalogFilter", BindingFlags.NonPublic)!;
            Set("allView", Activator.CreateInstance(filters)!);
            Set("mapView", Activator.CreateInstance(filters)!);
            Set("places", new Dictionary<ushort,string> { [41] = "本地地图", [42] = "异地地图" });
            var draw = T("Plugin").GetMethod("Draw", all)!.CreateDelegate<Action>(plugin);
            var command = T("Plugin").GetMethod("Command", all)!.CreateDelegate<Action<string,string>>(plugin);
            var context = ImGui.GetCurrentContext();
            const string title = "###Wayfinder.Main";
            const string recordTitle = "###Wayfinder.Records";
            var guideType = assembly.GetType("LocalToolkit.Styling.StarterGuide", true)!;
            var stepType = guideType.GetNestedType("Step", all)!;
            var steps = Array.CreateInstance(stepType, 1);
            steps.SetValue(Activator.CreateInstance(stepType, all, null, ["第一步", "模拟教程正文", "提示"], null), 0);
            var guide = Activator.CreateInstance(guideType, all, null, ["/wf", "使用说明测试", steps], null)!;
            Set("guide", guide);
            var contents = T("Plugin").GetMethod("Contents", all)!.CreateDelegate<Action<float>>(plugin);
            string Labels(float width)
            {
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new(1300,50));
                ImGui.SetNextWindowSize(new(width,790));
                ImGui.Begin("Offline page text");
                try
                {
                    ImGuiP.LogToBuffer(0);
                    try
                    {
                        contents(ImGui.GetFontSize());
                        return System.Text.Encoding.UTF8.GetString(context.LogBuffer.Buf.AsSpan());
                    }
                    finally { ImGui.LogFinish(); }
                }
                finally { ImGui.End(); ImGui.EndFrame(); }
            }
            ImGuiWindowPtr Render(float width, float height = 790)
            {
                gate.SetValue(null, false);
                ImGui.NewFrame();
                try
                {
                    if (ImGuiP.FindWindowByName(title).Handle != null)
                    {
                        ImGui.SetWindowPos(title, new Vector2(15, 15), ImGuiCond.Always);
                        ImGui.SetWindowSize(title, new Vector2(width, height), ImGuiCond.Always);
                    }
                    var stacks = (context.StyleVarStack.Size, context.ColorStack.Size);
                    draw();
                    if (stacks != (context.StyleVarStack.Size, context.ColorStack.Size))
                        throw new Exception("切换页面后样式栈泄漏");
                    return ImGuiP.FindWindowByName(title);
                }
                finally { ImGui.EndFrame(); }
            }

            command("/wf", "");
            io.AddMousePosEvent(-100,-100);
            Render(840);
            var pageCount = ((Array)T("Plugin").GetField("Pages", all)!.GetValue(null)!).Length;
            foreach (var width in new[] { 840f, 350f })
            {
                var wide = width > 600;
                Render(width);
                var root = Render(width);
                Check(root.Handle != null && root.Active && !root.Hidden &&
                    root.DC.ChildWindows.Size == (wide ? 2 : 1), "任务视图宽窄布局 " + width);
                var em = ImGui.GetFontSize();
                var pad = Math.Clamp(width * .027f, em * .7f, em * 1.7f);
                var rail = MathF.Round(Math.Clamp(width * .198f, em * 12.8f, em * 15.8f));
                if (wide)
                {
                    var list = root.DC.ChildWindows[0];
                    var details = root.DC.ChildWindows[1];
                    var inset = Math.Clamp((width - rail) * .027f, em * .7f, em * 1.7f);
                    Check((list.Flags & details.Flags & ImGuiWindowFlags.NoBackground) != 0 &&
                        list.Pos.Y == details.Pos.Y && list.Size.Y == details.Size.Y &&
                        Math.Abs(list.Pos.X + list.Size.X - details.Pos.X) <= 1,
                        "同一任务面板用分隔线衔接两个滚动区域");
                    Check(Math.Abs(list.Pos.X - root.Pos.X - rail - inset) <= 1 &&
                        Math.Abs(details.Pos.X + details.Size.X - root.Pos.X - width + inset) <= 2 &&
                        Math.Abs(list.Pos.Y - root.Pos.Y - 7.02f * em) <= 1, "侧栏和双行标题保留一致边距");
                    var waves = 0;
                    var fades = new HashSet<uint>();
                    foreach (var v in root.DrawList.VtxBuffer.AsSpan())
                    {
                        if (v.Col == 0xD6FFAABF) ++waves;
                        if ((v.Col & 0x00ffffff) == 0x00ffaabf && (v.Col >> 24) is >0 and <210)
                            fades.Add(v.Col >> 24);
                    }
                    Check(waves >= 40 * 5 && fades.Count >= 12, "页标题波纹直接以不同顶点透明度平滑渐入");
                }
                Vector2 Tab(int index)
                {
                    if (!wide)
                        return root.Pos + new Vector2(pad + (index + .5f) * (root.Size.X - pad * 2) / pageCount,
                            (2.55f + 1.07f) * em);
                    var brand = Math.Clamp(root.Size.Y * .117f, 2.6f * em, 5.3f * em);
                    var section = Math.Min(root.Size.Y * .046f, 2.14f * em);
                    var slot = Math.Min(3.42f * em, (root.Size.Y - brand - 2 * section - 5.35f * em) / pageCount);
                    return root.Pos + new Vector2(rail * .5f,
                        brand + .13f * em + section * (index >= 3 ? 2 : 1) + slot * (index + .5f));
                }
                foreach (var (index, name, marker) in new[]
                    { (1,"All","任务完成情况"), (2,"Map","自动完成当前地图所有任务"),
                        (3,"Settings","自动跳过所有对话"), (4,"Manual","已接任务支持按搜索结果批量执行"),
                        (0,"Quests","下一步") })
                {
                    var point = Tab(index);
                    io.AddMousePosEvent(point.X, point.Y); Render(width); Render(width);
                    Check(gate.GetValue(null) is true && io.WantCaptureMouse, $"页签不穿透 {name} {width}");
                    io.AddMouseButtonEvent(0,true); Render(width);
                    io.AddMouseButtonEvent(0,false); Render(width);
                    root = Render(width);
                    var lastText = Labels(width);
                    Check(Get("page").ToString() == name && lastText.Contains(marker),
                        $"页签切换后实际画出指定内容 {name} {width}");
                    if (name == "All" || name == "Map")
                        Check(lastText.Contains("本地样例") && lastText.Contains("跨区样例") == (name == "All") &&
                            lastText.Contains(name == "Map" ? "0 / 1" : "1 / 2"), $"完成率和地图范围 {name} {width}");
                    if (name == "Settings")
                        Check(lastText.Contains("推荐预设") && lastText.Contains("野外战斗循环") &&
                            lastText.Contains("过场或界面隐藏时自动处理") && lastText.Contains("关窗只隐藏") &&
                            lastText.Contains("手动移动时暂时让出控制") && lastText.Contains("/wf stop") &&
                            lastText.Contains("暂时跳过发光武器任务") && lastText.Contains("点击「停止执行」") &&
                            !lastText.Contains("关闭窗口后继续执行") &&
                            lastText.Contains("接取任务后立刻开始做接取的任务") &&
                            lastText.Contains("接取任务后自动跳过一切") && lastText.Contains("自动进行接取阶段的剧情") && lastText.Contains("回复偏好") &&
                            lastText.Contains("自动进行对话") && lastText.Contains("自动跳过所有动画 CG") &&
                            lastText.Contains("自动翻页阅读速度") && lastText.Contains("20 字") && lastText.Contains("40 字") &&
                            lastText.Contains("自动对话翻页") && lastText.Contains("自动选择对话选项") &&
                            lastText.Contains("自动选择选项") && lastText.Contains("传送与换区") &&
                            lastText.Contains("自动处理寻路途中遭遇的敌人") && lastText.Contains("自动完成野外战斗任务") &&
                            lastText.Contains("战斗结束后恢复原有循环设置") && lastText.Contains("坐骑与飞行") &&
                            lastText.Contains("自动恢复热键栏和界面输入"), $"设置页两组控件均可见 {width}");
                    if (name == "Manual")
                    {
                        Check(lastText.Contains("优先使用 SPARROW") && lastText.Contains("适合的路段可改用探路者") &&
                            lastText.Contains("委托探路者跨区需允许传送和付费且未组队") && lastText.Contains("跨区结合游戏交通") &&
                            lastText.Contains("手动取消时不切换导航"), $"功能介绍提供导航和停止指引 {width}");
                        command("/wf", "guide");
                        Check(Get("manualTab") is 1 && Get("page").ToString()=="Manual" &&
                            Labels(width).Contains("模拟教程正文"), $"手动重看新手教程 {width}");
                        Set("manualTab", 2);
                        Check(Labels(width).Contains("执行记录小窗"), $"更新历史可查看 {width}");
                        Set("manualTab", 3);
                        var thanks=Labels(width);
                        Check(thanks.Contains("肥肥皇帝") && thanks.Contains("查看探路者接口文档") &&
                            !thanks.Contains("DACT") && !thanks.Contains("Daily Routines"),
                            $"致谢和推荐分开 {width}");
                        Set("manualTab", 4);
                        var recommendations=Labels(width);
                        Check(recommendations.Contains("DACT") && recommendations.Contains("FFUI") &&
                            recommendations.Contains("WAYFINDER") && recommendations.Contains("AETHER GHOST") &&
                            recommendations.Contains("DREDGEN") && recommendations.Contains("SPARROW") &&
                            recommendations.Contains("Daily Routines") && !recommendations.Contains("快雀"),
                            $"推荐页包含系列插件和 DR 公告 {width}");
                        command("/wf","help");
                        Check(Get("manualTab") is 0, $"使用说明回到功能介绍 {width}");
                    }
                    if (name == "Quests")
                    {
                        Check(lastText.Contains("自动完成列表内所有任务"), $"列表批量执行入口 {width}");
                        Set("selected", Activator.CreateInstance(T("QuestEntry"), all, null, [10u, "目标", (byte)1], null)!);
                        Set("navigationHint", "缺少导航插件模拟提示");
                        Check(Labels(width).Contains("缺少导航插件模拟提示"), $"任务页显示本次目标的缺失提示 {width}");
                        Set("selected", null!);
                        Check(!Labels(width).Contains("缺少导航插件模拟提示"), $"未选任务时不显示旧提示 {width}");
                        Set("navigationHint", null!);
                    }
                    var panes = root.DC.ChildWindows;
                    Check(panes.Size == (wide && name == "Quests" ? 2 : 1) &&
                        (wide ? panes[0].Pos.X >= root.Pos.X + rail : panes[0].Pos.Y > point.Y) && panes[0].Pos.X >= root.Pos.X &&
                        panes[panes.Size - 1].Pos.X + panes[panes.Size - 1].Size.X <= root.Pos.X + root.Size.X + 1,
                        $"页面未溢出或遮盖导航 {name} {width}");
                    io.AddMousePosEvent(panes[0].Pos.X + 12, panes[0].Pos.Y + 15);
                    Render(width); Render(width);
                    Check(gate.GetValue(null) is true && io.WantCaptureMouse, $"内容区不穿透 {name} {width}");
                    Check(T("Expedition").GetProperty("Active", all)!.GetValue(expedition) is false,
                        $"页面切换不触发自动操作 {name} {width}");
                }
                io.AddMousePosEvent(2400,900); Render(width); Render(width);
                Check(gate.GetValue(null) is false, $"窗外正常交还鼠标 {width}");
                var quickButton = root.Pos + (wide ? new Vector2(rail * .5f, root.Size.Y - em * 3.92f) :
                    new Vector2(root.Size.X - pad - 2.89f * em, 1.275f * em));
                io.AddMousePosEvent(quickButton.X, quickButton.Y); Render(width); Render(width);
                io.AddMouseButtonEvent(0,true); Render(width);
                io.AddMouseButtonEvent(0,false); Render(width);
                Check(Get("recordsOpen") is true && Get("page").ToString()=="Quests" &&
                    ImGuiP.FindWindowByName(recordTitle).Active, $"侧栏或紧凑顶栏打开独立执行记录 {width}");
                command("/wf","quick"); Render(width);
                Check(Get("recordsOpen") is false && Get("open") is true, $"独立关闭记录时任务面板保持可用 {width}");
            }

            var pixel = T("Plugin").GetMethod("Pixel", all)!.CreateDelegate<Func<Vector2,Vector2>>();
            Check(pixel(new(31.45f, 22.78f)) == new Vector2(31, 23) &&
                pixel(new(-.76f, .23f)) == new Vector2(-1, 0), "自绘标题按屏幕像素对齐");
            Render(840);
            var topWindow = Render(840);
            Check((topWindow.Flags & ImGuiWindowFlags.NoTitleBar) != 0, "主窗口没有重叠的系统标题栏");
            void TopClick(float offset)
            {
                var em = ImGui.GetFontSize();
                var rail = MathF.Round(Math.Clamp(topWindow.Size.X * .198f, em * 12.8f, em * 15.8f));
                var pad = Math.Clamp((topWindow.Size.X - rail) * .027f, em * .7f, em * 1.7f);
                var target = topWindow.Pos + new Vector2(topWindow.Size.X - pad, 0) +
                    new Vector2(-offset, 1.725f) * em;
                io.AddMousePosEvent(target.X, target.Y); Render(840); Render(840);
                io.AddMouseButtonEvent(0,true); Render(840);
                io.AddMouseButtonEvent(0,false); Render(840);
            }
            TopClick(12);
            io.AddInputCharacter('7'); Render(840);
            Check(Get("filter") as string == "7", "顶栏搜索直接筛选已接任务");
            TopClick(4.105f);
            Check(Get("page").ToString() == "Settings", "顶栏快捷打开设置");
            TopClick(6.655f);
            Check(Get("recordsOpen") is true && Get("page").ToString() == "Settings", "记录小窗不替换主窗口页面");
            Render(840);
            var records = ImGuiP.FindWindowByName(recordTitle);
            Check(records.Handle!=null && records.Active && records.DC.ChildWindows.Size==1, "记录作为独立窗口绘制");
            command("/wf","hide"); Render(840);
            Check(!topWindow.Active && records.Active && Get("recordsOpen") is true, "主窗隐藏仍显示记录");
            var recordPane=records.DC.ChildWindows[0];
            io.AddMousePosEvent(recordPane.Pos.X+10,recordPane.Pos.Y+10);
            Render(840);Render(840);
            Check(gate.GetValue(null) is true && io.WantCaptureMouse, "独立记录区域阻止鼠标穿透");
            void ClickRecords()
            {
                var em=ImGui.GetFontSize();
                var p=records.Pos+new Vector2(records.Size.X-2.7f*em,records.TitleBarHeight()+.66f*em+ImGui.GetFrameHeight()*.5f);
                io.AddMousePosEvent(p.X,p.Y); Render(840); Render(840);
                io.AddMouseButtonEvent(0,true); Render(840);
                io.AddMouseButtonEvent(0,false); Render(840); Render(840);
            }
            var storedPos = records.Pos;
            var storedSize = records.Size;
            ClickRecords();
            Check(Get("recordsExpanded") is true && records.Pos==ImGui.GetMainViewport().WorkPos &&
                records.Size==ImGui.GetMainViewport().WorkSize, "执行记录窗口铺满游戏可用区域");
            var listArea=records.DC.ChildWindows[0];
            Check(listArea.Size.X>records.Size.X-2*ImGui.GetFontSize() &&
                listArea.Size.Y>records.Size.Y-6*ImGui.GetFontSize(), "执行记录列表使用全部剩余宽高");
            ClickRecords();
            Check(Get("recordsExpanded") is false && storedPos==records.Pos && storedSize==records.Size, "还原记录窗口尺寸和位置");
            command("/wf","records"); command("/wf","settings"); Render(840);
            Check(Get("recordsOpen") is false && !records.Active && topWindow.Active, "命令可独立关闭记录小窗");
            TopClick(12);
            io.AddInputCharacter('2'); Render(840);
            Check(Get("page").ToString() == "All" && filters.GetField("Text", all)!.GetValue(Get("allView")) as string == "2" &&
                Get("filter") as string == "7", "在设置页输入转到全部任务检索，保留已接搜索词");
            TopClick(4.105f);
            Set("filter", "");
            Set("allView", Activator.CreateInstance(filters)!);
            command("/wf", "");
            var config = (ConfigStore)DispatchProxy.Create(T("Plugin").GetField("pi", all)!.FieldType, typeof(ConfigStore));
            Set("pi", config);
            {
                var drawPrice = T("Plugin").GetMethod("DeliveryPriceField", all)!.CreateDelegate<Action<float>>(plugin);
                var original = Get("options");
                var testOptions = Copy(original);
                Write(testOptions, "DeliveryPriceCap", 600);
                Write(testOptions, "AutoBuyDelivery", true);
                Set("options", testOptions);
                void PriceFrame()
                {
                    ImGui.NewFrame();
                    ImGui.SetNextWindowPos(new(10, 10));
                    ImGui.SetNextWindowSize(new(550, 220));
                    ImGui.Begin("Price field", ImGuiWindowFlags.NoTitleBar);
                    drawPrice(ImGui.GetFontSize());
                    ImGui.End();
                    ImGui.Render();
                }
                void ClickPrice(bool inside)
                {
                    io.AddMousePosEvent(35, inside ? 25 : 130); PriceFrame(); PriceFrame();
                    io.AddMouseButtonEvent(0, true); PriceFrame();
                    io.AddMouseButtonEvent(0, false); PriceFrame();
                }
                void PriceKey(ImGuiKey key)
                {
                    io.AddKeyEvent(key, true); PriceFrame();
                    io.AddKeyEvent(key, false); PriceFrame();
                }
                void TypePrice(string value)
                {
                    foreach (char ch in value) { io.AddInputCharacter(ch); PriceFrame(); }
                }
                PriceFrame(); PriceFrame();
                ClickPrice(true); TypePrice("10000");
                Check(config.Saves == 0 && Read(Get("options"), "DeliveryPriceCap") is 600 &&
                    Get("deliveryPriceDraft") as string == "10000", "逐位输入只更新草稿，不写配置");
                PriceKey(ImGuiKey.Enter); ClickPrice(false);
                Check(config.Saves == 1 && Read(Get("options"), "DeliveryPriceCap") is 10000, "回车保存一次，移开焦点不重复保存");
                ClickPrice(true); PriceKey(ImGuiKey.Backspace);
                Check(config.Saves == 1 && Read(Get("options"), "AutoBuyDelivery") is true, "临时清空不关闭采购");
                TypePrice("4500"); ClickPrice(false);
                Check(config.Saves == 2 && Read(Get("options"), "DeliveryPriceCap") is 4500 &&
                    Read(Get("options"), "AutoBuyDelivery") is true, "移开焦点提交一次，保留采购开关");
                ClickPrice(true); TypePrice("0"); PriceKey(ImGuiKey.Escape); ClickPrice(false);
                ClickPrice(true); PriceKey(ImGuiKey.Backspace); ClickPrice(false);
                ClickPrice(true); TypePrice("4500"); ClickPrice(false);
                Check(config.Saves == 2 && Read(Get("options"), "AutoBuyDelivery") is true, "取消、留空或原价不保存");
                ClickPrice(true); TypePrice("0"); PriceKey(ImGuiKey.KeypadEnter);
                Check(config.Saves == 3 && Read(Get("options"), "DeliveryPriceCap") is 0 &&
                    Read(Get("options"), "AutoBuyDelivery") is false, "小键盘回车确认零价后才关闭采购");
                Set("options", original);
                config.Saved = null;
            }
            var large = Array.CreateInstance(T("CatalogQuest"), 2304);
            for (int i = 0; i < large.Length; ++i)
                large.SetValue(Activator.CreateInstance(T("CatalogQuest"), all, null,
                    [(uint)(67000 + i), $"任务{i:D4}", (ushort)(i < 2048 ? 41 : 42), 1 + i % 30, 1000000u,
                     i % 3 == 0 ? "发布甲" : "发布乙", Vector3.One, i % 4 == 2, i % 4 == 1, false, i % 4 == 0,
                     "", i % 8 < 4 ? "支线任务" : "职业任务"], null), large.Length - 1 - i);
            Write(book, "Rows", large);
            Write(book, "Version", 2);
            io.AddMousePosEvent(-100, -100);
            foreach (var name in new[] { "All", "Map" })
            {
                Set("page", Enum.Parse(Get("page").GetType(), name));
                var view = Get(name == "All" ? "allView" : "mapView");
                int Field(string key) => (int)filters.GetField(key, all)!.GetValue(view)!;
                void Update(string key, object value) => filters.GetField(key, all)!.SetValue(view, value);
                int count = name == "All" ? large.Length : 2048;
                var byId = Enumerable.Range(0, count).ToArray();
                var byLevel = byId.OrderBy(i => i % 30).ThenBy(i => i).ToArray();
                var id = T("CatalogQuest").GetProperty("Id", all)!;
                int[] Visible() => ((Array)filters.GetField("Visible", all)!.GetValue(view)!).Cast<object>()
                    .Select(q => (int)(uint)id.GetValue(q)! - 67000).ToArray();
                ImGuiWindowPtr Pane(float w = 840, float h = 790) => Render(w, h).DC.ChildWindows[0];
                void Choose(string tag, string choice)
                {
                    ImGuiP.ActivateItem(Pane().GetID(tag));
                    Pane(); Pane();
                    Check(context.OpenPopupStack.Size == 1, $"{name} 打开 {tag}");
                    ImGuiWindowPtr menu = context.OpenPopupStack[0].Window;
                    ImGuiP.ActivateItem(menu.GetID(choice));
                    Pane(); Pane();
                    Check(context.OpenPopupStack.Size == 0 && config.Saved == Get("options"), $"{name} 保存 {choice}");
                }
                int small = 0;
                foreach (var (width, height) in new[] { (312, 312), (350, 540), (840, 790) })
                {
                    Pane(width, height);
                    var frame = Pane(width, height);
                    var rows = frame.DC.ChildWindows[0];
                    Check(!frame.ScrollbarY && !rows.ScrollbarY && rows.ScrollMax.Y == 0 &&
                        rows.DC.CursorMaxPos.Y <= rows.ClipRect.Max.Y + 1 && rows.Scroll.Y == 0,
                        $"{name} 分页不截断 {width} {rows.ScrollMax.Y} {rows.DC.CursorMaxPos.Y - rows.ClipRect.Max.Y}");
                    Check(Field("PerPage") > small, $"{name} 随窗口调整容量 {width}");
                    small = Field("PerPage");
                }
                Check(Visible().SequenceEqual(byLevel), $"{name} 全目录按等级、同级按编号");
                var pane = Pane();
                ImGuiP.ActivateItem(pane.GetID("下一页"));
                Pane();
                Check(Field("Page") == 1, $"{name} 下一页可操作");
                ImGuiP.ActivateItem(pane.GetID("上一页"));
                Pane();
                Check(Field("Page") == 0, $"{name} 上一页可操作");
                Update("Page", -1);
                Pane();
                Check(Field("Page") == 0, $"{name} 页码下限");
                Update("Page", int.MaxValue);
                Pane();
                Check(Field("Page") == (count - 1) / Field("PerPage"), $"{name} 页码上限");
                Choose("##order", "按任务编号");
                Check(Field("Page") == 0 && Read(Get("options"), name + "SortById") is true &&
                    Visible().SequenceEqual(byId), $"{name} 按编号排序并回到首页");
                Update("Page", 1);
                Choose("##display", "连续滚动");
                var other = name == "Map" ? "All" : "Map";
                Check(Read(Get("options"), name + "Scroll") is true && Read(Get("options"), other + "Scroll") is false &&
                    Read(Get("options"), other + "SortById") is false && Field("Page") == 0 && Field("PerPage") == 0,
                    $"{name} 连续滚动取消分页，另一目录设置不变");
                var scroll = Pane().DC.ChildWindows[0];
                Check(scroll.ScrollbarY && scroll.ScrollMax.Y > count * 25 && scroll.Scroll.Y == 0,
                    $"{name} 数千条任务可滚动");
                io.AddMousePosEvent(scroll.Pos.X + 14, scroll.Pos.Y + 20); Pane(); Pane();
                io.AddMouseWheelEvent(0, -1); Pane(); Pane();
                Check(scroll.Scroll.Y > 0, $"{name} 鼠标滚轮滚动");
                ImGuiP.SetScrollY(scroll, scroll.ScrollMax.Y);
                Pane(); Pane();
                Check(Math.Abs(scroll.Scroll.Y - scroll.ScrollMax.Y) <= 1 && Field("Page") == 0 &&
                    scroll.DC.CursorMaxPos.Y <= scroll.ClipRect.Max.Y + 1, $"{name} 滚动到最后一项");
                // Hover the final selectable, checking its actual ImGui ID instead of just scroll range.
                var pitch = scroll.ContentSize.Y / count;
                // In these bindings PushID(int) uses the pointer-sized overload.
                var last = ImGuiP.ImHashStr("###entry", scroll.GetID((void*)(67000 + count - 1)));
                io.AddMousePosEvent(scroll.Pos.X + scroll.Size.X * .65f,
                    scroll.DC.CursorMaxPos.Y - pitch + ImGui.GetFontSize() * .5f);
                Pane(); Pane();
                Check(context.HoveredId == last, $"{name} 实际可指向末条 {count - 1} {context.HoveredId} {last} {pitch}");
                io.AddMousePosEvent(-100, -100);
                Choose("##order", "按等级");
                Check(Visible().SequenceEqual(byLevel) && scroll.Scroll.Y == 0, $"{name} 重新按等级时回到顶部");
                Update("Text", " 发布甲 "); Update("Group", "职业任务"); Update("Status", 2); Update("Dirty", true);
                Pane();
                Check(Visible().SequenceEqual(byLevel.Where(i => i % 3 == 0 && i % 8 == 4)),
                    $"{name} 等级排序下可接、分类、发放人组合筛选");
                Choose("##order", "按任务编号");
                Check(Visible().SequenceEqual(byId.Where(i => i % 3 == 0 && i % 8 == 4)),
                    $"{name} 切换排序保留组合筛选");
                Update("Text", "67012"); Update("Dirty", true);
                var labels = Labels(840);
                Check(Visible().SequenceEqual([12]) && labels.Contains("任务0012") &&
                    !labels.Contains("上一页") && !labels.Contains("下一页"), $"{name} 编号搜索，滚动时无翻页按钮");
                Choose("##display", "分页浏览");
                labels = Labels(840);
                Check(labels.Contains("上一页") && labels.Contains("下一页") && Field("PerPage") > 0 &&
                    Visible().SequenceEqual([12]), $"{name} 回到分页保留筛选和排序");
                Update("Text", "异地地图"); Update("Group", ""); Update("Status", 0); Update("Dirty", true);
                Pane();
                Check(Visible().SequenceEqual(byId.Where(i => i >= 2048)), $"{name} 搜索地图不跨目录");
                Update("Text", "不存在"); Update("Page", 2); Update("Dirty", true);
                Check(Labels(840).Contains("没有符合条件的任务") && Field("Page") == 0 &&
                    Visible().Length == 0, $"{name} 空结果回到首页");
                Update("Text", ""); Update("Dirty", true);
                Choose("##order", "按等级");
                Check(Visible().SequenceEqual(byLevel) && !Pane().DC.ChildWindows[0].ScrollbarY,
                    $"{name} 恢复分页等级排序");
            }
            command("/wf", "");
            foreach (var alias in new[] { "hide", "隐藏" })
            {
                command("/wf", alias);
                Check(Get("open") is false, "命令隐藏 " + alias);
                command("/wf", "");
                Check(Get("open") is true, "命令重新打开 " + alias);
            }
            foreach (var alias in new[] { "settings", "config", "设置" })
            {
                command("/wf", alias);
                Render(840);
                Check(Get("page").ToString() == "Settings" && Get("filter") as string == "" &&
                    Get("open") is true, "命令直达独立设置，不改变任务搜索 " + alias);
                command("/wf", "");
                Check(Get("page").ToString() == "Quests", "普通命令返回任务视图");
            }
            var activeQuest = Activator.CreateInstance(T("QuestEntry"), all, null, [42u, "测试", (byte)1], null)!;
            T("Expedition").GetMethod("Start", all)!.Invoke(expedition,
                [activeQuest, 1UL, (ushort)132, modes.GetValue(0), 1000L, true]);
            var note=T("Plugin").GetMethod("Note", all)!.CreateDelegate<Action<string,uint?>>(plugin);
            for(int i=0;i<105;i++) note("步骤"+i, null);
            Check(((Queue<string>)Get("history")).Count==100, "记录小窗仅保留最近 100 条内存记录");
            command("/wf","records"); Render(840); Render(840);
            Check(records.Active && records.DC.ChildWindows[0].ScrollMax.Y>0 &&
                records.DC.ChildWindows[0].Pos.Y+records.DC.ChildWindows[0].Size.Y <
                records.Pos.Y+records.Size.Y-2.1f*ImGui.GetFontSize(), "记录独立滚动，停止栏固定在下方");
            command("/wf","records"); Render(840);
            Check(!records.Active && T("Expedition").GetProperty("Active",all)!.GetValue(expedition) is true,
                "关记录小窗不停止行程");
            command("/wf", "settings");
            Render(840);
            var saveColors = T("Plugin").GetMethod("SaveUiColors", all)!
                .CreateDelegate<Action<Dictionary<string, uint>>>(plugin);
            Dictionary<string, uint> palette = new()
            {
                ["0.Window"] = 0xA1234511, ["0.Rail"] = 0xB2678912, ["0.Header"] = 0xC325F213,
                ["0.Panel"] = 0xD45A5614, ["0.Title"] = 0xE5382615, ["0.Accent"] = 0xF6592716,
                ["0.Decoration"] = 0x47935017, ["0.Selected"] = 0x58995018, ["0.Border"] = 0x69980219,
            };
            static bool HasInk(ImGuiWindowPtr window, uint ink)
            {
                foreach (var v in window.DrawList.VtxBuffer.AsSpan())
                    if (v.Col == ink) return true;
                return false;
            }
            var defaultFrame = Render(840);
            Check(HasInk(defaultFrame, 0xF6050403) && HasInk(defaultFrame, 0x5713100E),
                "默认侧栏与顶栏使用黑灰底色");
            var prior = Get("options");
            saveColors(palette);
            Check(config.Saved == Get("options") && Colors(prior).Count == 0 &&
                !ReferenceEquals(Colors(Get("options")), palette) && Colors(Get("options")).Count == palette.Count &&
                T("Expedition").GetProperty("Active",all)!.GetValue(expedition) is true,
                "任务执行中保存自定义配色，新值独立持久化且任务继续");
            var coloredWindow = Render(840);
            foreach (var (key, ink) in palette)
                Check(HasInk(coloredWindow, ink) || HasInk(coloredWindow.DC.ChildWindows[0], ink),
                    "窗口实际呈现自定义颜色和透明度 " + key);
            saveColors([]);
            var resetWindow = Render(840);
            Check(HasInk(resetWindow, 0xF6050403) && !HasInk(resetWindow, palette["0.Rail"]) &&
                Colors(config.Saved!).Count == 0, "清除覆盖后恢复原主题并保存");
            var beforeSpeed = Get("options");
            var speedControl = Render(840).DC.ChildWindows[0].DC.CursorStartPos + new Vector2(8, .55f) * ImGui.GetFontSize();
            var speedSaves = config.Saves;
            int LiveSpeed() => (int)T("Plugin").GetProperty("LiveReadingSpeed", all)!.GetValue(plugin)!;
            io.AddMousePosEvent(speedControl.X, speedControl.Y); Render(840); Render(840);
            io.AddMouseButtonEvent(0, true); Render(840);
            for (int i = 0; i < 5; ++i)
            {
                io.AddMousePosEvent(speedControl.X - i * 6, speedControl.Y); Render(840);
            }
            Check(config.Saves == speedSaves && Read(Get("options"), "ReadingSpeed") is 8 && LiveSpeed() > 8,
                "拖动阅读速度立即预览，不保存中间值");
            io.AddMouseButtonEvent(0, false); Render(840); Render(840);
            Check(config.Saves == ++speedSaves && config.Saved == Get("options") &&
                Read(Get("options"), "ReadingSpeed") is > 8 and <= 30 &&
                Read(beforeSpeed, "ReadingSpeed") is 8 && T("Expedition").GetProperty("Active", all)!.GetValue(expedition) is true,
                "任务执行中可调整自动翻页阅读速度，保存新值且不中断行程");
            void TypeSpeed(string number)
            {
                io.AddMousePosEvent(speedControl.X, speedControl.Y); Render(840); Render(840);
                io.AddKeyEvent(ImGuiKey.ModCtrl, true); Render(840);
                io.AddMouseButtonEvent(0, true); Render(840);
                io.AddMouseButtonEvent(0, false); Render(840);
                io.AddKeyEvent(ImGuiKey.ModCtrl, false); Render(840);
                foreach (var c in number) { io.AddInputCharacter(c); Render(840); Render(840); }
            }
            TypeSpeed("23");
            Check(config.Saves == speedSaves && LiveSpeed() == 23, "阅读速度逐位输入只改变预览");
            io.AddKeyEvent(ImGuiKey.Enter, true); Render(840);
            io.AddKeyEvent(ImGuiKey.Enter, false); Render(840);
            Check(config.Saves == ++speedSaves && Read(Get("options"), "ReadingSpeed") is 23, "阅读速度回车只保存一次");
            TypeSpeed("17");
            io.AddKeyEvent(ImGuiKey.Escape, true); Render(840);
            io.AddKeyEvent(ImGuiKey.Escape, false); Render(840);
            Check(config.Saves == speedSaves && LiveSpeed() == 23, "取消调速恢复原值");
            TypeSpeed("16");
            command("/wf", "hide"); Render(840);
            Check(config.Saves == speedSaves + 1 && Read(Get("options"), "ReadingSpeed") is 16, "隐藏时提交未结束的调速");
            command("/wf", "settings"); Render(840);
            command("/wf", "");
            var isStop = T("Plugin").GetMethod("IsStopCommand", all)!.CreateDelegate<Func<string, string, bool>>();
            Check(isStop("/wayfinder", "stop") && isStop("/wf", " stop ") && isStop("/wf", "STOP") &&
                !isStop("/other", "stop"), "只识别本插件的 stop 子命令");
            foreach (var arg in new[] { "pause", "停止", "stop all", "stop!", "取消", "暂停", "hide", "settings" })
            {
                Check(!isStop("/wf", arg), "拒绝其他停止别名和多余参数 " + arg);
                command("/wf", arg);
                Check(T("Expedition").GetProperty("Active", all)!.GetValue(expedition) is true,
                    "非停止指令保留任务 " + arg);
            }
            command("/wf", "");
            foreach (var width in new[] { 840f, 350f })
            {
                var labels = Labels(width);
                Check(!labels.Contains("[ 隐藏窗口 ]") && labels.Contains("[ 停止执行 ]"),
                    $"执行栏提供停止按钮 {width}");
                command("/wf","help");
                Check(Labels(width).Contains("点击「停止执行」或输入 /wf stop"), $"使用说明提供停止命令 {width}");
                Set("alias", false);
                Check(Labels(width).Contains("点击「停止执行」或输入 /wayfinder stop"), $"短命令被占用时显示全名 {width}");
                Set("alias", true);
                command("/wf", "");
                Render(width);
                var frame = Render(width);
                var em = ImGui.GetFontSize();
                var rail = width > 600 ? MathF.Round(Math.Clamp(width * .198f, em * 12.8f, em * 15.8f)) : 0;
                var pad = Math.Clamp((width - rail) * .027f, em * .7f, em * 1.7f);
                var where = frame.Pos + new Vector2(width - pad - (width > 600 ? 1.275f : .87f) * em,
                    (width > 600 ? 1.725f : 1.275f) * em);
                io.AddMousePosEvent(where.X, where.Y); Render(width); Render(width);
                io.AddMouseButtonEvent(0,true); Render(width);
                io.AddMouseButtonEvent(0,false); Render(width);
                Check(Get("open") is false && T("Expedition").GetProperty("Active",all)!.GetValue(expedition) is true,
                    $"标题栏关闭不停止 {width}");
                command("/wf", "");
                Check(Get("open") is true && T("Expedition").GetProperty("Active",all)!.GetValue(expedition) is true,
                    "再次打开行程仍在");
            }
            Console.WriteLine($"PASS WayfinderWindow · {checks} 项，ImGui {ImGui.GetVersion()}");
        }
        finally { ImGui.DestroyContext(ctx); }
    }
}
