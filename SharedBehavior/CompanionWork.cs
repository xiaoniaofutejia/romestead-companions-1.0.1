#nullable enable
using System;
using System.Text.Json;

namespace RomesteadCompanion;

internal enum CompanionWorkKind { Gather, Build }
internal enum WorkPhase { Running, Succeeded, Failed, Cancelled }
internal sealed record CompanionWorkOrder(Guid Id, CompanionWorkKind Kind, string Target, Guid World, int? X, int? Y)
{
    public bool Valid => Id != Guid.Empty && World != Guid.Empty && Enum.IsDefined(Kind) &&
        !string.IsNullOrWhiteSpace(Target) && Target.Length <= 256 && X.HasValue == Y.HasValue &&
        (Kind == CompanionWorkKind.Build || !X.HasValue);
}
internal sealed record CompanionWorkResult(Guid Id, WorkPhase Phase, string Message);

internal static class CompanionWorkFile
{
    public static T? Read<T>(string path) where T : class
    {
        var json = CompanionControl.Read(path);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }

    public static void Write<T>(string path, T value) =>
        CompanionControl.WriteAtomic(path, JsonSerializer.Serialize(value));
}
