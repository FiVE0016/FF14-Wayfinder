using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Dalamud.Bindings.ImGui;

internal static unsafe class Program
{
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
        var options = Activator.CreateInstance(T("Settings"))!;
        T("Settings").GetProperty("Diagnostics", all)!.SetValue(options, false);
        var expedition = Activator.CreateInstance(T("Expedition"))!;
        Set("recovery", Activator.CreateInstance(T("RecoveryPolicy"))!);
        Set("handIns", Activator.CreateInstance(T("HandInWatch"))!);
        Set("options", options); Set("run", expedition); Set("history", new Queue<string>());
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
            Check(Read(legacy, "StartOnAccept") is true, "旧配置默认在接取后连续执行");
            Check(Read(legacy, "SkipOnAccept") is false && Read(legacy, "AdvanceOnAccept") is true, "旧版升级默认正常翻页，不强开跳过");
            Check(Read(legacy, "SkipDialogue") is false && Read(legacy, "SkipCutscenes") is false &&
                Read(legacy, "Fare") is 1 && Read(legacy, "Teleport") is false && Read(legacy, "Flight") is false,
                "旧版不自动开启跳过，原费用和飞行偏好不变");
            Check(Read(legacy, "AutoPayFares") is true, "旧版保留自动付费默认，费用策略不变");
            Check(Read(legacy, "AutoHandleScenes") is true && Read(legacy, "KeepRunningWhenHidden") is true,
                "旧版缺少新配置时默认处理剧情，关闭窗口继续执行");
            Check(Read(legacy, "FreeAdvance") is false && Read(legacy, "FreeChoices") is false,
                "旧配置不替玩家接管任务外的日常对话");
            Write(legacy, "FreeAdvance", !advance);
            Write(legacy, "FreeChoices", advance);
            Write(legacy, "AutoHandleScenes", false);
            Check(Read(legacy, "PluginStopOnly") is false, "默认沿用关窗设置，WASD 只暂让移动");
            Write(legacy, "PluginStopOnly", true);
            Write(legacy, "KeepRunningWhenHidden", false);
            Check(Read(legacy, "ContinueChain") is true, "连续执行默认接取后续");
            Check(Read(legacy, "FollowManualHandIns") is true, "待命时交付默认接续同系列");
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
            Check(Read(updated, "FollowManualHandIns") is false, "保留待命时交付的开关");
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
            ImGuiWindowPtr Render(float width)
            {
                gate.SetValue(null, false);
                ImGui.NewFrame();
                try
                {
                    if (ImGuiP.FindWindowByName(title).Handle != null)
                    {
                        ImGui.SetWindowPos(title, new Vector2(15, 15), ImGuiCond.Always);
                        ImGui.SetWindowSize(title, new Vector2(width, 790), ImGuiCond.Always);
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
            foreach (var width in new[] { 840f, 350f })
            {
                var wide = width > 600;
                Render(width);
                var root = Render(width);
                Check(root.Handle != null && root.Active && !root.Hidden &&
                    root.DC.ChildWindows.Size == (wide ? 2 : 1), "任务视图宽窄布局 " + width);
                var em = ImGui.GetFontSize();
                var start = root.DC.CursorStartPos;
                var area = root.ContentRegionRect.Max.X - start.X;
                var spacing = .52f * em;
                var tab = wide ? 5.4f * em : (area - spacing * 4) / 5;
                var first = new Vector2(start.X + (wide ? area - 5 * tab - 4 * spacing : 0) + .5f * tab,
                    start.Y + (wide ? 1.825f : 3.35f) * em);
                foreach (var (index, name, marker) in new[]
                    { (1,"All","任务完成情况"), (2,"Map","自动完成当前地图所有任务"),
                        (3,"Settings","自动跳过所有对话"), (4,"Records","使用说明"), (0,"Quests","下一步") })
                {
                    var point = first + new Vector2(index * (tab + spacing), 0);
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
                        Check(lastText.Contains("过场或界面隐藏时自动处理") && lastText.Contains("关闭窗口后继续执行") &&
                            lastText.Contains("接取任务后立刻开始做接取的任务") &&
                            lastText.Contains("接取任务后自动跳过一切") && lastText.Contains("自动进行接取阶段的剧情") && lastText.Contains("回复偏好") &&
                            lastText.Contains("自动进行对话") && lastText.Contains("自动跳过所有动画 CG") &&
                            lastText.Contains("自动对话翻页") && lastText.Contains("自动选择对话选项") &&
                            lastText.Contains("自动选择选项") && lastText.Contains("传送与换区") &&
                            lastText.Contains("坐骑与飞行"), $"设置页两组控件均可见 {width}");
                    if (name == "Records")
                        Check(lastText.Contains("卫月插件安装器") && lastText.Contains("MappingTheRealm") &&
                            lastText.Contains("vnavmesh") && lastText.Contains("直达水晶"), $"记录页提供寻路插件指引 {width}");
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
                        panes[0].Pos.Y > point.Y && panes[0].Pos.X >= root.Pos.X &&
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
            }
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
            foreach (var width in new[] { 840f, 350f })
            {
                var labels = Labels(width);
                // Closing the title bar records "已隐藏窗口" in the activity
                // log. Check the ImGui button labels, not that status string.
                Check(!labels.Contains("[ 隐藏窗口 ]") && labels.Contains("[ 停止执行  /wf stop ]"),
                    $"执行栏只保留停止按钮 {width} " + labels.Split('\n').LastOrDefault(x => x.Contains("/wf stop")));
                command("/wf", "");
                Render(width);
                var frame = Render(width);
                var where = frame.Pos + new Vector2(frame.Size.X - 10, 9);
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
