using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;

namespace MitigationTimeline.Windows;

public class ReminderWindow : Window, IDisposable
{
    private static readonly Vector4 CountdownColor = new(1f, 0.85f, 0.2f, 1f); // yellow
    private static readonly Vector4 NowColor = new(0.3f, 1f, 0.3f, 1f);        // green

    private readonly Plugin plugin;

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

    // Draw while unlocked (so it can be moved), or while the timer runs and a preset matches
    public override bool DrawConditions() =>
        plugin.OverlayUnlocked || plugin.GetOverlayState() != null || plugin.Recorder.IsRecording;

    public override void PreDraw()
    {
        // Locked: clicks pass straight through to the game and it can't be moved by accident
        if (plugin.OverlayUnlocked)
            Flags &= ~(ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs);
        else
            Flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs;

        BgAlpha = plugin.OverlayUnlocked ? 0.85f : 0.6f;
    }

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var state = plugin.GetOverlayState();

        if (plugin.OverlayUnlocked)
            ImGui.TextColored(CountdownColor, "Overlay unlocked: drag to move, lock it in the settings");

        // Reminder that the fight recorder is on
        if (plugin.Recorder.IsRecording)
            ImGui.TextColored(new Vector4(1f, 0.3f, 0.3f, 1f), "● REC");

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
        var config = plugin.Configuration;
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
        var clock = TimeText.Format(Math.Floor(Math.Max(0, now)));
        var label = phases.Count > 1 ? $"P{phaseIndex + 1} – {phases[phaseIndex].Name}  {clock}" : clock;
        ImGui.TextDisabled(isPreview ? $"Preview {label}" : phases.Count > 1 ? label : $"Fight time {label}");

        // Only this phase's reminders; anything left from an earlier phase stops showing
        var shownAny = false;
        foreach (var entry in preset.EntriesIn(phaseIndex).OrderBy(e => e.TimeSeconds))
        {
            var remaining = entry.TimeSeconds - now;
            if (remaining > config.DurationFor(entry) || remaining < -config.LingerFor(entry))
                continue;

            if (entry.PlaySound && soundPlayed.Add(entry))
                GameSound.Play(entry.SoundId);

            shownAny = true;
            DrawEntry(entry, remaining, scale, level);
        }

        if (!shownAny)
            ImGui.TextDisabled("Nothing coming up");
    }

    // Draws one reminder line. Public so the settings can show a preview of it.
    // `level` decides which rank is shown (e.g. Shadow Wall below 92, Shadowed Vigil from 92)
    public static void DrawEntry(MitigationEntry entry, double remaining, float scale, int level)
    {
        var start = ImGui.GetCursorScreenPos();
        var iconSize = 32 * scale;

        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        var found = sheet.TryGetRow(AbilityRanks.ForLevel(entry.ActionId, level), out var row);
        var abilityName = found ? row.Name.ToString() : "Unknown ability";
        var name = string.IsNullOrWhiteSpace(entry.Text) ? abilityName : entry.Text;

        if (found)
        {
            var icon = Plugin.TextureProvider
                .GetFromGameIcon(new GameIconLookup(row.Icon))
                .GetWrapOrEmpty();
            ImGui.Image(icon.Handle, new Vector2(iconSize, iconSize));
            ImGui.SameLine();
        }

        string text;
        if (remaining > 0)
            text = entry.ShowCountdown ? $"{name} in {Math.Ceiling(remaining)}s" : name;
        else
            text = $"{name} NOW!";

        var color = entry.Color ?? (remaining > 0 ? CountdownColor : NowColor);

        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (iconSize - ImGui.GetTextLineHeight()) / 2);
        ImGui.TextColored(color, text);

        if (entry.Glow && remaining <= 0)
        {
            var pad = new Vector2(4, 2) * scale;
            var min = start - pad;
            var max = new Vector2(ImGui.GetItemRectMax().X, start.Y + iconSize) + pad;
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
