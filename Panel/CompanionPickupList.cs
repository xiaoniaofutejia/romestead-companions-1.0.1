using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RomesteadCompanion;
using Shared.Data;
using Shared.Text;

namespace RomesteadPanel;

internal sealed class CompanionPickupList
{
    internal sealed record Entry(string Id, string Name, string Icon);
    readonly string _path = Path.Combine(AppContext.BaseDirectory, PickupRules.FileName);
    readonly Entry[] _items = ItemDataBase.DataMap.Values
        .Select(item => new Entry(item.Id, item.Name.GetTranslation() ?? item.Id, item.Icon ?? "sam"))
        .OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
    List<string> _rules = [];
    bool _canWrite = true;

    internal string Notice { get; private set; } = "";

    internal CompanionPickupList()
    {
        try
        {
            if (File.Exists(_path)) _rules = PickupRules.Parse(File.ReadAllText(_path)).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _canWrite = false;
            Notice = "无法读取拾取名单。";
            StartupHook.Log(error.ToString());
        }
    }

    internal int AllowedCount => _items.Count(item => Allows(item.Id));
    internal bool Allows(string id) => _rules.Any(rule => PickupRules.Matches(rule, id));

    internal Entry[] Search(string text)
    {
        string query = text.Trim();
        return query.Length == 0 ? _items : _items.Where(item =>
            item.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.Icon.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    internal void Set(IEnumerable<Entry> entries, bool allow)
    {
        if (!_canWrite) return;
        var changed = entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        var next = _rules.ToHashSet(StringComparer.Ordinal);
        if (allow)
        {
            next.UnionWith(changed.Where(id => !Allows(id)));
        }
        else
        {
            var removed = next.Where(rule => changed.Any(id => PickupRules.Matches(rule, id))).ToArray();
            next.ExceptWith(removed);
            // Expand only wildcard rules that contain an item being removed.
            foreach (var rule in removed.Where(rule => rule.EndsWith('*')))
            {
                next.UnionWith(_items.Select(item => item.Id)
                    .Where(id => !changed.Contains(id) && PickupRules.Matches(rule, id)));
            }
        }
        if (next.SetEquals(_rules)) return;
        try
        {
            var lines = next.Order(StringComparer.Ordinal).ToArray();
            CompanionControl.WriteAtomic(_path, "# Romestead AI pickup whitelist" + Environment.NewLine +
                string.Join(Environment.NewLine, lines) + Environment.NewLine);
            _rules = lines.ToList();
            Notice = "拾取名单已保存。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notice = "无法保存拾取名单。";
            StartupHook.Log(error.ToString());
        }
    }
}
