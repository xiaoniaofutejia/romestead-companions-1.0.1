using CandideServer.Entities;
using Microsoft.Xna.Framework;

namespace RomesteadBot;

sealed class CampfireCrafting(Navigator navigator)
{
    public const string Station = "campfire";
    const float Range = 32f;
    static readonly Guid PlacedCampfire = new("5a3eea41-dfc3-49d7-ace6-65e511ba4b0f");
    static readonly Guid SpawnCampfire = new("c1496246-784d-445a-acda-94b4b3c1af0a");

    public static bool IsUsable(ServerEntityModel entity)
        => (entity.BaseId == SpawnCampfire || (entity.BaseId == PlacedCampfire
                && entity.Parameters?.TryGetValue("owner_character_id", out var owner) == true
                && Guid.TryParse(owner, out var character) && character != Guid.Empty))
            && (entity.MaxHealth <= 0f || entity.Health > 0f);

    public static bool InRange(Vector3 player, Vector3 station)
    {
        float dx = player.X - station.X;
        float dy = player.Y - station.Y;
        return dx * dx + dy * dy <= Range * Range && MathF.Abs(player.Z - station.Z) <= 16f;
    }

    public PlayStation Describe(ServerEntityModel entity, Vector3 player)
    {
        var (x, y) = navigator.Terrain.PixelToTile(entity.Position.X, entity.Position.Y);
        return new PlayStation(Station, x, y, InRange(player, entity.Position));
    }

    public bool Confirm(IEnumerable<ServerEntityModel> candidates, Vector3 position, Guid world,
        Func<Vector3> confirmedPosition, CancellationToken cancellation)
    {
        foreach (var candidate in candidates.Where(entry => InRange(position, entry.Position)))
        {
            var (x, y) = navigator.Terrain.PixelToChunk(candidate.Position.X, candidate.Position.Y);
            var chunk = navigator.RefreshChunk(x, y, cancellation: cancellation);
            var station = chunk?.Entities?.FirstOrDefault(entry => entry?.Id == candidate.Id && entry.WorldId == world);
            if (station != null && station.BaseId == candidate.BaseId && IsUsable(station)
                && InRange(confirmedPosition(), station.Position))
                return true;
        }
        return false;
    }
}
