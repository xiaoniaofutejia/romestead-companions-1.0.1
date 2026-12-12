using System;
using CandideCreator.Shared.Models;
using CandideCreator.Shared.Serialization;
using CandideServer.MessageModels;
using CandideServer.MessageModels.Players;
using Shared.Models.Player;
using LiteNetLib;

namespace RomesteadBot;

/// <summary>
/// 登录流程：check-version(op4/get) → user-login(op4/get)
/// 两者都必须走 get 请求，服务端以 op 5 + 同 handlerId 回应。
/// user-login 的响应携带 PlayerId，这是后续 player-update 的必需条件。
/// </summary>
public static class LoginFlow
{
    public static readonly ReleaseVersion GameVersion = new ReleaseVersion(0u, 26u, 2u, 4u);

    /// <summary>发 check-version，等 op 5</summary>
    public static CheckVersionResponse CheckVersion(BotClient bot, CandideReflection refl, ushort handlerId = 1, CancellationToken cancellation = default)
    {
        var req = new CheckVersionRequest { Version = GameVersion };
        var bytes = MessageCodec.BuildGetRequest(refl, handlerId, "check-version", req);
        Console.WriteLine($"[登录] → check-version (op4 h={handlerId}) {bytes.Length}B");
        bot.Send(bytes);

        CheckVersionResponse resp = null;
        Action<ushort, byte[], bool> h = (id, payload, gz) =>
        {
            if (id != handlerId) return;
            try
            {
                var obj = MessageCodec.DecodeDynamic(refl, payload, gz);
                resp = obj as CheckVersionResponse;
                if (resp == null && obj != null)
                    Console.WriteLine("[登录] 响应类型异常: " + obj.GetType().FullName);
            }
            catch (Exception e) { Console.WriteLine("[登录] 解码失败: " + e.Message); }
        };
        bot.OnResponse += h;
        try { bot.PumpUntil(() => resp != null, 4000, cancellation); }
        finally { bot.OnResponse -= h; }

        if (resp == null) { Console.WriteLine("[登录] 无版本响应"); return null; }
        Console.WriteLine($"[登录] 服务端 {resp.Version.Major}.{resp.Version.Minor}.{resp.Version.Patch} 兼容={resp.Compatible} 需密码={resp.IsPasswordProtected}");
        return resp;
    }

    /// <summary>发 user-login（op 4 get），返回 PlayerId 与完整状态</summary>
    public static LoginResponseMessage Login(BotClient bot, CandideReflection refl,
        PlayerCharacterSaveModel save, string playerName, ushort handlerId = 2, CancellationToken cancellation = default)
    {
        var login = new LoginModelMessage
        {
            Name = playerName,
            Password = null,
            ExternalId = null,
            CharacterInfo = PlayerLoginModel.FromSaveModel(save),
            ViewArea = new Microsoft.Xna.Framework.Point(42, 36),
        };
        var bytes = MessageCodec.BuildGetRequest(refl, handlerId, "user-login", login);
        Console.WriteLine($"[登录] → user-login (op4 h={handlerId}) name={playerName} {bytes.Length}B");
        bot.Send(bytes);

        LoginResponseMessage resp = null;
        Action<ushort, byte[], bool> h = (id, payload, gz) =>
        {
            if (id != handlerId) return;
            try
            {
                var obj = MessageCodec.DecodeDynamic(refl, payload, gz);
                Console.WriteLine($"[登录] ← 响应类型 {obj?.GetType().Name ?? "null"}");
                resp = obj as LoginResponseMessage;
            }
            catch (Exception e) { Console.WriteLine("[登录] 解码失败: " + e.GetType().Name + ": " + e.Message); }
        };
        bot.OnResponse += h;
        try { bot.PumpUntil(() => resp != null, 8000, cancellation); }
        finally { bot.OnResponse -= h; }

        if (resp == null) { Console.WriteLine("[登录] 无登录响应"); return null; }
        Console.WriteLine($"[登录] 成功 PlayerId={resp.PlayerId}");
        return resp;
    }
}
