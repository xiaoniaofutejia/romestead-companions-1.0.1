using CandideCreator.Shared.Serialization;
using CandideServer.MessageModels.PlayerCharacters;
using CandideServer.MessageModels.Quests;
using Shared.Data;
using Shared.Inventory;
using Shared.Inventory.DeltaModels;
using Shared.Models.Items;
using Shared.Models.Player;
using Shared.Models.Quests;
using Shared.Models.Quests.Objectives;

namespace RomesteadBot;

/// <summary>Hand crafting for recipes available to the signed-in character.</summary>
sealed class HandCrafting
{
    // Recipes added to the player menu by the stock 26.2.4 client.
    static readonly string[] BaseRecipes =
    [
        "torch:0", "food:bread", "food:meat_small", "food:meat_medium", "food:meat_large",
        "consumable:antidote", "consumable:aloe_salve", "consumable:poison:major", "torch:2",
        "potion:health:minor:1", "potion:health:minor:2", "potion:health:base:1", "potion:health:base:2",
        "potion:health:major:1", "potion:health:major:2", "wardeclaration:satyr:desert",
        "wardeclaration:satyr:forest", "wardeclaration:potmen", "wardeclaration:rats",
    ];

    readonly BotClient _client;
    readonly CandideReflection _reflection;
    readonly Looter _looter;
    readonly Guid _inventory;
    readonly Guid _equipment;
    readonly Guid _character;
    readonly HashSet<string> _personalQuests;
    readonly Dictionary<string, QuestInstanceModel> _activeQuests;
    readonly HashSet<string> _worldQuests;
    readonly string[] _favours;

    public HandCrafting(BotClient client, CandideReflection reflection, Looter looter, PlayerCharacterModel character,
        IEnumerable<string> worldQuests)
    {
        _client = client;
        _reflection = reflection;
        _looter = looter;
        _inventory = character.CharacterInventoryModel.InventoryId;
        _equipment = character.CharacterInventoryModel.EquipmentInventoryId;
        _character = character.EntityId;
        _personalQuests = character.FinishedPersonalQuests;
        _activeQuests = character.ActivePersonalQuest;
        _worldQuests = worldQuests.ToHashSet(StringComparer.Ordinal);
        _favours = character.Skills.Favours?.Keys.ToArray() ?? [];
    }

    public void TrackQuestUpdate(string key, byte[] payload, bool compressed)
    {
        if (key == "quests-add-personal-quests")
        {
            if (MessageCodec.DecodeDynamic(_reflection, payload, compressed) is AddPersonalQuestsMessage added
                && added.CharacterId == _character && added.AddQuestsMessage?.QuestInstances != null)
            {
                foreach (var quest in added.AddQuestsMessage.QuestInstances)
                    if (quest != null) _activeQuests[quest.QuestId] = quest;
            }
        }
        else if (key == "quests-update-personal-quests")
        {
            if (MessageCodec.DecodeDynamic(_reflection, payload, compressed) is UpdatePersonalQuestsMessage personal
                && personal.CharacterId == _character)
                ApplyQuestUpdates(personal.UpdateQuestsMessage, _personalQuests, _activeQuests);
        }
        else if (key == "quests-update-world-quests"
            && MessageCodec.DecodeDynamic(_reflection, payload, compressed) is UpdateQuestsMessage world)
            ApplyQuestUpdates(world, _worldQuests);
    }

    static void ApplyQuestUpdates(UpdateQuestsMessage? update, HashSet<string> completed,
        Dictionary<string, QuestInstanceModel>? active = null)
    {
        if (update?.Updates == null) return;
        foreach (var quest in update.Updates)
        {
            if (quest == null) continue;
            if (active != null && active.TryGetValue(quest.QuestId, out var current))
            {
                current.State = quest.State;
                current.ObjectivesState = quest.ObjectivesState;
                if (quest.State is QuestState.Failed or QuestState.Finished) active.Remove(quest.QuestId);
            }

            switch (quest.State)
            {
                case QuestState.Finished:
                    if (QuestsDataBase.DataMap.TryGetValue(quest.QuestId, out var data) && !data.Repeatable)
                        completed.Add(quest.QuestId);
                    break;
                case QuestState.Failed:
                    completed.Remove(quest.QuestId);
                    break;
            }
        }
    }

    public PlayQuest[] ReadQuests()
        => _activeQuests.Values.Select(quest =>
        {
            var data = QuestsDataBase.DataMap.GetValueOrDefault(quest.QuestId);
            var requirements = data?.Objectives?.Select(entry => DescribeRequirement(entry.Item1, entry.Item2,
                quest.ObjectivesState.GetValueOrDefault(entry.Item1))).ToArray();
            return new PlayQuest(quest.QuestId, quest.State.ToString(), quest.ObjectivesState, CanTurnIn(quest.QuestId),
                data?.RewardPlayerCraftingRecipeIds, requirements);
        })
            .OrderByDescending(quest => quest.CanTurnIn).ThenBy(quest => quest.Quest, StringComparer.Ordinal).ToArray();

    static PlayQuestRequirement DescribeRequirement(string id, QuestObjective objective, int progress)
    {
        var (type, target) = objective switch
        {
            PlayerCollectItemsObjective item => ("collect", item.TargetItemId),
            PlayerCraftItemObjective item => ("craft", item.TargetItemId),
            PlayerHarvestCropObjective crop => ("harvest", crop.TargetItemId),
            PlayerEquipItemTypeObjective equipment => ("equip", equipment.Type.ToString()),
            _ => (objective.GetType().Name, (string?)null)
        };
        return new PlayQuestRequirement(id, type, target, progress, objective.TargetAmount);
    }

    bool CanTurnIn(string id)
        => _activeQuests.TryGetValue(id, out var progress) && progress.State == QuestState.ObjectivesComplete
            && QuestsDataBase.DataMap.TryGetValue(id, out var quest) && quest.QuestType == QuestType.PlayerCharacter
            && !quest.Repeatable;

    public PlayOutcome TurnIn(string id, CancellationToken cancellation)
    {
        if (!CanTurnIn(id)) return PlayOutcome.Reject("该个人任务尚未由游戏确认达到交付条件。");

        cancellation.ThrowIfCancellationRequested();
        var request = new FinishQuestMessage { QuestId = id, Type = QuestType.PlayerCharacter };
        _client.Send(MessageCodec.BuildEvent(_reflection, "quests-try-finish-quest", request));
        return _client.PumpUntil(() => _personalQuests.Contains(id), 2500, cancellation)
            ? PlayOutcome.Complete($"已确认完成个人任务 {id}。")
            : PlayOutcome.Unknown("未收到个人任务完成回传。");
    }

    IEnumerable<ItemRecipe> Recipes()
    {
        var completed = _personalQuests.Union(_worldQuests)
            .SelectMany(id => QuestsDataBase.DataMap.TryGetValue(id, out var quest)
                ? quest.RewardPlayerCraftingRecipeIds ?? Array.Empty<string>()
                : Array.Empty<string>());
        var favours = _favours.Select(id => FavourDataBase.DataMap.TryGetValue(id, out var favour) ? favour.PlayerCraftingRecipeId : null);
        return BaseRecipes.Concat(completed).Concat(favours).Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Select(ItemRecipeDataBase.GetItemRecipeOrNull)
            .OfType<ItemRecipe>();
    }

    public PlayRecipe[] Read(SharedInventoryModel? inventory, SharedInventoryModel? equipment, bool campfireNearby)
    {
        var counts = Counts(inventory);
        bool equipmentReadable = InventoryActions.ResolveEquipmentData(equipment);
        return Recipes().Select(recipe => new PlayRecipe(recipe.Id, recipe.CraftedItemId, recipe.CraftedAmount,
                recipe.RequiredCraftingStation, Materials(recipe),
                CheckRequirements(recipe, inventory, counts, equip: false, campfireNearby) == null,
                equipmentReadable && CheckRequirements(recipe, inventory, counts, equip: true, campfireNearby) == null
                    && EquipSlot(recipe, equipment) >= 0))
            .OrderByDescending(recipe => recipe.CanCraft)
            .ThenBy(recipe => recipe.Station != null)
            .ThenBy(recipe => recipe.Recipe, StringComparer.Ordinal).ToArray();
    }

    public PlayOutcome Craft(string recipeId, CancellationToken cancellation, bool equip = false, Func<bool>? confirmCampfire = null)
    {
        var recipe = Recipes().FirstOrDefault(available => available.Id == recipeId);
        if (recipe == null) return PlayOutcome.Reject("当前角色未解锁该制作配方。");

        var before = _looter.GetInventory(_inventory, cancellation: cancellation);
        var countsBefore = Counts(before);
        string? rejection = CheckRequirements(recipe, before, countsBefore, equip, confirmCampfire != null);
        if (rejection != null) return PlayOutcome.Reject(rejection);

        int equipSlot = -1;
        if (equip)
        {
            var equipment = _looter.GetInventory(_equipment, cancellation: cancellation);
            if (InventoryActions.ResolveEquipmentData(equipment)) equipSlot = EquipSlot(recipe, equipment);
            if (equipSlot < 0) return PlayOutcome.Reject("当前没有兼容的空装备槽。");
        }

        if (recipe.RequiredCraftingStation == CampfireCrafting.Station && confirmCampfire?.Invoke() != true)
            return PlayOutcome.Reject("重新观察后未确认有可使用的篝火在制作范围内。");

        cancellation.ThrowIfCancellationRequested();
        if (equip)
        {
            var request = new CraftItemAndEquipMessage
            {
                PlayerCharacterId = _character,
                CraftingRecipeId = recipe.Id,
                TargetSlotIndex = equipSlot,
                CraftAmount = 1,
            };
            _client.Send(MessageCodec.BuildEvent(_reflection, "player-craft-item-and-equip", request));
        }
        else
        {
            var request = new CraftItemMessage { PlayerCharacterId = _character, CraftingRecipeId = recipe.Id, CraftAmount = 1 };
            _client.Send(MessageCodec.BuildEvent(_reflection, "player-craft-item", request));
        }
        _client.Pump(300, cancellation);

        var after = Counts(_looter.GetInventory(_inventory, cancellation: cancellation));
        if (after == null) return PlayOutcome.Unknown("制作已请求，未收到新的背包数据。");

        var expected = Materials(recipe).ToDictionary(stack => stack.Item, stack => -stack.Count, StringComparer.Ordinal);
        if (!equip)
            expected[recipe.CraftedItemId] = expected.GetValueOrDefault(recipe.CraftedItemId) + recipe.CraftedAmount;
        if (!expected.All(delta => after.GetValueOrDefault(delta.Key) - countsBefore!.GetValueOrDefault(delta.Key) == delta.Value))
            return PlayOutcome.Unknown("背包变化未同时确认材料消耗和制作产出。");
        if (equip)
        {
            var changed = _looter.GetInventory(_equipment, cancellation: cancellation);
            var slots = changed?.InventorySlots;
            if (slots == null || equipSlot >= slots.Length || slots[equipSlot]?.BaseDataId != recipe.CraftedItemId)
                return PlayOutcome.Unknown("材料已变更，尚未确认装备槽内的产物。");
        }

        return PlayOutcome.Complete(equip
            ? $"已制作并装备 {recipe.CraftedItemId}。"
            : $"已制作 {recipe.CraftedItemId} × {recipe.CraftedAmount}。", recipe.CraftedItemId);
    }

    static PlayStack[] Materials(ItemRecipe recipe)
        => recipe.ItemsAmounts.GroupBy(material => material.ItemId, StringComparer.Ordinal)
            .Select(group => new PlayStack(group.Key, group.Sum(item => item.Amount))).ToArray();

    static Dictionary<string, int>? Counts(SharedInventoryModel? inventory)
        => inventory?.InventorySlots?.Where(slot => slot != null && !string.IsNullOrEmpty(slot.BaseDataId))
            .GroupBy(slot => slot!.BaseDataId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(slot => slot!.StackCount), StringComparer.Ordinal);

    static string? CheckRequirements(ItemRecipe recipe, SharedInventoryModel? inventory, Dictionary<string, int>? counts,
        bool equip, bool campfireNearby)
    {
        if (recipe.RequiredCraftingStation == CampfireCrafting.Station && !campfireNearby)
            return "需要走到可使用的篝火旁。";
        if (!string.IsNullOrWhiteSpace(recipe.RequiredCraftingStation) && recipe.RequiredCraftingStation != CampfireCrafting.Station)
            return $"此配方需要在 {recipe.RequiredCraftingStation} 制作。";
        if (inventory == null || counts == null) return "未读取到角色背包。";
        foreach (var material in Materials(recipe))
        {
            int missing = material.Count - counts.GetValueOrDefault(material.Item);
            if (missing > 0) return $"缺少 {material.Item} × {missing}。";
        }
        if (!equip && !FitsOutput(inventory, recipe.CraftedItemId, recipe.CraftedAmount))
            return "背包没有足够的产物空间。";
        return null;
    }

    static int EquipSlot(ItemRecipe recipe, SharedInventoryModel? equipment)
    {
        var item = ItemDataBase.GetItemDataOrNull(recipe.CraftedItemId);
        if (recipe.CraftedAmount != 1 || item?.Equippable == null || equipment?.InventorySlots == null)
            return -1;

        for (int slot = 0; slot < equipment.InventorySlots.Length; slot++)
        {
            if (equipment.InventorySlots[slot] == null && equipment.SlotsFilter![slot] != SlotsFilter.None
                && equipment.SlotAcceptsItemData(item, slot))
                return slot;
        }
        return -1;
    }

    static bool FitsOutput(SharedInventoryModel inventory, string itemId, int amount)
    {
        var data = ItemDataBase.GetItemDataOrNull(itemId);
        if (data == null || amount <= 0) return false;
        if (inventory.HasMoneyField() && data.IsMoney()) return true;
        if (inventory.InventoryType != InventoryType.Default || (inventory.FilterItemFlags != ItemFlag.NoFlags
            && (inventory.FilterItemFlags & data.Flags) == 0)) return false;

        for (int i = 0; i < inventory.InventorySlots.Length; i++)
        {
            if (!inventory.SlotAcceptsItemData(data, i)) continue;

            var slot = inventory.InventorySlots[i];
            if (slot == null)
                amount -= data.MaxStackSize;
            else if (slot.BaseDataId == itemId)
                amount -= Math.Max(0, (slot.Data?.MaxStackSize ?? data.MaxStackSize) - slot.StackCount);

            if (amount <= 0) return true;
        }
        return false;
    }
}
