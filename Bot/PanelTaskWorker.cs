using System.Diagnostics;
using RomesteadCompanion;

namespace RomesteadBot;

internal static class PanelTaskWorker
{
    public static void Run(string[] args)
    {
        if (args.Length != 2 || !Path.IsPathFullyQualified(args[1]))
            throw new ArgumentException("缺少面板任务会话。");
        var files = new PanelTaskFiles(Path.GetFullPath(args[1]));
        var start = PanelTaskFiles.Read<PanelTaskStart>(files.Start)
            ?? throw new InvalidDataException("无法读取面板任务参数。");
#if ROMESTEAD_PUBLIC_MOD
        if (start.Mode != PanelTaskMode.Manual) throw new InvalidDataException("此版本提供手动任务。");
#endif
        if (!Path.IsPathFullyQualified(start.Character) || !File.Exists(start.Character) ||
            !string.Equals(Path.GetExtension(start.Character), ".char", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(files.Run), CompanionProfile.RunFolder(start.Character), StringComparison.OrdinalIgnoreCase) ||
            start.Port is < 1 or > 65535 || start.GameId == Guid.Empty || start.ParentId <= 0 ||
            !Enum.IsDefined(start.Mode) || start.Goal?.Length > 1000 ||
            start.Mode == PanelTaskMode.Adventure && start.Limit is < 1 or > 240 ||
            start.Mode == PanelTaskMode.Harvest && start.Limit is < 1 or > 100)
            throw new InvalidDataException("任务参数、角色档或房间绑定无效。");

        using var parent = Process.GetProcessById(start.ParentId);
        using var sessionLock = CompanionProfile.Lock(start.Character);
        using var cancelled = new CancellationTokenSource();
        using var watcher = new Timer(_ =>
        {
            if (File.Exists(files.Stop) || HasExited(parent)) cancelled.Cancel();
        }, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(150));

        try
        {
            cancelled.Token.ThrowIfCancellationRequested();
            string role = PrepareRole(start.Character);
            Report(files, new(PanelTaskPhase.Joining, "正在进入当前房间。"));

#if ROMESTEAD_PUBLIC_MOD
            var ending = Manual(files, start, role, cancelled.Token);
#else
            var ending = start.Mode switch
            {
                PanelTaskMode.Manual => Manual(files, start, role, cancelled.Token),
                PanelTaskMode.Adventure => Adventure(files, start, role, cancelled.Token),
                PanelTaskMode.Harvest => Harvest(files, start, role, cancelled.Token),
                _ => throw new InvalidDataException("未知任务模式。")
            };
#endif
            Report(files, ending);
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
        {
            Report(files, new(PanelTaskPhase.Stopped, "任务已停止。"));
        }
        catch (Exception error)
        {
            Report(files, new(PanelTaskPhase.Failed, error.Message));
            throw;
        }
        finally
        {
            watcher.Change(Timeout.Infinite, Timeout.Infinite);
            using var drained = new ManualResetEvent(false);
            if (watcher.Dispose(drained)) drained.WaitOne();
        }
    }

    static bool HasExited(Process parent)
    {
        try { return parent.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    static string PrepareRole(string source)
    {
        var role = Path.GetFileNameWithoutExtension(source);
        SaveIo.UsePanelCompanionProfile(source);
        var characters = Path.Combine(SaveIo.SaveRoot, "characters");
        Directory.CreateDirectory(characters);
        string destination = Path.Combine(characters, role + ".char");
        if (!File.Exists(destination))
        {
            string staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, staged);
                File.Move(staged, destination, overwrite: false);
            }
            finally { File.Delete(staged); }
        }
        if (!string.Equals(SaveIo.LoadCharacter(role).CharacterModel.Name, role, StringComparison.Ordinal))
            throw new InvalidDataException("角色名与存档内容不匹配。");
        return role;
    }

    static PanelTaskStatus Manual(PanelTaskFiles files, PanelTaskStart start, string role, CancellationToken token)
    {
        using var game = GameSession.Open(start.Port, role, token, start.GameId);
        long handled = 0;
        bool dirty = false;
        var state = game.Read(token);
        Report(files, new(PanelTaskPhase.Ready, "已读取角色状态。", handled, View(state)));

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (PanelTaskFiles.Read<PanelTaskRequest>(files.Request) is not { } request || request.Sequence <= handled)
                {
                    game.Wait(150, token);
                    continue;
                }
                handled = request.Sequence;
                bool sameRevision = request.Revision == state.Revision;
                Report(files, new(PanelTaskPhase.Working, "正在核对最新游戏状态。", handled));

                // The backend validates each request against a fresh observation of this character.
                state = game.Read(token);
                var outcome = request.Action == "refresh"
                    ? PlayOutcome.Complete("角色状态已刷新。")
                    : sameRevision
                        ? RunAction(game, state, request, token, ref dirty)
                        : PlayOutcome.Reject("面板观测已更新，请重新选择目标。");

                if (request.Action != "refresh") state = game.Read(token);
                Report(files, new(PanelTaskPhase.Ready, OutcomeText(outcome), handled, View(state)));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            var result = dirty ? SaveBeforeExit(game) : null;
            return new(PanelTaskPhase.Stopped, result == null ? "任务已关闭。" : "任务已关闭。 " + OutcomeText(result));
        }
    }

    static PlayOutcome RunAction(GameSession game, PlayState state, PanelTaskRequest request, CancellationToken token, ref bool dirty)
    {
        if (!AllowedPickup(state, request.Action, request.Target))
            return PlayOutcome.Reject("目标不存在或不在拾取白名单内。");

        dirty |= request.Action is not ("wait" or "checkpoint");
        var outcome = game.Execute(new PlayAction(state.Revision, request.Action, request.X, request.Y, request.Target), token);
        if (request.Action == "checkpoint" && outcome.Completed) dirty = false;
        return outcome;
    }

#if !ROMESTEAD_PUBLIC_MOD
    static PanelTaskStatus Adventure(PanelTaskFiles files, PanelTaskStart start, string role, CancellationToken token)
    {
        var detail = "自主游玩已开始。";
        void Update(string message)
        {
            detail = message;
            Report(files, new(PanelTaskPhase.Working, message));
        }

        AdventureAgent.Play(start.Port, role, start.Limit, 6, start.Goal, token, start.GameId, Update);
        return new(token.IsCancellationRequested ? PanelTaskPhase.Stopped : PanelTaskPhase.Completed, detail);
    }

    static PanelTaskStatus Harvest(PanelTaskFiles files, PanelTaskStart start, string role, CancellationToken token)
    {
        using var game = GameSession.Open(start.Port, role, token, start.GameId);
        var phase = PanelTaskPhase.Completed;
        string detail = "已完成模型采收。";
        try
        {
            HarvestAgent.Play(game, start.Goal ?? "找到附近一株成熟作物并采收。", start.Limit, token,
                message => Report(files, new(PanelTaskPhase.Working, message)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            phase = PanelTaskPhase.Stopped;
            detail = "已停止模型采收。";
        }
        var saved = SaveBeforeExit(game);
        return new(phase, detail + " " + OutcomeText(saved));
    }
#endif

    internal static PlayOutcome SaveBeforeExit(GameSession game)
    {
        if (!game.Connected) return PlayOutcome.Reject("房间已断开，未写入角色存档。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            var state = game.Read(timeout.Token);
            return game.Execute(new PlayAction(state.Revision, "checkpoint"), timeout.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException or IOException
            or UnauthorizedAccessException or InvalidOperationException or GameTransportException)
        {
            return PlayOutcome.Unknown("结束时未能确认角色存档。 " + error.Message);
        }
    }

    internal static bool AllowedPickup(PlayState state, string action, string? target)
    {
        if (action != "pickup") return true;
        var item = state.GroundItems.FirstOrDefault(entry => entry.Target == target);
        if (item == null) return false;
        PickupFilter.Reload();
        return PickupFilter.IsAllowed(item.Item);
    }

    static PanelTaskView View(PlayState state)
    {
        var targets = new List<PanelTaskTarget>();
        string Tile(int x, int y) => $"({x}, {y})";
        string Stack(PlayStack stack) => $"{stack.Item} × {stack.Count}";

        var ripe = state.Crops.Where(crop => crop.Ripe)
            .Select(crop => new PanelTaskTarget("harvest", crop.Target, $"{crop.Crop} {Tile(crop.X, crop.Y)}"));
        var forage = state.Forage.Select(node => new PanelTaskTarget("forage", node.Target, $"{node.Resource} {Tile(node.X, node.Y)}"));
        targets.AddRange(ripe);
        targets.AddRange(forage);
        PickupFilter.Reload();
        targets.AddRange(state.GroundItems.Where(item => PickupFilter.IsAllowed(item.Item))
            .Select(item => new PanelTaskTarget("pickup", item.Target, $"{item.Item} × {item.Count} {Tile(item.X, item.Y)}")));
        foreach (var flint in state.Flint ?? [])
        {
            string label = $"燧石 {Tile(flint.X, flint.Y)}";
            if (flint.Rock != null) targets.Add(new("sharpen", flint.Target, label));
            if (flint.Tree != null) targets.Add(new("knock_sticks", flint.Target, label));
        }

        targets.AddRange((state.Timber ?? []).Where(entry => entry.Kind == "stump" && entry.LogTarget == null)
            .Select(entry => new PanelTaskTarget("stage_log", entry.Target, $"树桩 {Tile(entry.X, entry.Y)}")));
        targets.AddRange((state.KnownSites ?? []).Select(site =>
            new PanelTaskTarget("visit_site", site.Target, $"{site.Resource} {Tile(site.X, site.Y)}")));
        foreach (var recipe in state.Recipes)
        {
            string station = recipe.Station == null ? "" : " · " + recipe.Station;
            string label = $"{recipe.Product} × {recipe.Count}{station} [{recipe.Recipe}]";
            targets.Add(new("craft", recipe.Recipe, label, recipe.CanCraft));
            if (recipe.CanEquip) targets.Add(new("craft_equip", recipe.Recipe, label, recipe.CanCraft));
        }
        foreach (var item in state.Inventory ?? [])
        {
            targets.Add(new("drop", item.Item, Stack(item)));
            if (Shared.Data.ItemDataBase.GetItemDataOrNull(item.Item)?.Equippable != null)
                targets.Add(new("equip", item.Item, Stack(item)));
        }
        targets.AddRange(state.Placeables.Select(site =>
            new PanelTaskTarget("place", site.Item, $"{site.Item} × {site.Count} ({site.Width}×{site.Height})")));
        targets.AddRange(state.Quests.Where(quest => quest.CanTurnIn)
            .Select(quest => new PanelTaskTarget("turn_in", quest.Quest, quest.Quest)));
        var inventory = (state.Inventory ?? []).Select(Stack).ToArray();
        var equipment = (state.Equipment ?? []).Select(Stack).ToArray();
        return new(state.Revision, state.Position.TileX, state.Position.TileY, state.Position.Health, state.FreeSlots,
            state.Navigation.NearFrontier.Length > 0, state.Navigation.Retreat != null, state.ResumeTarget != null,
            targets.ToArray(), inventory, equipment);
    }

    static string OutcomeText(PlayOutcome outcome) => outcome.Status switch
    {
        "completed" => "完成。 " + outcome.Detail,
        "rejected" => "未执行。 " + outcome.Detail,
        _ => outcome.Detail
    };

    static void Report(PanelTaskFiles files, PanelTaskStatus status) => PanelTaskFiles.Write(files.Status, status);
}

