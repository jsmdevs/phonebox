using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Fork: the media apps Now playing has met on this computer, kept over restarts, so Settings › Now playing can offer each
/// one to follow or ignore also while it is closed. Only the app's key, its name and when it was last seen are kept, in one
/// file on this computer; like the choice itself (<see cref="MediaAppsConfig"/>) it is never sent to a phone.
/// </summary>
internal sealed class MediaSources(string? file = null, TimeProvider? clock = null)
{
    internal const int Max = 60;
    /// <summary>A known app's time is written again only when it is this much older.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    internal sealed record Source(string Key, string Name, DateTimeOffset Last);

    private readonly string _file = file ?? Path.Combine(AppPaths.LocalDir, "media-sources.json");
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private List<Source>? _all;

    /// <summary>The apps met so far, the last seen first.</summary>
    internal IReadOnlyList<Source> All()
    {
        lock (_gate) return [.. Load().OrderByDescending(s => s.Last)];
    }

    /// <summary>These apps are here now. Called on every reading: the file is written for a new app or an old time only.</summary>
    internal void Note(IEnumerable<(string Key, string Name)> players)
    {
        lock (_gate)
        {
            var all = Load();
            var now = _clock.GetUtcNow();
            var changed = false;
            foreach (var (rawKey, name) in players)
            {
                var key = rawKey?.Trim();
                if (string.IsNullOrEmpty(key) || key.Length > MediaApps.MaxChars) continue;
                var i = all.FindIndex(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
                if (i >= 0 && all[i].Name == name && (now - all[i].Last).Duration() < Fresh) continue;
                if (i >= 0) all.RemoveAt(i);
                all.Add(new(key, name ?? "", now));
                changed = true;
            }
            if (!changed) return;
            if (all.Count > Max) all.RemoveRange(0, all.Count - Max); // the order is the one they were last written in
            Save(all);
        }
    }

    private List<Source> Load()
    {
        if (_all is not null) return _all;
        try
        {
            _all = File.Exists(_file)
                ? (JsonSerializer.Deserialize<List<Source?>>(File.ReadAllText(_file)) ?? []).Where(s => !string.IsNullOrWhiteSpace(s?.Key))
                    .Select(s => s! with { Name = s.Name ?? "" }).OrderBy(s => s.Last).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { _all = []; }
        return _all;
    }

    private void Save(List<Source> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(all));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // kept in memory until the next change
    }
}
