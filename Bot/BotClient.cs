using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;

namespace RomesteadBot;

/// <summary>
/// 最小连通测试：握手 → 版本校验 → 登录 → 位置同步
/// 目标只是证明 Bot 能被当成合法客户端接纳，不含任何游戏行为
/// </summary>
public class BotClient
{
    public const string ConnectionKey = "Romestead";
    public const int DefaultPort = 8050;

    readonly bool _tracePackets;
    readonly EventBasedNetListener _listener;
    readonly NetManager _net;
    NetPeer _server;
    readonly List<string> _log = new();
    ushort _nextRequestId = 1000;

    public bool Connected { get; private set; }
    public string LastError { get; private set; }
    public IReadOnlyList<string> Log => _log;

    public BotClient(bool tracePackets = true)
    {
        _tracePackets = tracePackets;
        _listener = new EventBasedNetListener();
        _net = new NetManager(_listener)
        {
            AutoRecycle = true,
            DisconnectTimeout = 5000,
            EnableStatistics = false,
        };

        _listener.PeerConnectedEvent += p =>
        {
            _server = p;
            Connected = true;
            Say($"已连接 peer#{p.Id} {p.Address}:{p.Port}");
        };
        _listener.PeerDisconnectedEvent += (p, info) =>
        {
            Connected = false;
            Say($"断开 peer#{p.Id} 原因={info.Reason}");
        };
        _listener.NetworkErrorEvent += (ep, err) =>
        {
            LastError = $"{err} @ {ep}";
            Say("网络错误: " + LastError);
        };
        _listener.NetworkReceiveEvent += OnReceive;
    }

    void OnReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
    {
        var data = reader.GetRemainingBytes();
        reader.Recycle();
        if (data == null || data.Length == 0) return;

        var f = MessageCodec.Parse(data);
        switch (f.Op)
        {
            case MessageCodec.OpGetResponse:
                Say($"← get响应 handler={f.HandlerId} {f.Payload.Length}B{(f.Compressed ? " (gzip)" : "")}");
                try { OnResponse?.Invoke(f.HandlerId, f.Payload, f.Compressed); }
                catch (Exception e) { Say("响应处理异常: " + e.GetType().Name + ": " + e.Message); }
                break;

            case MessageCodec.OpEventBus:
            case 3:
            case 7:
            case MessageCodec.OpForwardToOthers:
            case MessageCodec.OpForwardToAll:
                if (_tracePackets) Say($"← op{f.Op} [{f.Key}] {f.Payload.Length}B{(f.Compressed ? " (gzip)" : "")}");
                try { OnEvent?.Invoke(f.Key, f.Payload, f.Compressed); }
                catch (Exception e) { Say("事件处理异常: " + e.GetType().Name + ": " + e.Message); }
                break;

            default:
                if (_tracePackets) Say($"← op={f.Op} {f.Payload.Length}B");
                break;
        }
    }

    /// <summary>收到 op 2 事件时触发（key, 载荷, 是否 gzip）</summary>
    public event Action<string, byte[], bool> OnEvent;

    /// <summary>收到 op 5 get 响应时触发（handlerId, 载荷, 是否 gzip）</summary>
    public event Action<ushort, byte[], bool> OnResponse;

    void Say(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
        if (_log.Count == 1024) _log.RemoveRange(0, 256);
        _log.Add(line);
        Console.WriteLine(line);
    }

    public bool Start(int localPort = 0)
    {
        if (!_net.Start(localPort))
        {
            LastError = "NetManager 启动失败";
            return false;
        }
        Say($"NetManager 监听端口 {_net.LocalPort}");
        return true;
    }

    /// <summary>连接服务端；key 必须与服务端 Config.ConnectionKey 一致</summary>
    public bool Connect(string host, int port)
    {
        Say($"连接 {host}:{port} (key={ConnectionKey})");
        // 必须在 Connect 之前设置，否则本次连接仍用默认值（只重试约 2.5 秒）
        if (host == "127.0.0.1" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            _net.MaxConnectAttempts = 1000;
        _net.Connect(host, port, ConnectionKey);
        return true;
    }

    /// <summary>驱动网络循环，直到连接成功或超时</summary>
    public bool WaitConnected(int timeoutMs = 20000, CancellationToken cancellation = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            cancellation.ThrowIfCancellationRequested();
            _net.PollEvents();
            if (Connected) return true;
            System.Threading.Thread.Sleep(15);
        }
        LastError ??= "连接超时";
        return false;
    }

    /// <summary>简单驱动一段时间的网络循环</summary>
    public void Pump(int ms, CancellationToken cancellation = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            cancellation.ThrowIfCancellationRequested();
            _net.PollEvents();
            System.Threading.Thread.Sleep(15);
        }
    }

    internal ushort ReserveRequestId()
    {
        if (_nextRequestId == ushort.MaxValue) _nextRequestId = 1000;
        return _nextRequestId++;
    }

    internal bool PumpUntil(Func<bool> done, int timeoutMs, CancellationToken cancellation = default)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (Connected && !done() && timer.ElapsedMilliseconds < timeoutMs)
        {
            cancellation.ThrowIfCancellationRequested();
            _net.PollEvents();
            if (!done()) Thread.Sleep(10);
        }
        cancellation.ThrowIfCancellationRequested();
        return done();
    }

    public void Send(byte[] payload, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
    {
        if (_server == null || !Connected)
        {
            Say("未连接，发送丢弃");
            return;
        }
        _server.Send(payload, 0, payload.Length, method);
    }

    public void Stop()
    {
        try { _net.Stop(); }
        catch { }
        finally
        {
            Connected = false;
            _server = null;
        }
    }
}
