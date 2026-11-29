using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace TimelineReminders.Windows;

// Edits one reminder. Works on a copy, so nothing changes until Save is pressed.
public class ReminderEditorWindow : Window, IDisposable
{
    private static readonly Vector4 DefaultSwatch = new(1f, 0.85f, 0.2f, 1f);
    private static readonly Vector4 ErrorColor = new(1f, 0.4f, 0.4f, 1f);

    // Pause between preview loops, with the reminder hidden
    private const double PreviewGapSeconds = 1.5;

    private readonly Plugin plugin;
    private readonly AbilityPicker abilityPicker = new();

    private Preset? preset;
    private MitigationEntry? original;      // null while creating a new reminder
    private MitigationEntry draft = new();
    private string timeText = string.Empty;
    private bool timeValid = true;
    private bool confirmDelete;
    private double previewStart;

    public ReminderEditorWindow(Plugin plugin) : base("Reminder###MitiReminderEditor")
    {
        Size = new Vector2(440, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(380, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        Flags = ImGuiWindowFlags.NoCollapse;

        this.plugin = plugin;
    }

    public void Dispose() { }

    // The saved reminder being edited right now (null when closed or creating a new one)
    public MitigationEntry? EditingEntry => IsOpen ? original : null;

    // Open an existing reminder
    public void Edit(Preset target, MitigationEntry entry)
    {
        Start(target, entry, entry.Clone());
        WindowName = "Edit reminder###MitiReminderEditor";
    }

    // Open a blank reminder at the given time. Nothing is added unless Save is pressed.
    public void New(Preset target, double timeSeconds, uint actionId = 0, Guid phaseId = default)
    {
        Start(target, null, new MitigationEntry
        {
            TimeSeconds = Math.Round(Math.Max(0, timeSeconds), 1),
            ActionId = actionId,
            PhaseId = phaseId == default ? target.EnsurePhases()[0].Id : phaseId,
        });
        WindowName = "New reminder###MitiReminderEditor";
    }

    private void Start(Preset target, MitigationEntry? entry, MitigationEntry copy)
    {
        preset = target;
        original = entry;
        draft = copy;
        timeText = TimeText.Format(copy.TimeSeconds);
        timeValid = true;
        confirmDelete = false;
        previewStart = ImGui.GetTime();
        IsOpen = true;
        BringToFront();
    }

    public override void Draw()
    {
        var config = plugin.Configuration;

        // The preset (or the reminder) was deleted while this was open
        if (preset == null || !config.Presets.Contains(preset) ||
            (original != null && !preset.Entries.Contains(original)))
        {
            IsOpen = false;
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;

        DrawPreview(scale);
        ImGui.Spacing();

        // Ability
        var (level, levelReason) = Planning.LevelFor(preset);
        ImGui.Text("Ability");
        if (draft.ActionId != 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"({Cooldowns.Summary(AbilityRanks.ForLevel(draft.ActionId, level))})");
        }
        abilityPicker.Draw(draft, preset.JobId, level, -1);
        if (draft.ActionId != 0 && !AbilityRanks.IsLearned(AbilityRanks.ForLevel(draft.ActionId, level), level))
            ImGui.TextColored(ErrorColor,
                $"Not learned until level {AbilityRanks.LearnedLevel(AbilityRanks.ForLevel(draft.ActionId, level))}. " +
                $"This plan is for level {level} ({levelReason}).");

        // Phase (the time counts from this phase's start)
        var phases = preset.EnsurePhases();
        if (phases.Count > 1)
        {
            ImGui.Text("Phase");
            var current = preset.PhaseIndexOf(draft);
            ImGui.SetNextItemWidth(-1);
            using var combo = ImRaii.Combo("##phase", $"P{current + 1}: {phases[current].Name}");
            if (combo.Success)
            {
                for (var i = 0; i < phases.Count; i++)
                {
                    if (ImGui.Selectable($"P{i + 1}: {phases[i].Name}##phaseOpt{i}", i == current))
                        draft.PhaseId = phases[i].Id;
                }
            }
        }

        // Time
        ImGui.Text(phases.Count > 1 ? "Time (from the start of the phase)" : "Time");
        ImGui.SetNextItemWidth(120 * scale);
        if (ImGui.InputText("##time", ref timeText, 16))
        {
            timeValid = TimeText.TryParse(timeText, out var seconds);
            if (timeValid)
                draft.TimeSeconds = seconds;
        }
        ImGui.SameLine();
        if (timeValid)
            ImGui.TextDisabled($"= {TimeText.Format(draft.TimeSeconds)} into the fight");
        else
            ImGui.TextColored(ErrorColor, "Type 83.5 or 1:23.5");

        ImGui.Spacing();

        // Warning and linger side by side
        using (var table = ImRaii.Table("##timing", 2))
        {
            if (table.Success)
            {
                ImGui.TableNextColumn();
                ImGui.Text("Warning");
                ImGui.SameLine();
                ImGui.TextDisabled("(sec before)");
                var warning = draft.DurationSeconds;
                if (Widgets.OverrideSlider("##warning", ref warning, config.DefaultDurationSeconds, 60))
                    draft.DurationSeconds = warning;

                ImGui.TableNextColumn();
                ImGui.Text("Linger");
                ImGui.SameLine();
                ImGui.TextDisabled("(sec after)");
                var linger = draft.LingerSeconds;
                if (Widgets.OverrideSlider("##linger", ref linger, config.DefaultLingerSeconds, 10))
                    draft.LingerSeconds = linger;
            }
        }

        ImGui.Spacing();

        // Text and color swatch
        ImGui.Text("Text");
        var swatchSize = ImGui.GetFrameHeight();
        var text = draft.Text;
        ImGui.SetNextItemWidth(-(swatchSize + ImGui.GetStyle().ItemSpacing.X));
        if (ImGui.InputTextWithHint("##text", GameData.ActionName(draft.ActionId) ?? "Ability name", ref text, 64))
            draft.Text = text;
        ImGui.SameLine();
        if (ImGui.ColorButton("##swatch", draft.Color ?? DefaultSwatch, ImGuiColorEditFlags.NoAlpha,
                new Vector2(swatchSize, swatchSize)))
            ImGui.OpenPopup("ColorPopup");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(draft.Color == null ? "Color: default (yellow, then green)" : "Color");
        DrawColorPopup();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Options
        var countdown = draft.ShowCountdown;
        if (ImGui.Checkbox("Countdown", ref countdown))
            draft.ShowCountdown = countdown;
        ImGui.SameLine();
        ImGui.TextDisabled("shows \"in 5s\" while counting down");

        var sound = draft.PlaySound;
        if (ImGui.Checkbox("Sound", ref sound))
            draft.PlaySound = sound;
        if (draft.PlaySound)
        {
            ImGui.SameLine();
            var soundId = draft.SoundId;
            ImGui.SetNextItemWidth(120 * scale);
            if (ImGui.SliderInt("##sound", ref soundId, 1, 16, "<se.%d>"))
                draft.SoundId = soundId;
            ImGui.SameLine();
            if (ImGui.Button("Test"))
                GameSound.Play(draft.SoundId);
        }
        else
        {
            ImGui.SameLine();
            ImGui.TextDisabled("plays when the reminder appears");
        }

        var glow = draft.Glow;
        if (ImGui.Checkbox("Glow", ref glow))
            draft.Glow = glow;
        ImGui.SameLine();
        ImGui.TextDisabled("pulses when it's time to press");

        // Not allowed while the ability is still on cooldown
        var conflict = timeValid ? Cooldowns.Check(preset, draft, draft.TimeSeconds, original) : null;
        if (conflict != null)
        {
            ImGui.Spacing();
            ImGui.TextColored(ErrorColor, Cooldowns.Describe(conflict.Value, draft));
            if (ImGui.Button("Move to the next time it's ready"))
            {
                draft.TimeSeconds = Cooldowns.NextFreeTime(preset, draft, draft.TimeSeconds, original);
                timeText = TimeText.Format(draft.TimeSeconds);
            }
        }

        // Might still be on cooldown if the phase before ends early (a warning only)
        if (conflict == null && timeValid)
        {
            var withDraft = preset.ShownEntries.Where(e => e != original).Append(draft);
            if (Cooldowns.CrossPhaseWarnings(preset, withDraft).TryGetValue(draft, out var caution))
            {
                ImGui.Spacing();
                ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), caution);
            }
        }

        DrawBottomButtons(scale, timeValid && conflict == null);
    }

    // Plays the reminder on a loop: warning countdown, NOW, linger, short pause
    private void DrawPreview(float scale)
    {
        var config = plugin.Configuration;
        var warning = config.DurationFor(draft);
        var linger = config.LingerFor(draft);
        var loop = warning + linger + PreviewGapSeconds;

        var t = (ImGui.GetTime() - previewStart) % loop;
        var remaining = warning - t;

        // Same look as the overlay (text size, icon size)
        var style = OverlayStyle.From(config, scale);
        var contentHeight = Math.Max(style.ShowIcon ? style.IconSize : 0,
            ImGui.GetTextLineHeight() * config.OverlayTextScale);

        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0f, 0f, 0f, 0.45f)))
        using (var child = ImRaii.Child("##preview", new Vector2(-1, contentHeight + 28 * scale), true))
        {
            if (child.Success)
            {
                ImGui.SetWindowFontScale(config.OverlayTextScale);
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 6 * scale);
                if (remaining < -linger)
                    ImGui.TextDisabled("(hidden)");
                else
                    ReminderWindow.DrawEntry(draft, remaining, scale, Planning.LevelFor(preset!).Level, style);
            }
        }
        ImGui.TextDisabled("Preview: loops through the warning, NOW!, then the linger");
    }

    private void DrawColorPopup()
    {
        using var popup = ImRaii.Popup("ColorPopup");
        if (!popup.Success)
            return;

        var color = draft.Color ?? DefaultSwatch;
        if (ImGui.ColorPicker4("##picker", ref color, ImGuiColorEditFlags.NoAlpha))
            draft.Color = color;

        if (ImGui.Button("Use default colors (yellow, then green)"))
        {
            draft.Color = null;
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawBottomButtons(float scale, bool canSave)
    {
        // Push the buttons to the bottom of the window
        var buttonHeight = ImGui.GetFrameHeight();
        var bottom = ImGui.GetWindowContentRegionMax().Y - buttonHeight;
        if (ImGui.GetCursorPosY() < bottom)
            ImGui.SetCursorPosY(bottom);

        if (original != null)
        {
            if (ImGui.Button(confirmDelete ? "Click again to delete" : "Delete"))
            {
                if (confirmDelete)
                {
                    preset!.Entries.Remove(original);
                    plugin.Configuration.Save();
                    IsOpen = false;
                    return;
                }
                confirmDelete = true;
            }
            ImGui.SameLine();
        }

        var buttonWidth = 80 * scale;
        var right = ImGui.GetWindowContentRegionMax().X - buttonWidth * 2 - ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), right));

        using (ImRaii.Disabled(!canSave))
        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.15f, 0.55f, 0.2f, 1f)))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.2f, 0.7f, 0.25f, 1f)))
        {
            if (ImGui.Button("Save", new Vector2(buttonWidth, 0)))
                Save();
        }

        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.6f, 0.15f, 0.15f, 1f)))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.75f, 0.2f, 0.2f, 1f)))
        {
            if (ImGui.Button("Cancel", new Vector2(buttonWidth, 0)))
                IsOpen = false;
        }
    }

    private void Save()
    {
        if (preset == null)
            return;

        var index = original == null ? -1 : preset.Entries.IndexOf(original);
        if (index >= 0)
            preset.Entries[index] = draft;
        else
            preset.Entries.Add(draft);

        // Keep the list in time order
        preset.Entries.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));

        plugin.Configuration.Save();
        IsOpen = false;
    }
}
