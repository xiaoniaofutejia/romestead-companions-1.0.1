using System;
using System.Collections.Generic;
using System.Linq;

namespace RomesteadBot;

/// <summary>
/// 法术查询工具：直接从 Shared.dll 的 SpellDataBase.DataMap 读取内置法术表，
/// 以及从 EntityDataBase 读实体表。用于找出可用的攻击法术与实体类型，
/// 不必猜测 ID。
/// </summary>
public static class GameData
{
    static bool _loaded;

    /// <summary>
    /// 加载游戏内置数据表（法术/物品/实体等）。
    /// 这些表由 Shared.Data.SharedDataSetup.Setup() 从代码里的硬编码数据生成，
    /// 不依赖游戏资源文件，Bot 进程内可直接调用。
    /// </summary>
    public static void EnsureLoaded()
    {
        if (_loaded) return;
        try
        {
            Shared.Data.SharedDataSetup.Setup();
#if !ROMESTEAD_PUBLIC_MOD
            RomesteadWeapons.LongSpearRegistry.Ensure();
#endif
            _loaded = true;
        }
        catch (Exception e)
        {
            Console.WriteLine("加载数据表失败: " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>列出全部法术（可按关键字过滤）</summary>
    public static List<Shared.Models.Spells.SpellDataModel> Spells(string filter = null)
    {
        EnsureLoaded();
        var list = new List<Shared.Models.Spells.SpellDataModel>();
        try
        {
            foreach (var kv in Shared.Data.SpellDataBase.DataMap)
            {
                if (filter != null && kv.Key.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                list.Add(kv.Value);
            }
        }
        catch (Exception e)
        {
            Console.WriteLine("读 SpellDataBase 失败: " + e.GetType().Name + ": " + e.Message);
        }
        list.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.Ordinal));
        return list;
    }

    /// <summary>按 ID 取法术</summary>
    public static Shared.Models.Spells.SpellDataModel Spell(string id)
    {
        EnsureLoaded();
        try { return Shared.Data.SpellDataBase.GetSpellOrNull(id); }
        catch { return null; }
    }

    /// <summary>全部物品（Id 排序）</summary>
    public static List<Shared.Models.Items.ItemData> Items()
    {
        EnsureLoaded();
        var list = new List<Shared.Models.Items.ItemData>();
        try
        {
            foreach (var kv in Shared.Data.ItemDataBase.DataMap)
                if (kv.Value != null) list.Add(kv.Value);
        }
        catch (Exception e)
        {
            Console.WriteLine("读 ItemDataBase 失败: " + e.GetType().Name + ": " + e.Message);
        }
        list.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.Ordinal));
        return list;
    }
}
