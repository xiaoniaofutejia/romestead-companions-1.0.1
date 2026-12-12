using System;
using System.IO;
using Shared.Models.Player;

namespace RomesteadBot;

/// <summary>
/// 从现有存档克隆出第二个角色。
/// 必须换掉 Name 和 EntityId，否则服务端会与主客户端撞同一实体。
/// </summary>
public static class CharacterClone
{
    public static void Clone(string sourceName, string newName, float offsetPixels = 48f)
    {
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("新角色名不能为空");

        var src = SaveIo.LoadCharacter(sourceName);
        var cm = src.CharacterModel;

        var oldEntity = cm.EntityId;
        var oldName = cm.Name;

        cm.Name = newName;
        cm.EntityId = Guid.NewGuid();
        // 错开一点，避免正好压在主玩家身上
        cm.Position = new Microsoft.Xna.Framework.Vector3(
            cm.Position.X + offsetPixels,
            cm.Position.Y + offsetPixels,
            cm.Position.Z);

        src.SaveFileName = null;

        SaveIo.SaveCharacter(newName, src);

        var path = Path.Combine(SaveIo.SaveRoot, "characters", newName + ".char");
        Console.WriteLine("=== 克隆完成 ===");
        Console.WriteLine($"  源角色   : {oldName}  ({oldEntity})");
        Console.WriteLine($"  新角色   : {newName}  ({cm.EntityId})");
        Console.WriteLine($"  世界     : {cm.WorldId}");
        Console.WriteLine($"  位置     : {cm.Position.X:F1}, {cm.Position.Y:F1}, {cm.Position.Z:F1}");
        Console.WriteLine($"  金钱     : {src.Money}");
        Console.WriteLine($"  背包     : {src.Inventory.Length} 槽");
        Console.WriteLine($"  写入     : {path}  ({new FileInfo(path).Length} B)");

        // 立刻回读验证
        var check = SaveIo.LoadCharacter(newName);
        Console.WriteLine($"  回读校验 : 名字={check.CharacterModel.Name}  EntityId={check.CharacterModel.EntityId}");
        Console.WriteLine(check.CharacterModel.Name == newName && check.CharacterModel.EntityId == cm.EntityId
            ? "  结果     : OK" : "  结果     : 不一致！");
    }
}
