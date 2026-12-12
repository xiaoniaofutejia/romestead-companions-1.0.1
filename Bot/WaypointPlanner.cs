namespace RomesteadBot;

record PlayWaypoint(int X, int Y);
record PlayNavigation(int VisitedAreas, PlayWaypoint[] NearFrontier, PlayWaypoint? Retreat, int? NearestThreatTiles,
    PlayWaypoint[]? Threats = null, int VisitedThisSession = 0);
record NavigationArea(int X, int Y, int Visits, ulong ObservedTiles);

/// <summary>Chooses nearby reachable frontiers and routes away from visible hostile entities.</summary>
sealed class WaypointPlanner
{
    public const int AreaSize = 8;
    const int MaximumSteps = 22;
    const int ThreatRadius = 6;
    public const int SiteRange = 2;
    static readonly (int x, int y)[] Directions = [(-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (1, -1), (-1, 1), (1, 1)];

    readonly Dictionary<(int x, int y), int> _visits = new();
    readonly Dictionary<(int x, int y), int> _sessionVisits = new();
    readonly Dictionary<(int x, int y), ulong> _observedTiles = new();
    (int x, int y)? _lastArea;

    public NavigationArea[] Save()
        => _observedTiles.Keys.Union(_visits.Keys).OrderBy(area => area.y).ThenBy(area => area.x)
            .Select(area => new NavigationArea(area.x, area.y, _visits.GetValueOrDefault(area), _observedTiles.GetValueOrDefault(area)))
            .ToArray();

    public void Restore(NavigationArea[] areas, int worldWidth, int worldHeight)
    {
        foreach (var area in areas)
        {
            if (area == null || area.X < 0 || area.X > (worldWidth - 1) / AreaSize
                || area.Y < 0 || area.Y > (worldHeight - 1) / AreaSize) continue;
            var key = (area.X, area.Y);
            if (area.Visits > 0) _visits[key] = area.Visits;
            if (area.ObservedTiles != 0) _observedTiles[key] = area.ObservedTiles;
        }
    }

    public PlayNavigation Read(PlayMap map, PlayPosition position, IEnumerable<PlayEntity> entities)
    {
        var start = (x: position.TileX, y: position.TileY);
        var area = Area(start);
        if (_lastArea != area)
        {
            int visits = _visits.GetValueOrDefault(area);
            if (visits < int.MaxValue) _visits[area] = visits + 1;
            _sessionVisits[area] = _sessionVisits.GetValueOrDefault(area) + 1;
            _lastArea = area;
        }

        for (int row = 0; row < map.Rows.Length; row++)
        for (int column = 0; column < map.Rows[row].Length; column++)
        {
            if (map.Rows[row][column] == '?') continue;
            var known = (x: map.MinX + column, y: map.MinY + row);
            var region = Area(known);
            _observedTiles[region] = _observedTiles.GetValueOrDefault(region) | ObservationBit(known);
        }

        var threats = entities.Where(entity => entity.Type is "Hostile" or "HostileSummon" or "Boss")
            .Select(entity => new PlayWaypoint(entity.X, entity.Y)).Distinct()
            .OrderBy(enemy => Distance(start, (enemy.X, enemy.Y))).Take(16).ToArray();
        var allowed = AvoidThreats(position, threats);
        var reachable = Reachable(map, start, allowed: allowed);
        var frontier = reachable
            .Where(entry => entry.Value >= 5 && IsFrontier(map, entry.Key))
            .Select(entry => (Tile: entry.Key, Steps: entry.Value,
                NewlyVisible: Directions.Count(step => !WasObserved((entry.Key.x + step.x, entry.Key.y + step.y)))))
            .OrderByDescending(entry => entry.NewlyVisible > 0)
            .ThenBy(entry => _visits.GetValueOrDefault(Area(entry.Tile)))
            .ThenByDescending(entry => entry.NewlyVisible)
            .ThenByDescending(entry => entry.Steps)
            .DistinctBy(entry => Area(entry.Tile))
            .Take(6).Select(entry => new PlayWaypoint(entry.Tile.x, entry.Tile.y)).ToArray();

        if (threats.Length == 0) return new PlayNavigation(_visits.Count, frontier, null, null, VisitedThisSession: _sessionVisits.Count);
        int startGap = NearestDistance(start, threats);
        PlayWaypoint? retreat = null;
        if (startGap <= ThreatRadius)
        {
            var safe = Reachable(map, start, 6, allowed);
            retreat = safe.Where(entry => entry.Value > 0 && NearestDistance(entry.Key, threats) > startGap)
                .OrderByDescending(entry => NearestDistance(entry.Key, threats))
                .ThenBy(entry => entry.Value)
                .Select(entry => new PlayWaypoint(entry.Key.x, entry.Key.y)).FirstOrDefault();
        }
        return new PlayNavigation(_visits.Count, frontier, retreat, startGap, threats, _sessionVisits.Count);
    }

    public static Func<(int x, int y), bool>? AvoidThreats(PlayPosition position, PlayWaypoint[]? threats)
    {
        if (threats is not { Length: > 0 }) return null;
        var start = (x: position.TileX, y: position.TileY);
        int minimum = Math.Clamp(NearestDistance(start, threats), 1, ThreatRadius + 2);
        return tile => threats.All(threat => Distance(tile, (threat.X, threat.Y)) >= minimum);
    }

    public PlayWaypoint? Toward(PlayMap map, PlayPosition position, PlayWaypoint target)
    {
        var start = (x: position.TileX, y: position.TileY);
        var reachable = Reachable(map, start);
        if (reachable.ContainsKey((target.X, target.Y))) return target;

        return reachable.Where(entry => entry.Value >= 4 && IsFrontier(map, entry.Key))
            .OrderBy(entry => Distance(entry.Key, (target.X, target.Y))
                + _sessionVisits.GetValueOrDefault(Area(entry.Key)) * 8)
            .Select(entry => new PlayWaypoint(entry.Key.x, entry.Key.y)).FirstOrDefault();
    }

    public PlayWaypoint? TowardSite(PlayMap map, PlayPosition position, PlayWaypoint target, PlayWaypoint[]? threats)
    {
        var start = (x: position.TileX, y: position.TileY);
        var destination = (x: target.X, y: target.Y);
        int currentGap = Distance(start, destination);
        var safe = AvoidThreats(position, threats);
        return Reachable(map, start, allowed: tile => tile != destination && (safe?.Invoke(tile) ?? true))
            .Select(entry => (Tile: entry.Key, Steps: entry.Value, Gap: Distance(entry.Key, destination)))
            .Where(entry => entry.Steps > 0 && entry.Gap < currentGap)
            .OrderBy(entry => entry.Gap > SiteRange)
            .ThenBy(entry => entry.Gap <= SiteRange ? entry.Steps : entry.Gap)
            .ThenBy(entry => entry.Steps)
            .Select(entry => new PlayWaypoint(entry.Tile.x, entry.Tile.y)).FirstOrDefault();
    }

    public static PlayWaypoint? CompanionStep(PlayState state, PlayWaypoint leader, int spacing,
        Func<(int x, int y), bool> allowed, Func<int, int, bool> recentlyFailed)
    {
        var start = (x: state.Position.TileX, y: state.Position.TileY);
        var target = (x: leader.X, y: leader.Y);
        int currentGap = Distance(start, target);
        return Reachable(state.Map, start, limit: 5, allowed: allowed)
            .Where(entry => entry.Value > 0 && !recentlyFailed(entry.Key.x, entry.Key.y))
            .Select(entry => (Tile: entry.Key, Steps: entry.Value, Gap: Distance(entry.Key, target)))
            .Where(entry => entry.Gap >= spacing && entry.Gap < currentGap)
            .OrderBy(entry => entry.Gap).ThenBy(entry => entry.Steps)
            .Select(entry => new PlayWaypoint(entry.Tile.x, entry.Tile.y)).FirstOrDefault();
    }

    public static PlayWaypoint? CompanionCover(PlayState state, PlayWaypoint leader, PlayWaypoint[] threats, int leash,
        Func<(int x, int y), bool> allowed, Func<int, int, bool> recentlyFailed)
    {
        if (threats.Length == 0) return null;
        var start = (x: state.Position.TileX, y: state.Position.TileY);
        var target = (x: leader.X, y: leader.Y);
        int currentGap = NearestDistance(start, threats);
        return Reachable(state.Map, start, limit: 5, allowed: allowed)
            .Where(entry => entry.Value > 0 && !recentlyFailed(entry.Key.x, entry.Key.y))
            .Select(entry => (Tile: entry.Key, Steps: entry.Value, AllyGap: Distance(entry.Key, target),
                EnemyGap: NearestDistance(entry.Key, threats)))
            .Where(entry => entry.AllyGap >= 2 && entry.AllyGap <= leash && entry.EnemyGap > currentGap)
            .OrderByDescending(entry => entry.EnemyGap).ThenBy(entry => entry.Steps)
            .Select(entry => new PlayWaypoint(entry.Tile.x, entry.Tile.y)).FirstOrDefault();
    }

    static Dictionary<(int x, int y), int> Reachable(PlayMap map, (int x, int y) start, int limit = MaximumSteps,
        Func<(int x, int y), bool>? allowed = null)
    {
        var distance = new Dictionary<(int x, int y), int> { [start] = 0 };
        var pending = new Queue<(int x, int y)>();
        pending.Enqueue(start);
        while (pending.TryDequeue(out var current))
        {
            int next = distance[current] + 1;
            if (next > limit) continue;
            foreach (var (dx, dy) in Directions)
            {
                var to = (x: current.x + dx, y: current.y + dy);
                if (map.At(to.x, to.y) != '.' || (allowed != null && !allowed(to))) continue;
                if (dx != 0 && dy != 0 && (map.At(to.x, current.y) != '.' || map.At(current.x, to.y) != '.')) continue;
                if (distance.TryAdd(to, next)) pending.Enqueue(to);
            }
        }
        return distance;
    }

    static bool IsFrontier(PlayMap map, (int x, int y) point)
        => Directions.Any(step => map.At(point.x + step.x, point.y + step.y) == '?');

    static (int x, int y) Area((int x, int y) point) => (point.x / AreaSize, point.y / AreaSize);
    static ulong ObservationBit((int x, int y) point) => 1UL << (point.x % AreaSize + (point.y % AreaSize) * AreaSize);
    bool WasObserved((int x, int y) point) => point.x >= 0 && point.y >= 0
        && (_observedTiles.GetValueOrDefault(Area(point)) & ObservationBit(point)) != 0;
    static int NearestDistance((int x, int y) point, PlayWaypoint[] threats)
        => threats.Min(threat => Distance(point, (threat.X, threat.Y)));

    static int Distance((int x, int y) a, (int x, int y) b)
        => Math.Max(Math.Abs(a.x - b.x), Math.Abs(a.y - b.y));
}

