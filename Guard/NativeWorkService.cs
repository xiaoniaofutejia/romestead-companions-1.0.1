using System;
using System.IO;
using RomesteadCompanion;
using Shared.Entity;

namespace RomesteadGuard;

internal readonly record struct WorkStep(WorkPhase Phase, string Message)
{
    public static WorkStep Running(string message) => new(WorkPhase.Running, message);
    public static WorkStep Done(string message) => new(WorkPhase.Succeeded, message);
    public static WorkStep Fail(string message) => new(WorkPhase.Failed, message);
}

internal interface INativeCompanionWork
{
    WorkStep Tick(EntityWrapper self, EntityWrapper leader, NativeCombatInput input);
    void Stop(NativeCombatInput input);
}

internal sealed class NativeWorkService(string stopPath)
{
    readonly string orders = Path.ChangeExtension(stopPath, ".work");
    readonly string results = Path.ChangeExtension(stopPath, ".work-result");
    readonly string cancellations = Path.ChangeExtension(stopPath, ".work-cancel");
    Guid lastId;
    CompanionWorkOrder? order;
    INativeCompanionWork? executor;
    CompanionWorkResult? result;
    bool dirty;
    long nextPoll, deadline;
    public bool Pending => order != null;
    public CompanionActivity Activity => order?.Kind == CompanionWorkKind.Gather
        ? CompanionActivity.Gathering : CompanionActivity.Building;

    public void Poll(NativeCombatInput input)
    {
        long now = Environment.TickCount64;
        if (now < nextPoll) return;
        nextPoll = now + 150;
        Flush();
        if (order == null && File.Exists(orders) &&
            CompanionWorkFile.Read<CompanionWorkOrder>(orders) is { } next && next.Id != lastId)
        {
            lastId = next.Id;
            order = next;
            deadline = now + 300000;
            if (!next.Valid) { Fail(input, "任务目标、区域或坐标无效。"); return; }
            Report(WorkPhase.Running, "已接单，等待与主人同处指定区域。");
        }
        if (order == null) return;
        if (File.Exists(cancellations) && Guid.TryParse(CompanionControl.Read(cancellations), out var id) && id == lastId)
            Finish(input, WorkPhase.Cancelled, "任务已取消。");
        else if (now >= deadline)
            Fail(input, "任务超时，已停止操作。");
    }

    // Before the guest finishes joining it can briefly be in a different area from its host.
    public void LoseContext(NativeCombatInput input)
    {
        if (executor != null) Fail(input, "主人或随从已离开作业区域，任务结束。");
    }

    public bool Tick(EntityWrapper self, EntityWrapper leader, NativeCombatInput input, CombatGuard combat)
    {
        if (order == null) return false;
        if (self.WorldId != order.World || leader.WorldId != order.World)
        {
            Fail(input, "主人或随从已离开指定区域，请在当前区域重新下令。");
            return false;
        }
        try
        {
            if (executor == null)
            {
                combat.Suspend(input);
                executor = order.Kind == CompanionWorkKind.Gather ? new NativeGatherWork(order) : new NativeBuildWork(order);
            }
            var step = executor.Tick(self, leader, input);
            if (step.Phase == WorkPhase.Running) { Report(step.Phase, step.Message); return true; }
            Finish(input, step.Phase, step.Message);
        }
        catch (Exception ex)
        {
            GuardLog.Write($"work-error {lastId} {ex}");
            Fail(input, "任务未完成：" + ex.Message);
        }
        return false;
    }

    public void Fail(NativeCombatInput input, string reason)
    {
        if (order != null) Finish(input, WorkPhase.Failed, reason);
    }

    void Finish(NativeCombatInput input, WorkPhase phase, string message)
    {
        try { executor?.Stop(input); }
        catch (Exception ex) { GuardLog.Write($"work-stop-error {lastId} {ex}"); }
        finally { if (executor != null) input.Clear(); }
        executor = null;
        order = null;
        Report(phase, message);
    }

    void Report(WorkPhase phase, string message)
    {
        if (result?.Id == lastId && result.Phase == phase && result.Message == message) return;
        result = new CompanionWorkResult(lastId, phase, message);
        dirty = true;
        GuardLog.Write($"work {lastId} {phase} {message}");
        Flush();
    }

    void Flush()
    {
        if (!dirty) return;
        try { CompanionWorkFile.Write(results, result); dirty = false; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
