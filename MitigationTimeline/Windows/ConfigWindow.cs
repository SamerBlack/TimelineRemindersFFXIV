using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;
using LAction = Lumina.Excel.Sheets.Action;

namespace MitigationTimeline.Windows;

public class ConfigWindow : Window, IDisposable
{
    private readonly Plugin plugin;
    private readonly Configuration configuration;
    private readonly AbilityPicker abilityPicker = new();
    private readonly TimelineView timeline;

    private int selected;
    private bool dirty;
    private bool confirmDelete;

    // New preset popup
    private List<(uint TerritoryId, string Name, bool HighEnd)>? duties;
    private List<(uint Id, string Abbr)>? jobs;
    private string dutySearch = string.Empty;
    private bool showAllDuties;
    private uint newTerritoryId;
    private string newFightName = string.Empty;
    private uint newJobId;

    public ConfigWindow(Plugin plugin) : base("Mitigation Timeline###MitiReminderConfig")
    {
        Size = new Vector2(820, 500);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.plugin = plugin;
        configuration = plugin.Configuration;
        timeline = new TimelineView(plugin);
    }

    public void Dispose() { }

    public override void PreDraw()
    {
        if (configuration.IsConfigWindowMovable)
            Flags &= ~ImGuiWindowFlags.NoMove;
        else
            Flags |= ImGuiWindowFlags.NoMove;

        // Ctrl/Shift + wheel over the timeline zooms/scrolls it instead of scrolling this window
        if (timeline.CapturesWheel)
            Flags |= ImGuiWindowFlags.NoScrollWithMouse;
        else
            Flags &= ~ImGuiWindowFlags.NoScrollWithMouse;
    }

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;

        DrawGlobalOptions(scale);
        ImGui.Separator();
        DrawPresetSelector(scale);

        if (selected >= 0 && selected < configuration.Presets.Count)
        {
            ImGui.Separator();
            DrawPresetEditor(configuration.Presets[selected], scale);
        }
        else
        {
            ImGui.TextDisabled("No preset selected. Click New preset to create one.");
        }

        DrawNewPresetPopup(scale);

        if (dirty)
        {
            configuration.Save();
            dirty = false;
        }
    }

    private void DrawGlobalOptions(float scale)
    {
        var movable = configuration.IsConfigWindowMovable;
        if (ImGui.Checkbox("Movable Config Window", ref movable))
        {
            configuration.IsConfigWindowMovable = movable;
            dirty = true;
        }

        var unlocked = plugin.OverlayUnlocked;
        if (ImGui.Checkbox("Unlock overlay (drag it where you want it)", ref unlocked))
            plugin.OverlayUnlocked = unlocked;

        // Fight recorder
        var record = configuration.RecordFights;
        if (ImGui.Checkbox("Record fights", ref record))
        {
            configuration.RecordFights = record;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Records when enemies appear, cast and lose HP during each pull,\n" +
                             "so you can pick phase triggers from what actually happened.\n" +
                             "Stays on until you turn it off. Keeps the last " +
                             FightRecorder.PullsKeptPerFight + " pulls of each fight.");
        ImGui.SameLine();
        if (record)
            ImGui.TextColored(new Vector4(1f, 0.3f, 0.3f, 1f), "● REC");
        ImGui.SameLine();
        if (ImGui.SmallButton("Recordings..."))
        {
            var preset = selected >= 0 && selected < configuration.Presets.Count ? configuration.Presets[selected] : null;
            plugin.Recordings.Open(preset);
        }

        var duration = configuration.DefaultDurationSeconds;
        ImGui.SetNextItemWidth(150 * scale);
        if (ImGui.SliderInt("Default warning (sec before)", ref duration, 0, 60))
        {
            configuration.DefaultDurationSeconds = duration;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How many seconds of countdown you get before it's time to press the button");

        var linger = configuration.DefaultLingerSeconds;
        ImGui.SetNextItemWidth(150 * scale);
        if (ImGui.SliderInt("Default linger (sec after)", ref linger, 0, 10))
        {
            configuration.DefaultLingerSeconds = linger;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How many seconds the reminder stays on screen after it's time to press, before it disappears");

        DrawFflogsSettings(scale);

        var active = plugin.GetActivePreset();
        ImGui.TextDisabled(active == null
            ? "Active now: none (no preset matches this zone and job)"
            : $"Active now: {PresetLabel(active)}");
    }

    // FFLogs: on/off, the user's API key, and a connection test
    private void DrawFflogsSettings(float scale)
    {
        var use = configuration.UseFflogs;
        if (ImGui.Checkbox("Use FFLogs", ref use))
        {
            configuration.UseFflogs = use;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Import phase timings and boss abilities from FFLogs logs.\nNeeds your own free FFLogs API key.");

        if (!configuration.UseFflogs)
            return;

        using var indent = ImRaii.PushIndent();

        if (ImGui.CollapsingHeader("How to get an FFLogs API key"))
        {
            ImGui.TextWrapped("1. Sign in to fflogs.com and open the API clients page (button below).");
            ImGui.TextWrapped("2. Click \"Create Client\". Any name works, e.g. \"Mitigation Reminders\". " +
                              "For the redirect URL you can enter https://localhost. Leave \"Public client\" unticked.");
            ImGui.TextWrapped("3. Copy the Client ID and Client Secret it shows into the boxes below, then press Test connection.");
            if (ImGui.Button("Open the FFLogs API clients page"))
                Dalamud.Utility.Util.OpenLink("https://www.fflogs.com/api/clients/");
        }

        ImGui.AlignTextToFramePadding();
        ImGui.Text("Client ID");
        ImGui.SameLine(110 * scale);
        var id = configuration.FflogsClientId;
        ImGui.SetNextItemWidth(320 * scale);
        if (ImGui.InputText("##fflogsId", ref id, 128))
        {
            configuration.FflogsClientId = id.Trim();
            dirty = true;
        }

        ImGui.AlignTextToFramePadding();
        ImGui.Text("Client Secret");
        ImGui.SameLine(110 * scale);
        var secret = configuration.FflogsClientSecret;
        ImGui.SetNextItemWidth(320 * scale);
        if (ImGui.InputText("##fflogsSecret", ref secret, 128, ImGuiInputTextFlags.Password))
        {
            configuration.FflogsClientSecret = secret.Trim();
            dirty = true;
        }

        using (ImRaii.Disabled(fflogsTesting || !plugin.Fflogs.HasKey))
        {
            if (ImGui.Button(fflogsTesting ? "Testing..." : "Test connection"))
            {
                fflogsTesting = true;
                fflogsStatus = string.Empty;
                Task.Run(async () =>
                {
                    try
                    {
                        fflogsStatus = await plugin.Fflogs.TestAsync();
                        fflogsOk = true;
                    }
                    catch (Exception e)
                    {
                        fflogsStatus = e.Message;
                        fflogsOk = false;
                    }
                    finally
                    {
                        fflogsTesting = false;
                    }
                });
            }
        }
        if (fflogsStatus.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(fflogsOk ? new Vector4(0.4f, 1f, 0.5f, 1f) : new Vector4(1f, 0.35f, 0.35f, 1f),
                fflogsStatus);
        }

        ImGui.TextDisabled("Your key is saved only on this PC, in the plugin's settings file. Don't share that file. " +
                           "You can delete the key on FFLogs any time.");
    }

    private volatile bool fflogsTesting;
    private volatile bool fflogsOk;
    private volatile string fflogsStatus = string.Empty;

    private void DrawPresetSelector(float scale)
    {
        var preview = selected >= 0 && selected < configuration.Presets.Count
            ? PresetLabel(configuration.Presets[selected])
            : "No presets";

        ImGui.SetNextItemWidth(340 * scale);
        using (var combo = ImRaii.Combo("##presetCombo", preview))
        {
            if (combo.Success)
            {
                for (var i = 0; i < configuration.Presets.Count; i++)
                {
                    if (ImGui.Selectable($"{PresetLabel(configuration.Presets[i])}##preset{i}", i == selected))
                    {
                        selected = i;
                        confirmDelete = false;
                    }
                }
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("New preset"))
        {
            dutySearch = string.Empty;
            newTerritoryId = 0;
            newFightName = string.Empty;
            newJobId = Plugin.PlayerState.IsLoaded && Plugin.PlayerState.ClassJob.IsValid
                ? Plugin.PlayerState.ClassJob.RowId
                : 0;
            ImGui.OpenPopup("NewPreset");
        }
    }

    private void DrawPresetEditor(Preset preset, float scale)
    {
        // (The timeline offset is now set per phase, on the Timeline tab.)

        // Which level this plan is for: decides which abilities and ranks are offered
        var (planLevel, planReason) = Planning.LevelFor(preset);
        var overrideLevel = preset.LevelOverride != null;
        if (ImGui.Checkbox("Plan for a specific level", ref overrideLevel))
        {
            preset.LevelOverride = overrideLevel ? planLevel : null;
            dirty = true;
        }
        if (preset.LevelOverride is { } chosenLevel)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(100 * scale);
            if (ImGui.InputInt("##planLevel", ref chosenLevel))
            {
                preset.LevelOverride = Math.Clamp(chosenLevel, 1, AbilityRanks.MaxLevel);
                dirty = true;
            }
        }
        ImGui.SameLine();
        ImGui.TextDisabled($"Planning for level {planLevel} ({planReason})");

        // FFLogs import
        if (configuration.UseFflogs)
        {
            if (ImGui.Button("Import from FFLogs..."))
                plugin.FflogsImporter.Open(preset);
            if (preset.FflogsSource.Length > 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled($"Boss abilities from log {preset.FflogsSource}");
            }
        }

        using (var tabs = ImRaii.TabBar("##views"))
        {
            if (tabs.Success)
            {
                using (var tab = ImRaii.TabItem("Timeline"))
                {
                    if (tab.Success && timeline.Draw(preset, scale))
                        dirty = true;
                }

                using (var tab = ImRaii.TabItem("List"))
                {
                    if (tab.Success)
                        DrawList(preset, scale);
                }
            }
        }

        ImGui.Spacing();
        if (ImGui.Button(confirmDelete ? "Click again to delete this preset" : "Delete preset"))
        {
            if (confirmDelete)
            {
                configuration.Presets.RemoveAt(selected);
                selected = Math.Max(0, selected - 1);
                confirmDelete = false;
                dirty = true;
            }
            else
            {
                confirmDelete = true;
            }
        }
    }

    // The table of reminders, for typing exact numbers
    private void DrawList(Preset preset, float scale)
    {
        MitigationEntry? removeEntry = null;
        var conflicts = Cooldowns.AllConflicts(preset);
        var crossPhase = Cooldowns.CrossPhaseWarnings(preset);
        var level = Planning.LevelFor(preset).Level;
        var phases = preset.EnsurePhases();

        // Listed by phase, then by time within the phase
        var ordered = preset.Entries
            .OrderBy(preset.PhaseIndexOf)
            .ThenBy(e => e.TimeSeconds)
            .ToList();

        using (var table = ImRaii.Table("EntriesTable", 8,
                   ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders))
        {
            if (table.Success)
            {
                ImGui.TableSetupColumn("Phase", ImGuiTableColumnFlags.WidthFixed, 110 * scale);
                ImGui.TableSetupColumn("Time (sec)", ImGuiTableColumnFlags.WidthFixed, 100 * scale);
                ImGui.TableSetupColumn("Ability", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Text", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Warning (sec)", ImGuiTableColumnFlags.WidthFixed, 90 * scale);
                ImGui.TableSetupColumn("Linger (sec)", ImGuiTableColumnFlags.WidthFixed, 90 * scale);
                ImGui.TableSetupColumn("##edit", ImGuiTableColumnFlags.WidthFixed, 40 * scale);
                ImGui.TableSetupColumn("##del", ImGuiTableColumnFlags.WidthFixed, 30 * scale);
                ImGui.TableHeadersRow();

                for (var i = 0; i < ordered.Count; i++)
                {
                    var entry = ordered[i];
                    using var rowId = ImRaii.PushId(i);

                    ImGui.TableNextRow();

                    // Phase
                    ImGui.TableNextColumn();
                    var phaseIndex = preset.PhaseIndexOf(entry);
                    ImGui.SetNextItemWidth(-1);
                    using (var combo = ImRaii.Combo("##phase", $"P{phaseIndex + 1}: {phases[phaseIndex].Name}"))
                    {
                        if (combo.Success)
                        {
                            for (var p = 0; p < phases.Count; p++)
                            {
                                if (ImGui.Selectable($"P{p + 1}: {phases[p].Name}##phaseOpt{p}", p == phaseIndex))
                                {
                                    entry.PhaseId = phases[p].Id;
                                    dirty = true;
                                }
                            }
                        }
                    }

                    // Time (tenths of a second allowed, from the start of the phase)
                    ImGui.TableNextColumn();
                    var time = (float)entry.TimeSeconds;
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.InputFloat("##time", ref time, 1f, 10f, "%.1f"))
                    {
                        entry.TimeSeconds = Math.Round(Math.Max(0, time), 1);
                        dirty = true;
                    }
                    ImGui.TextDisabled($"= {TimeText.Format(entry.TimeSeconds)}");
                    if (conflicts.TryGetValue(entry, out var conflict))
                    {
                        ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), "On cooldown");
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(Cooldowns.Describe(conflict, entry));
                    }
                    else if (crossPhase.TryGetValue(entry, out var caution))
                    {
                        ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), "May be on cooldown");
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(caution);
                    }

                    // Ability picker
                    ImGui.TableNextColumn();
                    if (abilityPicker.Draw(entry, preset.JobId, level, -1))
                        dirty = true;

                    // Custom text (blank = ability name)
                    ImGui.TableNextColumn();
                    var text = entry.Text;
                    ImGui.SetNextItemWidth(-1);
                    var hint = GameData.ActionName(AbilityRanks.ForLevel(entry.ActionId, level)) ?? "";
                    if (ImGui.InputTextWithHint("##text", hint, ref text, 64))
                    {
                        entry.Text = text;
                        dirty = true;
                    }

                    // Warning (stored as DurationSeconds) and linger: show the default until changed
                    ImGui.TableNextColumn();
                    var entryDuration = entry.DurationSeconds;
                    if (Widgets.OverrideSlider("##duration", ref entryDuration, configuration.DefaultDurationSeconds, 60))
                    {
                        entry.DurationSeconds = entryDuration;
                        dirty = true;
                    }

                    ImGui.TableNextColumn();
                    var entryLinger = entry.LingerSeconds;
                    if (Widgets.OverrideSlider("##linger", ref entryLinger, configuration.DefaultLingerSeconds, 10))
                    {
                        entry.LingerSeconds = entryLinger;
                        dirty = true;
                    }

                    // Full editor: color, countdown, sound, glow and a live preview
                    ImGui.TableNextColumn();
                    if (ImGui.Button("Edit"))
                        plugin.ReminderEditor.Edit(preset, entry);

                    // Delete
                    ImGui.TableNextColumn();
                    if (ImGui.Button("X"))
                        removeEntry = entry;
                }
            }
        }

        if (removeEntry != null)
        {
            preset.Entries.Remove(removeEntry);
            dirty = true;
        }

        if (ImGui.Button("Add reminder"))
        {
            var firstPhase = preset.EntriesIn(0).ToList();
            var lastTime = firstPhase.Count > 0 ? firstPhase.Max(e => e.TimeSeconds) : 0;
            plugin.ReminderEditor.New(preset, lastTime + 30);
        }
    }

    private void DrawNewPresetPopup(float scale)
    {
        using var popup = ImRaii.Popup("NewPreset");
        if (!popup.Success)
            return;

        ImGui.Text("Fight");
        ImGui.SetNextItemWidth(380 * scale);
        ImGui.InputText("##dutySearch", ref dutySearch, 64);
        ImGui.Checkbox("Show all duties (not just high-end)", ref showAllDuties);

        using (var child = ImRaii.Child("##duties", new Vector2(380 * scale, 180 * scale), true))
        {
            if (child.Success)
            {
                if (ImGui.Selectable("Any zone (for testing)", newFightName == "Any zone (testing)"))
                {
                    newTerritoryId = 0;
                    newFightName = "Any zone (testing)";
                }

                if (ImGui.Selectable("Use the zone I'm standing in now"))
                {
                    var territory = Plugin.ClientState.TerritoryType;
                    var sheet = Plugin.DataManager.GetExcelSheet<TerritoryType>();
                    newTerritoryId = territory;
                    newFightName = sheet.TryGetRow(territory, out var row)
                        ? row.PlaceName.Value.Name.ToString()
                        : $"Zone {territory}";
                }

                ImGui.Separator();

                var rowIndex = 0;
                var shown = 0;
                foreach (var (territoryId, name, highEnd) in GetDuties())
                {
                    rowIndex++;
                    if (!showAllDuties && !highEnd)
                        continue;
                    if (dutySearch.Length >= 2 &&
                        !name.Contains(dutySearch, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (ImGui.Selectable($"{name}##duty{rowIndex}",
                            newTerritoryId == territoryId && newFightName == name))
                    {
                        newTerritoryId = territoryId;
                        newFightName = name;
                    }

                    if (++shown >= 150)
                        break;
                }
            }
        }

        ImGui.Text("Job");
        ImGui.SetNextItemWidth(160 * scale);
        using (var combo = ImRaii.Combo("##newJob", JobAbbr(newJobId)))
        {
            if (combo.Success)
            {
                if (ImGui.Selectable("Any job", newJobId == 0))
                    newJobId = 0;

                foreach (var (id, abbr) in GetJobs())
                {
                    if (ImGui.Selectable($"{abbr}##job{id}", newJobId == id))
                        newJobId = id;
                }
            }
        }

        ImGui.Text(string.IsNullOrEmpty(newFightName) ? "Pick a fight above" : $"Selected: {newFightName}");

        using (ImRaii.Disabled(string.IsNullOrEmpty(newFightName)))
        {
            if (ImGui.Button("Create"))
            {
                var existing = configuration.Presets.FindIndex(p =>
                    p.TerritoryId == newTerritoryId && p.JobId == newJobId);

                if (existing >= 0)
                {
                    selected = existing;
                }
                else
                {
                    configuration.Presets.Add(new Preset
                    {
                        TerritoryId = newTerritoryId,
                        JobId = newJobId,
                        FightName = newFightName
                    });
                    selected = configuration.Presets.Count - 1;
                    dirty = true;
                }

                confirmDelete = false;
                ImGui.CloseCurrentPopup();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
    }

    private List<(uint TerritoryId, string Name, bool HighEnd)> GetDuties()
    {
        if (duties != null)
            return duties;

        var list = new List<(uint TerritoryId, string Name, bool HighEnd)>();
        var sheet = Plugin.DataManager.GetExcelSheet<ContentFinderCondition>();
        foreach (var row in sheet)
        {
            var name = row.Name.ToString();
            if (string.IsNullOrEmpty(name) || row.TerritoryType.RowId == 0)
                continue;

            name = char.ToUpper(name[0]) + name[1..];
            list.Add((row.TerritoryType.RowId, name, row.HighEndDuty));
        }

        duties = list.OrderBy(d => d.Name).ToList();
        return duties;
    }

    private List<(uint Id, string Abbr)> GetJobs()
    {
        if (jobs != null)
            return jobs;

        var list = new List<(uint Id, string Abbr)>();
        foreach (var row in Plugin.DataManager.GetExcelSheet<ClassJob>())
        {
            // Real jobs with a combat role (excludes base classes and crafters/gatherers)
            if (row.JobIndex > 0 && row.Role > 0)
                list.Add((row.RowId, row.Abbreviation.ToString()));
        }

        jobs = list.OrderBy(j => j.Abbr).ToList();
        return jobs;
    }

    private static string JobAbbr(uint id) => GameData.JobAbbr(id);

    private static string PresetLabel(Preset p)
    {
        var fight = string.IsNullOrEmpty(p.FightName) ? "Any zone" : p.FightName;
        return $"{fight} - {JobAbbr(p.JobId)}";
    }
}
