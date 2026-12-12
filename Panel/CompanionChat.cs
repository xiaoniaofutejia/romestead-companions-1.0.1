using System;
using System.Collections.Concurrent;
using Candide.GameModels;
using Candide.Multiplayer.Chat;
using CandideServer.MessageModels;
using CandideServer.Models;
using RomesteadCompanion;

namespace RomesteadPanel;

internal static class CompanionChat
{
    sealed record Command(CompanionRoom Room, string Name, string Text);
    sealed record Received(Guid World, string Text);
    sealed record BehaviorReply(Command Command, CompanionBehavior Desired, long Deadline);

    static readonly ConcurrentQueue<Received> Commands = new();
    static BehaviorReply _behaviorReply;

    internal static void Subscribe() => ChatLogManager.ChatLogMessageReceived += OnMessage;

    internal static void Unsubscribe()
    {
        ChatLogManager.ChatLogMessageReceived -= OnMessage;
        Commands.Clear();
        _behaviorReply = null;
    }

    static void OnMessage(ChatMessage message)
    {
        var local = GameState.LocalPlayer?.Character;
        if (local == null || !ReferenceEquals(message.Player, local) || message.MessageType != ChatMessageType.Normal)
            return;

        var text = message.Message.AsSpan().TrimStart();
        if (!text.IsEmpty && text[0] is '@' or '＠' && GameState.GameDescription is { } world)
            Commands.Enqueue(new(world.GameId, message.Message));
    }

    internal static bool TryAddress(string message, string name, out string instruction)
    {
        instruction = null;
        var text = message.AsSpan().Trim();
        if (text.Length <= name.Length || text[0] is not ('@' or '＠') ||
            !text.Slice(1, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = text[(name.Length + 1)..];
        if (!rest.IsEmpty && !char.IsWhiteSpace(rest[0]) && rest[0] is not ('：' or ':' or '，' or ','))
            return false;
        instruction = rest.TrimStart().TrimStart("：:，,").Trim().ToString();
        return true;
    }

    internal static void Tick()
    {
        CheckBehavior();
        if (!Commands.TryDequeue(out var received) || GameState.GameDescription?.GameId != received.World) return;
        try
        {
            if (!CompanionControls.TryBindChat(received.Text, out var room, out var name, out var instruction, out var error))
                return;
            var command = new Command(room, name, instruction);
            if (error == null) Execute(command);
            else Reply(command, error);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            StartupHook.Log(error.ToString());
            ChatLogManager.SendLocalChatMessage("随从指令未执行。 " + error.Message, ChatMessageType.DeveloperError);
        }
    }

    static void Execute(Command command)
    {
        string text = CompanionChatAction.Clean(command.Text);
        if (text is "停止当前任务" or "取消任务" or "停止任务")
        {
            if (CompanionWorkPanel.Busy) Reply(command, CompanionWorkPanel.Cancel());
            else if (PanelTasks.Busy)
            {
                PanelTasks.Stop(restoreGuard: true);
                Reply(command, "正在停止当前任务并保存已确认的进度。");
            }
            else Reply(command, "当前没有任务。");
            return;
        }
        if ((text is "停止" or "待命" or "停下") && PanelTasks.Busy)
        {
            PanelTasks.Stop(restoreGuard: false);
            Reply(command, "正在停止任务和随从行为。");
            return;
        }

        var behavior = text switch
        {
            "跟随" or "跟随我" or "跟着我" or "跟我来" or "过来" => (CompanionBehavior.Follow, true),
            "取消跟随" or "停止跟随" or "别跟着我" => (CompanionBehavior.Follow, false),
            "战斗" or "开始战斗" or "保护我" or "护卫我" => (CompanionBehavior.Combat, true),
            "停止战斗" or "取消战斗" => (CompanionBehavior.Combat, false),
            "开启白名单拾取" or "开启自动拾取" => (CompanionBehavior.Pickup, true),
            "关闭白名单拾取" or "关闭自动拾取" => (CompanionBehavior.Pickup, false),
            "停止" or "待命" or "停下" => (CompanionBehavior.None, true),
            _ => (CompanionBehavior.None, false)
        };
        if (behavior != (CompanionBehavior.None, false))
        {
            string error = CompanionControls.SetBehaviorFromChat(command.Room, behavior.Item1, behavior.Item2);
            if (error != null) Reply(command, error);
            else
            {
                _behaviorReply = new(command, CompanionControls.Behavior, Environment.TickCount64 + 25000);
                Reply(command, CompanionControls.Behavior == CompanionBehavior.None
                    ? "已收到，正在停止随从行为。" : "已收到，等待随从确认行为。");
            }
            return;
        }

        if (CompanionWorkInstruction.TryParse(text, out var work, out string problem))
        {
            string error = problem ?? CompanionWorkPanel.Start(command.Room, work, result => Reply(command, result));
            Reply(command, error ?? "已收到委托，等待随从响应。");
            return;
        }
        var action = CompanionChatAction.Parse(text);
        if (action == null)
        {
            Reply(command, "可以说「跟随我」「采集木材」「建造木墙」「建造木墙 1500,1500」「采收附近成熟的橄榄」「拾取附近物品」「制作一把木弓」「移动到 1500,1500」「探索」「撤退」或「停止当前任务」。");
            return;
        }
        var failure = PanelTasks.StartChat(action, result => Reply(command, result));
        Reply(command, failure ?? "已接单，正在核对游戏状态。");
    }

    static void CheckBehavior()
    {
        if (_behaviorReply is not { } pending) return;
        if (!CompanionControls.Matches(pending.Command.Room))
        {
            _behaviorReply = null;
            return;
        }
        string detail = pending.Desired == CompanionBehavior.None
            ? (!CompanionControls.HasGuard ? "随从已停止。" : null)
            : CompanionControls.Activity switch
            {
                CompanionActivity.Following => "正在跟随。",
                CompanionActivity.Holding => "随从已就绪，正在待命。",
                CompanionActivity.Fighting => "正在战斗。",
                CompanionActivity.Dodging => "正在闪避。",
                CompanionActivity.PickingUp => "正在拾取白名单物品。",
                CompanionActivity.Gathering => "正在采集，委托结束后会按所选行为行动。",
                CompanionActivity.Building => "正在建造，委托结束后会按所选行为行动。",
                CompanionActivity.NeedMeleeWeapon => "已就绪，战斗需要可用的近战武器。",
                _ => null
            };
        if (detail == null && pending.Desired != CompanionBehavior.None && !CompanionControls.HasGuard)
            detail = string.IsNullOrEmpty(CompanionControls.Notice) ? "随从已退出。" : CompanionControls.Notice;
        if (detail == null && Environment.TickCount64 >= pending.Deadline)
            detail = "暂未收到随从确认，可以在随从面板查看状态。";
        if (detail == null) return;
        _behaviorReply = null;
        Reply(pending.Command, detail);
    }

    static void Reply(Command command, string detail)
    {
        var message = ChatLogMessage.DirectText(detail, ChatMessageType.DeveloperInfo, command.Name);
        message.Silent = true;
        ChatLogManager.SendLocalChatMessage(message);
        StartupHook.Log($"聊天指令回执 [{command.Name}] {detail}");
    }
}
