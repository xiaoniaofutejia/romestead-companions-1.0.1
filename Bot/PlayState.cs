using System.Text.Json;
using System.Text.Json.Serialization;

namespace RomesteadBot;

record PlayPoint(float X, float Y, float Z);
record PlayPosition(PlayPoint Pixels, int TileX, int TileY, float? Health, DateTimeOffset ObservedAt);
record PlayMap(int MinX, int MinY, string[] Rows)
{
    public char At(int x, int y)
    {
        long row = (long)y - MinY;
        long column = (long)x - MinX;
        return row >= 0 && row < Rows.Length && column >= 0 && column < Rows[row].Length
            ? Rows[(int)row][(int)column]
            : '?';
    }
}

record PlayCrop(string Target, string Crop, int X, int Y, int Stage, bool Ripe);
record PlayForage(string Target, string Resource, int X, int Y);
record PlayFlint(string Target, int X, int Y, PlayWaypoint? Rock, PlayWaypoint? Tree = null);
record PlayTimber(string Target, string Kind, int X, int Y, float? Health = null, string? LogTarget = null);
record PlayLootChest(string Target, int X, int Y, int? State);
record PlayItem(string Target, string Item, int X, int Y, int Count);
record PlayStack(string Item, int Count);
record PlayQuestRequirement(string Id, string Type, string? Target, int Progress, int Required);
record PlayQuest(string Quest, string State, IReadOnlyDictionary<string, int> Objectives, bool CanTurnIn,
    string[]? RewardRecipes = null, PlayQuestRequirement[]? Requirements = null)
{
    public static HashSet<string> MissingCollectItems(IEnumerable<PlayQuest> quests)
        => quests.SelectMany(quest => quest.Requirements ?? [])
            .Where(requirement => requirement.Type == "collect" && requirement.Progress < requirement.Required)
            .Select(requirement => requirement.Target).OfType<string>().ToHashSet(StringComparer.Ordinal);
}
record PlayPlaceable(string Item, string Construction, int Count, int Width, int Height, int RangeTiles);
record PlayStation(string Kind, int X, int Y, bool InRange);
record PlaySite(string Target, string Kind, string Resource, int X, int Y, DateTimeOffset LastSeen, bool? Visible = null);
record PlayFailure(string Action, string? Target, int? X, int? Y, string Status, string Detail, DateTimeOffset ObservedAt)
{
    public bool Matches(PlayAction action) => Action == action.Action && Target == action.Target && X == action.X && Y == action.Y;
}
record PlayTaskMemory(string? Goal, PlayFailure[] RecentFailures);
record PlayFacility(Guid Id, string Item, int X, int Y);
record PlayWorldInfo(Guid GameId, DateTime Created, DateTime? LastPlayed, double TimePlayedSeconds, int Tier);
record PlayCheckpoint(Guid WorldId, int WorldSeed, PlayWaypoint Tile, PlayStack[] Inventory,
    PlayStack[] Equipment, PlayStack[] SecondaryEquipment, string Sha256);
record PlayRecipe(string Recipe, string Product, int Count, string? Station, PlayStack[] Materials, bool CanCraft, bool CanEquip);
record PlayPlayer(int PlayerId, PlayPoint Pixels, float Health, DateTimeOffset ObservedAt);
record PlayEntity(string Target, string Type, int X, int Y);

record PlayState(long Revision, DateTimeOffset CapturedAt, Guid WorldId, int WorldSeed, PlayPosition Position,
    PlayMap Map, PlayCrop[] Crops, PlayItem[] GroundItems, PlayEntity[] Entities, PlayPlayer[] Teammates,
    PlayStack[]? Inventory, int? FreeSlots, PlayStack[]? Equipment, PlayStack[]? SecondaryEquipment,
    PlayRecipe[] Recipes, PlayPlaceable[] Placeables, PlayNavigation Navigation, PlayWaypoint? ResumeTarget, PlayQuest[] Quests,
    PlayForage[] Forage, PlayStation[]? Stations = null, PlayFlint[]? Flint = null, PlayTimber[]? Timber = null,
    PlayLootChest[]? LootChests = null, PlaySite[]? KnownSites = null, PlayTaskMemory? TaskMemory = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
record PlayAction(long Revision, string Action, int? X = null, int? Y = null, string? Target = null);

record PlayOutcome(string Status, string Detail, string? Item = null, Guid? FacilityId = null)
{
    public bool Completed => Status == "completed";

    public static PlayOutcome Complete(string detail, string? item = null, Guid? facilityId = null)
        => new("completed", detail, item, facilityId);
    public static PlayOutcome Reject(string detail) => new("rejected", detail);
    public static PlayOutcome Unknown(string detail) => new("outcome_unknown", detail);
}

static class PlayJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
#if NET9_0_OR_GREATER
        RespectRequiredConstructorParameters = true,
#endif
    };
}

