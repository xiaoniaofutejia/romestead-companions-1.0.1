using CandideCreator.Shared.Models.Items;
using CandideServer.Database;
using CandideServer.Helpers;
using Shared.Data;
using Shared.Models.Items;
using Shared.Models.Player;
using Shared.Models.Skill;

namespace RomesteadBot;

static class StarterCharacter
{
    public static void Run(string[] args)
    {
        if (args.Length is < 2 or > 3)
            throw new ArgumentException("用法: RomesteadBot new-test-role <角色名> [原版职业名]");
        if (!SaveIo.IsIsolatedRoot)
            throw new InvalidOperationException("新测试角色需使用独立存档目录。");

        var role = args[1];
        string classId = "player_class:" + (args.Length == 3 ? args[2] : "woodcutter");
        GameData.EnsureLoaded();
        var classes = PlayerClassDataBase.DataMap.Values.ToArray();
        int appearanceIndex = Array.FindIndex(classes, playerClass => playerClass.Id == classId);
        if (appearanceIndex < 0) throw new ArgumentException($"未找到原版职业 {classId}。");
        var starterClass = classes[appearanceIndex];

        var character = new PlayerCharacterModel
        {
            Name = role,
            CreatedDateTime = DateTime.Now,
            Appearance = new PlayerAppearanceData { Class = checked((byte)appearanceIndex) },
            EntityId = Guid.NewGuid(),
            CharacterInventoryModel = new CharacterInventoryModel
            {
                InventoryId = Guid.NewGuid(),
                EquipmentInventoryId = Guid.NewGuid(),
                SecondaryEquipmentInventoryId = Guid.NewGuid()
            },
            Difficulty = Difficulty.Normal,
            Skills = new Skills()
        };
        foreach (var skill in SkillsDataBase.GetAllSkills())
            character.Skills.CharacterSkills.Add(skill.Id, new CharacterSkill(skill.Id));
        character.Skills.CharacterSkills[starterClass.BonusSkill].Level = 5;
        foreach (var (skill, level) in starterClass.SkillBonuses ?? [])
            character.Skills.CharacterSkills[skill].Level = level;
        if (starterClass.StartingFavourPoints.HasValue)
            character.Skills.CurrentFavourPoints = starterClass.StartingFavourPoints.Value;

        var save = new PlayerCharacterSaveModel
        {
            SaveFileName = role,
            CharacterModel = character,
            Inventory = new ItemInstanceModel?[36],
            Equipment = new ItemInstanceModel?[EquipmentSimpleInventoryHelper.EquipmentSlotsCount],
            SecondaryEquipment = new ItemInstanceModel?[SecondaryEquipmentSimpleInventoryHelper.SecondaryEquipmentSlotsCount],
            Version = LoginFlow.GameVersion
        };
        foreach (var clothes in starterClass.StartingClothes) AddStarterItem(save, clothes, 1);
        foreach (var item in starterClass.StartingInventory)
        {
            AddStarterItem(save, item.ItemId, item.Amount);
            if (ItemDataBase.GetItemDataOrNull(item.ItemId)?.Usable?.Type == UsableItem.UsableType.Healing
                && !save.SavedHotBar.Any(slot => slot?.Id == item.ItemId))
                save.SavedHotBar.Add(new HotBarSaveModel { Id = item.ItemId, Type = HotBarSlotType.Item });
        }

        SaveIo.CreateTestCharacter(role, save);
        var loaded = SaveIo.LoadCharacter(role);
        if (loaded.CharacterModel.EntityId != character.EntityId || loaded.CharacterModel.Name != role)
            throw new InvalidDataException("新角色存档回读校验失败。");
        PlayConsole.Write("STARTER", new { Role = role, Profession = classId,
            Inventory = loaded.Inventory.Where(item => item != null).Select(item => new PlayStack(item!.BaseDataId, item.StackCount)),
            Equipment = loaded.Equipment.Where(item => item != null).Select(item => new PlayStack(item!.BaseDataId, item.StackCount)) });
    }

    static void AddStarterItem(PlayerCharacterSaveModel save, string itemId, int count)
    {
        if (ItemDataBase.GetItemDataOrNull(itemId) == null)
            throw new InvalidDataException($"职业起始物品 {itemId} 不在当前游戏数据中。");
        var item = new ItemInstanceModel(itemId) { StackCount = count, Id = Guid.NewGuid() };
        for (int slot = 0; slot < save.Equipment.Length; slot++)
        {
            if (save.Equipment[slot] == null && item.Data.Equippable?.EquipmentType == EquipmentSimpleInventoryHelper.EquipmentSlotType[slot])
            {
                save.Equipment[slot] = item;
                return;
            }
        }
        int inventorySlot = Array.IndexOf(save.Inventory, null);
        if (inventorySlot < 0) throw new InvalidDataException("职业起始物品超出了原版背包容量。");
        save.Inventory[inventorySlot] = item;
    }
}
