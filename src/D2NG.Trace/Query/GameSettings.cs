using System;
using System.Collections.Generic;
using System.Linq;

namespace D2NG.Trace.Query;

/// <summary>
/// The bot settings a game was played under: the "settings" events its clients wrote on entering it (bot type and the
/// bot's own switches). Clients that disagree give "a|b". Games recorded before 25 Nov 2026 also carry monsterMotion and
/// monsterMotionEffective; every bot has run simulated motion since 15 Nov 2026, and newer games no longer record them.
/// A game recorded before settings were traced has none.
/// </summary>
public static class GameSettings
{
    public const string NotRecorded = "(not recorded)";

    public static SortedDictionary<string, string> Of(GameQuery query)
    {
        var values = new SortedDictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, string value) => (values.TryGetValue(key, out var set) ? set : values[key] = new SortedSet<string>(StringComparer.Ordinal)).Add(value ?? "");
        foreach (var entry in query.GameEntries().Where(e => e.Kind == "settings"))
        {
            foreach (var (key, value) in entry.FieldPairs())
            {
                Add(key, value);
            }
        }

        return new SortedDictionary<string, string>(values.ToDictionary(v => v.Key, v => string.Join("|", v.Value)), StringComparer.OrdinalIgnoreCase);
    }

    public static string ValueOf(GameQuery query, string key) => Of(query).GetValueOrDefault(key) ?? NotRecorded;

    /// <summary>key=value[,key=value]: a game matches when every key has that value (case ignored; "(not recorded)" or "none" for a game without it).</summary>
    public static Func<GameQuery, bool> Filter(string where)
    {
        var wanted = where.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .Select(p => p.Length == 2 ? (Key: p[0].Trim(), Value: p[1].Trim()) : throw new ArgumentException($"--where {where}: give key=value[,key=value]"))
            .ToList();
        return query =>
        {
            var settings = Of(query);
            return wanted.All(w => settings.TryGetValue(w.Key, out var value)
                ? string.Equals(value, w.Value, StringComparison.OrdinalIgnoreCase)
                : w.Value is NotRecorded or "none");
        };
    }
}
