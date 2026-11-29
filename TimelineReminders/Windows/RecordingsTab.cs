using System;
using System.Collections.Generic;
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
            if (phases.Count < 2)
                ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f),
                    $"\"{target.FightName}\" has only Phase 1, which always starts on the pull. " +
                    "Add a phase on the Timeline tab to use these events as its trigger.");
            else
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

        // New fights: put every boss cast of this pull on the timeline in one go
        using (ImRaii.Disabled(target == null))
        {
            ImGui.SameLine(0, 20 * ImGuiHelpers.GlobalScale);
            if (ImGui.SmallButton("Add all casts to timeline"))
            {
                var added = recording.Events.Count(e => e.Kind == TriggerKind.EnemyCasts && AddToTimeline(recording, e, save: false));
                plugin.Configuration.Save();
                lastAction = added == 0
                    ? "Every cast of this pull is already on the timeline."
                    : $"Added {added} boss cast(s) to \"{target!.FightName}\". Open the Timeline tab and expand Boss abilities to see them.";
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(target == null
                ? "Pick a preset on the Timeline tab first."
                : "Adds every \"started casting\" event of this pull as a boss ability marker.\nOnes already on the timeline are skipped.");

        using var child = ImRaii.Child("##events", new Vector2(-1, -1), false);
        if (!child.Success)
            return;

        using var table = ImRaii.Table("##eventTable", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY);
        if (!table.Success)
            return;

        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 60 * scale);
        ImGui.TableSetupColumn("What happened", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("##use", ImGuiTableColumnFlags.WidthFixed, 270 * scale);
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

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(target == null
                    ? "Pick a preset on the Timeline tab first."
                    : target.EnsurePhases().Count < 2
                        ? "This preset has only Phase 1 (starts on the pull).\nAdd a phase on the Timeline tab, then use this event to start it."
                        : "Make this event start one of the preset's phases.");

            if (menuEvent == e)
                DrawUseForMenu(e);

            // Boss casts can become markers in the timeline's "Boss abilities" rows
            if (e.Kind == TriggerKind.EnemyCasts)
            {
                ImGui.SameLine();
                var onCast = target != null ? FindOnTimeline(recording, e) : null;
                var onTimeline = onCast != null;
                using (ImRaii.Disabled(target == null))
                {
                    if (onTimeline)
                    {
                        if (ImGui.SmallButton("On timeline (remove)"))
                            RemoveFromTimeline(recording, e);
                    }
                    else if (ImGui.SmallButton("Add to timeline"))
                    {
                        AddToTimeline(recording, e, save: true);
                        lastAction = $"Added {e.ActionName} to \"{target!.FightName}\"'s boss abilities.";
                    }
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(target == null
                        ? "Pick a preset on the Timeline tab first."
                        : onTimeline
                            ? "Already a boss ability marker on the timeline. Click to remove it."
                            : "Add this cast as a boss ability marker on the timeline.");

                // The cast that wiped you when time ran out
                ImGui.SameLine();
                var isEnrage = onCast is { IsEnrage: true };
                using (ImRaii.Disabled(target == null))
                using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.6f, 0.1f, 0.1f, 1f), isEnrage))
                {
                    if (ImGui.SmallButton("Enrage"))
                        ToggleEnrage(recording, e, !isEnrage);
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(target == null
                        ? "Pick a preset on the Timeline tab first."
                        : isEnrage
                            ? "This is marked as the phase's enrage. Click to unmark it."
                            : "Mark this cast as the phase's enrage (the wipe when time runs out).\n" +
                              "Its hit becomes the phase's planned length and shows as a red line on the timeline.");
            }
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

    // Where an event lands on the preset's timeline: which phase, and the time on that phase's clock.
    // The recording marks when each phase started ("— Phase 2 (...) started —"); without marks it's all Phase 1.
    private (int Phase, double Seconds) TimelinePosition(Recording recording, RecordedEvent e)
    {
        var phases = target!.EnsurePhases();
        var phase = 0;
        var phaseStart = 0.0;
        foreach (var (time, index) in PhaseMarks(recording))
        {
            if (time > e.Time)
                break;
            phase = index;
            phaseStart = time;
        }

        // A phase the preset doesn't have (yet): count from the pull in Phase 1 instead
        if (phase >= phases.Count)
        {
            phase = 0;
            phaseStart = 0;
        }

        // The timeline shows each phase's clock plus its offset
        var seconds = Math.Max(0, e.Time - phaseStart + phases[phase].OffsetSeconds);
        return (phase, Math.Round(seconds, 1));
    }

    // When each phase started in a recording, worked out once per recording (not every frame)
    private Recording? marksFor;
    private List<(double Time, int Phase)> marks = new();

    private List<(double Time, int Phase)> PhaseMarks(Recording recording)
    {
        if (marksFor == recording)
            return marks;

        marks = new List<(double, int)>();
        foreach (var mark in recording.Events)
        {
            if (mark.Kind != TriggerKind.Manual)
                continue;
            var match = System.Text.RegularExpressions.Regex.Match(mark.Text, @"Phase (\d+)");
            if (match.Success && int.TryParse(match.Groups[1].Value, out var number) && number >= 1)
                marks.Add((mark.Time, number - 1));
        }
        marksFor = recording;
        return marks;
    }

    private BossCast? FindOnTimeline(Recording recording, RecordedEvent e)
    {
        var (phase, seconds) = TimelinePosition(recording, e);
        var phaseId = target!.EnsurePhases()[phase].Id;
        return target.BossCasts.FirstOrDefault(c =>
            c.PhaseId == phaseId &&
            (c.ActionId == e.ActionId || string.Equals(c.Name, e.ActionName, StringComparison.OrdinalIgnoreCase)) &&
            Math.Abs(c.TimeSeconds - seconds) < 1.5);
    }

    // Adds a recorded cast as a boss ability marker; false if it was already there
    private bool AddToTimeline(Recording recording, RecordedEvent e, bool save)
    {
        if (target == null || FindOnTimeline(recording, e) != null)
            return false;

        var (phase, seconds) = TimelinePosition(recording, e);
        var castSeconds = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>()
            .TryGetRow(e.ActionId, out var action) ? action.Cast100ms / 10.0 : 0;

        target.BossCasts.Add(new BossCast
        {
            PhaseId = target.EnsurePhases()[phase].Id,
            TimeSeconds = seconds,
            CastSeconds = castSeconds,
            ActionId = e.ActionId,
            Name = e.ActionName.Length > 0 ? e.ActionName : $"Action {e.ActionId}",
            FromRecording = true,
        });

        if (save)
            plugin.Configuration.Save();
        return true;
    }

    // Marks (or unmarks) a recorded cast as its phase's enrage
    private void ToggleEnrage(Recording recording, RecordedEvent e, bool enrage)
    {
        if (target == null)
            return;
        AddToTimeline(recording, e, save: false);
        if (FindOnTimeline(recording, e) is not { } cast)
            return;

        var (phaseIndex, _) = TimelinePosition(recording, e);
        var phase = target.EnsurePhases()[phaseIndex];
        cast.IsEnrage = enrage;

        if (enrage)
        {
            phase.EnrageSeconds = Math.Round(cast.HitSeconds, 1);
            phase.LengthSeconds = Math.Ceiling(phase.EnrageSeconds);
            lastAction = $"P{phaseIndex + 1} enrage set to {TimeText.Format(phase.EnrageSeconds)} ({cast.Name}).";
        }
        else
        {
            if (Math.Abs(phase.EnrageSeconds - Math.Round(cast.HitSeconds, 1)) < 0.5)
                phase.EnrageSeconds = 0;
            lastAction = $"{cast.Name} is no longer marked as the enrage.";
        }
        plugin.Configuration.Save();
    }

    private void RemoveFromTimeline(Recording recording, RecordedEvent e)
    {
        if (target == null || FindOnTimeline(recording, e) is not { } cast)
            return;
        target.BossCasts.Remove(cast);
        plugin.Configuration.Save();
        lastAction = $"Removed {cast.Name} from the timeline.";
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
