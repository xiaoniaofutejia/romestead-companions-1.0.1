#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace RomesteadCompanion;

[Flags]
internal enum CompanionBehavior
{
    None = 0,
    Follow = 1,
    Combat = 2,
    Pickup = 4,
    CloseFollow = 8
}

internal enum CompanionActivity
{
    Joining,
    WaitingForLeader,
    Holding,
    Following,
    Fighting,
    Dodging,
    PickingUp,
    NeedMeleeWeapon,
    Stopping,
    Failed,
    ChangingArea,
    Gathering,
    Building
}

internal static class CompanionControl
{
    public static void PublishBehavior(string path, CompanionBehavior behavior) =>
        WriteAtomic(path, ((int)behavior).ToString(CultureInfo.InvariantCulture));

    public static CompanionBehavior? ReadBehavior(string path)
    {
        const CompanionBehavior known = CompanionBehavior.Follow | CompanionBehavior.Combat |
            CompanionBehavior.Pickup | CompanionBehavior.CloseFollow;
        return int.TryParse(Read(path), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            && ((CompanionBehavior)value & ~known) == 0 ? (CompanionBehavior)value : null;
    }

    public static void PublishActivity(string path, CompanionActivity activity) => WriteAtomic(path, activity.ToString());

    public static CompanionActivity? ReadActivity(string path) =>
        Enum.TryParse<CompanionActivity>(Read(path), out var activity) && Enum.IsDefined(activity) ? activity : null;

    public static string? Read(string path)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static void WriteAtomic(string path, string value)
    {
        string temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, value);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

internal static class PickupRules
{
    public const string FileName = "pickup-whitelist.txt";

    public static IEnumerable<string> Parse(string text)
    {
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            string rule = line.Trim();
            if (rule.Length > 0 && rule[0] != '#') yield return rule;
        }
    }

    public static bool Matches(string rule, string? id) =>
        !string.IsNullOrEmpty(id) && (rule.EndsWith('*')
            ? id.StartsWith(rule[..^1], StringComparison.Ordinal)
            : string.Equals(id, rule, StringComparison.Ordinal));
}

