using System;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace MitigationTimeline;

// The plugin used to be called "SamplePlugin" (the template it started from). Dalamud keeps settings
// under the plugin's name, so on the first start under the new name, copy the old settings and
// fight recordings across. The old files are left untouched as a backup.
public static class OldSettings
{
    private const string OldName = "SamplePlugin";

    public static Configuration? TryLoad()
    {
        try
        {
            var configFolder = Plugin.PluginInterface.ConfigFile.Directory?.FullName;
            if (configFolder == null)
                return null;

            var oldFile = Path.Combine(configFolder, OldName + ".json");
            if (!File.Exists(oldFile))
                return null;

            // The old file names its C# types ("SamplePlugin.Configuration, SamplePlugin").
            // Drop those type labels; the new code knows its own types.
            var json = File.ReadAllText(oldFile);
            json = Regex.Replace(json, "\"\\$type\"\\s*:\\s*\"[^\"]*\"\\s*,?", "");

            var loaded = JsonConvert.DeserializeObject<Configuration>(json);
            if (loaded == null)
                return null;

            CopyRecordings(configFolder);
            loaded.Save();
            Plugin.Log.Information($"Brought over settings from the old \"{OldName}\" name ({loaded.Presets.Count} presets)");
            return loaded;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Couldn't bring over the old settings; starting fresh");
            return null;
        }
    }

    private static void CopyRecordings(string configFolder)
    {
        var oldRecordings = Path.Combine(configFolder, OldName, "recordings.json");
        var newRecordings = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "recordings.json");
        if (File.Exists(oldRecordings) && !File.Exists(newRecordings))
            File.Copy(oldRecordings, newRecordings);
    }
}
