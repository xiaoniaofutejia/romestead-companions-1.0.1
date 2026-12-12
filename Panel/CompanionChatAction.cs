using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using RomesteadCompanion;
using Shared.Data;
using Shared.Text;

namespace RomesteadPanel;

internal sealed record CompanionChatAction(string Id, string Subject = "", int? X = null, int? Y = null)
{
    static readonly Regex Politeness = new(@"^(?:请|帮我|帮忙|麻烦你|让你|去)+");
    static readonly Regex TargetPrefix = new(@"^(?:(?:附近|最近|成熟|已成熟)的?|地上的?|背包里的?|一株|一棵|一个|一件|一把|一份|1[株棵个件把份])\s*");
    static readonly Regex Move = new(@"^(?:移动到|走到|前往|去往)\s*[（(]?\s*(\d+)\s*[,，\s]\s*(\d+)\s*[）)]?$");
    static readonly Regex Tile = new(@"\((-?\d+),\s*(-?\d+)\)$");

    static readonly (string Verb, string Action)[] TargetVerbs =
    {
        ("制作并装备", "craft_equip"), ("采收", "harvest"), ("收割", "harvest"),
        ("收获", "harvest"), ("摘", "harvest"), ("采集", "forage"),
        ("捡起", "pickup"), ("拾取", "pickup"), ("捡", "pickup"),
        ("制作", "craft"), ("造", "craft"), ("做", "craft"), ("装备", "equip"),
    };

    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["橄榄"] = "olive", ["小麦"] = "wheat", ["葡萄"] = "grape",
        ["木弓"] = "wood:bow", ["木制弓"] = "wood:bow",
        ["燧石"] = "flint", ["木棍"] = "stick",
    };

    internal static string Clean(string text) =>
        Politeness.Replace(text.Trim(), "").Trim().TrimEnd('。', '！', '!', '吧').Trim();

    internal static CompanionChatAction Parse(string text)
    {
        if (text.Length > 256) return null;
        if (text is "探索" or "探索附近" or "探索一段") return new("explore");
        if (text is "撤退" or "快撤退" or "远离敌人") return new("retreat");
        var move = Move.Match(text);
        if (move.Success && TryNumber(move.Groups[1].Value, out int x) && TryNumber(move.Groups[2].Value, out int y))
            return new("move", X: x, Y: y);

        foreach (var (verb, action) in TargetVerbs)
        {
            if (!text.StartsWith(verb, StringComparison.Ordinal)) continue;
            string subject = text[verb.Length..].Trim();
            while (TargetPrefix.Match(subject) is { Success: true } prefix)
                subject = subject[prefix.Length..];
            if (subject.EndsWith("一下", StringComparison.Ordinal))
                subject = subject[..^2].Trim();
            if (subject is "作物" or "掉落物" or "物品" or "资源") subject = "";
            return string.IsNullOrEmpty(subject) && action is ("craft" or "craft_equip" or "equip")
                ? null : new(action, subject);
        }
        return null;
    }

    internal bool TryResolve(PanelTaskView view, out string target, out string error)
    {
        target = null;
        error = null;
        if (Id == "move") return true;
        if (Id is "explore" or "retreat")
        {
            bool available = Id == "explore" ? view.CanExplore : view.CanRetreat;
            if (!available) error = Id == "explore" ? "当前看不到可探索的前沿。" : "当前没有可确认的安全撤退路线。";
            return available;
        }

        var options = view.Targets.Where(option => option.Action == Id && Matches(option)).ToArray();
        if (options.Length == 0)
        {
            error = Id == "pickup"
                ? "附近没有符合指令且在白名单内的掉落物。"
                : Id == "harvest" ? "附近看不到符合指令的成熟作物。" : "当前看不到符合指令的目标。";
            return false;
        }
        var chosen = options.Where(option => option.Available)
            .OrderBy(option => Distance(option.Label, view)).FirstOrDefault();
        if (chosen == null)
        {
            error = "找到了目标，但目前缺少材料或所需设施。";
            return false;
        }
        target = chosen.Id;
        return true;
    }

    bool Matches(PanelTaskTarget option)
    {
        if (Subject.Length == 0 || string.Equals(option.Id, Subject, StringComparison.OrdinalIgnoreCase)) return true;
        var key = option.Label.Split(' ', 2)[0];
        var shortId = key[(key.LastIndexOf(':') + 1)..];
        if (string.Equals(key, Subject, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(shortId, Subject, StringComparison.OrdinalIgnoreCase))
            return true;
        var item = ItemDataBase.GetItemDataOrNull(key);
        if (item != null && string.Equals(item.Name.GetTranslation(), Subject, StringComparison.OrdinalIgnoreCase))
            return true;
        return Aliases.TryGetValue(Subject, out var alias) &&
            (string.Equals(key, alias, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(shortId, alias, StringComparison.OrdinalIgnoreCase));
    }

    static long Distance(string label, PanelTaskView view)
    {
        var tile = Tile.Match(label);
        return tile.Success && TryNumber(tile.Groups[1].Value, out int x) && TryNumber(tile.Groups[2].Value, out int y)
            ? Math.Abs((long)x - view.X) + Math.Abs((long)y - view.Y)
            : 0;
    }

    static bool TryNumber(string text, out int value) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
