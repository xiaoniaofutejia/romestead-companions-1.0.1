using System;
using System.Globalization;
using System.Text.RegularExpressions;
using RomesteadCompanion;

namespace RomesteadPanel;

internal sealed record CompanionWorkInstruction(CompanionWorkKind Kind, string Target, int? X = null, int? Y = null)
{
    const string Pair = @"(?<x>[+-]?[0-9]+)\s*[,，]\s*(?<y>[+-]?[0-9]+)";
    const string Point = @"(?:[(（]\s*" + Pair + @"\s*[)）]|" + Pair + ")";
    const string BuildVerb = "(?:建造|搭建|修建|建)";
    internal const string TileHint = "地格请写成 X,Y，例如 1500,1500。";
    static readonly Regex Tile = new(@"^\s*" + Point + @"\s*$");
    static readonly Regex BuildAt = new(@"^在\s*(?<tile>.*?)\s*" + BuildVerb + @"\s*(?<target>.*)$");
    static readonly Regex Build = new("^" + BuildVerb);
    static readonly Regex TrailingTile = new(@"(?:\s*在\s*|\s+|(?=[(（]))(?<tile>" + Point + @")\s*$");
    static readonly Regex BadTile = new(@"[,，()（）]|(?:^|\s|在)\s*[+-]?[0-9]+(?:\s|$)|在\s*[+-]?[0-9]");
    static readonly Regex Prefix = new(@"^(?:(?:附近|最近)的?|一[座间个棵块堵段面道])\s*");

    internal static bool TryParse(string text, out CompanionWorkInstruction work, out string error)
    {
        work = null;
        error = null;
        if (text.Length > 256) return false;
        var start = BuildAt.Match(text);
        if (start.Success)
            return FromBuild(start.Groups["target"].Value, start.Groups["tile"].Value, out work, out error);
        var verb = Build.Match(text);
        if (verb.Success)
        {
            string target = text[verb.Length..].Trim();
            var tail = TrailingTile.Match(target);
            if (tail.Success)
                return FromBuild(target[..tail.Index], tail.Groups["tile"].Value, out work, out error);
            if (BadTile.IsMatch(target)) error = TileHint;
            else return FromBuild(target, null, out work, out error);
            return true;
        }

        string resource;
        if (text.StartsWith("采集", StringComparison.Ordinal))
            resource = CleanTarget(text[2..]);
        else resource = text switch { "砍树" => "木材", "采石" => "石料", "挖矿" => "矿石", _ => null };
        if (resource == null) return false;
        if (resource.Length == 0 || resource == "资源") error = "请指定要采集的资源，例如「采集木材」。";
        else work = new(CompanionWorkKind.Gather, resource);
        return true;
    }

    internal static bool TryTile(string text, out int x, out int y)
    {
        x = y = 0;
        var tile = Tile.Match(text);
        return tile.Success && int.TryParse(tile.Groups["x"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
            && int.TryParse(tile.Groups["y"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
    }

    static bool FromBuild(string target, string tile, out CompanionWorkInstruction work, out string error)
    {
        work = null;
        error = null;
        target = CleanTarget(target);
        if (target.Length == 0) error = "请写出建造菜单里的建筑名称或蓝图 ID。";
        else if (tile == null) work = new(CompanionWorkKind.Build, target);
        else if (TryTile(tile, out int x, out int y)) work = new(CompanionWorkKind.Build, target, x, y);
        else error = TileHint;
        return true;
    }

    static string CleanTarget(string target)
    {
        target = target.Trim();
        while (Prefix.Match(target) is { Success: true } prefix) target = target[prefix.Length..];
        if (target.EndsWith("一下", StringComparison.Ordinal)) target = target[..^2].TrimEnd();
        return target;
    }
}
