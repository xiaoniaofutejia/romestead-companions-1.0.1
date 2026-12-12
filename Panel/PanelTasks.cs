using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using RomesteadCompanion;

namespace RomesteadPanel;

internal static class PanelTasks
{
    sealed record ChatTask(CompanionChatAction Action, Action<string> Reply);
    sealed record PendingTask(CompanionRoom Room, PanelTaskMode Mode, string Goal, int Limit,
        CompanionBehavior Resume, ChatTask Chat);
    internal sealed record ActionChoice(string Id, string Label, bool Target = false, bool Coordinates = false);

    internal static readonly ActionChoice[] Choices =
    {
        new("move", "走到指定地格", Coordinates: true),
        new("explore", "探索一段"),
        new("retreat", "撤退"),
        new("visit_site", "访问已知地点", true),
        new("harvest", "采收成熟作物", true),
        new("forage", "野外采集", true),
        new("pickup", "拾取白名单物品", true),
        new("sharpen", "投燧石取碎片", true),
        new("knock_sticks", "投燧石取木棍", true),
        new("stage_log", "搬原木上树桩", true),
        new("craft", "制作", true),
        new("craft_equip", "制作并装备", true),
        new("equip", "装备背包物品", true),
        new("drop", "放下整组物品", true),
        new("place", "放置设施", true, true),
        new("turn_in", "交付任务", true),
        new("checkpoint", "保存检查点"),
        new("resume", "走向上次检查点"),
        new("wait", "短时等待")
    };

    static PendingTask _task;
    static PanelTaskProcess _worker;
    static PanelTaskStatus _status;
    static bool _stopping;
    static bool _tryResume;
    static long _nextPoll;
    static long _sent;
    static string _notice = "";
    static string _chatOutcome;
    static bool _chatActionSent;

    public static bool Busy => _task != null;
    internal static bool CanStop => Busy && !_stopping;
    internal static string Notice => _notice;
    internal static PanelTaskView ManualView => _task is { Mode: PanelTaskMode.Manual, Chat: null } ? _status?.View : null;
    internal static bool ManualReady => ManualView != null && !_stopping && _status.Phase == PanelTaskPhase.Ready && _status.Sequence >= _sent;

    internal static void RefreshManual()
    {
        if (ManualReady) Send(ManualView, "refresh");
    }

    internal static bool CanPerform(ActionChoice choice, string targetId)
    {
        if (!ManualReady) return false;
        var view = ManualView;
        return choice.Id switch
        {
            "retreat" => view.CanRetreat,
            "explore" => view.CanExplore,
            "resume" => view.CanResume,
            _ => !choice.Target || view.Targets.Any(t => t.Action == choice.Id && t.Id == targetId && t.Available)
        };
    }

    internal static void Perform(ActionChoice choice, string targetId, int x, int y)
    {
        if (CanPerform(choice, targetId))
            Send(ManualView, choice.Id, choice.Target ? targetId : null, choice.Coordinates ? x : null, choice.Coordinates ? y : null);
    }

    static string Send(PanelTaskView view, string action, string target = null, int? x = null, int? y = null)
    {
        if (_sent > _status.Sequence) return "上一项动作尚未结束。";
        try
        {
            long next = _sent + 1;
            _worker.Send(new(next, view.Revision, action, target, x, y));
            _sent = next;
            _notice = "动作已提交，等待游戏回执。";
            return null;
        }
        catch (Exception error) when (IsSessionError(error)) { return _notice = error.Message; }
    }

    internal static string StartChat(CompanionChatAction action, Action<string> reply) =>
        StartTask(PanelTaskMode.Manual, null, 0, new ChatTask(action, reply));

    internal static void Start(PanelTaskMode mode, string goal, int limit) =>
        StartTask(mode, goal, limit, null);

    static string StartTask(PanelTaskMode mode, string goal, int limit, ChatTask chat)
    {
#if ROMESTEAD_PUBLIC_MOD
        if (mode != PanelTaskMode.Manual) return _notice = "此版本提供手动任务。";
#endif
        if (Busy || CompanionWorkPanel.Busy) return "已有任务在执行。可以先发「停止当前任务」。";
        if (!CompanionControls.TryGetBinding(out var room)) return "请在自己主持的 IP / LAN 世界内选择随从。";
        try
        {
            var restore = CompanionControls.PauseForTask();
            _task = new(room, mode, string.IsNullOrWhiteSpace(goal) ? null : goal.Trim(), limit, restore, chat);
            _tryResume = true;
            _stopping = false;
            _sent = 0;
            _status = null;
            _chatOutcome = null;
            _chatActionSent = false;
            _notice = CompanionControls.HasGuard ? "等待护卫保存角色并退出。" : "正在启动任务。";
            return null;
        }
        catch (Exception error) when (IsSessionError(error)) { return _notice = error.Message; }
    }

    public static void Tick()
    {
        long now = Environment.TickCount64;
        if (_task == null || now < _nextPoll) return;
        _nextPoll = now + 200;
        try
        {
            if (!CompanionControls.Matches(_task.Room)) Stop(restoreGuard: false);
            if (_worker == null)
            {
                if (CompanionControls.HasGuard) return;
                if (_stopping)
                {
                    Finish("任务已取消。");
                    return;
                }

                _worker = PanelTaskProcess.Start(_task.Room, _task.Mode, _task.Goal, _task.Limit);
                StartupHook.Log("随从任务日志 " + _worker.LogPath);
                _notice = "正在进入任务会话。";
            }
            if (_worker.Read() is { } update &&
                (update.Sequence >= _sent || update.Phase is PanelTaskPhase.Completed or PanelTaskPhase.Stopped or PanelTaskPhase.Failed))
            {
                _status = update;
                if (!_stopping || update.Phase is PanelTaskPhase.Stopped or PanelTaskPhase.Failed)
                    _notice = update.Detail;
            }
            if (!_worker.Active)
            {
                bool final = _status?.Phase is PanelTaskPhase.Completed or PanelTaskPhase.Stopped or PanelTaskPhase.Failed;
                Finish(final ? _status.Detail : $"任务进程已退出（{_worker.ExitCode}）。");
                return;
            }
            if (!_stopping && _task.Chat is { } chat &&
                _status is { Phase: PanelTaskPhase.Ready, View: { } current } && _status.Sequence >= _sent)
                AdvanceChat(chat, current);
        }
        catch (Exception error) when (IsSessionError(error))
        {
            if (_worker == null || !_worker.Active) Finish(error.Message);
            else _notice = error.Message;
        }
    }

    static void AdvanceChat(ChatTask chat, PanelTaskView view)
    {
        if (_chatActionSent)
            _chatOutcome = _status.Detail;
        else if (view.CanResume)
        {
            // The worker can only save after it has rejoined the previous checkpoint.
            if (_sent > 0 && !_status.Detail.StartsWith("完成。", StringComparison.Ordinal))
                _chatOutcome = "未能返回角色的上次检查点。 " + _status.Detail;
            else if (_sent >= 40)
                _chatOutcome = "本次未能返回角色的上次检查点，任务已停止。";
            else
            {
                if (_sent == 0) chat.Reply("正在返回角色的上次检查点，然后开始任务。");
                _chatOutcome = Send(view, "resume");
            }
        }
        else if (chat.Action.TryResolve(view, out var target, out var rejection))
        {
            _chatOutcome = Send(view, chat.Action.Id, target, chat.Action.X, chat.Action.Y);
            _chatActionSent = _chatOutcome == null;
        }
        else
            _chatOutcome = rejection;

        if (_chatOutcome != null) Stop(restoreGuard: true);
    }

    public static void Stop(bool restoreGuard)
    {
        _tryResume &= restoreGuard;
        if (_task == null || _stopping) return;
        _worker?.Stop();
        _stopping = true;
        _notice = "正在结束任务并保存已确认的角色进度。";
    }

    static void Finish(string detail)
    {
        var task = _task;
        try { _worker?.Dispose(); }
        catch (Exception error) when (IsSessionError(error)) { StartupHook.Log(error.Message); }
        _worker = null;
        _task = null;
        _notice = detail;
        if (_tryResume && task.Resume != CompanionBehavior.None)
            CompanionControls.ResumeAfterTask(task.Room, task.Resume);
        if (task.Chat != null && CompanionControls.Matches(task.Room))
        {
            var outcome = _chatOutcome == null ? detail : _chatActionSent ? _chatOutcome + " " + detail : _chatOutcome;
            task.Chat.Reply(outcome);
        }
    }

    static bool IsSessionError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception;
}

