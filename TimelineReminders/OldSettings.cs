using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace TimelineReminders;

// The plugin was called "SamplePlugin" (the template it started from), then briefly "MitigationTimeline".
// Dalamud keeps settings under the plugin's name, so on the first start under the current name, copy
// the newest settings and fight recordings saved under an earlier name. The old files are left as a backup.
public static class OldSettings
{
    private static readonly string[] OldNames = { "MitigationTimeline", "SamplePlugin" };

    public static Configuration? TryLoad()
    {
        try
        {
            var configFolder = Plugin.PluginInterface.ConfigFile.Directory?.FullName;
            if (configFolder == null)
                return null;

            // The most recently saved of the old names
            var oldName = OldNames
                .Where(n => File.Exists(Path.Combine(configFolder, n + ".json")))
                .OrderByDescending(n => File.GetLastWriteTimeUtc(Path.Combine(configFolder, n + ".json")))
                .FirstOrDefault();
            if (oldName == null)
                return null;

            // The old file names its C# types (e.g. "SamplePlugin.Configuration, SamplePlugin").
            // Drop those type labels; the new code knows its own types.
            var json = File.ReadAllText(Path.Combine(configFolder, oldName + ".json"));
            json = Regex.Replace(json, "\"\\$type\"\\s*:\\s*\"[^\"]*\"\\s*,?", "");

            var loaded = JsonConvert.DeserializeObject<Configuration>(json);
            if (loaded == null)
                return null;

            CopyRecordings(configFolder, oldName);
            loaded.Save();
            Plugin.Log.Information($"Brought over settings from the old \"{oldName}\" name ({loaded.Presets.Count} presets)");
            return loaded;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Couldn't bring over the old settings; starting fresh");
            return null;
        }
    }

    private static void CopyRecordings(string configFolder, string oldName)
    {
        var oldRecordings = Path.Combine(configFolder, oldName, "recordings.json");
        var newRecordings = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "recordings.json");
        if (File.Exists(oldRecordings) && !File.Exists(newRecordings))
            File.Copy(oldRecordings, newRecordings);
    }
}
