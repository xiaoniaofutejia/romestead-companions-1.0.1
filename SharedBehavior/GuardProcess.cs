#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace RomesteadCompanion;

internal sealed class GuardProcess : IDisposable
{
    readonly FileStream _roleLock;
    readonly string _run;
    Guid? _workId;
    public Process Client { get; }
    public string LogPath => _run + ".log";
    public string StatusPath => _run + ".status";
    public bool Active => !Client.HasExited;

    GuardProcess(Process client, FileStream roleLock, string run)
    {
        Client = client;
        _roleLock = roleLock;
        _run = run;
    }

    public static GuardProcess Start(string gameDir, string guardDll, string characterPath, string role,
        int port, int leader, Guid? gameId = null, CompanionBehavior? behavior = null)
    {
        if (!File.Exists(guardDll)) throw new FileNotFoundException("随从组件未安装。", guardDll);
        string character = Path.GetFullPath(characterPath);
        if (!File.Exists(character)) throw new FileNotFoundException("找不到随从角色档。", character);
        string folder = CompanionProfile.RunFolder(character);
        var roleLock = CompanionProfile.Lock(character);
        string run = Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            var start = new ProcessStartInfo(Path.Combine(gameDir, "Romestead.exe"), "-novid")
            {
                WorkingDirectory = gameDir,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.Environment["DOTNET_STARTUP_HOOKS"] = guardDll;
            start.Environment["ROMESTEAD_GUARD_CHARACTER"] = character;
            start.Environment["ROMESTEAD_GUARD_ROLE"] = role;
            start.Environment["ROMESTEAD_GUARD_PORT"] = port.ToString(CultureInfo.InvariantCulture);
            start.Environment["ROMESTEAD_GUARD_LEADER"] = leader.ToString(CultureInfo.InvariantCulture);
            start.Environment["ROMESTEAD_GUARD_PARENT"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            start.Environment["ROMESTEAD_GUARD_STOP"] = run + ".stop";
            start.Environment["ROMESTEAD_GUARD_LOG"] = run + ".log";
            start.Environment.Remove("ROMESTEAD_GUARD_CONTROL");
            start.Environment.Remove("ROMESTEAD_GUARD_GAME");
            if (behavior is { } selected)
            {
                CompanionControl.PublishBehavior(run + ".control", selected);
                start.Environment["ROMESTEAD_GUARD_CONTROL"] = run + ".control";
            }
            if (gameId is { } expected) start.Environment["ROMESTEAD_GUARD_GAME"] = expected.ToString("D");
            var client = Process.Start(start) ?? throw new IOException("无法启动随从游戏。");
            return new GuardProcess(client, roleLock, run);
        }
        catch
        {
            roleLock.Dispose();
            if (File.Exists(run + ".control")) File.Delete(run + ".control");
            throw;
        }
    }

    public void SetBehavior(CompanionBehavior behavior) => CompanionControl.PublishBehavior(_run + ".control", behavior);

    public Guid StartWork(CompanionWorkKind kind, string target, Guid world, int? x = null, int? y = null)
    {
        if (!Active) throw new InvalidOperationException("随从已离线。");
        if (_workId.HasValue && ReadWork()?.Phase is null or WorkPhase.Running)
            throw new InvalidOperationException("随从正在执行另一项指令。");
        var order = new CompanionWorkOrder(Guid.NewGuid(), kind, target?.Trim() ?? "", world, x, y);
        if (!order.Valid) throw new ArgumentException("请指定有效的任务目标、区域和地格。");
        CompanionWorkFile.Write(_run + ".work", order);
        _workId = order.Id;
        return order.Id;
    }

    public CompanionWorkResult? ReadWork()
    {
        var result = CompanionWorkFile.Read<CompanionWorkResult>(_run + ".work-result");
        return result != null && result.Id == _workId && Enum.IsDefined(result.Phase) ? result : null;
    }

    public void CancelWork(Guid id)
    {
        if (id == _workId) CompanionControl.WriteAtomic(_run + ".work-cancel", id.ToString("D"));
    }

    public void RequestStop()
    {
        if (Active) File.WriteAllText(_run + ".stop", "");
    }

    public void Dispose()
    {
        try
        {
            if (Active) RequestStop();
            else
            {
                File.Delete(_run + ".stop");
                File.Delete(_run + ".control");
                File.Delete(StatusPath);
                File.Delete(_run + ".work");
                File.Delete(_run + ".work-result");
                File.Delete(_run + ".work-cancel");
            }
        }
        finally
        {
            Client.Dispose();
            _roleLock.Dispose();
        }
    }
}

