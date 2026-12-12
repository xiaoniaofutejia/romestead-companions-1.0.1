using CandideCreator.Shared.Serialization;
using CandideServer.Entities;
using CandideServer.MessageModels.Chunks;
using CandideServer.MessageModels.Crops;
using CandideServer.MessageModels.Entities;
using CandideServer.MessageModels.PlayerCharacters;
using CandideServer.MessageModels.Players;
using CandideServer.MessageModels.WorldItems;
using Microsoft.Xna.Framework;
using Shared;
using Shared.Data;
using Shared.Models.Items;
using Shared.Models.Player;

namespace RomesteadBot;

sealed class GameTransportException(string message) : IOException(message);

/// <summary>拥有一个测试角色的连接、最新观测和单步动作。</summary>
sealed class GameSession : IDisposable
{
    const int ObservationRadius = 20;
    const int MaxResponseAgeSeconds = 45;
    const int RecentFailureLimit = 8;

    readonly BotClient _client;
    readonly CandideReflection _reflection;
    readonly CharacterController _character;
    readonly Navigator _navigator;
    readonly CropFarmer _farmer;
    readonly OutdoorForaging _foraging;
    readonly MaterialThrowing _materialThrowing;
    readonly TimberPlacement _timberPlacement;
    readonly Looter _looter;
    readonly HandCrafting _crafting;
    readonly CampfireCrafting _campfireCrafting;
    readonly StationPlacement _placement;
    readonly InventoryActions _inventoryActions;
    readonly WaypointPlanner _waypoints = new();
    readonly Dictionary<string, PlaySite> _knownSites = new(StringComparer.Ordinal);
    readonly List<PlayFailure> _recentFailures = new();
    string? _adventureGoal;
    readonly CharacterInventoryModel _inventoryIds;
    readonly PlayerCharacterSaveModel _save;
    readonly string _role;
    readonly System.Diagnostics.Stopwatch _sessionTime = System.Diagnostics.Stopwatch.StartNew();
    readonly double _timeAtLogin;
    byte[] _saveDigest;
    readonly Point _worldSize;
    readonly HashSet<int> _sameWorldPlayers;
    readonly Dictionary<int, PlayPlayer> _teammates = new();

    static long _nextRevision;
    PlayState? _last;
    PlayWaypoint? _resumeTarget;
    Dictionary<string, CropDataMessage> _crops = new();
    Dictionary<string, ServerEntityModel> _forageTargets = new();
    ServerEntityModel[] _timberEntities = [];
    readonly Dictionary<(string Target, MaterialThrowing.Resource Product), MaterialThrowing.Option> _throwOptions = new();
    ServerEntityModel[] _campfires = [];
    Dictionary<string, WorldItemModel> _items = new();
    Vector3 _confirmedPosition;
    float? _health;
    bool _receivedHealthChange;
    bool _dead;
    DateTimeOffset _positionObservedAt = DateTimeOffset.UtcNow;

    public Guid WorldId { get; }
    public int WorldSeed { get; }
    public PlayWorldInfo? WorldInfo { get; }
    public int PlayerId => _character.PlayerId;
    public bool Connected => _client.Connected;
    public float? ConfirmedHealth => _health;
    public PlayCheckpoint? LatestCheckpoint { get; private set; }

    public bool HasTeammate(int playerId) => _sameWorldPlayers.Contains(playerId);

    public PlayWaypoint TileOf(PlayPoint point)
    {
        var (x, y) = _navigator.Terrain.PixelToTile(point.X, point.Y);
        return new PlayWaypoint(x, y);
    }

    GameSession(BotClient client, CandideReflection reflection, LoginResponseMessage login,
        PlayerCharacterSaveModel save, string role, byte[] saveDigest)
    {
        var state = login.FullGameState;
        var self = state?.Players?.FirstOrDefault(player => player?.PlayerId == login.PlayerId)?.Model?.Character;
        if (self == null || self.EntityId != save.CharacterModel.EntityId)
            throw new InvalidOperationException("登录响应未确认测试角色。");
        if (self.WorldId != state.OutsideWorldId)
            throw new InvalidOperationException("当前会话支持室外世界。");
        var config = state.Config ?? throw new InvalidOperationException("未收到世界配置。");
        if (config.ChunkSize.X <= 0 || config.ChunkSize.X != config.ChunkSize.Y || config.TileSize != new Point(16, 16)
            || config.WorldSize.X <= 0 || config.WorldSize.Y <= 0
            || config.WorldSize.X % config.ChunkSize.X != 0 || config.WorldSize.Y % config.ChunkSize.Y != 0)
            throw new InvalidOperationException("当前世界的地格尺寸不受支持。");

        _client = client;
        _reflection = reflection;
        _worldSize = config.WorldSize;
        WorldId = self.WorldId;
        WorldSeed = config.WorldSeed;
        if (state.GameDescription is { } description && description.GameId != Guid.Empty)
            WorldInfo = new PlayWorldInfo(description.GameId, description.Created, description.LastPlayed,
                description.TimePlayed, description.Tier);
        _inventoryIds = self.CharacterInventoryModel;
        _save = save;
        _role = role;
        _saveDigest = saveDigest;
        _timeAtLogin = self.TimePlayed;
        _confirmedPosition = self.Position;
        _character = CharacterController.FromLogin(client, reflection, login);
        _navigator = new Navigator(client, reflection, _character, config.ChunkSize.X, _worldSize);
        var memory = SaveIo.ReadNavigation(role, saveDigest, WorldId, WorldInfo?.GameId, WorldSeed);
        _waypoints.Restore(memory?.Areas ?? [], _worldSize.X, _worldSize.Y);
        foreach (var site in memory?.KnownSites ?? [])
        {
            if (site != null && site.X >= 0 && site.X < _worldSize.X && site.Y >= 0 && site.Y < _worldSize.Y
                && !string.IsNullOrWhiteSpace(site.Resource) && ValidSiteTarget(site))
                _knownSites[site.Target] = site;
        }
        _adventureGoal = memory?.TaskMemory?.Goal;
        _recentFailures.AddRange((memory?.TaskMemory?.RecentFailures ?? []).OfType<PlayFailure>().TakeLast(RecentFailureLimit));
        if (SaveIo.HasCheckpoint(role) && save.CharacterModel.WorldId == WorldId)
        {
            var (savedX, savedY) = _navigator.Terrain.PixelToTile(save.CharacterModel.Position.X, save.CharacterModel.Position.Y);
            var (spawnX, spawnY) = _navigator.Terrain.PixelToTile(self.Position.X, self.Position.Y);
            if ((savedX, savedY) != (spawnX, spawnY) && savedX >= 0 && savedX < _worldSize.X
                && savedY >= 0 && savedY < _worldSize.Y)
                _resumeTarget = new PlayWaypoint(savedX, savedY);
        }
        _save.CharacterModel = self;
        _farmer = new CropFarmer(client, reflection, _character, _navigator);
        _foraging = new OutdoorForaging(new Harvester(client, reflection, _character, _navigator), _navigator, _character);
        var carrying = new EntityCarrying(client, reflection, _navigator, _character, self.EntityId);
        _materialThrowing = new MaterialThrowing(client, reflection, _navigator, _character, carrying);
        _timberPlacement = new TimberPlacement(client, _navigator, _character, carrying);
        _looter = new Looter(client, reflection, _character, _navigator);
        _crafting = new HandCrafting(client, reflection, _looter, self, state.FinishedWorldQuests ?? Enumerable.Empty<string>());
        _campfireCrafting = new CampfireCrafting(_navigator);
        _inventoryActions = new InventoryActions(client, reflection, _looter, _navigator, _character, _inventoryIds.InventoryId);
        _placement = new StationPlacement(client, reflection, _looter, _navigator, _character, _inventoryIds.InventoryId, WorldId, _worldSize);
        _client.OnEvent += _crafting.TrackQuestUpdate;
        _sameWorldPlayers = state.Players.Where(p => p != null && p.PlayerId != PlayerId && p.Model?.Character?.WorldId == WorldId)
            .Select(p => p.PlayerId).ToHashSet();
        _client.OnEvent += TrackPlayers;
    }

    public static GameSession Open(int port, string role, CancellationToken cancellation, Guid? expectedGame = null)
    {
        var digest = SaveIo.CharacterDigest(role);
        var save = SaveIo.LoadCharacter(role);
        if (!SaveIo.CharacterDigest(role).AsSpan().SequenceEqual(digest))
            throw new IOException("角色档在读取时发生了变更，请重试。");
        var reflection = SaveIo.Reflection;
        var client = new BotClient(tracePackets: false);
        try
        {
            if (!client.Start()) throw new InvalidOperationException("启动失败: " + client.LastError);
            client.Connect("127.0.0.1", port);
            if (!client.WaitConnected(5000, cancellation))
                throw new GameTransportException("连接失败: " + client.LastError);
            var version = LoginFlow.CheckVersion(client, reflection, cancellation: cancellation);
            if (version == null)
                throw new TimeoutException("未收到游戏版本校验响应。");
            if (!version.Compatible)
                throw new InvalidOperationException("未通过游戏版本校验。");
            if (version.IsPasswordProtected)
                throw new InvalidOperationException("当前入口需要无需密码的自建测试房。");
            var login = LoginFlow.Login(client, reflection, save, save.CharacterModel.Name, cancellation: cancellation)
                ?? throw new TimeoutException("未收到登录响应。");
            if (expectedGame is { } expected && login.FullGameState?.GameDescription?.GameId != expected)
                throw new InvalidOperationException("任务连接的世界与面板房间不一致。");
            return new GameSession(client, reflection, login, save, role, digest);
        }
        catch
        {
            client.Stop();
            throw;
        }
    }

    void TrackPlayers(string key, byte[] payload, bool compressed)
    {
        if (key is "change-player-health" or "update-entity-health" or "player-has-died")
        {
            TrackOwnHealth(MessageCodec.DecodeDynamic(_reflection, payload, compressed));
            return;
        }
        if (key != "player-updates") return;
        if (MessageCodec.DecodeDynamic(_reflection, payload, compressed) is not PlayerUpdatesMessage update
            || update.Messages == null) return;

        var time = DateTimeOffset.UtcNow;
        foreach (var player in update.Messages)
        {
            if (player == null || !float.IsFinite(player.Position.X) || !float.IsFinite(player.Position.Y)
                || !float.IsFinite(player.Position.Z) || !float.IsFinite(player.Health)) continue;
            if (player.PlayerId == PlayerId)
            {
                _confirmedPosition = player.Position;
                _positionObservedAt = time;
                if (!_receivedHealthChange && !_dead) SetHealth(player.Health);
            }
            else if (_sameWorldPlayers.Contains(player.PlayerId))
                _teammates[player.PlayerId] = new PlayPlayer(player.PlayerId, Pixels(player.Position), player.Health, time);
        }
    }

    void TrackOwnHealth(object? message)
    {
        if (_dead) return;
        switch (message)
        {
            case PlayerHasDiedMessage death when death.PlayerId == PlayerId:
                _dead = true;
                SetHealth(0);
                break;
            case UpdateEntityHealthMessage entity when entity.EntityId == _save.CharacterModel.EntityId:
                if (SetHealth(entity.Health)) _receivedHealthChange = true;
                break;
            case ChangePlayerHealthMessage health when health.SetHealth || _health.HasValue:
                if (SetHealth(health.SetHealth ? health.Value : _health!.Value + health.Value)) _receivedHealthChange = true;
                break;
        }
    }

    bool SetHealth(float health)
    {
        if (!float.IsFinite(health)) return false;
        _health = MathF.Max(0f, health);
        _character.Health = _health.Value;
        return true;
    }

    static PlayPoint Pixels(Vector3 point) => new(point.X, point.Y, point.Z);

    public void Wait(int milliseconds, CancellationToken cancellation, Func<bool>? stopWhen = null)
    {
        EnsureConnected();
        if (stopWhen == null) _client.Pump(milliseconds, cancellation);
        else _client.PumpUntil(stopWhen, milliseconds, cancellation);
        EnsureConnected();
    }

    public bool ConfirmFacility(PlayFacility facility, CancellationToken cancellation)
    {
        EnsureConnected();
        bool confirmed = _placement.Confirm(facility, cancellation);
        EnsureConnected();
        return confirmed;
    }

    public bool MatchesCheckpoint(PlayCheckpoint checkpoint, PlayState state)
        => checkpoint.WorldId == WorldId && checkpoint.WorldSeed == WorldSeed
            && checkpoint.Sha256 == Convert.ToHexString(_saveDigest)
            && checkpoint.Inventory != null && state.Inventory?.SequenceEqual(checkpoint.Inventory) == true
            && checkpoint.Equipment != null && state.Equipment?.SequenceEqual(checkpoint.Equipment) == true
            && checkpoint.SecondaryEquipment != null && state.SecondaryEquipment?.SequenceEqual(checkpoint.SecondaryEquipment) == true;

    public string SetAdventureGoal(string? requested, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(requested)) _adventureGoal = requested.Trim();
        if (string.IsNullOrWhiteSpace(_adventureGoal)) _adventureGoal = fallback;
        return _adventureGoal;
    }

    public PlayTaskMemory ReadTaskMemory() => new(_adventureGoal, _recentFailures.ToArray());

    public PlayState Read(CancellationToken cancellation)
    {
        EnsureConnected();
        _last = null;
        var start = _confirmedPosition;
        var (tileX, tileY) = _navigator.Terrain.PixelToTile(start.X, start.Y);
        if (tileX < 0 || tileX >= _worldSize.X || tileY < 0 || tileY >= _worldSize.Y)
            throw new InvalidOperationException("角色位置位于室外地图范围之外。");

        int minX = Math.Max(0, tileX - ObservationRadius);
        int minY = Math.Max(0, tileY - ObservationRadius);
        int maxX = Math.Min(_worldSize.X - 1, tileX + ObservationRadius);
        int maxY = Math.Min(_worldSize.Y - 1, tileY + ObservationRadius);
        var chunks = new List<(int x, int y)>();
        int chunkSize = _navigator.ChunkSize;
        for (int y = minY / chunkSize; y <= maxY / chunkSize; y++)
        for (int x = minX / chunkSize; x <= maxX / chunkSize; x++)
            chunks.Add((x, y));

        var freshChunks = _navigator.RefreshChunks(chunks, 2500, cancellation);
        if (!freshChunks.Any(chunk => chunk.Position == new Point(tileX / chunkSize, tileY / chunkSize)))
            throw new TimeoutException("当前地块刷新失败。");
        var terrain = new Terrain(chunkSize, _worldSize);
        foreach (var chunk in freshChunks) terrain.Store(chunk);

        var rows = new string[maxY - minY + 1];
        for (int y = minY; y <= maxY; y++)
        {
            var row = new char[maxX - minX + 1];
            for (int x = minX; x <= maxX; x++)
                row[x - minX] = terrain.WalkableAt2(x, y) switch { true => '.', false => '#', _ => '?' };
            rows[y - minY] = new string(row);
        }
        var map = new PlayMap(minX, minY, rows);

        _crops = freshChunks.SelectMany(chunk => chunk.Crops ?? Array.Empty<CropDataMessage>())
            .Where(crop => crop != null && crop.TilePosition.X >= minX && crop.TilePosition.X <= maxX
                && crop.TilePosition.Y >= minY && crop.TilePosition.Y <= maxY)
            .GroupBy(crop => $"crop:{crop.TilePosition.X}:{crop.TilePosition.Y}")
            .ToDictionary(group => group.Key, group => group.First());
        _items = freshChunks.SelectMany(chunk => chunk.WorldItems?.AsEnumerable() ?? Enumerable.Empty<WorldItemModel>())
            .Where(item => item != null && WithinMap(item.Position, map))
            .GroupBy(item => $"item:{item.Id:N}")
            .ToDictionary(group => group.Key, group => group.First());

        var cropViews = _crops.Select(entry => new PlayCrop(entry.Key, entry.Value.CropId, entry.Value.TilePosition.X,
                entry.Value.TilePosition.Y, entry.Value.Stage, CropFarmer.IsMature(entry.Value)))
            .OrderBy(crop => (crop.X - tileX) * (crop.X - tileX) + (crop.Y - tileY) * (crop.Y - tileY))
            .Take(40).ToArray();
        var nearbyEntities = freshChunks.SelectMany(chunk => chunk.Entities?.AsEnumerable()
                ?? Enumerable.Empty<ServerEntityModel>())
            .Where(entity => entity != null && entity.WorldId == WorldId && WithinMap(entity.Position, map))
            .DistinctBy(entity => entity.Id)
            .OrderBy(entity => Vector3.DistanceSquared(start, entity.Position)).ToArray();
        var forageSources = nearbyEntities.Select(entity => (entity, resource: OutdoorForaging.AvailableResource(entity)))
            .Where(entry => entry.resource != null).OrderByDescending(entry => entry.resource == "axe_in_stump")
            .Take(16).ToDictionary(entry => $"entity:{entry.entity.Id:N}");
        _forageTargets = forageSources.ToDictionary(entry => entry.Key, entry => entry.Value.entity);
        var forage = forageSources.Select(entry =>
        {
            var (x, y) = terrain.PixelToTile(entry.Value.entity.Position.X, entry.Value.entity.Position.Y);
            return new PlayForage(entry.Key, entry.Value.resource!, x, y);
        }).ToArray();
        var entities = nearbyEntities
            .Select(entity =>
            {
                var (x, y) = terrain.PixelToTile(entity.Position.X, entity.Position.Y);
                return new PlayEntity($"entity:{entity.Id:N}", entity.EntityType.ToString(), x, y);
            }).ToArray();
        var inventory = ReadInventory(cancellation);
        var equipment = ReadInventory(_inventoryIds.EquipmentInventoryId, cancellation);
        var secondary = ReadInventory(_inventoryIds.SecondaryEquipmentInventoryId, cancellation);
        var now = DateTimeOffset.UtcNow;
        EnsureConnected();

        var quests = _crafting.ReadQuests();
        var wantedItems = PlayQuest.MissingCollectItems(quests);
        var itemViews = _items.OrderByDescending(entry => wantedItems.Contains(entry.Value.DataId))
            .ThenBy(entry => Vector3.DistanceSquared(start, entry.Value.Position)).Take(30)
            .Select(entry =>
            {
                var (x, y) = terrain.PixelToTile(entry.Value.Position.X, entry.Value.Position.Y);
                return new PlayItem(entry.Key, entry.Value.DataId, x, y, entry.Value.StackCount);
            }).ToArray();

        var (currentX, currentY) = terrain.PixelToTile(_confirmedPosition.X, _confirmedPosition.Y);
        var position = new PlayPosition(Pixels(_confirmedPosition), currentX, currentY, _health, _positionObservedAt);
        var nearbyPlayers = _teammates.Values.Where(player => now - player.ObservedAt < TimeSpan.FromSeconds(3)).ToArray();
        _campfires = nearbyEntities.Where(CampfireCrafting.IsUsable).Take(8).ToArray();
        var stations = _campfires.Select(entity => _campfireCrafting.Describe(entity, _confirmedPosition)).ToArray();
        _throwOptions.Clear();
        var flint = nearbyEntities.Where(MaterialThrowing.RawFlint).Take(12).Select(entity =>
        {
            string target = $"entity:{entity.Id:N}";
            var (x, y) = terrain.PixelToTile(entity.Position.X, entity.Position.Y);
            return new PlayFlint(target, x, y, ObserveTarget(MaterialThrowing.Resource.FlintShard),
                ObserveTarget(MaterialThrowing.Resource.WoodStick));

            PlayWaypoint? ObserveTarget(MaterialThrowing.Resource product)
            {
                var option = _materialThrowing.Choose(entity, nearbyEntities, map, _confirmedPosition, product);
                if (option == null) return null;
                _throwOptions.Add((target, product), option);
                var (targetX, targetY) = terrain.PixelToTile(option.ImpactTarget.Position.X, option.ImpactTarget.Position.Y);
                return new PlayWaypoint(targetX, targetY);
            }
        }).ToArray();
        _timberEntities = nearbyEntities.Where(entity => entity.BaseId == EntityIds.TreeEntityGuid
            || TimberPlacement.AvailableLog(entity)).ToArray();
        var timber = ReadTimber(_timberEntities, terrain);
        var lootChests = nearbyEntities.Where(entity => entity.BaseId == EntityIds.Chest
                && entity.ControllerState is null or 0 or 1 or 2
                && entity.Parameters?.GetValueOrDefault("loot") is "Minor" or "Major" or "Poi" or "Supplies")
            .Take(12).Select(entity =>
            {
                var (x, y) = terrain.PixelToTile(entity.Position.X, entity.Position.Y);
                return new PlayLootChest($"entity:{entity.Id:N}", x, y, entity.ControllerState);
            }).ToArray();
        var knownSites = ObserveSites(map, freshChunks, nearbyEntities, position, now);
        _last = new PlayState(Interlocked.Increment(ref _nextRevision), now, WorldId, WorldSeed, position, map, cropViews, itemViews,
            entities.Take(20).ToArray(),
            nearbyPlayers, Stacks(inventory), inventory?.InventorySlots?.Count(slot => slot == null),
            Stacks(equipment), Stacks(secondary), _crafting.Read(inventory, equipment, stations.Any(station => station.InRange)),
            StationPlacement.Read(inventory), _waypoints.Read(map, position, entities), _resumeTarget, quests, forage, stations, flint, timber,
            lootChests, knownSites, ReadTaskMemory());
        return _last;
    }

    PlaySite[] ObserveSites(PlayMap map, IEnumerable<ChunkDataMessage> chunks, ServerEntityModel[] entities, PlayPosition position, DateTimeOffset now)
    {
        var current = new Dictionary<string, PlaySite>(StringComparer.Ordinal);
        foreach (var crop in _crops.Values)
        {
            var (x, y) = (crop.TilePosition.X, crop.TilePosition.Y);
            string target = $"site:crop:{x}:{y}";
            current[target] = new PlaySite(target, "crop", crop.CropId, x, y, now);
        }
        foreach (var entity in entities)
        {
            var facility = StationPlacement.Identify(entity);
            if (facility == null) continue;
            var (x, y) = _navigator.Terrain.PixelToTile(entity.Position.X, entity.Position.Y);
            string target = $"site:facility:{entity.Id:N}";
            current[target] = new PlaySite(target, "facility", facility, x, y, now);
        }

        var refreshed = chunks.Select(chunk => chunk.Position).ToHashSet();
        foreach (var site in _knownSites.Values.ToArray())
        {
            if (map.At(site.X, site.Y) != '?' && !current.ContainsKey(site.Target)
                && refreshed.Contains(new Point(site.X / _navigator.ChunkSize, site.Y / _navigator.ChunkSize)))
                _knownSites.Remove(site.Target);
        }
        foreach (var site in current.Values) _knownSites[site.Target] = site;

        var nearest = _knownSites.Values.OrderBy(site => SiteGap(site, position.TileX, position.TileY)).ToArray();
        var cropSites = nearest.Where(site => site.Kind == "crop").OrderBy(site => site.Y).ThenBy(site => site.X)
            .DistinctBy(site => (site.Resource, site.X / WaypointPlanner.AreaSize, site.Y / WaypointPlanner.AreaSize))
            .OrderBy(site => SiteGap(site, position.TileX, position.TileY)).ToArray();
        return nearest.Where(site => site.Kind == "facility").Take(8)
            .Concat(SelectCropTypes(cropSites.Where(site => current.ContainsKey(site.Target))))
            .Concat(SelectCropTypes(cropSites.Where(site => !current.ContainsKey(site.Target))))
            .Select(site => site with { Visible = current.ContainsKey(site.Target) }).ToArray();
    }

    static IEnumerable<PlaySite> SelectCropTypes(IEnumerable<PlaySite> nearest)
    {
        var candidates = nearest.ToArray();
        return candidates.DistinctBy(site => site.Resource).UnionBy(candidates, site => site.Target).Take(8);
    }

    static int SiteGap(PlaySite site, int x, int y) => Math.Max(Math.Abs(site.X - x), Math.Abs(site.Y - y));

    static bool ValidSiteTarget(PlaySite site) => site.Kind switch
    {
        "crop" => site.Target == $"site:crop:{site.X}:{site.Y}",
        "facility" => TryFacilityId(site.Target, out _) && StationPlacement.IsStationItem(site.Resource),
        _ => false,
    };

    static bool TryFacilityId(string target, out Guid id)
    {
        const string prefix = "site:facility:";
        id = default;
        return target?.StartsWith(prefix, StringComparison.Ordinal) == true
            && Guid.TryParseExact(target.AsSpan(prefix.Length), "N", out id) && id != Guid.Empty;
    }

    PlayOutcome VisitSite(PlayState state, string target, CancellationToken cancellation)
    {
        if (state.KnownSites?.Any(site => site.Target == target) != true || !_knownSites.TryGetValue(target, out var site))
            return PlayOutcome.Reject("当前观测没有这处已记录地点。");

        var (x, y) = (state.Position.TileX, state.Position.TileY);
        if (SiteGap(site, x, y) > WaypointPlanner.SiteRange)
        {
            var waypoint = _waypoints.TowardSite(state.Map, state.Position, new PlayWaypoint(site.X, site.Y), state.Navigation.Threats);
            var result = FollowWaypoint(state, waypoint, "当前观测未确认可接近这处地点的路线。", cancellation, avoidThreats: true);
            if (!result.Completed) return result;
            (x, y) = _navigator.Terrain.PixelToTile(_confirmedPosition.X, _confirmedPosition.Y);
            if (SiteGap(site, x, y) > WaypointPlanner.SiteRange)
                return PlayOutcome.Complete($"已向记录的 {site.Resource} 地点推进。");
        }

        var fresh = _navigator.RefreshChunk(site.X / _navigator.ChunkSize, site.Y / _navigator.ChunkSize, cancellation: cancellation);
        if (fresh == null) return PlayOutcome.Unknown("到达记录地点，地块刷新暂未完成。");
        bool present = site.Kind == "crop"
            ? fresh.Crops?.Any(crop => crop?.TilePosition == new Point(site.X, site.Y) && crop.CropId == site.Resource) == true
            : TryFacilityId(site.Target, out var id) && fresh.Entities?.Any(entity => entity?.Id == id && entity.WorldId == WorldId
                && StationPlacement.Identify(entity) == site.Resource
                && _navigator.Terrain.PixelToTile(entity.Position.X, entity.Position.Y) == (site.X, site.Y)) == true;
        if (present)
        {
            _knownSites[target] = site with { LastSeen = DateTimeOffset.UtcNow };
            return PlayOutcome.Complete($"已到达并重新确认 {site.Resource}。", site.Resource);
        }
        _knownSites.Remove(target);
        return PlayOutcome.Reject("已检查记录地点，该作物或设施已不在，探索记忆已更新。");
    }

    static PlayTimber[] ReadTimber(ServerEntityModel[] entities, Terrain terrain)
    {
        var logs = entities.Where(TimberPlacement.AvailableLog).Select(entity => entity.Id).ToHashSet();
        var timber = new List<PlayTimber>();
        foreach (var entity in entities)
        {
            var (x, y) = terrain.PixelToTile(entity.Position.X, entity.Position.Y);
            string target = $"entity:{entity.Id:N}";
            if (logs.Contains(entity.Id))
            {
                timber.Add(new PlayTimber(target, "log", x, y));
            }
            else if (entity.BaseId == EntityIds.TreeEntityGuid)
            {
                if (entity.ControllerState == 3)
                {
                    string? logTarget = TimberPlacement.LoadOnStump(entity) is Guid logId && logs.Contains(logId)
                        ? $"entity:{logId:N}" : null;
                    timber.Add(new PlayTimber(target, logTarget == null ? "occupied_stump" : "log_on_stump", x, y, LogTarget: logTarget));
                }
                else if (entity.ControllerState == 2 || (entity.ControllerState is null or -1
                    && bool.TryParse(entity.Parameters?.GetValueOrDefault("stub"), out bool stump) && stump))
                {
                    timber.Add(new PlayTimber(target, "stump", x, y));
                }
                else if (entity.ControllerState is null or -1 && (entity.MaxHealth <= 0 || entity.Health > 0))
                {
                    timber.Add(new PlayTimber(target, "tree", x, y, entity.MaxHealth > 0 ? entity.Health : null));
                }
            }
        }
        return timber.OrderBy(t => t.Kind == "tree").Take(16).ToArray();
    }

    PlayOutcome StageLog(PlayState state, string target, CancellationToken cancellation)
    {
        if (state.Timber?.Any(entry => entry.Kind == "stump" && entry.Target == target) != true)
            return PlayOutcome.Reject("当前观测中没有这个空树桩。");

        var stump = _timberEntities.FirstOrDefault(entity => TimberPlacement.EmptyStump(entity) && $"entity:{entity.Id:N}" == target);
        if (stump == null) return PlayOutcome.Reject("当前树桩尚未确认可以放置原木。");

        var mounted = _timberEntities.Select(TimberPlacement.LoadOnStump).OfType<Guid>().ToHashSet();
        var visibleLogs = state.Timber.Where(entry => entry.Kind == "log").Select(entry => entry.Target).ToHashSet();
        var log = _timberEntities.Where(entity => TimberPlacement.AvailableLog(entity) && !mounted.Contains(entity.Id)
                && visibleLogs.Contains($"entity:{entity.Id:N}") && Vector3.DistanceSquared(entity.Position, stump.Position) <= 96f * 96f)
            .MinBy(entity => Vector3.DistanceSquared(entity.Position, stump.Position));
        return log == null ? PlayOutcome.Reject("树桩附近没有看到可搬运的原木。")
            : _timberPlacement.Stage(state, stump, log, cancellation);
    }

    bool WithinMap(Vector3 position, PlayMap map)
    {
        var (x, y) = _navigator.Terrain.PixelToTile(position.X, position.Y);
        return map.At(x, y) != '?';
    }

    PlayOutcome GatherThrownMaterial(PlayState state, string target, MaterialThrowing.Resource product, CancellationToken cancellation)
    {
        if (!_throwOptions.TryGetValue((target, product), out var option))
            return PlayOutcome.Reject("当前观测没有确认对应的燧石和投掷目标。");
        return _materialThrowing.Gather(state, option, () => ConfirmedItemCount(option.Item, false, cancellation), cancellation);
    }

    SharedInventoryModel? ReadInventory(CancellationToken cancellation)
        => ReadInventory(_inventoryIds.InventoryId, cancellation);

    SharedInventoryModel? ReadInventory(Guid inventoryId, CancellationToken cancellation)
        => inventoryId == Guid.Empty ? null : _looter.GetInventory(inventoryId, cancellation: cancellation);

    static PlayStack[]? Stacks(SharedInventoryModel? inventory)
        => inventory?.InventorySlots?.Where(slot => slot != null && !string.IsNullOrEmpty(slot.BaseDataId))
            .GroupBy(slot => slot!.BaseDataId)
            .Select(group => new PlayStack(group.Key, group.Sum(slot => slot!.StackCount)))
            .OrderBy(stack => stack.Item, StringComparer.Ordinal).ToArray();

    public PlayOutcome Execute(PlayAction command, CancellationToken cancellation)
        => ExecuteAction(command, cancellation, null);

    public PlayOutcome ExecuteCompanionMove(PlayAction command, Func<(int x, int y), bool> allowed, CancellationToken cancellation)
        => ExecuteAction(command, cancellation, allowed);

    PlayOutcome ExecuteAction(PlayAction command, CancellationToken cancellation, Func<(int x, int y), bool>? moveAllowed)
    {
        cancellation.ThrowIfCancellationRequested();
        EnsureConnected();
        var state = _last;
        _last = null;
        if (state == null || state.Revision != command.Revision)
            return PlayOutcome.Reject("动作需要当前观测版本。");
        if (DateTimeOffset.UtcNow - state.CapturedAt > TimeSpan.FromSeconds(MaxResponseAgeSeconds))
            return PlayOutcome.Reject("观测已过期。请先刷新状态。");
        if (_health is <= 0f) return PlayOutcome.Reject("角色已倒下，当前动作未执行。");

        // 动作从服务端最近确认的角色位置开始。
        _character.Position = _confirmedPosition;
        var result = command.Action switch
        {
            "explore" when command.Target == null && command.X == null && command.Y == null
                => FollowWaypoint(state, state.Navigation.NearFrontier.FirstOrDefault(), "没有找到可通行的探索边缘。", cancellation,
                    avoidThreats: true),
            "retreat" when command.Target == null && command.X == null && command.Y == null
                => FollowWaypoint(state, state.Navigation.Retreat, "没有观察到可确认拉开距离的撤退位置。", cancellation,
                    avoidThreats: true),
            "move" when command.X is int x && command.Y is int y && command.Target == null
                => Move(state, x, y, cancellation, moveAllowed),
            "harvest" when command.Target != null && command.X == null && command.Y == null
                => Harvest(state, command.Target, cancellation),
            "forage" when command.Target != null && command.X == null && command.Y == null
                && _forageTargets.TryGetValue(command.Target, out var forageTarget)
                => _foraging.Collect(state, forageTarget, cancellation),
            "sharpen" or "knock_sticks" when command.Target != null && command.X == null && command.Y == null
                => GatherThrownMaterial(state, command.Target, command.Action == "sharpen"
                    ? MaterialThrowing.Resource.FlintShard : MaterialThrowing.Resource.WoodStick, cancellation),
            "stage_log" when command.Target != null && command.X == null && command.Y == null
                => StageLog(state, command.Target, cancellation),
            "visit_site" when command.Target != null && command.X == null && command.Y == null
                => VisitSite(state, command.Target, cancellation),
            "pickup" when command.Target != null && command.X == null && command.Y == null
                => Pickup(state, command.Target, cancellation),
            "equip" when command.Target != null && command.X == null && command.Y == null
                && state.Inventory?.Any(stack => stack.Item == command.Target) == true
                => _inventoryActions.Equip(command.Target, _inventoryIds.EquipmentInventoryId, cancellation),
            "drop" when command.Target != null && command.X == null && command.Y == null
                && state.Inventory?.Any(stack => stack.Item == command.Target) == true
                => _inventoryActions.DropStack(command.Target, cancellation),
            "turn_in" when command.Target != null && command.X == null && command.Y == null
                && state.Quests.Any(quest => quest.CanTurnIn && quest.Quest == command.Target)
                => _crafting.TurnIn(command.Target, cancellation),
            "craft" or "craft_equip" when command.Target != null && command.X == null && command.Y == null
                => Craft(state, command.Target, command.Action == "craft_equip", cancellation),
            "place" when command.Target != null && command.X is int siteX && command.Y is int siteY
                => _placement.Place(state, command.Target, siteX, siteY, cancellation),
            "resume" when command.Target == null && command.X == null && command.Y == null
                => ResumeCheckpoint(state, cancellation),
            "checkpoint" when command.Target == null && command.X == null && command.Y == null
                => SaveCheckpoint(cancellation),
            "wait" when command.Target == null && command.X == null && command.Y == null
                => Idle(cancellation),
            _ => PlayOutcome.Reject("动作名或参数不符合接口。"),
        };
        EnsureConnected();
        RememberOutcome(command, result);
        return result;
    }

    void RememberOutcome(PlayAction action, PlayOutcome outcome)
    {
        if (action.Action is not ("move" or "explore" or "retreat" or "resume" or "visit_site" or "harvest" or "forage" or "pickup"
            or "sharpen" or "knock_sticks" or "stage_log" or "craft" or "craft_equip" or "equip" or "drop" or "place" or "turn_in")) return;

        _recentFailures.RemoveAll(failure => failure.Matches(action));
        if (outcome.Completed) return;

        _recentFailures.Add(new PlayFailure(action.Action, action.Target, action.X, action.Y, outcome.Status, outcome.Detail, DateTimeOffset.UtcNow));
        if (_recentFailures.Count > RecentFailureLimit) _recentFailures.RemoveAt(0);
    }

    PlayOutcome FollowWaypoint(PlayState state, PlayWaypoint? target, string unavailable, CancellationToken cancellation,
        bool avoidThreats = false)
    {
        if (target == null) return PlayOutcome.Reject(unavailable);
        var allowed = avoidThreats ? WaypointPlanner.AvoidThreats(state.Position, state.Navigation.Threats) : null;
        return Move(state, target.X, target.Y, cancellation, allowed);
    }

    PlayOutcome Craft(PlayState state, string id, bool equip, CancellationToken cancellation)
    {
        var recipe = state.Recipes.FirstOrDefault(entry => entry.Recipe == id);
        if (recipe == null) return PlayOutcome.Reject("当前观测中没有此配方。");
        Func<bool>? confirmCampfire = recipe.Station == CampfireCrafting.Station
            && state.Stations?.Any(station => station.InRange) == true
            ? () => _campfireCrafting.Confirm(_campfires, _confirmedPosition, WorldId, () => _confirmedPosition, cancellation)
            : null;
        return _crafting.Craft(id, cancellation, equip, confirmCampfire);
    }

    PlayOutcome Move(PlayState state, int x, int y, CancellationToken cancellation, Func<(int x, int y), bool>? allowed = null)
    {
        if (state.Map.At(x, y) != '.') return PlayOutcome.Reject("目标格未知或不可通行。");
        float px = (x + 0.5f) * _navigator.Terrain.TileSize;
        float py = (y + 0.5f) * _navigator.Terrain.TileSize;
        if (!_navigator.MoveTo(px, py, maxIterations: 1, cancellation: cancellation, allowed: allowed))
            return new PlayOutcome("unreachable", "当前状态下没有到达目标的可通行路线。");
        return _character.ConfirmPosition(px, py, 4f, 1500, cancellation)
            ? PlayOutcome.Complete("服务端确认已到达目标地格。")
            : PlayOutcome.Unknown("已移动，未收到目标位置确认。");
    }

    PlayOutcome Harvest(PlayState state, string target, CancellationToken cancellation)
    {
        if (!state.Crops.Any(crop => crop.Target == target && crop.Ripe) || !_crops.TryGetValue(target, out var crop))
            return PlayOutcome.Reject("目标不在本次观测的成熟作物中。");
        return _farmer.HarvestOne(crop, cancellation)
            ? PlayOutcome.Complete($"已确认采收 {crop.CropId}。")
            : PlayOutcome.Unknown("采收未获确认，需重新观察目标。");
    }

    PlayOutcome Pickup(PlayState state, string target, CancellationToken cancellation)
    {
        if (!state.GroundItems.Any(item => item.Target == target) || !_items.TryGetValue(target, out var item))
            return PlayOutcome.Reject("目标不在本次观测的掉落物中。");

        var (cx, cy) = _navigator.Terrain.PixelToChunk(item.Position.X, item.Position.Y);
        var chunk = _navigator.RefreshChunk(cx, cy, cancellation: cancellation);
        var current = chunk?.WorldItems?.FirstOrDefault(entry => entry?.Id == item.Id);
        if (current == null) return PlayOutcome.Reject("未在新地块中确认掉落物。");
        bool includeEquipment = ItemDataBase.GetItemDataOrNull(current.DataId)?.Flags.HasFlag(ItemFlag.Ammunition) == true;
        int? before = ConfirmedItemCount(current.DataId, includeEquipment, cancellation);
        if (before == null) return PlayOutcome.Unknown("背包状态不可读，未开始拾取。");

        int eventRemainder = current.StackCount;
        int ownPickup = 0;
        void TrackPickup(string key, byte[] payload, bool compressed)
        {
            if (key == "loot-world-item" && MessageCodec.DecodeDynamic(_reflection, payload, compressed) is LootWorldItemMessage loot
                && loot.WorldItemId == current.Id && loot.StackCountRemaining >= 0 && loot.StackCountRemaining < eventRemainder)
            {
                if (loot.LootingEntityId == _save.CharacterModel.EntityId)
                    ownPickup += eventRemainder - loot.StackCountRemaining;
                eventRemainder = loot.StackCountRemaining;
            }
        }

        _client.OnEvent += TrackPickup;
        try
        {
            bool arrived = _looter.GoPickup(current, cancellation);
            int? after = ConfirmedItemCount(current.DataId, includeEquipment, cancellation);
            var refreshed = _navigator.RefreshChunk(cx, cy, cancellation: cancellation);
            if (after == null || refreshed == null)
                return PlayOutcome.Unknown("拾取后未获得完整的背包和地面状态。");

            int delta = after.Value - before.Value;
            int remainder = refreshed.WorldItems?.FirstOrDefault(entry => entry?.Id == current.Id)?.StackCount ?? 0;
            int amount = current.StackCount - remainder;
            if (ownPickup > 0 && amount >= ownPickup && delta >= ownPickup)
                return PlayOutcome.Complete($"已确认拾取目标 {current.DataId} × {ownPickup}。", current.DataId);
            if (eventRemainder == current.StackCount && delta > 0 && delta == amount)
                return PlayOutcome.Complete($"已拾取 {current.DataId} × {delta}。", current.DataId);
            return arrived ? PlayOutcome.Unknown("掉落物与角色库存变化未能核对本次拾取。")
                : new PlayOutcome("unreachable", "未能走到掉落物附近。");
        }
        finally
        {
            _client.OnEvent -= TrackPickup;
        }
    }

    int? ConfirmedItemCount(string item, bool includeEquipment, CancellationToken cancellation)
    {
        var bag = Stacks(ReadInventory(cancellation));
        if (bag == null) return null;
        int count = bag.FirstOrDefault(stack => stack.Item == item)?.Count ?? 0;
        if (!includeEquipment) return count;

        var equipment = Stacks(ReadInventory(_inventoryIds.EquipmentInventoryId, cancellation));
        return equipment == null ? null : count + (equipment.FirstOrDefault(stack => stack.Item == item)?.Count ?? 0);
    }

    PlayOutcome ResumeCheckpoint(PlayState state, CancellationToken cancellation)
    {
        if (_resumeTarget == null) return PlayOutcome.Reject("当前世界没有待返回的角色检查点。");
        var waypoint = _waypoints.Toward(state.Map, state.Position, _resumeTarget);
        var outcome = FollowWaypoint(state, waypoint, "当前地图未给出通向检查点的路线。", cancellation);
        if (!outcome.Completed) return outcome;
        if (waypoint != _resumeTarget)
            return PlayOutcome.Complete("已向角色检查点推进。");

        _resumeTarget = null;
        return PlayOutcome.Complete("已通过游戏导航返回角色检查点。");
    }

    PlayOutcome SaveCheckpoint(CancellationToken cancellation)
    {
        if (!SaveIo.IsIsolatedRoot) return PlayOutcome.Reject("检查点需使用独立测试档。");
        if (_resumeTarget != null) return PlayOutcome.Reject("请先回到上一次检查点再保存。");
        if (_health is <= 0) return PlayOutcome.Reject("角色当前无法保存可继续游玩的状态。");
        if (!_character.ConfirmPosition(_confirmedPosition.X, _confirmedPosition.Y, 4f, 1500, cancellation))
            return PlayOutcome.Unknown("未获得保存前的位置确认。");

        var bag = ReadInventory(cancellation);
        var equipment = ReadInventory(_inventoryIds.EquipmentInventoryId, cancellation);
        var secondary = ReadInventory(_inventoryIds.SecondaryEquipmentInventoryId, cancellation);
        if (bag?.InventorySlots == null || equipment?.InventorySlots == null || secondary?.InventorySlots == null)
            return PlayOutcome.Unknown("背包或装备读取不完整，检查点未写入。");

        cancellation.ThrowIfCancellationRequested();
        EnsureConnected();
        var character = _save.CharacterModel;
        character.LastPlayedDateTime = DateTime.UtcNow;
        character.Position = _confirmedPosition;
        character.Direction = _character.Direction;
        character.TimePlayed = _timeAtLogin + _sessionTime.Elapsed.TotalSeconds;
        _save.Inventory = bag.InventorySlots;
        _save.Equipment = equipment.InventorySlots;
        _save.SecondaryEquipment = secondary.InventorySlots;
        _save.Money = bag.Money ?? _save.Money;
        _save.SaveFileName = _role;
        _save.Version = LoginFlow.GameVersion;
        var navigation = new ExplorationCheckpoint(WorldId, WorldInfo?.GameId, WorldSeed, _waypoints.Save(),
            KnownSites: _knownSites.Values.ToArray(), TaskMemory: ReadTaskMemory());
        var saved = SaveIo.Checkpoint(_role, _save, _saveDigest, navigation);
        _saveDigest = saved.Digest;
        var (x, y) = _navigator.Terrain.PixelToTile(character.Position.X, character.Position.Y);
        LatestCheckpoint = new PlayCheckpoint(WorldId, WorldSeed, new PlayWaypoint(x, y), Stacks(bag)!,
            Stacks(equipment)!, Stacks(secondary)!, Convert.ToHexString(_saveDigest));
        return PlayOutcome.Complete(saved.NavigationSaved
            ? "已保存并回读角色检查点，已保存探索记录。世界存档由房主管理。"
            : "已保存并回读角色检查点。探索记录写入失败。世界存档由房主管理。");
    }

    PlayOutcome Idle(CancellationToken cancellation)
    {
        Wait(300, cancellation);
        return PlayOutcome.Complete("等待结束。");
    }

    void EnsureConnected()
    {
        if (!_client.Connected) throw new GameTransportException("游戏会话已断开。");
    }

    public void Dispose()
    {
        _client.OnEvent -= TrackPlayers;
        _client.OnEvent -= _crafting.TrackQuestUpdate;
        _navigator.Detach();
        _client.Stop();
    }
}

