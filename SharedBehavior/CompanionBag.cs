#nullable enable
using System;
using System.IO;
using System.Text.Json;

namespace RomesteadCompanion;

internal enum BagSection { Pack, Equipment, Secondary, Trash }
internal enum BagAction { Equipment, Sort, Craft, SwitchWeapons }

internal sealed record BagSlot(BagSection Section, int Index, Guid Item, string Name, int Count, int EquipmentType)
{
    public string BaseItem { get; init; } = "";
    public int? Tier { get; init; }
    public int? UsesLeft { get; init; }
}
internal sealed record BagSnapshot(Guid Session, Guid Game, Guid World, int Port, int Leader, int Player, Guid Entity,
    string Role, long Updated, int Revision, BagSlot[] Slots, int Capacity, Guid Reply, string Message)
{
    public ulong? Money { get; init; }
    public int TrashCapacity { get; init; }
    public BagSlot[]? Trash { get; init; }
    public string[]? Recipes { get; init; }
}
internal sealed record BagCommand(Guid Id, Guid Session, Guid World, int Revision, long Created, BagSection From,
    int Slot, Guid Item, BagSection To, int Destination)
{
    public BagAction Action { get; init; }
    public string? Recipe { get; init; }
}

internal static class CompanionBag
{
    public const float Reach = 48f;
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static bool IsFresh(long stamp, long now) => stamp >= 0 && stamp <= now && now - stamp <= 2500;

    public static string Address(Guid game, int port, int leader, int player, Guid entity) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RomesteadBot", "bags",
        $"{game:N}-{port}-{leader}-{player}-{entity:N}");

    public static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static void Write<T>(string path, T message)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CompanionControl.WriteAtomic(path, JsonSerializer.Serialize(message));
    }
}
