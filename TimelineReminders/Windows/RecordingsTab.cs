using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace TimelineReminders.Windows;

// The Recordings tab: recorded pulls, and turning any event into a phase trigger
public class RecordingsTab
{
    private static readonly Vector4 Red = new(1f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 Green = new(0.4f, 1f, 0.5f, 1f);

    private readonly Plugin plugin;

    private Preset? target;          // the preset whose phases get the trigger
    private int? targetPhase;        // opened from a phase's settings: "Use for P2" directly
    private uint zone;
    private Recording? selected;
    private RecordedEvent? menuEvent;
    private string lastAction = string.Empty;
    private bool confirmDelete;

    // Event filters
    private bool showAppear = true, showTargetable = true, showUntargetable = true, showCasts = true, showHp = true;

    public RecordingsTab(Plugin plugin)
    {
        this.plugin = plugin;
    }

    // Aim at one phase of a preset ("Pick from a recording..." in a phase's settings)
    public void AimAt(Preset? preset, int? phaseIndex)
    {
        target = null;            // forces the fight to be re-picked for this preset on the next draw
        targetPhase = phaseIndex is > 0 ? phaseIndex : null;
        lastAction = string.Empty;
        confirmDelete = false;
        nextTarget = preset;
    }

    private Preset? nextTarget;

    // Draws the tab for the preset selected in the main window
    public void Draw(Preset? preset)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var store = plugin.Recorder.Store;

        // A different preset than last time: show its fight's recordings
        if (nextTarget != null)
            preset = nextTarget;
        if (preset != target)
        {
            if (nextTarget == null)
                targetPhase = null;
            nextTarget = null;
            target = preset;
            if (preset != null && store.ContainsKey(preset.TerritoryId))
                zone = preset.TerritoryId;
            else if (!store.ContainsKey(zone))
                zone = store.Count == 0 ? 0
                    : store.OrderByDescending(kv => kv.Value.Max(r => r.Started)).Select(kv => kv.Key).First();
            selected = store.TryGetValue(zone, out var pulls) ? pulls.LastOrDefault() : null;
        }

        DrawRecordSwitch();

        if (target != null)
        {
            var phases = target.EnsurePhases();
            ImGui.TextDisabled(targetPhase is { } p && p < phases.Count
                ? $"Pick an event to start P{p + 1} ({phases[p].Name}) of \"{target.FightName}\"."
                : $"Pick an event, then choose which phase of \"{target.FightName}\" it should start.");
        }
        else
        {
            ImGui.TextDisabled("Pick a preset on the Timeline tab to turn events into its phase triggers.");
        }

        if (lastAction.Length > 0)
            ImGui.TextColored(Green, lastAction);

        if (store.Count == 0)
        {
            ImGui.Spacing();
            ImGui.TextWrapped("No recordings yet. Turn on \"Record fights\", do a pull, and it will show up here. " +
                              "Recordings keep the last " + FightRecorder.PullsKeptPerFight + " pulls of each fight.");
            return;
        }

        // Fight (zone)
        ImGui.AlignTextToFramePadding();
        ImGui.Text("Fight");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(300 * scale);
        var zoneName = store.TryGetValue(zone, out var current) && current.Count > 0 ? current[^1].Zone : "Pick a fight";
        using (var combo = ImRaii.Combo("##zone", zoneName))
        {
            if (combo.Success)
            {
                foreach (var (territory, pulls) in store)
                {
                    if (pulls.Count == 0)
                        continue;
                    if (ImGui.Selectable($"{pulls[^1].Zone} ({pulls.Count} pulls)##zone{territory}", territory == zone))
                    {
                        zone = territory;
                        selected = pulls.LastOrDefault();
                        confirmDelete = false;
                    }
                }
            }
        }

        if (!store.TryGetValue(zone, out var zonePulls) || zonePulls.Count == 0)
            return;
        if (selected == null || !zonePulls.Contains(selected))
            selected = zonePulls[^1];

        // Pulls on the left, events on the right
        using (var table = ImRaii.Table("##recordingsLayout", 2, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable))
        {
            if (!table.Success)
                return;

            ImGui.TableSetupColumn("Pulls", ImGuiTableColumnFlags.WidthFixed, 190 * scale);
            ImGui.TableSetupColumn("Events", ImGuiTableColumnFlags.WidthStretch);

            ImGui.TableNextColumn();
            for (var i = zonePulls.Count - 1; i >= 0; i--)
            {
                var pull = zonePulls[i];
                var label = $"{pull.Started:MMM d, HH:mm}  ·  {TimeText.Format(Math.Floor(pull.Duration))}";
                if (ImGui.Selectable($"{label}##pull{i}", pull == selected))
                {
                    selected = pull;
                    confirmDelete = false;
                }
            }

            ImGui.Spacing();
            if (ImGui.SmallButton(confirmDelete ? "Click again to delete this pull" : "Delete this pull"))
            {
                if (confirmDelete)
                {
                    plugin.Recorder.Delete(selected);
                    selected = null;
                    confirmDelete = false;
                }
                else
                {
                    confirmDelete = true;
                }
            }

            ImGui.TableNextColumn();
            if (selected != null)
                DrawEvents(selected, scale);
        }
    }

    private void DrawRecordSwitch()
    {
        var config = plugin.Configuration;
        var record = config.RecordFights;
        if (ImGui.Checkbox("Record fights", ref record))
        {
            config.RecordFights = record;
            config.Save();
        }
        ImGui.SameLine();
        if (record)
            ImGui.TextColored(Red, "● REC is on: every pull is recorded until you turn this off");
        else
            ImGui.TextDisabled("(off: nothing is recorded)");
    }

    private void DrawEvents(Recording recording, float scale)
    {
        ImGui.Checkbox("Appears", ref showAppear);
        ImGui.SameLine();
        ImGui.Checkbox("Targetable", ref showTargetable);
        ImGui.SameLine();
        ImGui.Checkbox("Untargetable", ref showUntargetable);
        ImGui.SameLine();
        ImGui.Checkbox("Casts", ref showCasts);
        ImGui.SameLine();
        ImGui.Checkbox("HP", ref showHp);

        using var child = ImRaii.Child("##events", new Vector2(-1, -1), false);
        if (!child.Success)
            return;

        using var table = ImRaii.Table("##eventTable", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY);
        if (!table.Success)
            return;

        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 60 * scale);
        ImGui.TableSetupColumn("What happened", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("##use", ImGuiTableColumnFlags.WidthFixed, 110 * scale);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        for (var i = 0; i < recording.Events.Count; i++)
        {
            var e = recording.Events[i];
            if (!Shown(e))
                continue;

            using var id = ImRaii.PushId(i);
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.Text(TimeText.Format(e.Time));

            ImGui.TableNextColumn();
            if (e.UsableAsTrigger)
                ImGui.Text(e.Text);
            else
                ImGui.TextDisabled(e.Text);

            ImGui.TableNextColumn();
            if (!e.UsableAsTrigger)
                continue;

            using (ImRaii.Disabled(target == null || target.EnsurePhases().Count < 2))
            {
                if (targetPhase is { } phase)
                {
                    if (ImGui.SmallButton($"Use for P{phase + 1}"))
                        Apply(e, phase);
                }
                else if (ImGui.SmallButton("Use for..."))
                {
                    menuEvent = e;
                    ImGui.OpenPopup("UseFor");
                }
            }

            if (menuEvent == e)
                DrawUseForMenu(e);
        }
    }

    private void DrawUseForMenu(RecordedEvent e)
    {
        using var popup = ImRaii.Popup("UseFor");
        if (!popup.Success || target == null)
            return;

        var phases = target.EnsurePhases();
        ImGui.TextDisabled("Start this phase when it happens:");
        for (var p = 1; p < phases.Count; p++)
        {
            if (ImGui.Selectable($"P{p + 1}: {phases[p].Name}"))
                Apply(e, p);
        }
    }

    // Turn a recorded event into the phase's trigger
    private void Apply(RecordedEvent e, int phaseIndex)
    {
        if (target == null)
            return;
        var phases = target.EnsurePhases();
        if (phaseIndex <= 0 || phaseIndex >= phases.Count)
            return;

        var trigger = phases[phaseIndex].Trigger;
        trigger.Kind = e.Kind;
        trigger.EnemyNameId = e.NameId;
        trigger.EnemyName = e.Name;
        trigger.Occurrence = Math.Max(1, e.Count);
        trigger.ActionId = e.ActionId;
        trigger.ActionName = e.ActionName;
        if (e.Kind == TriggerKind.EnemyHpBelow)
            trigger.HpPercent = e.HpPercent;
        trigger.FromImport = false;

        plugin.Configuration.Save();
        lastAction = $"P{phaseIndex + 1} ({phases[phaseIndex].Name}) now starts when: {e.Text}";
    }

    private bool Shown(RecordedEvent e) => e.Kind switch
    {
        TriggerKind.EnemyAppears => showAppear,
        TriggerKind.EnemyTargetable => showTargetable,
        TriggerKind.EnemyUntargetable => showUntargetable,
        TriggerKind.EnemyCasts => showCasts,
        TriggerKind.EnemyHpBelow => showHp,
        _ => true,
    };
}
