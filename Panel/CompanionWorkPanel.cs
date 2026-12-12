using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Candide.GameModels;
using RomesteadCompanion;
using Shared.Data;
using Shared.Models.Construction;
using Shared.Text;

namespace RomesteadPanel;

internal static class CompanionWorkPanel
{
    sealed record Pending(GuardProcess Guard, CompanionRoom Room, Guid World, Guid Id, Action<string> Reply);
    static Pending _pending;
    static bool _cancelling;
    static string _notice = "";
    static CompanionRoom _noticeRoom;
    internal static bool Busy => _pending != null;
    internal static bool CanCancel => Busy && !_cancelling;

    internal static string NoticeFor(CompanionRoom room) => room == _noticeRoom ? _notice : "";

    internal static (string Id, string Name)[] Blueprints() =>
        GameState.ConstructionRecipes.Select(ConstructionDataBase.GetConstructionOrNull)
            .Where(c => c is { UpgradeLevel: 0,
                Type: ConstructionType.Building or ConstructionType.Entity or ConstructionType.TileEdit or ConstructionType.Decoration,
                ConstructionUiCategory: ConstructionUiCategory.Buildings or ConstructionUiCategory.Defense
                    or ConstructionUiCategory.Infrastructure or ConstructionUiCategory.Decorations })
            .Select(c => (c.Id, Name: c.Name.GetTranslation()))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    internal static void Gather(string resource)
    {
        if (!string.IsNullOrWhiteSpace(resource) && CompanionControls.TryGetBinding(out var room))
            Submit(room, new(CompanionWorkKind.Gather, resource.Trim()));
    }

    internal static void Build(string blueprint, string tile)
    {
        if (!CompanionControls.TryGetBinding(out var room) || blueprint == null ||
            !Blueprints().Any(choice => choice.Id == blueprint)) return;
        if (string.IsNullOrWhiteSpace(tile)) Submit(room, new(CompanionWorkKind.Build, blueprint));
        else if (CompanionWorkInstruction.TryTile(tile, out int x, out int y))
            Submit(room, new(CompanionWorkKind.Build, blueprint, x, y));
        else { _noticeRoom = room; _notice = CompanionWorkInstruction.TileHint; }
    }

    static void Submit(CompanionRoom room, CompanionWorkInstruction work)
    {
        string error = Start(room, work, null);
        if (error != null) { _noticeRoom = room; _notice = error; }
    }

    internal static string Start(CompanionRoom room, CompanionWorkInstruction work, Action<string> reply)
    {
        if (Busy || PanelTasks.Busy) return "已有任务在执行。可以先发「停止当前任务」。";
        var world = GameState.CurrentWorld?.Id ?? Guid.Empty;
        if (world == Guid.Empty || GameState.LocalPlayer?.Character?.Entity?.WorldId != world)
            return "请等角色进入当前区域后再下达委托。";
        try
        {
            string error = CompanionControls.GetWorkSession(room, out var guard);
            if (error != null) return error;
            var id = guard.StartWork(work.Kind, work.Target, world, work.X, work.Y);
            _pending = new(guard, room, world, id, reply);
            _cancelling = false;
            _noticeRoom = room;
            _notice = "已提交委托，等待随从响应。";
            return null;
        }
        catch (Exception error) when (IsSessionError(error))
        {
            StartupHook.Log(error.ToString());
            return "提交委托失败。 " + error.Message;
        }
    }

    internal static string Cancel()
    {
        if (_pending == null) return "当前没有采集或建造委托。";
        if (!_cancelling)
        {
            try { _pending.Guard.CancelWork(_pending.Id); }
            catch (Exception error) when (IsSessionError(error)) { return _notice = "取消委托失败。 " + error.Message; }
            _cancelling = true;
        }
        return _notice = "已请求停止委托，等待随从确认。";
    }

    internal static void Tick(GuardProcess guard)
    {
        if (_pending is not { } pending || pending.Guard != guard) return;
        if (ReadResult(pending)) return;
        if (!_cancelling && pending.World != GameState.CurrentWorld?.Id) Cancel();
    }

    internal static void SessionEnded(GuardProcess guard, bool stopped)
    {
        if (_pending is not { } pending || pending.Guard != guard) return;
        try { if (ReadResult(pending)) return; }
        catch (Exception error) when (IsSessionError(error)) { StartupHook.Log(error.ToString()); }
        Finish(pending, stopped ? "随从已退出，委托已中止。" : "随从进程已退出，未收到本次委托的完成回执。");
    }

    static bool ReadResult(Pending pending)
    {
        var result = pending.Guard.ReadWork();
        if (result == null || result.Id != pending.Id) return false;
        if (result.Phase == WorkPhase.Running)
        {
            if (!_cancelling) _notice = result.Message;
            return false;
        }
        Finish(pending, result.Message);
        return true;
    }

    static void Finish(Pending pending, string detail)
    {
        _pending = null;
        _cancelling = false;
        _notice = detail;
        if (pending.Reply != null && CompanionControls.Matches(pending.Room)) pending.Reply(detail);
    }

    static bool IsSessionError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception;
}
