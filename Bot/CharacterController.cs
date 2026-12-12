using System;
using System.Diagnostics;
using System.Threading;
using CandideCreator.Shared.Helpers;
using CandideCreator.Shared.Serialization;
using CandideServer.Entities.Controllers;
using CandideServer.MessageModels.Players;
using LiteNetLib;
using Microsoft.Xna.Framework;

namespace RomesteadBot;

/// <summary>
/// 同步本角色的位置与方向键状态，供游戏客户端驱动远端角色的步态。
/// </summary>
public class CharacterController
{
    readonly BotClient _bot;
    readonly CandideReflection _refl;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    Vector3 _movementInput;
    bool _movementKeysDown;

    public int PlayerId { get; }
    public Microsoft.Xna.Framework.Vector3 Position { get; set; }
    public float Direction { get; set; }
    public float Health { get; set; } = 100f;

    /// <summary>当前速度，用于合成 Velocity 让其他客户端动画自然</summary>
    public Microsoft.Xna.Framework.Vector3 Velocity { get; set; }

    /// <summary>移动速度上限（像素/秒）。玩家常速约 128</summary>
    public float MaxSpeed { get; set; } = 128f;

    public CharacterController(BotClient bot, CandideReflection refl, int playerId, Microsoft.Xna.Framework.Vector3 startPos)
    {
        _bot = bot;
        _refl = refl;
        PlayerId = playerId;
        Position = startPos;
    }

    // 以进房后实际角色位置初始化。存档可能来自另一个世界或室内区域。
    public static CharacterController FromLogin(BotClient bot, CandideReflection reflection, LoginResponseMessage login)
    {
        var character = login.FullGameState?.Players?
            .FirstOrDefault(player => player.PlayerId == login.PlayerId)?.Model?.Character
            ?? throw new InvalidOperationException("服务端未同步自己的角色。");

        return new CharacterController(bot, reflection, login.PlayerId, character.Position) { Direction = character.Direction };
    }

    public bool ConfirmPosition(float x, float y, float tolerance, int timeoutMs, CancellationToken cancellation = default)
    {
        if (Health <= 0) return false;
        bool confirmed = false;
        void ReadPosition(string key, byte[] payload, bool compressed)
        {
            if (key != "player-updates") return;
            if (MessageCodec.DecodeDynamic(_refl, payload, compressed) is not PlayerUpdatesMessage update) return;

            var player = update.Messages?.FirstOrDefault(message => message?.PlayerId == PlayerId);
            if (player == null) return;

            float dx = x - player.Position.X;
            float dy = y - player.Position.Y;
            confirmed = dx * dx + dy * dy <= tolerance * tolerance;
        }

        _bot.OnEvent += ReadPosition;
        try
        {
            Velocity = Microsoft.Xna.Framework.Vector3.Zero;
            SendUpdate();
            _bot.PumpUntil(() => confirmed || Health <= 0, timeoutMs, cancellation);
            return confirmed && Health > 0;
        }
        finally
        {
            _bot.OnEvent -= ReadPosition;
        }
    }

    void SendUpdate() => SendUpdate((float)_clock.Elapsed.TotalSeconds);

    /// <summary>使用本次会话的累计秒数同步角色。</summary>
    public void SendUpdate(float dt)
    {
        var msg = new PlayerUpdateMessage
        {
            PlayerId = PlayerId,
            Position = Position,
            Direction = Direction,
            Velocity = Velocity,
            Acceleration = _movementInput,
            UpdateTime = TimeSpan.FromSeconds(dt),
            Health = Health,
        };
        var bytes = MessageCodec.BuildEvent(_refl, "player-update", msg);
        // 真实客户端：reliable:false, ordered:true
        _bot.Send(bytes, DeliveryMethod.Sequenced);
    }

    /// <summary>朝目标点移动 durMs 毫秒，边移动边按 20Hz 上报</summary>
    public void MoveTo(Microsoft.Xna.Framework.Vector3 target, int durMs = 2000, CancellationToken cancellation = default)
    {
        try
        {
            MoveSegment(target, durMs, cancellation);
        }
        finally
        {
            StopMovement();
        }
    }

    internal void MoveSegment(Vector3 target, int durMs, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Health <= 0 || !_bot.Connected) return;
        var start = Position;
        var delta = new Vector2(target.X - start.X, target.Y - start.Y);
        var dist = delta.Length();
        if (dist < 0.01f) { Console.WriteLine("[移动] 已在目标附近"); return; }

        durMs = Math.Max(durMs, (int)Math.Ceiling(dist / MaxSpeed * 1000f));
        var speed = dist * 1000f / durMs;
        Direction = delta.To8Direction();
        _movementInput = new Vector3(delta / dist, 0f);
        Velocity = _movementInput * speed;
        if (!_movementKeysDown)
        {
            const int defaultMovementKeysStatus = 0;
            _bot.Send(MessageCodec.BuildEvent(_refl, "player-action-int",
                (PlayerId, PlayerActionTypes.MovementKeysPressed, defaultMovementKeysStatus)));
            _movementKeysDown = true;
        }

        Console.WriteLine($"[移动] -> ({target.X:F0},{target.Y:F0}) 距离 {dist:F0}px 速度 {speed:F0}px/s 用时 {durMs}ms");

        var segmentTime = Stopwatch.StartNew();
        while (_bot.Connected && Health > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            int elapsedMs = (int)Math.Min(segmentTime.ElapsedMilliseconds, durMs);
            float t = (float)elapsedMs / durMs;
            Position = new Vector3(start.X + delta.X * t, start.Y + delta.Y * t, start.Z);
            SendUpdate();
            if (elapsedMs == durMs) break;
            _bot.Pump(Math.Min(50, durMs - elapsedMs), cancellation);
        }
    }

    internal void StopMovement()
    {
        Velocity = Vector3.Zero;
        _movementInput = Vector3.Zero;
        if (!_movementKeysDown) return;
        _movementKeysDown = false;
        if (!_bot.Connected) return;
        _bot.Send(MessageCodec.BuildEvent(_refl, "player-action", (PlayerId, PlayerActionTypes.MovementKeysReleased)));
        if (Health > 0) SendUpdate();
        _bot.Pump(60);
    }

    /// <summary>原地待机，持续上报位置（保持在线）</summary>
    public void Idle(int ms, CancellationToken cancellation = default)
    {
        StopMovement();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_bot.Connected && Health > 0 && sw.ElapsedMilliseconds < ms)
        {
            cancellation.ThrowIfCancellationRequested();
            SendUpdate();
            _bot.Pump(100, cancellation);
        }
    }
}
