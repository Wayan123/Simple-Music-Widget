using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MusicWidget;

public sealed class HistoryStore
{
    private const int Max = 50;
    private readonly string _searchFile;
    private readonly string _playedFile;
    public string DirectoryPath { get; }
    public List<string> Searches { get; }
    public List<YtResult> Played { get; }

    public HistoryStore(string directory)
    {
        DirectoryPath = directory;
        _searchFile = Path.Combine(directory, "searches.json");
        _playedFile = Path.Combine(directory, "played.json");
        Searches = Load<string>(_searchFile).Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(Max).ToList();
        Played = Load<YtResult>(_playedFile).Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Id)
            && !string.IsNullOrWhiteSpace(t.Title)).DistinctBy(t => t.Id).Take(Max).ToList();
    }

    public void AddSearch(string query)
    {
        query = query.Trim();
        if (query.Length == 0 || Searches.FirstOrDefault() == query) return;
        Searches.RemoveAll(s => s.Equals(query, StringComparison.OrdinalIgnoreCase));
        Searches.Insert(0, query);
        if (Searches.Count > Max) Searches.RemoveAt(Max);
        Save(_searchFile, Searches);
    }

    public void AddPlayed(YtResult track)
    {
        if (Played.FirstOrDefault() == track) return;
        Played.RemoveAll(t => t.Id == track.Id);
        Played.Insert(0, track);
        if (Played.Count > Max) Played.RemoveAt(Max);
        Save(_playedFile, Played);
    }

    public void RemoveSearch(string query)
    {
        if (Searches.RemoveAll(s => s.Equals(query, StringComparison.OrdinalIgnoreCase)) > 0)
            Save(_searchFile, Searches);
    }

    public void RemovePlayed(string id)
    {
        if (Played.RemoveAll(t => t.Id == id) > 0) Save(_playedFile, Played);
    }

    public IEnumerable<string> MatchSearches(string prefix) =>
        Searches.Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static List<T> Load<T>(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            using var file = File.OpenRead(path);
            return JsonSerializer.Deserialize<List<T>>(file) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private void Save<T>(string path, List<T> data)
    {
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            using (var file = File.Create(temp)) JsonSerializer.Serialize(file, data);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Could not save history: {ex.GetType().Name}");
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
