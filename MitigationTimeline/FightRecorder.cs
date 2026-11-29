using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Lumina.Excel.Sheets;

namespace MitigationTimeline;

// One thing that happened during a recorded pull
[Serializable]
public class RecordedEvent
{
    public double Time { get; set; }            // seconds from the pull
    public TriggerKind Kind { get; set; }       // Manual = a note (like a phase change), not usable as a trigger
    public uint NameId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Count { get; set; }              // "Nth time" for appear/targetable/untargetable
    public uint ActionId { get; set; }
    public string ActionName { get; set; } = string.Empty;
    public float HpPercent { get; set; }
    public string Text { get; set; } = string.Empty;

    public bool UsableAsTrigger => Kind != TriggerKind.Manual && Kind != TriggerKind.Pull;
}

[Serializable]
public class Recording
{
    public DateTime Started { get; set; }
    public uint TerritoryId { get; set; }
    public string Zone { get; set; } = string.Empty;
    public double Duration { get; set; }
    public List<RecordedEvent> Events { get; set; } = new();
}

// Records enemy events during pulls while "Record fights" is on, and keeps the last few pulls
// of each fight in recordings.json next to the plugin's settings.
public class FightRecorder
{
    public const int PullsKeptPerFight = 10;

    private readonly Plugin plugin;
    private Dictionary<uint, List<Recording>>? store;
    private Recording? current;

    public FightRecorder(Plugin plugin)
    {
        this.plugin = plugin;
    }

    // True while a pull is being recorded (shows REC on the overlay)
    public bool IsRecording => current != null;

    private static string FilePath =>
        Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "recordings.json");

    // Every recorded fight, by zone
    public Dictionary<uint, List<Recording>> Store
    {
        get
        {
            if (store != null)
                return store;
            try
            {
                store = File.Exists(FilePath)
                    ? JsonSerializer.Deserialize<Dictionary<uint, List<Recording>>>(File.ReadAllText(FilePath))
                    : null;
            }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, "Couldn't read recordings.json, starting fresh");
            }
            store ??= new Dictionary<uint, List<Recording>>();
            return store;
        }
    }

    // Called by the trigger watcher every frame of a pull
    public void Begin()
    {
        if (!plugin.Configuration.RecordFights)
        {
            current = null;
            return;
        }

        var territory = Plugin.ClientState.TerritoryType;
        var zones = Plugin.DataManager.GetExcelSheet<TerritoryType>();
        var zone = zones.TryGetRow(territory, out var row) ? row.PlaceName.Value.Name.ToString() : $"Zone {territory}";
        current = new Recording { Started = DateTime.Now, TerritoryId = territory, Zone = zone };
    }

    public void Add(double time, RecordedEvent recorded)
    {
        if (current == null)
            return;
        recorded.Time = Math.Round(time, 1);
        current.Events.Add(recorded);
    }

    // The pull ended: keep it (if it was more than a few seconds) and save
    public void End(double duration)
    {
        var finished = current;
        current = null;
        if (finished == null || duration < 5)
            return;

        finished.Duration = Math.Round(duration, 1);
        if (!Store.TryGetValue(finished.TerritoryId, out var pulls))
            Store[finished.TerritoryId] = pulls = new List<Recording>();

        pulls.Add(finished);
        while (pulls.Count > PullsKeptPerFight)
            pulls.RemoveAt(0);

        Save();
    }

    public void Delete(Recording recording)
    {
        foreach (var pulls in Store.Values)
            pulls.Remove(recording);
        foreach (var empty in Store.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList())
            Store.Remove(empty);
        Save();
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Store));
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Couldn't save recordings.json");
        }
    }
}
