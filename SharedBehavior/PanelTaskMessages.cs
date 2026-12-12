#nullable enable

using System;
using System.IO;
using System.Text.Json;

namespace RomesteadCompanion;

internal enum PanelTaskMode { Manual, Adventure, Harvest }
internal enum PanelTaskPhase { Joining, Ready, Working, Completed, Stopped, Failed }

internal sealed record PanelTaskStart(string Character, int Port, Guid GameId, int ParentId,
    PanelTaskMode Mode, string? Goal, int Limit);

internal sealed record PanelTaskRequest(long Sequence, long Revision, string Action, string? Target = null,
    int? X = null, int? Y = null);

internal sealed record PanelTaskTarget(string Action, string Id, string Label, bool Available = true);

internal sealed record PanelTaskView(long Revision, int X, int Y, float? Health, int? FreeSlots,
    bool CanExplore, bool CanRetreat, bool CanResume, PanelTaskTarget[] Targets, string[] Inventory, string[] Equipment);

internal sealed record PanelTaskStatus(PanelTaskPhase Phase, string Detail, long Sequence = 0,
    PanelTaskView? View = null);

internal readonly record struct PanelTaskFiles(string Run)
{
    public string Start => Run + ".task-start";
    public string Request => Run + ".task-request";
    public string Status => Run + ".task-status";
    public string Stop => Run + ".task-stop";

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static T? Read<T>(string path) where T : class
    {
        try
        {
            var content = CompanionControl.Read(path);
            return content == null ? null : JsonSerializer.Deserialize<T>(content, Json);
        }
        catch (JsonException) { return null; }
    }

    public static void Write<T>(string path, T data) =>
        CompanionControl.WriteAtomic(path, JsonSerializer.Serialize(data, Json));
}

