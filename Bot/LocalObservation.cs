using System;
using System.Linq;
using System.Text.Json;
using CandideServer.MessageModels.Chunks;
using CandideServer.MessageModels.Players;
using Microsoft.Xna.Framework;

namespace RomesteadBot;

/// <summary>在本地房间确认登录同步与一块地形可读。</summary>
static class LocalObservation
{
    public static void Run(string[] args)
    {
        if (args.Length is < 3 or > 5 || !ushort.TryParse(args[1], out var port) || port == 0)
            throw new ArgumentException("用法: RomesteadBot observe <本地端口> <测试角色名> [次数] [间隔毫秒]");

        var save = SaveIo.LoadCharacter(args[2]);
        var reflection = SaveIo.Reflection;
        var client = new BotClient(tracePackets: false);
        int samples = args.Length > 3 ? int.Parse(args[3]) : 1;
        int intervalMs = args.Length > 4 ? int.Parse(args[4]) : 1000;
        if (samples < 1 || samples > 1000 || intervalMs < 100)
            throw new ArgumentException("采样次数须为 1 至 1000，间隔至少 100 毫秒。");

        using var cancellation = new CancellationTokenSource();
        void StopOnCancel(object sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        }
        Console.CancelKeyPress += StopOnCancel;


        try
        {
            if (!client.Start())
                throw new InvalidOperationException("启动失败: " + client.LastError);
            client.Connect("127.0.0.1", port);
            if (!client.WaitConnected(5000, cancellation.Token))
                throw new InvalidOperationException("连接失败: " + client.LastError);

            var version = LoginFlow.CheckVersion(client, reflection, cancellation: cancellation.Token);
            if (version == null)
                throw new InvalidOperationException("版本校验未收到响应。");
            if (!version.Compatible)
                throw new InvalidOperationException("服务端版本不兼容。");
            if (version.IsPasswordProtected)
                throw new InvalidOperationException("观察入口目前支持无需密码的自建本地房。");

            var login = LoginFlow.Login(client, reflection, save, save.CharacterModel.Name, cancellation: cancellation.Token);
            if (login == null)
                throw new InvalidOperationException("登录未收到响应。");

            var state = login.FullGameState;
            var config = state?.Config;
            if (state?.GameDescription == null || config == null)
                throw new InvalidOperationException("登录响应缺少世界配置。");
            var character = state.Players?.FirstOrDefault(p => p.PlayerId == login.PlayerId)?.Model?.Character;
            if (character == null || character.EntityId != save.CharacterModel.EntityId)
                throw new InvalidOperationException("登录响应未同步预期测试角色。");
            if (character.WorldId != state.OutsideWorldId)
                throw new InvalidOperationException("测试角色须在室外世界，当前处于其他区域。");
            if (config.ChunkSize.X <= 0 || config.ChunkSize.Y <= 0 || config.TileSize.X <= 0 || config.TileSize.Y <= 0)
                throw new InvalidOperationException("服务端地格配置无效。");

            var position = character.Position;
            var characterObservedAt = DateTimeOffset.Now;
            void TrackPosition(string key, byte[] payload, bool compressed)
            {
                if (key != "player-updates") return;
                if (MessageCodec.DecodeDynamic(reflection, payload, compressed) is not PlayerUpdatesMessage update) return;
                var player = update.Messages?.FirstOrDefault(entry => entry?.PlayerId == login.PlayerId);
                if (player == null) return;
                position = player.Position;
                characterObservedAt = DateTimeOffset.Now;
            }

            client.OnEvent += TrackPosition;
            try
            {
                for (int sequence = 1; sequence <= samples; sequence++)
                {
                    if (sequence > 1)
                        client.Pump(intervalMs, cancellation.Token);
                    if (!client.Connected)
                        throw new InvalidOperationException("观察过程中与房主断开。");

                    var observedPosition = position;
                    var observedAt = characterObservedAt;
                    var cx = (int)Math.Floor(observedPosition.X / (config.ChunkSize.X * (double)config.TileSize.X));
                    var cy = (int)Math.Floor(observedPosition.Y / (config.ChunkSize.Y * (double)config.TileSize.Y));
                    var chunk = RequestChunk(client, reflection, new Point(cx, cy),
                        (ushort)(100 + sequence), cancellation.Token);

                    var result = new
                    {
                        Sequence = sequence,
                        ObservedAt = DateTimeOffset.Now,
                        CharacterObservedAt = observedAt,
                        GameVersion = $"{version.Version.Major}.{version.Version.Minor}.{version.Version.Patch}",
                        state.GameDescription.GameId,
                        config.WorldSeed,
                        character.WorldId,
                        login.PlayerId,
                        Position = new { observedPosition.X, observedPosition.Y, observedPosition.Z },
                        Chunk = new
                        {
                            X = cx,
                            Y = cy,
                            Tiles = chunk.Tiles.Length,
                            Entities = chunk.Entities?.Count,
                            Crops = chunk.Crops?.Length,
                        },
                    };
                    Console.WriteLine("OBSERVATION " + JsonSerializer.Serialize(result));
                }
            }
            finally
            {
                client.OnEvent -= TrackPosition;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.WriteLine("观察已取消。");
            Environment.ExitCode = 2;
        }
        finally
        {
            Console.CancelKeyPress -= StopOnCancel;
            client.Stop();
        }
    }

    static ChunkDataMessage RequestChunk(BotClient client, CandideCreator.Shared.Serialization.CandideReflection reflection, Point location, ushort handlerId, CancellationToken cancellation)
    {

        ChunkDataMessage chunk = null;
        Exception decodeError = null;

        void ReadResponse(ushort id, byte[] payload, bool compressed)
        {
            if (id != handlerId) return;
            try
            {
                chunk = MessageCodec.DecodeDynamic(reflection, payload, compressed) as ChunkDataMessage;
            }
            catch (Exception error)
            {
                decodeError = error;
            }
        }

        client.OnResponse += ReadResponse;
        try
        {
            client.Send(MessageCodec.BuildGetRequest(reflection, handlerId, "get-chunk", location));
            client.Pump(2000, cancellation);
        }
        finally
        {
            client.OnResponse -= ReadResponse;
        }

        if (decodeError != null)
            throw new InvalidOperationException("地块响应解码失败。", decodeError);
        if (chunk?.Tiles is not { Length: > 0 } || chunk.Position != location)
            throw new InvalidOperationException($"未收到有效地块数据 ({location.X}, {location.Y})。");
        return chunk;
    }
}

