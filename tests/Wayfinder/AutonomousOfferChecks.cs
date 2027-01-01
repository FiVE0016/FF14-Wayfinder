namespace Wayfinder.OfflineTests;

internal static partial class Program
{
    private static void AutonomousOfferChecks()
    {
        Check(OfferEvidence.Rejected(OfferObstacle.TalkOnly, false, false) &&
              OfferEvidence.Rejected(OfferObstacle.MissingRow, true, true) &&
              OfferEvidence.Rejected(OfferObstacle.Busy, false, false) &&
              !OfferEvidence.Rejected(OfferObstacle.Receipt, false, true) &&
              !OfferEvidence.Rejected(OfferObstacle.Silent, true, false),
            "发放人普通对白、无任务行和无标记占用不反复重开，提交回执和临时无响应仍可复核");
        var entry = new CatalogQuest(70001, "测试接取", 42, 1, 1000010, "测试对象",
            new(4, 6, 7), false, false, false, true, "", "") { IssuerLevel = 810 };
        var issuer = new Objective(entry.Issuer, 4, entry.IssuerName, entry.Territory,
            entry.Position, GoalKind.Talk, 90, "");
        var session = new OfferSession(entry, issuer, 0);
        var evidence = new OfferEvidence();
        session.Wait("未出现窗口");
        evidence.Observe(session);
        Check(evidence.Diagnose(session, false, false) == OfferObstacle.Silent &&
              evidence.Diagnose(session, true, false) == OfferObstacle.Busy, "未响应与事件忙分开处理");
        session.Wait("普通对白", "Talk");
        evidence.Observe(session);
        session.Wait("窗口已关闭");
        evidence.Observe(session);
        Check(evidence.Diagnose(session, false, false) == OfferObstacle.TalkOnly,
            "发放人只说话没有接取窗，关闭后仍能辨认");
        Check(OfferEvidence.Choose(OfferObstacle.TalkOnly, true, true, 0, 0) == OfferRemedy.OtherInstance &&
              OfferEvidence.Choose(OfferObstacle.TalkOnly, true, true, 0, 1) == OfferRemedy.StepAside &&
              OfferEvidence.Choose(OfferObstacle.Silent, false, true, 2, 0) == OfferRemedy.StepAside,
            "同对象其他实例与换侧按经验排序，现场条件优先");
        session.Wait("等待", "SelectIconString");
        evidence.Observe(session);
        Check(evidence.Diagnose(session, true, true) == OfferObstacle.MissingRow &&
              OfferEvidence.Choose(OfferObstacle.MissingRow, false, true, 0, 0) == OfferRemedy.None,
            "列表无可选行不会靠换位重复请求");
        var disabled = new OfferMenu("SelectString", [entry.Name], 1, 21, "测试");
        disabled.Match(entry.Name, out var reason);
        session.Wait(reason, disabled.Window);
        evidence.Observe(session);
        Check(evidence.Denied, "禁用行与还没有收到回复分开识别");
        session.CheckMenu(disabled, reason, 1000);
        Check(!session.NegativeList && !OfferEvidence.Rejected(OfferObstacle.MissingRow, true, false),
            "首次读到禁用行或未读完整不撤回真实任务");
        session.CheckMenu(disabled, reason, 1700);
        Check(session.NegativeList, "相同完整列表稳定后才认定禁用");
        session.CheckMenu(disabled with { Labels = [""] }, Wayfinder.OfferMenu.MissingTitle, 2300);
        Check(!session.NegativeList, "空行不能证明菜单中没有目标");
        var enabled = disabled with { Disabled = 0, Hash = 22 };
        enabled.Match(entry.Name, out reason);
        session.CheckMenu(enabled, reason, 2700);
        session.Wait(reason, enabled.Window);
        evidence.Observe(session);
        Check(!evidence.Denied && !session.NegativeList &&
              !OfferEvidence.Rejected(OfferObstacle.SelectionLost, true, true),
            "禁用后转为可选不影响重新核对选行回执");
        session.Sent(OfferAction.Selected, 23, 4000);
        Check(evidence.Diagnose(session, false, false) == OfferObstacle.SelectionLost &&
              OfferEvidence.Choose(OfferObstacle.SelectionLost, true, true, 4, 3) == OfferRemedy.SwitchRow,
            "已选未弹接取窗才在新会话切换列表方式");
        session.Wait("标题已核对", "JournalAccept");
        evidence.Observe(session);
        Check(evidence.Diagnose(session, false, false) == OfferObstacle.Prompt,
            "已见接取窗不可误当作菜单无响应");
        session.Sent(OfferAction.Accepted, 19, 4900);
        session.Yield();
        Check(evidence.Diagnose(session, false, false) == OfferObstacle.Receipt &&
              new[] { OfferObstacle.Busy, OfferObstacle.Receipt, OfferObstacle.Prompt, OfferObstacle.Conflict }
                  .All(issue => OfferEvidence.Choose(issue, true, true, 2, 1) == OfferRemedy.None),
            "提交、冲突、接取窗与忙碌均不再次打开菜单");
        Check(OfferEvidence.Eligible(entry, entry, entry.Territory) &&
              !OfferEvidence.Eligible(entry, entry with { CanOffer = false }, entry.Territory) &&
              !OfferEvidence.Eligible(entry, entry with { IssuerLevel = 99 }, entry.Territory) &&
              !OfferEvidence.Eligible(entry, entry with { Accepted = true }, entry.Territory) &&
              !OfferEvidence.Eligible(entry, entry, 53), "重试重新核对接取资格、发放点和区域");
    }
}
