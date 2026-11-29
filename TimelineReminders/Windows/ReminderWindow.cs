using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;

namespace TimelineReminders.Windows;

// How a reminder is drawn (from the Config tab's Overlay settings)
public readonly record struct OverlayStyle(float IconSize, bool ShowIcon)
{
    public static OverlayStyle From(Configuration config, float scale) =>
        new(config.OverlayIconSize * scale, config.OverlayShowIcons);
}

public class ReminderWindow : Window, IDisposable
{
    private static readonly Vector4 CountdownColor = new(1f, 0.85f, 0.2f, 1f); // yellow
    private static readonly Vector4 NowColor = new(0.3f, 1f, 0.3f, 1f);        // green

    private readonly Plugin plugin;
    private readonly AbilityPicker sampleAbilities = new();

    // Reminders whose sound already played this pull
    private readonly HashSet<MitigationEntry> soundPlayed = new();
    private double lastNow = double.MinValue;
    private int lastPhase;

    public ReminderWindow(Plugin plugin)
        : base("Mitigation Reminder###MitiReminderOverlay",
               ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoCollapse |
               ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysAutoResize |
               ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav)
    {
        Position = new Vector2(400, 200);
        PositionCondition = ImGuiCond.FirstUseEver;
        BgAlpha = 0.6f;
        RespectCloseHotkey = false;

        this.plugin = plugin;
    }

    public void Dispose() { }

    // Reminders to show right now, soonest first, limited to the "how many at once" setting
    private List<(MitigationEntry Entry, double Remaining)> Upcoming((Preset Preset, int PhaseIndex, double Seconds, bool IsPreview) state)
    {
        var config = plugin.Configuration;
        return state.Preset.EntriesIn(state.PhaseIndex)
            .Select(e => (Entry: e, Remaining: e.TimeSeconds - state.Seconds))
            .Where(r => r.Remaining <= config.DurationFor(r.Entry) && r.Remaining >= -config.LingerFor(r.Entry))
            .OrderBy(r => r.Entry.TimeSeconds)
            .Take(Math.Max(1, config.OverlayMaxShown))
            .ToList();
    }

    // Draw while unlocked or showing samples (so it can be moved and tuned), while recording,
    // or while a fight or preview is running (unless set to hide when nothing is coming up)
    public override bool DrawConditions()
    {
        if (plugin.OverlayUnlocked || plugin.OverlaySamples || plugin.Recorder.IsRecording)
            return true;
        if (plugin.GetOverlayState() is not { } state)
            return false;
        return !plugin.Configuration.OverlayHideWhenEmpty || Upcoming(state).Count > 0;
    }

    public override void PreDraw()
    {
        // Locked: clicks pass straight through to the game and it can't be moved by accident
        if (plugin.OverlayUnlocked)
            Flags &= ~(ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs);
        else
            Flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs;

        BgAlpha = plugin.OverlayUnlocked ? Math.Max(0.85f, plugin.Configuration.OverlayBackground)
            : plugin.Configuration.OverlayBackground;
    }

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var config = plugin.Configuration;
        var style = OverlayStyle.From(config, scale);
        ImGui.SetWindowFontScale(config.OverlayTextScale);

        if (plugin.OverlayUnlocked)
            ImGui.TextColored(CountdownColor, "Overlay unlocked: drag to move, lock it in the settings");

        // Reminder that the fight recorder is on
        if (plugin.Recorder.IsRecording)
            ImGui.TextColored(new Vector4(1f, 0.3f, 0.3f, 1f), "● REC");

        var state = plugin.GetOverlayState();

        // Sample reminders (from the Config tab), when nothing real is playing
        if (state == null && plugin.OverlaySamples)
        {
            DrawSamples(style, scale);
            return;
        }

        if (state == null)
        {
            if (!plugin.OverlayUnlocked && plugin.Recorder.IsRecording)
            {
                ImGui.TextDisabled("Recording this pull");
                return;
            }
            ImGui.TextDisabled("Reminders will appear here");
            soundPlayed.Clear();
            lastNow = double.MinValue;
            return;
        }

        var (preset, phaseIndex, now, isPreview) = state.Value;
        var phases = preset.EnsurePhases();

        // Time went backwards (new pull, new phase, or jumping back in the preview): sounds may play again
        if (now < lastNow - 0.5 || phaseIndex != lastPhase)
            soundPlayed.Clear();
        lastNow = now;
        lastPhase = phaseIndex;

        // Preview: the rank for the plan's level. Real fight: the rank you have right now (level sync included).
        var level = isPreview || !Plugin.PlayerState.IsLoaded
            ? Planning.LevelFor(preset).Level
            : Plugin.PlayerState.EffectiveLevel;

        // e.g. "Fight time 1:05" or, with several phases, "P2 – Usurper of Frost  0:34"
        if (config.OverlayShowClock || isPreview)
        {
            var clock = TimeText.Format(Math.Floor(Math.Max(0, now)));
            var label = phases.Count > 1 ? $"P{phaseIndex + 1} – {phases[phaseIndex].Name}  {clock}" : clock;
            ImGui.TextDisabled(isPreview ? $"Preview {label}" : phases.Count > 1 ? label : $"Fight time {label}");
        }

        // Only this phase's reminders; anything left from an earlier phase stops showing
        var upcoming = Upcoming(state.Value);
        for (var i = 0; i < upcoming.Count; i++)
        {
            var (entry, remaining) = upcoming[i];
            if (entry.PlaySound && soundPlayed.Add(entry))
                GameSound.Play(entry.SoundId);

            if (i > 0 && config.OverlayHorizontal)
                ImGui.SameLine(0, 20 * scale);
            DrawEntry(entry, remaining, scale, level, style);
        }

        if (upcoming.Count == 0)
            ImGui.TextDisabled("Nothing coming up");
    }

    // Three made-up reminders, so the look can be tuned without a fight or preview
    private void DrawSamples(OverlayStyle style, float scale)
    {
        var config = plugin.Configuration;
        var level = Plugin.PlayerState.IsLoaded ? Plugin.PlayerState.EffectiveLevel : AbilityRanks.MaxLevel;
        var jobId = Plugin.PlayerState.IsLoaded && Plugin.PlayerState.ClassJob.IsValid ? Plugin.PlayerState.ClassJob.RowId : 0;
        var abilities = jobId == 0 ? new List<uint>() : sampleAbilities.MitigationFor(jobId, level).Select(a => a.Id).ToList();
        uint Ability(int i) => abilities.Count == 0 ? 0 : abilities[i % abilities.Count];

        if (config.OverlayShowClock)
            ImGui.TextDisabled("Sample  1:23");

        var samples = new[]
        {
            (new MitigationEntry { ActionId = Ability(0), Glow = true }, -1.0),
            (new MitigationEntry { ActionId = Ability(1) }, 3.4),
            (new MitigationEntry { ActionId = Ability(2), Text = abilities.Count < 3 ? "Custom text" : "" }, 8.0),
        };

        var count = Math.Min(samples.Length, Math.Max(1, config.OverlayMaxShown));
        for (var i = 0; i < count; i++)
        {
            if (i > 0 && config.OverlayHorizontal)
                ImGui.SameLine(0, 20 * scale);
            DrawEntry(samples[i].Item1, samples[i].Item2, scale, level, style);
        }
    }

    // Draws one reminder. Public so the editor can show a preview of it.
    // `level` decides which rank is shown (e.g. Shadow Wall below 92, Shadowed Vigil from 92)
    public static void DrawEntry(MitigationEntry entry, double remaining, float scale, int level, OverlayStyle style)
    {
        var start = ImGui.GetCursorScreenPos();
        var startY = ImGui.GetCursorPosY();

        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        var found = sheet.TryGetRow(AbilityRanks.ForLevel(entry.ActionId, level), out var row);
        var abilityName = found ? row.Name.ToString() : "Unknown ability";
        var name = string.IsNullOrWhiteSpace(entry.Text) ? abilityName : entry.Text;

        // The row is as tall as the icon (or just the text when icons are hidden)
        var showIcon = found && style.ShowIcon;
        var rowHeight = Math.Max(showIcon ? style.IconSize : 0, ImGui.GetTextLineHeight());

        if (showIcon)
        {
            var icon = Plugin.TextureProvider
                .GetFromGameIcon(new GameIconLookup(row.Icon))
                .GetWrapOrEmpty();
            ImGui.SetCursorPosY(startY + (rowHeight - style.IconSize) / 2);
            ImGui.Image(icon.Handle, new Vector2(style.IconSize, style.IconSize));
            ImGui.SameLine();
        }

        string text;
        if (remaining > 0)
            text = entry.ShowCountdown ? $"{name} in {Math.Ceiling(remaining)}s" : name;
        else
            text = $"{name} NOW!";

        var color = entry.Color ?? (remaining > 0 ? CountdownColor : NowColor);

        ImGui.SetCursorPosY(startY + (rowHeight - ImGui.GetTextLineHeight()) / 2);
        ImGui.TextColored(color, text);

        if (entry.Glow && remaining <= 0)
        {
            var pad = new Vector2(4, 2) * scale;
            var min = start - pad;
            var max = new Vector2(ImGui.GetItemRectMax().X, start.Y + rowHeight) + pad;
            var pulse = 0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 8f);

            var drawList = ImGui.GetWindowDrawList();
            drawList.AddRectFilled(min, max,
                ImGui.GetColorU32(new Vector4(color.X, color.Y, color.Z, 0.1f + 0.2f * pulse)), 4 * scale);
            drawList.AddRect(min, max,
                ImGui.GetColorU32(new Vector4(color.X, color.Y, color.Z, 0.4f + 0.6f * pulse)), 4 * scale,
                ImDrawFlags.None, 2 * scale);
        }
    }
}
