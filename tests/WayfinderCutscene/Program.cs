using Lumina;
using Lumina.Excel.Sheets;
using Wayfinder;

using var game = new GameData(args[0], new LuminaOptions { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
var sheet = game.Excel.GetSheet<Addon>();
var count = 0;
void Check(bool ok, string why)
{
    if (!ok) throw new InvalidOperationException(why);
    count++;
}
var dailyModules = new DailyModules();
dailyModules.Refresh(true, key => key switch { "AutoTalkSkip" => true, "AutoQuestComplete" => null, "m_b781f96a" => true, _ => false });
Check(dailyModules.Enabled("AutoTalkSkip") && dailyModules.Enabled("AutoQuestComplete") &&
    !dailyModules.Enabled("AutoCutsceneSkip"), "Daily 名称、ID 回退和独立开关");
dailyModules.Refresh(true, key => key == "AutoMount");
Check(!dailyModules.Enabled("AutoTalkSkip") && dailyModules.Enabled("AutoMount"), "Daily 运行时开关切换");
dailyModules.Refresh(true, key => throw new InvalidOperationException());
Check(!dailyModules.Enabled("AutoMount"), "Daily 重载时清除旧状态");
dailyModules.Refresh(true, null);
Check(!dailyModules.Enabled("AutoQuestComplete"), "无 Daily 保持独立流程");
var reads = 0;
dailyModules.Refresh(false, key => { reads++; return true; });
Check(reads == 0 && !dailyModules.Enabled("AutoMount"), "关闭协调不读取 Daily");
var question = sheet.GetRow(281).Text.ToString();
var yes = sheet.GetRow(3).Text.ToString();
var no = sheet.GetRow(4).Text.ToString();
var promptLayout = game.GetFile<Lumina.Data.Files.UldFile>("ui/uld/SelectString.uld");
Check(promptLayout?.WidgetData.Nodes.Any(n => n.NodeId == 2 &&
    n.Node is Lumina.Data.Parsing.Uld.NodeData.TextNode) == true, "国服原生选项标题对应文本节点 2");
Check(CutsceneGate.Yes(question, yes, no) == 0, "国服过场提示");
Check(CutsceneGate.Yes(question, no, yes) == 1, "接受反序按钮");
Check(CutsceneGate.Yes(question, yes, yes) < 0, "重复确认");
Check(CutsceneGate.Yes(question, yes, "取消") < 0, "未知拒绝按钮");
Check(CutsceneGate.Yes("前往下一张地图？", yes, no) < 0, "其他对话框");
Check(CutsceneGate.Yes(question + "另外付费？", yes, no) < 0, "拼接内容");
Check(CutsceneGate.Yes(sheet.GetRow(5882).Text.ToString(), yes, no) < 0, "其他动画");
var quest = 68552u;
Check(CutsceneGate.Owns(quest, quest, 0) && CutsceneGate.Owns(quest, 0, quest), "任务事件");
Check(!CutsceneGate.Owns(quest, quest, quest + 1) && !CutsceneGate.Owns(quest, quest + 1, quest), "冲突任务");
Check(!CutsceneGate.Owns(quest, 0, 0) && !CutsceneGate.Owns(0, 0, 0), "未知任务");
// A long introduction can leave both event slots empty while the journal
// still lacks an entry. Waiting longer never grants permission to skip it.
var introGate = new CutsceneGate();
var introKey = new MovieKey(quest, -1, 77, 42);
foreach (var elapsed in new long[] { 0, 350, 179999, 180000, 180001, 360000, 900000 })
{
    var source = CutsceneGate.Source(quest, 0, 0, false);
    Check(!CutsceneGate.Expired(false, elapsed, liveAcceptance: true) &&
        !CutsceneGate.Expired(true, elapsed), "当前接取剧情和已启动的任务均可等待长过场");
    Check(source == MovieSource.Unknown && !CutsceneGate.Permitted(source, false) &&
        !CutsceneGate.TrustedDialog(source, false) && !introGate.TryRequest(introKey, false, elapsed) &&
        !introGate.Pending && !introGate.Answered, "空事件过场只等待，不将保活当作跳过或对白授权");
}
Check(!CutsceneGate.Expired(false, 180000) && CutsceneGate.Expired(false, 180001) &&
    CutsceneGate.Expired(false, 900000, liveAcceptance: false),
    "没有接取上下文时仍限制被动等待，停止接取后不继承长剧情资格");
Check(CutsceneGate.Source(quest, 0, quest + 1, true) == MovieSource.Conflict &&
    CutsceneGate.Source(quest, quest, 0, false) == MovieSource.Native,
    "长过场恢复后按新事件重新核实归属");
foreach (var id in new uint[] { 68688, 68701, 68702 })
{
    Check(game.Excel.GetSheet<Quest>().GetRow(id).RowId == id, "国服日志对应任务");
    Check(CutsceneGate.Source(id, 0, 0, true) == MovieSource.Interaction &&
        CutsceneGate.Source(id, 0x20001, 0, true) == MovieSource.Interaction,
        "两个事件槽未给出任务编号时，核实本次任务交互");
    Check(CutsceneGate.Source(id, 0, 0, false) == MovieSource.Unknown &&
        CutsceneGate.Source(id, 0x20001, 0, false) == MovieSource.Unknown,
        "无受托交互不接管无主过场");
    Check(CutsceneGate.Source(id, id, id + 1, true) == MovieSource.Conflict &&
        CutsceneGate.Source(id, id + 1, 0, true) == MovieSource.Conflict,
        "其他任务优先阻断，不能凭近期交互跳过");
    Check(CutsceneGate.Source(id, id, 0, false) == MovieSource.Native &&
        CutsceneGate.Source(id, 0, id, true) == MovieSource.Native, "保留原生任务事件证据");
}
Check(!CutsceneGate.TrustedDialog(MovieSource.Interaction, false) &&
    !CutsceneGate.TrustedDialog(MovieSource.Unknown, false) &&
    !CutsceneGate.TrustedDialog(MovieSource.Conflict, false) &&
    CutsceneGate.TrustedDialog(MovieSource.Native, false),
    "过场交互不能代替对白与剧情选择的独立核验");
Check(Enum.GetValues<MovieSource>().All(source => !CutsceneGate.TrustedDialog(source, true)),
    "结算一律重新核验交付对象和任务阶段");
// Observed on CN: after explicitly starting the selected quest, the game
// exposed only a skip callback. Both event slots, scene and movie were empty.
const uint selected = 69572;
Check(game.Excel.GetSheet<Quest>().GetRow(selected).RowId == selected, "国服任务 69572");
var requested = CutsceneGate.Source(selected, 0, 0, false, activeRun: true);
Check(requested == MovieSource.ActiveRun && !CutsceneGate.Owns(selected, 0, 0) &&
    CutsceneGate.Permitted(requested, nativeOnly: true) && CutsceneGate.Permitted(requested, nativeOnly: false),
    "主动行程可以接续空事件过场，来源与原生事件分开");
Check(CutsceneGate.TrustedDialog(requested, false) && !CutsceneGate.TrustedDialog(requested, true),
    "主动行程允许剧情对白和问题，不放行结算");
Check(CutsceneGate.Source(selected, 0, 0, true, activeRun: true) == MovieSource.ActiveRun &&
    CutsceneGate.Source(selected, 0, selected, false, activeRun: true) == MovieSource.Native,
    "主动运行接受当前交互，保留能证实的原生事件");
Check(!CutsceneGate.Permitted(CutsceneGate.Source(selected, 0, 0, false), nativeOnly: true) &&
    !CutsceneGate.Permitted(CutsceneGate.Source(selected, 0, 0, false), nativeOnly: false) &&
    !CutsceneGate.Permitted(MovieSource.Interaction, true) && CutsceneGate.Permitted(MovieSource.Interaction, false),
    "未启动时不接管未知来源，接取保留原交互条件");
foreach (var source in new[] {
    CutsceneGate.Source(selected, selected, selected + 1, true, true),
    CutsceneGate.Source(selected, selected + 1, 0, false, true),
    CutsceneGate.Source(0, 0, 0, true, true) })
    Check(source == MovieSource.Conflict && !CutsceneGate.Permitted(source, false) &&
        !CutsceneGate.Permitted(source, true) && !CutsceneGate.TrustedDialog(source, false),
        "主动授权仍拒绝其他任务、冲突和无效任务");
var observedKey = new MovieKey(selected, -1, 0, 42);
var observedGate = new CutsceneGate();
Check(!observedGate.Match(selected, -1, 42, 21, 21, 0) &&
    !observedGate.TryAnswer(selected, -1, 42, 21, 21, 0, 500), "不确认已存在的窗口");
Check(!observedGate.TryRequest(observedKey, false, 501) &&
    !observedGate.TryRequest(observedKey with { Callback = 0 }, true, 600), "关闭跳过或无入口时不请求");
Check(!observedGate.TryRequest(observedKey, true, 700) && !observedGate.TryRequest(observedKey, true, 1049) &&
    observedGate.TryRequest(observedKey, true, 1050), "场景 -1 片段 0 时仍等待原生回调稳定");
Check(!observedGate.Match(selected, -1, 43, 21, 21, 0) && !observedGate.Match(selected, -1, 42, 20, 21, 0) &&
    !observedGate.Match(selected, 9, 42, 21, 21, 0), "未知场景也必须核对回调、窗口与场景");
Check(!observedGate.TryAnswer(selected, -1, 42, 21, 21, 0, 1100) &&
    observedGate.TryAnswer(selected, -1, 42, 21, 21, 0, 1450) &&
    !observedGate.TryAnswer(selected, -1, 42, 21, 21, 0, 1810), "原生提示核验后只确认一次");
Check(CutsceneGate.SensitiveQuestion("消耗 500 金币？", "好的", "不用") &&
    CutsceneGate.SensitiveQuestion("是否继续？", "否", "是") &&
    CutsceneGate.SensitiveQuestion("确认吗？", "确定", "取消") &&
    !CutsceneGate.SensitiveQuestion("如何作答？", "我想试试", "还有别的办法吗？"),
    "普通消费确认、是非按钮与剧情回答分开");
var key = new MovieKey(quest, 21, 512, 123);
var manualGate = new CutsceneGate();
var manualKey = new MovieKey(70828, -1, 0, 42);
Check(manualGate.ManualPrompt(question, false) && manualGate.ManualPrompt(question, true) &&
    !manualGate.ManualPrompt("该如何回答？", false), "玩家手动打开跳过提示时等待，正常剧情选项仍交给选项逻辑");
Check(!manualGate.TryRequest(manualKey, false, 1000), "关闭自动跳过时不发起请求");
manualGate.YieldPrompt(manualKey.Quest, manualKey.Scene, manualKey.Movie);
manualGate.LostEntry();
Check(!manualGate.Pending && !manualGate.TryAnswer(70828, -1, 42, 31, 31, 0, 1700) &&
    !manualGate.TryRequest(manualKey, true, 2000) &&
    !manualGate.TryRequest(manualKey with { Callback = 89 }, true, 3000),
    "玩家主动打开跳过提示后，不代答，也不因回调重建而重开原提示");
Check(!manualGate.TryRequest(key, true, 3100) && manualGate.TryRequest(key, true, 3500),
    "其他片段重新核实后仍能跳过");
manualGate.PromptClosed();
Check(manualGate.Pending && !manualGate.TryAnswer(quest, 21, 123, 31, 31, 0, 3600),
    "原生窗口未显示时允许等待，首次显示先核实");
manualGate.PromptClosed();
Check(!manualGate.Pending && !manualGate.TryAnswer(quest, 21, 123, 31, 31, 0, 4000) &&
    !manualGate.TryRequest(key, true, 4600), "玩家已处理确认窗口后，不重复点击或重新请求");
manualGate.Reset();
Check(!manualGate.TryRequest(manualKey, true, 4800) && manualGate.TryRequest(manualKey, true, 5300),
    "退出过场后清除用户上次处理的提示");
Check(!manualGate.ManualPrompt(question, true) && manualGate.ManualPrompt(question, false) &&
    manualGate.ManualPrompt(sheet.GetRow(5882).Text.ToString(), true), "仅自己的请求且仍允许跳过时才继续核实原生窗口");
manualGate.YieldPrompt(70828, -1, 0);
Check(!manualGate.Pending && !manualGate.TryAnswer(70828, -1, 42, 31, 31, 0, 6000),
    "跳过等待期间关闭自动跳过，撤销代答资格");
var gate = new CutsceneGate();
Check(!gate.TryRequest(key, false, 1000) && !gate.TryRequest(key, false, 3000), "关闭自动跳过");
Check(!gate.TryRequest(key with { Callback = 0 }, true, 3080), "禁止跳过的场景");
Check(!gate.TryRequest(key, true, 3200) && !gate.TryRequest(key, true, 3549), "入口未稳定");
Check(gate.TryRequest(key, true, 3550) && !gate.TryRequest(key, true, 4000), "只请求一次");
Check(!gate.TryRequest(key with { Movie = 513 }, true, 4200), "等待期间不切换动画");
Check(!gate.Match(quest, 21, 0, 22, 22, 0), "回调缺失");
Check(!gate.Match(quest, 21, 124, 22, 22, 0), "回调变化");
Check(!gate.Match(quest, 22, 123, 22, 22, 0), "场景变化");
Check(!gate.Match(quest + 1, 21, 123, 22, 22, 0), "任务变化");
Check(!gate.Match(quest, 21, 123, 22, 23, 0) && !gate.Match(quest, 21, 123, 0, 0, 0), "非过场窗口");
Check(!gate.Match(quest, 21, 123, 22, 22, -1), "未知选项");
Check(!gate.TryAnswer(quest, 21, 123, 22, 22, 0, 4400), "确认前等待");
Check(!gate.TryAnswer(quest, 21, 123, 22, 22, 1, 4780), "选项变化");
Check(!gate.TryAnswer(quest, 21, 123, 23, 23, 0, 4800), "窗口变化");
Check(gate.TryAnswer(quest, 21, 123, 22, 22, 0, 4900), "精确匹配后确认");
Check(!gate.TryAnswer(quest, 21, 123, 22, 22, 0, 5300), "不重复确认");
Check(!gate.TryRequest(key, true, 6000), "不重复请求同一场景");
var next = key with { Movie = 513 };
Check(!gate.TryRequest(next, true, 6100) && gate.TryRequest(next, true, 6500), "连续动画");
Check(gate.TimedOut(10500) && !gate.TryAnswer(quest, 21, 123, 22, 22, 0, 10500), "超时");
gate.Reset();
Check(!gate.TryAnswer(quest, 21, 123, 22, 22, 0, 11000) && !gate.Requested && !gate.Answered, "手动中断和重置");
Check(!gate.TryRequest(key, true, 11100) && gate.TryRequest(key, true, 11500), "新的过场");
gate.Refuse();
Check(!gate.Pending && !gate.TimedOut(16100) && !gate.TryRequest(key, true, 16100) &&
    !gate.Match(quest, 21, 123, 22, 22, 0), "游戏拒绝后不重试、不确认，允许正常对白");
Check(!gate.TryRequest(next, true, 17200) && gate.TryRequest(next, true, 17600), "拒绝后下一个片段独立处理");
gate.Reset();
Check(!gate.TryRequest(key, true, 0), "交互后进入过场");
gate.LostEntry();
Check(!gate.TryRequest(key, true, 4100) && !gate.TryRequest(key, true, 4449) &&
    gate.TryRequest(key, true, 4450), "入口暂时消失或归属失效后，超过旧四秒限制仍重新稳定");
Check(gate.SameMovie(0) && gate.SameMovie(key.Movie) && !gate.SameMovie(next.Movie),
    "片段变化不能确认上一段的弹窗");
gate.LostEntry();
Check(gate.Pending && !gate.TryRequest(key, true, 4900), "弹窗抢占原生入口后不重复打开");
gate.Refuse();
gate.LostEntry();
Check(!gate.TryRequest(key, true, 5100) && !gate.TryRequest(key, true, 5550),
    "原生入口重现不重复尝试已拒绝片段");
// Local CN quests from the two observed Talk sessions. Compare the stored
// speaker prefix with the separately rendered speaker and text on the addon.
foreach (var id in new uint[] { 68552, 68688 })
{
    var data = game.Excel.GetSheet<Quest>().GetRow(id);
    var rows = game.Excel.GetSheet<Lumina.Excel.RawRow>(name: $"quest/{(ushort)id / 100:000}/{data.Id}");
    var chain = new QuestDialogue();
    var observed = new List<(string Name, string Text)>();
    foreach (var line in rows)
    {
        var label = line.ReadStringColumn(0).ToString();
        var text = line.ReadStringColumn(1).ToString().Replace("\n", "").Replace("\r", "").Trim();
        chain.Read(label, text);
        if (id == 68552 && label.Contains("_BUNCHIN_") && label[^3..] is "160" or "161" or "162")
            observed.Add(("文镇", text));
        if (id == 68688 && label.StartsWith("TEXT_STMBDY321_03152_") &&
            label.Contains("_000_") && int.TryParse(label[^3..], out var n) && n is >= 10 and <= 21)
        {
            const string embedded = "(-塔塔露的声音-)";
            observed.Add(text.StartsWith(embedded) ? ("塔塔露的声音", text[embedded.Length..]) :
                (label.Contains("_GENBU_") ? "玄武" : "塔塔露", text));
        }
    }
    Check(observed.Count == (id == 68552 ? 4 : 12), "核对实际任务脚本");
    if (id == 68688)
    {
        Check(observed[2].Name == "塔塔露的声音" && observed[5].Text.Length == 7, "国服跨说话人和短对白");
        Check(!chain.Follows(observed[2].Name, observed[2].Text, true, true, false), "不能从耳语中段接管");
    }
    for (int i = 0; i < observed.Count; ++i)
    {
        var (speaker, body) = observed[i];
        Check(chain.Follows(speaker, body, true, true, false) == (i > 0), $"连续行 {id} {i}");
        Check(!chain.Follows(speaker, body, true, true, true) &&
            !chain.Follows(speaker, body, false, true, false) && !chain.Follows(speaker, body, true, false, false),
            "冲突事件、原对象离开或失去占用不继续");
        if (speaker == "塔塔露的声音")
            Check(!chain.Follows("另一个人", body, true, true, false), "核实内嵌的说话人身份");
        chain.Observed(speaker, body);
        Check(!chain.Follows(speaker, body, true, true, false), "不能重复推进同一页");
    }
    chain.Break();
    Check(!chain.Follows(observed[0].Name, observed[0].Text, true, true, false), "手动操作或窗口重置会断开对白");
}
Check(QuestDialogue.AwaitNext(true, false, 2812) && QuestDialogue.AwaitNext(true, false, 3048) &&
    QuestDialogue.AwaitNext(true, true, 19381) && QuestDialogue.AwaitNext(true, true, 23303), "两次记录中的对白空窗");
Check(!QuestDialogue.AwaitNext(false, true, 2801) && !QuestDialogue.AwaitNext(true, false, 12001) &&
    !QuestDialogue.AwaitNext(true, true, 35001), "菜单和无事件窗口不延长到过场等待上限");
var daily = new DailyDialogGate();
Check(!daily.Wait("Talk", 1, 900, null), "无 Daily 时不增加翻页等待");
Check(!daily.Wait("Talk", 2, 1000, _ => false), "未启用时不改变推进策略");
foreach (var (window, module, ms) in new[] {
    ("Talk", "AutoTalkSkip", 1300), ("JournalResult", "AutoQuestComplete", 1800),
    ("Request", "AutoRequestItemSubmit", 2500), ("RequestItem", "AutoRequestItemSubmit", 2500),
    ("JournalAccept", "AutoQuestAccept", 1800), ("SkipPrompt", "AutoCutsceneSkip", 2200) })
{
    daily.Reset();
    int calls = 0;
    bool Enabled(string current) { calls++; return current == module; }
    Check(daily.Wait(window, 3, 1000, Enabled) && daily.Wait(window, 3, 999 + ms, Enabled),
        $"先等待 {module}");
    Check(!daily.Wait(window, 3, 1000 + ms, Enabled) && calls == 1,
        $"同一窗口 {module} 不重复延长");
    Check(daily.Wait(window, 4, 1001 + ms, Enabled) && calls == 2, "新页重新判断");
}
Check(!daily.Wait("SelectYesno", 1, 7000, _ => true) && !daily.Wait("SelectString", 1, 8000, _ => true),
    "普通确认和未知选项不交给无关模块");
gate.Reset();
Check(!gate.TryRequest(key, true, 0, true) && !gate.TryRequest(key, true, 1599, true) &&
    gate.TryRequest(key, true, 1600, true) && !gate.TryRequest(key, true, 1800, true),
    "等待 Daily 跳过后仍停留的核实过场只申请一次");
Console.WriteLine($"PASS WayfinderCutscene · {count} 项");
