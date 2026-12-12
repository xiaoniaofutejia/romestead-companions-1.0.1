using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RomesteadCompanion;

namespace RomesteadBot;

/// <summary>
/// 拾取白名单：只捡列表里的物品，其余忽略。
///
/// 规则文件：pickup-whitelist.txt（放在 exe 同目录，找不到则回落项目目录）
/// 格式：
///   - 一行一条规则，空行与 # 开头为注释
///   - 支持精确 ID：          material:wood_stick
///   - 支持前缀通配（后缀 *）：material:*   匹配 material: 开头的全部
///   - 区分大小写（游戏 ID 全小写）
///
/// 为什么需要：拾取是服务端全自动的（走进去 24px 内即入包），
/// 客户端唯一能控制的就是"要不要走过去"。
/// 所以过滤必须发生在【选目标】这一步，而不是拾取时。
/// </summary>
public static class PickupFilter
{
    public const string FileName = PickupRules.FileName;

    static List<string> _rules;
    static string _loadedFrom;

    /// <summary>默认白名单：常见可堆叠资源与消耗品</summary>
    static readonly string[] DefaultRules =
    {
        "# Romestead Bot 拾取白名单 —— 只捡这里列出的物品",
        "# 语法：精确 ID 或前缀通配（结尾 *）；# 开头为注释",
        "",
        "material:*",
        "seed:*",
        "food:*",
        "herb:*",
        "ore:*",
        "ingot:*",
        "ammo:*",
        "consumable:*",
        "currency:*",
    };

    public static string LoadedFrom => _loadedFrom;

    /// <summary>候选路径：exe 目录优先，其次当前工作目录</summary>
    static IEnumerable<string> CandidatePaths()
    {
        yield return Path.Combine(SaveIo.GameDir, FileName);
#if !ROMESTEAD_PUBLIC_MOD
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir)) yield return Path.Combine(baseDir, FileName);
        yield return Path.Combine(Directory.GetCurrentDirectory(), FileName);
        yield return Path.Combine(@"E:\romestead-bot", FileName);
#endif
    }

    public static void EnsureLoaded(bool force = false)
    {
        if (_rules != null && !force) return;

        foreach (var p in CandidatePaths())
        {
            if (!File.Exists(p)) continue;
            var lines = File.ReadAllLines(p);
            _rules = Parse(lines);
            _loadedFrom = p;
            return;
        }

        // 没有文件：写入默认规则到 exe 目录，方便用户直接改
        _rules = Parse(DefaultRules);
        var target = Path.Combine(AppContext.BaseDirectory, FileName);
        try
        {
            File.WriteAllLines(target, DefaultRules);
            _loadedFrom = target + "（新建，默认规则）";
        }
        catch
        {
            _loadedFrom = "<内置默认规则，无法写文件>";
        }
    }

    static List<string> Parse(IEnumerable<string> lines) =>
        PickupRules.Parse(string.Join(Environment.NewLine, lines)).ToList();

    /// <summary>当前规则（已去注释）</summary>
    public static IReadOnlyList<string> Rules
    {
        get { EnsureLoaded(); return _rules; }
    }

    /// <summary>判断某物品是否在白名单内</summary>
    public static bool IsAllowed(string dataId)
    {
        if (string.IsNullOrEmpty(dataId)) return false;
        EnsureLoaded();

        return _rules.Any(rule => PickupRules.Matches(rule, dataId));
    }

    /// <summary>重新加载（改完文件后调用）</summary>
    public static void Reload() => EnsureLoaded(force: true);

    /// <summary>命令行：打印当前白名单与匹配情况</summary>
    public static void RunCommand(string[] args)
    {
        Reload();
        Console.WriteLine($"\n=== 拾取白名单 ===");
        Console.WriteLine($"来源: {_loadedFrom}");
        Console.WriteLine($"规则数: {_rules.Count}");
        foreach (var r in _rules) Console.WriteLine($"  {r}");

        if (args.Length > 1)
        {
            var probe = args[1];
            Console.WriteLine($"\n测试 {probe}: {(IsAllowed(probe) ? "允许" : "拒绝")}");
        }
    }

    /// <summary>对一批物品分类统计（用于诊断输出）</summary>
    public static (int allowed, int blocked) Classify(IEnumerable<string> dataIds)
    {
        int a = 0, b = 0;
        foreach (var id in dataIds)
            if (IsAllowed(id)) a++; else b++;
        return (a, b);
    }
}
