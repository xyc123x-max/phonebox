using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The songs hearted on the phone. Windows’ media sessions (GSMTC) and MPRIS elsewhere have no "like" command,
/// and neither QQ Music nor Spotify exposes one to a desktop agent, so PhoneBox keeps the list itself:
/// a heart never reaches the player’s own liked songs. Stored in %APPDATA%\PhoneBox\media-favorites.json.
/// </summary>
public sealed class MediaFavorites
{
    private sealed record Entry(string App, string Title, string Artist, string Album, DateTimeOffset AddedAt);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;

    public MediaFavorites() : this(Path.Combine(AppPaths.ConfigDir, "media-favorites.json")) { }

    internal MediaFavorites(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) is { } saved)
                foreach (var entry in saved.Where(e => !string.IsNullOrWhiteSpace(e.Title)))
                    _items[Key(entry.App, entry.Title, entry.Artist)] = entry;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// <summary>Whether this song (same player, title and artist) is hearted.</summary>
    public bool IsLiked(string? app, string? title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        lock (_gate) return _items.ContainsKey(Key(app, title, artist));
    }

    /// <summary>Hearts the song, or takes the heart back. Returns whether it is hearted now.</summary>
    public bool Toggle(string? app, string? title, string? artist, string? album)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        lock (_gate)
        {
            var key = Key(app, title, artist);
            bool liked;
            if (_items.Remove(key)) liked = false;
            else { _items[key] = new Entry(app ?? "", title, artist ?? "", album ?? "", DateTimeOffset.Now); liked = true; }
            Save();
            return liked;
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            AppPaths.WriteAllTextPrivate(_path, JsonSerializer.Serialize(_items.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Key(string? app, string? title, string? artist) => string.Join('\u001f', app ?? "", title ?? "", artist ?? "");
}
