using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility.Raii;

namespace TimelineReminders.Windows;

// The visual timeline: a time ruler, one row per ability, a block per reminder,
// plus the Play / Pause / Stop preview controls underneath.
public class TimelineView
{
    private const float MinPixelsPerSecond = 1.5f;
    private const float MaxPixelsPerSecond = 60f;
    private const float DragThreshold = 3f;

    private static readonly Vector4 DefaultBlockColor = new(1f, 0.85f, 0.2f, 1f);
    private static readonly Vector4 RulerBg = new(0.08f, 0.09f, 0.13f, 1f);
    private static readonly Vector4 TrackBg = new(0.03f, 0.04f, 0.08f, 1f);
    private static readonly Vector4 RowAltBg = new(1f, 1f, 1f, 0.03f);
    private static readonly Vector4 RowHoverBg = new(1f, 1f, 1f, 0.07f);
    private static readonly Vector4 GridMinor = new(1f, 1f, 1f, 0.05f);
    private static readonly Vector4 GridMajor = new(1f, 1f, 1f, 0.14f);
    private static readonly Vector4 RulerText = new(0.85f, 0.85f, 0.9f, 1f);
    private static readonly Vector4 PlayheadColor = new(1f, 1f, 1f, 0.95f);
    private static readonly Vector4 PlayGreen = new(0.2f, 0.8f, 0.3f, 1f);
    private static readonly Vector4 ConflictRed = new(1f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 CooldownGray = new(0.75f, 0.78f, 0.85f, 1f);
    private static readonly Vector4 CautionYellow = new(1f, 0.8f, 0.3f, 1f);
    private static readonly Vector4 PhaseHeaderA = new(0.16f, 0.2f, 0.32f, 1f);
    private static readonly Vector4 PhaseHeaderB = new(0.13f, 0.16f, 0.26f, 1f);
    private static readonly Vector4 PhaseHeaderSelected = new(0.28f, 0.36f, 0.6f, 1f);
    private static readonly Vector4 DividerColor = new(0.55f, 0.65f, 1f, 0.9f);
    private static readonly Vector4 EnrageColor = new(0.9f, 0.15f, 0.15f, 1f);
    private static readonly Vector4 BossRaidwide = new(1f, 0.45f, 0.3f, 1f);
    private static readonly Vector4 BossTankbuster = new(0.75f, 0.45f, 1f, 1f);
    private static readonly Vector4 BossSpread = new(1f, 0.75f, 0.35f, 1f);
    private static readonly Vector4 BossNoDamage = new(0.6f, 0.62f, 0.7f, 1f);
    private static readonly Vector4 BossSectionBg = new(0.1f, 0.06f, 0.08f, 1f);

    private readonly Plugin plugin;
    private readonly AbilityPicker abilities = new();
    private readonly TriggerEditor triggerEditor = new();

    // Zoom, in pixels per second before UI scaling. It stays the same when the window is resized,
    // so a wider window shows more of the fight instead of stretching it.
    private const float DefaultPixelsPerSecond = 6f;
    private float zoom = DefaultPixelsPerSecond;
    private Preset? lastPreset;
    private bool trackHovered;

    // Dragging a block
    private MitigationEntry? dragEntry;
    private double dragStartTime;
    private Guid dragStartPhase;
    private double dragStartContent;
    private float dragMouseStartX;
    private bool dragMoved;

    // Dragging a phase divider (index of the phase after it, -1 = none)
    private int dividerDrag = -1;

    // Right-click menus
    private MitigationEntry? menuEntry;
    private string menuRow = string.Empty;
    private bool confirmRemoveRow;

    // Dragging a row up or down (index of the row being dragged, -1 = none)
    private int rowDragFrom = -1;

    // The level the open preset is planned for
    private int planningLevel = AbilityRanks.MaxLevel;

    // Which phase is selected (its settings are shown), and whether the timeline shows all phases
    private int shownPhase;
    private bool viewAll = true;
    private bool confirmDeletePhase;

    // One timeline row: an ability family, shown as the rank you have at the planning level
    private readonly record struct Row(string Family, uint ActionId, bool Learned);

    public TimelineView(Plugin plugin)
    {
        this.plugin = plugin;
    }

    // True while Ctrl/Shift + mouse wheel should go to the timeline instead of scrolling the window
    public bool CapturesWheel
    {
        get
        {
            var io = ImGui.GetIO();
            return trackHovered && (io.KeyCtrl || io.KeyShift);
        }
    }

    // Returns true when the preset changed and should be saved
    public bool Draw(Preset preset, float scale)
    {
        var dirty = false;
        if (preset != lastPreset)
        {
            lastPreset = preset;
            dragEntry = null;
            rowDragFrom = -1;
            shownPhase = 0;
            confirmDeletePhase = false;
        }

        var phases = preset.EnsurePhases();
        shownPhase = Math.Clamp(shownPhase, 0, phases.Count - 1);

        // Single-phase view: follow the preview (or real fight) into the next phase while it plays
        var playingNow = plugin.GetPlayhead(preset);
        var pausedNow = plugin.Preview.Preset == preset && plugin.Preview.IsPaused;
        if (!viewAll && playingNow is { } moving && moving.PhaseIndex != shownPhase && !pausedNow &&
            moving.PhaseIndex < phases.Count)
            shownPhase = moving.PhaseIndex;

        dirty |= DrawPhaseBar(preset, phases, scale);
        shownPhase = Math.Clamp(shownPhase, 0, phases.Count - 1);

        planningLevel = Planning.LevelFor(preset).Level;
        var rows = BuildRows(preset);

        var labelWidth = 170 * scale;
        var headerHeight = 22 * scale;
        var rulerHeight = 22 * scale;
        var rowHeight = 30 * scale;
        var topHeight = headerHeight + rulerHeight;

        // Fixed zoom; phases side by side, the last one stretched to fill the window
        var pixelsPerSecond = zoom * scale;
        var visible = ImGui.GetContentRegionAvail().X - labelWidth - 4 * scale;
        var playhead = plugin.GetPlayhead(preset);
        var layout = BuildLayout(preset, phases, pixelsPerSecond, visible, playhead);

        // Boss abilities (imported from FFLogs) sit between the ruler and your mitigation rows
        bossRows = BuildBossRows(preset, layout);
        var boss = new BossArea
        {
            Top = topHeight,
            HeaderHeight = bossRows.Count > 0 || preset.BossCasts.Count > 0 ? 20 * scale : 0,
            RowHeight = 22 * scale,
            Rows = plugin.Configuration.BossRowsCollapsed ? 0 : bossRows.Count,
        };

        var canvasHeight = topHeight + boss.Height + Math.Max(1, rows.Count) * rowHeight;
        var childHeight = canvasHeight + ImGui.GetStyle().ScrollbarSize + 2 * scale;

        DrawLabels(preset, rows, labelWidth, topHeight + boss.Height, rowHeight, childHeight, boss, ref dirty);
        ImGui.SameLine(0, 0);

        using (var child = ImRaii.Child("##track", new Vector2(-1, childHeight), false,
                   ImGuiWindowFlags.HorizontalScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (child.Success)
                dirty |= DrawTrack(preset, rows, layout, playhead, pixelsPerSecond, headerHeight, rulerHeight,
                    rowHeight, canvasHeight, boss, scale);
            else
                trackHovered = false;
        }

        dirty |= DrawControls(preset, scale);
        return dirty;
    }

    // Removes a phase with its reminders and boss abilities. If it was the first, the next one starts on the pull.
    private void DeletePhase(Preset preset, int index)
    {
        var phases = preset.EnsurePhases();
        if (phases.Count < 2 || index < 0 || index >= phases.Count)
            return;

        var removed = phases[index];
        preset.Entries.RemoveAll(e => preset.PhaseIndexOf(e) == index);
        preset.BossCasts.RemoveAll(c => c.PhaseId == removed.Id);
        phases.RemoveAt(index);
        if (index == 0)
            phases[0].Trigger = new PhaseTrigger { Kind = TriggerKind.Pull };

        shownPhase = Math.Clamp(index - 1, 0, phases.Count - 1);
        confirmDeletePhase = false;
    }

    // Right-click menu on a phase tab: rename or delete it
    private string renameBuffer = string.Empty;
    private int confirmDeleteFromMenu = -1;

    private bool DrawPhaseTabMenu(Preset preset, List<Phase> phases, int index)
    {
        var dirty = false;
        if (ImGui.BeginPopupContextItem($"##phaseMenu{index}"))
        {
            if (ImGui.IsWindowAppearing())
            {
                renameBuffer = phases[index].Name;
                confirmDeleteFromMenu = -1;
            }

            ImGui.TextDisabled($"P{index + 1}");
            ImGui.SetNextItemWidth(200 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
            if (ImGui.InputText("Name##renamePhase", ref renameBuffer, 48, ImGuiInputTextFlags.EnterReturnsTrue))
            {
                phases[index].Name = renameBuffer.Trim().Length > 0 ? renameBuffer.Trim() : phases[index].Name;
                dirty = true;
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.Button("Rename"))
            {
                phases[index].Name = renameBuffer.Trim().Length > 0 ? renameBuffer.Trim() : phases[index].Name;
                dirty = true;
                ImGui.CloseCurrentPopup();
            }

            if (phases.Count > 1)
            {
                ImGui.SameLine();
                var count = preset.Entries.Count(e => preset.PhaseIndexOf(e) == index);
                if (ImGui.Button(confirmDeleteFromMenu == index ? $"Click again to delete it and {count} reminder(s)" : "Delete phase"))
                {
                    if (confirmDeleteFromMenu == index)
                    {
                        DeletePhase(preset, index);
                        dirty = true;
                        ImGui.CloseCurrentPopup();
                    }
                    else
                    {
                        confirmDeleteFromMenu = index;
                    }
                }
            }
            ImGui.EndPopup();
        }
        return dirty;
    }

    // Phase tabs, "+ Add phase", and the settings of the phase being shown
    private bool DrawPhaseBar(Preset preset, List<Phase> phases, float scale)
    {
        var dirty = false;
        var activeTab = ImGui.GetColorU32(ImGuiCol.ButtonActive);

        // "Overall" shows every phase side by side; a phase tab shows just that phase
        ImGui.AlignTextToFramePadding();
        ImGui.Text("View");
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, activeTab, viewAll))
        {
            if (ImGui.Button("Overall##viewAll"))
                viewAll = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("All phases side by side, with warnings between phases");
        ImGui.SameLine();

        for (var i = 0; i < phases.Count; i++)
        {
            var selected = !viewAll && i == shownPhase;
            using (ImRaii.PushColor(ImGuiCol.Button, activeTab, selected))
            {
                if (ImGui.Button($"P{i + 1}: {phases[i].Name}##phaseTab{i}"))
                {
                    viewAll = false;
                    shownPhase = i;
                    confirmDeletePhase = false;
                }
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right-click to rename or delete this phase");
            if (DrawPhaseTabMenu(preset, phases, i))
                dirty = true;
            ImGui.SameLine();
        }

        if (ImGui.Button("+ Add phase"))
        {
            phases.Add(new Phase
            {
                Name = $"Phase {phases.Count + 1}",
                Trigger = new PhaseTrigger { Kind = TriggerKind.Manual },
            });
            shownPhase = phases.Count - 1;
            viewAll = false;
            confirmDeletePhase = false;
            dirty = true;
        }

        // Settings of the shown phase, in clearly separated boxes with the label on the left
        var phase = phases[shownPhase];
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextDisabled(viewAll
            ? $"P{shownPhase + 1} settings (click a phase name on the timeline to pick another)"
            : $"P{shownPhase + 1} settings");

        using (var table = ImRaii.Table("##phaseSettings", 4,
                   ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.PadOuterX))
        {
            if (table.Success)
            {
                ImGui.TableNextColumn();
                Label("Name");
                var name = phase.Name;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputText("##phaseName", ref name, 48))
                {
                    phase.Name = name;
                    dirty = true;
                }

                ImGui.TableNextColumn();
                Label("Offset (sec)");
                var offset = (float)phase.OffsetSeconds;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputFloat("##phaseOffset", ref offset, 0, 0, "%.1f"))
                {
                    phase.OffsetSeconds = offset;
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Shifts this phase's clock. Positive = reminders come earlier.\n" +
                                     "Useful to line the phase up with a guide's timeline.");

                ImGui.TableNextColumn();
                Label("Planned length (sec)");
                var length = (float)phase.LengthSeconds;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputFloat("##phaseLength", ref length, 0, 0, "%.0f"))
                {
                    phase.LengthSeconds = Math.Max(0, length);
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("How long this phase usually lasts. Used by the preview and the cooldown checks.\n" +
                                     "0 = automatic (10 seconds after its last reminder).\n" +
                                     "Real fights move on when the next phase's trigger happens.");

                ImGui.TableNextColumn();
                Label("Enrage at (sec)");
                var enrage = (float)phase.EnrageSeconds;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputFloat("##phaseEnrage", ref enrage, 0, 0, "%.1f"))
                {
                    var hadLength = phase.LengthSeconds <= 0 || Math.Abs(phase.LengthSeconds - Math.Ceiling(phase.EnrageSeconds)) < 0.5;
                    phase.EnrageSeconds = Math.Max(0, Math.Round(enrage, 1));
                    // The planned length follows the enrage, unless you set a different one yourself
                    if (phase.EnrageSeconds > 0 && hadLength)
                        phase.LengthSeconds = Math.Ceiling(phase.EnrageSeconds);
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("When this phase's enrage hits (the wipe when time runs out).\n" +
                                     "It's the longest the phase can last, so it's used as the planned length.\n" +
                                     "Found automatically by an FFLogs import of a pull that hit the enrage,\n" +
                                     "or set from a recording. 0 = unknown.");
            }
        }

        // How the phase starts
        ImGui.Spacing();
        if (shownPhase == 0)
        {
            Label("Starts");
            ImGui.TextDisabled("when the pull starts (combat begins)");
        }
        else
        {
            if (triggerEditor.Draw(phase.Trigger, shownPhase, scale))
            {
                phase.Trigger.FromImport = false;   // your own choice now; imports leave it alone
                dirty = true;
            }
            if (phase.Trigger.FromImport)
                ImGui.TextDisabled("This trigger was suggested by an FFLogs import. Change it and imports will leave it alone.");
            if (ImGui.SmallButton("Pick from a recording..."))
            {
                plugin.Recordings.AimAt(preset, shownPhase);
                plugin.ShowTab(ConfigWindow.MainTab.Recordings);
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Choose this phase's trigger from something the fight recorder saw");
        }

        if (phases.Count > 1)
        {
            // Every reminder in the phase, including other jobs' ones hidden in an "Any job" preset
            var count = preset.Entries.Count(e => preset.PhaseIndexOf(e) == shownPhase);
            var label = confirmDeletePhase
                ? $"Click again to delete this phase and its {count} reminder(s)"
                : "Delete phase";
            if (ImGui.SmallButton(label))
            {
                if (confirmDeletePhase)
                {
                    DeletePhase(preset, shownPhase);
                    dirty = true;
                }
                else
                {
                    confirmDeletePhase = true;
                }
            }
            if (ImGui.IsItemHovered() && shownPhase == 0)
                ImGui.SetTooltip("P2 becomes the first phase and starts on the pull");
        }

        ImGui.Separator();
        ImGui.Spacing();
        return dirty;
    }

    // ----- Boss abilities -----

    // One boss-ability row: every use of one ability (by name) in the phases being shown
    private sealed record BossRow(string Name, uint ActionId, List<(int Phase, BossCast Cast)> Casts);

    // Where the boss section sits (relative to the top of the timeline)
    private sealed class BossArea
    {
        public float Top;            // just under the ruler
        public float HeaderHeight;   // the "Boss abilities" strip (0 = no boss data)
        public float RowHeight;
        public int Rows;             // rows shown (0 while collapsed)
        public float Height => HeaderHeight + Rows * RowHeight;
    }

    private List<BossRow> bossRows = new();

    private List<BossRow> BuildBossRows(Preset preset, Layout layout)
    {
        var phases = preset.EnsurePhases();
        var showAll = plugin.Configuration.ShowAllBossAbilities;

        return preset.BossCasts
            .Select(c => (Phase: Math.Max(0, phases.FindIndex(p => p.Id == c.PhaseId)), Cast: c))
            .Where(c => c.Phase < layout.Visible.Length && layout.Visible[c.Phase])
            .Where(c => showAll || c.Cast.PlayersHit > 0 || c.Cast.FromRecording)
            .GroupBy(c => c.Cast.Name)
            .Select(g => new BossRow(g.Key, g.First().Cast.ActionId,
                g.OrderBy(c => c.Phase).ThenBy(c => c.Cast.TimeSeconds).ToList()))
            .OrderBy(r => r.Casts[0].Phase)
            .ThenBy(r => r.Casts[0].Cast.TimeSeconds)
            .ToList();
    }

    // Left column of the boss section: a "Boss abilities" strip that folds open/closed, then one name per row
    private void DrawBossLabels(Vector2 origin, float labelWidth, BossArea boss, float scale, ref bool dirty)
    {
        if (boss.HeaderHeight <= 0)
            return;

        var drawList = ImGui.GetWindowDrawList();
        var top = new Vector2(origin.X, origin.Y + boss.Top);

        // Header strip (click to fold)
        ImGui.SetCursorScreenPos(top);
        if (ImGui.InvisibleButton("##bossHeader", new Vector2(labelWidth, boss.HeaderHeight)))
        {
            plugin.Configuration.BossRowsCollapsed = !plugin.Configuration.BossRowsCollapsed;
            dirty = true;
        }
        var hovered = ImGui.IsItemHovered();
        if (hovered)
            ImGui.SetTooltip(plugin.Configuration.BossRowsCollapsed ? "Show boss abilities" : "Hide boss abilities");

        drawList.AddRectFilled(top, top + new Vector2(labelWidth, boss.HeaderHeight),
            Color(hovered ? RowHoverBg : BossSectionBg, hovered ? 1f : 1f));

        // A small triangle: pointing down when open, right when folded
        var size = 5 * scale;
        var center = top + new Vector2(10 * scale, boss.HeaderHeight / 2);
        if (plugin.Configuration.BossRowsCollapsed)
            drawList.AddTriangleFilled(center + new Vector2(-size / 2, -size), center + new Vector2(-size / 2, size),
                center + new Vector2(size, 0), Color(RulerText));
        else
            drawList.AddTriangleFilled(center + new Vector2(-size, -size / 2), center + new Vector2(size, -size / 2),
                center + new Vector2(0, size), Color(RulerText));

        drawList.AddText(top + new Vector2(20 * scale, (boss.HeaderHeight - ImGui.GetTextLineHeight()) / 2),
            Color(RulerText), $"Boss abilities ({bossRows.Count})");

        // One name per row
        for (var i = 0; i < boss.Rows && i < bossRows.Count; i++)
        {
            var row = bossRows[i];
            var rowTop = top + new Vector2(0, boss.HeaderHeight + i * boss.RowHeight);
            drawList.AddRectFilled(rowTop, rowTop + new Vector2(labelWidth, boss.RowHeight), Color(BossSectionBg));

            var (color, _) = BossHitKind(row.Casts.OrderByDescending(c => c.Cast.PlayersHit).First().Cast);
            drawList.AddCircleFilled(rowTop + new Vector2(10 * scale, boss.RowHeight / 2), 3.5f * scale, Color(color));

            drawList.PushClipRect(rowTop, rowTop + new Vector2(labelWidth - 4 * scale, boss.RowHeight), true);
            drawList.AddText(rowTop + new Vector2(20 * scale, (boss.RowHeight - ImGui.GetTextLineHeight()) / 2),
                Color(RulerText, 0.9f), row.Name);
            drawList.PopClipRect();

            ImGui.SetCursorScreenPos(rowTop);
            ImGui.InvisibleButton($"##bossRow{i}", new Vector2(labelWidth, boss.RowHeight));
            if (ImGui.IsItemHovered())
            {
                var first = row.Casts[0];
                ImGui.SetTooltip($"{row.Name}\nUsed {row.Casts.Count} time(s), first at P{first.Phase + 1} " +
                                 $"{TimeText.Format(first.Cast.HitSeconds)}");
            }
        }
    }

    // What kind of hit it was, for colors and tooltips
    private static (Vector4 Color, string Kind) BossHitKind(BossCast cast) => cast.PlayersHit switch
    {
        _ when cast.IsEnrage => (EnrageColor, "Enrage (time ran out)"),
        0 when cast.FromRecording => (BossNoDamage, "From your recording (damage not known)"),
        0 => (BossNoDamage, "No damage recorded"),
        <= 2 => (BossTankbuster, $"Tankbuster or targeted (hit {cast.PlayersHit})"),
        >= 6 => (BossRaidwide, $"Raidwide (hit {cast.PlayersHit} players)"),
        _ => (BossSpread, $"Hits {cast.PlayersHit} players"),
    };

    // Moves a time onto a boss hit if one is very close (unless snapping is off or Shift is held)
    private double SnapToBossHit(Preset preset, int phase, double seconds, float pps, float scale, bool shift)
    {
        snappedToBoss = false;
        if (shift || !plugin.Configuration.SnapToBossHits || preset.BossCasts.Count == 0)
            return seconds;

        var phaseId = preset.EnsurePhases()[phase].Id;
        var best = double.MaxValue;
        var snapped = seconds;
        foreach (var cast in preset.BossCasts)
        {
            if (cast.PhaseId != phaseId ||
                (cast.PlayersHit == 0 && !cast.FromRecording && !plugin.Configuration.ShowAllBossAbilities))
                continue;
            var distance = Math.Abs(cast.HitSeconds - seconds);
            if (distance * pps <= 8 * scale && distance < best)
            {
                best = distance;
                snapped = Math.Round(cast.HitSeconds, 1);
            }
        }
        snappedToBoss = best < double.MaxValue;
        return snapped;
    }

    private bool snappedToBoss;

    // Where each phase sits on the timeline, in seconds of content (x = Start * pixels per second)
    private sealed class Layout
    {
        public double[] Start = Array.Empty<double>();
        public double[] Length = Array.Empty<double>();
        public bool[] Visible = Array.Empty<bool>();
        public double Total;

        // The visible phase under a position (seconds from the left edge of the whole timeline)
        public int PhaseAt(double seconds)
        {
            var found = -1;
            for (var i = 0; i < Start.Length; i++)
            {
                if (!Visible[i])
                    continue;
                if (found < 0 || seconds >= Start[i])
                    found = i;
            }
            return Math.Max(0, found);
        }

        // Is there a visible phase right before this one (so a divider sits between them)?
        public bool HasDividerBefore(int phase) => phase > 0 && Visible[phase] && Visible[phase - 1];
    }

    private Layout BuildLayout(Preset preset, List<Phase> phases, float pps, float visibleWidth,
                               (int PhaseIndex, double Seconds)? playhead)
    {
        var config = plugin.Configuration;
        var layout = new Layout
        {
            Start = new double[phases.Count],
            Length = new double[phases.Count],
            Visible = new bool[phases.Count],
        };

        // One phase: it alone fills the timeline, starting at the left edge
        if (!viewAll)
        {
            var only = Math.Clamp(shownPhase, 0, phases.Count - 1);
            var length = Math.Max(config.TimelineLength(preset, only), visibleWidth / pps);
            if (playhead is { } p && p.PhaseIndex == only)
                length = Math.Max(length, p.Seconds + 10);

            layout.Visible[only] = true;
            layout.Length[only] = length;
            layout.Total = length;
            return layout;
        }

        var position = 0.0;
        for (var i = 0; i < phases.Count; i++)
        {
            layout.Visible[i] = true;
            var length = config.PhaseLength(preset, i);
            if (i == phases.Count - 1)
            {
                // The last phase runs on: at least 2:00, past its reminders, and to the window's edge
                length = Math.Max(length, config.TimelineLength(preset, i));
                if (playhead is { } p && p.PhaseIndex == i)
                    length = Math.Max(length, p.Seconds + 10);
                length = Math.Max(length, visibleWidth / pps - position);
            }

            layout.Start[i] = position;
            layout.Length[i] = length;
            position += length;
        }

        layout.Total = position;
        return layout;
    }

    // A label to the left of the next input
    private static void Label(string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.Text(text);
        ImGui.SameLine();
    }

    // One row for every mitigation the preset's job has at the planning level (the job you're playing
    // for "Any job"), plus rows for any other ability a reminder already uses.
    // Order: the order the user dragged them into, then everything else by cooldown.
    private List<Row> BuildRows(Preset preset)
    {
        var jobId = preset.JobId;
        if (jobId == 0 && Plugin.PlayerState.IsLoaded && Plugin.PlayerState.ClassJob.IsValid)
            jobId = Plugin.PlayerState.ClassJob.RowId;

        var rows = new List<Row>();
        if (jobId != 0)
        {
            foreach (var ability in abilities.MitigationFor(jobId, planningLevel))
                rows.Add(new Row(AbilityRanks.FamilyOf(ability.Id), ability.Id, true));
        }

        foreach (var entry in preset.ShownEntries)
        {
            var family = FamilyOf(entry);
            if (rows.Any(r => r.Family == family))
                continue;

            var shown = AbilityRanks.ForLevel(entry.ActionId, planningLevel);
            rows.Add(new Row(family, shown, entry.ActionId == 0 || AbilityRanks.IsLearned(shown, planningLevel)));
        }

        // Default order: shortest cooldown at the top, longest at the bottom (ties by name)
        rows = rows
            .OrderBy(r => Cooldowns.Get(r.ActionId).RecastSeconds)
            .ThenBy(r => GameData.ActionName(r.ActionId) ?? string.Empty)
            .ToList();

        var saved = preset.RowOrder;
        return rows
            .Select((row, defaultIndex) => (row, defaultIndex))
            .OrderBy(r => saved.IndexOf(r.row.Family) is var i && i >= 0 ? i : saved.Count + r.defaultIndex)
            .Select(r => r.row)
            .ToList();
    }

    private static string FamilyOf(MitigationEntry entry) =>
        entry.ActionId == 0 ? string.Empty : AbilityRanks.FamilyOf(entry.ActionId);

    private static int RowIndex(List<Row> rows, MitigationEntry entry)
    {
        var family = FamilyOf(entry);
        return rows.FindIndex(r => r.Family == family);
    }

    private void DrawLabels(Preset preset, List<Row> rows, float labelWidth, float rulerHeight,
                            float rowHeight, float childHeight, BossArea boss, ref bool dirty)
    {
        using var child = ImRaii.Child("##labels", new Vector2(labelWidth, childHeight), false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!child.Success)
            return;

        var scale = rowHeight / 30f;
        var origin = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var iconSize = 24 * scale;

        drawList.AddRectFilled(origin, origin + new Vector2(labelWidth, boss.Top), Color(RulerBg));
        drawList.AddText(origin + new Vector2(6 * scale, (boss.Top - ImGui.GetTextLineHeight()) / 2),
            Color(RulerText, 0.6f), "Ability");

        DrawBossLabels(origin, labelWidth, boss, scale, ref dirty);

        if (rows.Count == 0)
        {
            ImGui.SetCursorScreenPos(origin + new Vector2(6 * scale, rulerHeight + 6 * scale));
            ImGui.TextDisabled("No rows yet");
        }

        var rowsTop = origin.Y + rulerHeight;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var top = new Vector2(origin.X, rowsTop + i * rowHeight);

            ImGui.SetCursorScreenPos(top);
            ImGui.InvisibleButton($"##row{i}", new Vector2(labelWidth, rowHeight));
            var hovered = ImGui.IsItemHovered();

            // Start dragging this row
            if (rowDragFrom < 0 && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 4 * scale))
                rowDragFrom = i;

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                menuRow = row.Family;
                confirmRemoveRow = false;
                ImGui.OpenPopup("RowMenu");
            }
            if (hovered && rowDragFrom < 0)
            {
                var tip = $"{Cooldowns.Summary(row.ActionId)}\n" +
                          "Drag up or down to reorder. Right-click to reset the order or clear the row.\n" +
                          "Double-click the timeline to add a reminder.";
                if (!row.Learned)
                    tip = $"Not learned until level {AbilityRanks.LearnedLevel(row.ActionId)} " +
                          $"(this plan is for level {planningLevel}).\n" + tip;
                ImGui.SetTooltip(tip);
            }

            var bottomRight = top + new Vector2(labelWidth, rowHeight);
            if (i == rowDragFrom)
                drawList.AddRectFilled(top, bottomRight, Color(PlayheadColor, 0.15f));
            else if (hovered && rowDragFrom < 0)
                drawList.AddRectFilled(top, bottomRight, Color(RowHoverBg));
            else if (i % 2 == 1)
                drawList.AddRectFilled(top, bottomRight, Color(RowAltBg));

            // Abilities you won't have at this level are shown faded
            var alpha = row.Learned ? 1f : 0.4f;
            var textX = top.X + 6 * scale;
            if (GameData.ActionIcon(row.ActionId) is { } iconId)
            {
                var icon = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrEmpty();
                var iconPos = top + new Vector2(4 * scale, (rowHeight - iconSize) / 2);
                drawList.AddImage(icon.Handle, iconPos, iconPos + new Vector2(iconSize, iconSize),
                    Vector2.Zero, Vector2.One, Color(Vector4.One, alpha));
                textX = iconPos.X + iconSize + 6 * scale;
            }

            var name = GameData.ActionName(row.ActionId) ?? "No ability picked";
            if (!row.Learned)
                name += $" (lv {AbilityRanks.LearnedLevel(row.ActionId)})";
            drawList.AddText(new Vector2(textX, top.Y + (rowHeight - ImGui.GetTextLineHeight()) / 2),
                Color(RulerText, alpha), name);
        }

        // While dragging a row: show where it will land, and move it when the mouse is released
        if (rowDragFrom >= 0 && rowDragFrom < rows.Count)
        {
            var mouseY = ImGui.GetMousePos().Y;
            var target = Math.Clamp((int)Math.Round((mouseY - rowsTop) / rowHeight), 0, rows.Count);
            var lineY = rowsTop + target * rowHeight;
            drawList.AddLine(new Vector2(origin.X, lineY), new Vector2(origin.X + labelWidth, lineY),
                Color(PlayheadColor), 2 * scale);
            ImGui.SetTooltip($"Move {GameData.ActionName(rows[rowDragFrom].ActionId) ?? "row"} here");

            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var moved = rows[rowDragFrom];
                rows.RemoveAt(rowDragFrom);
                if (target > rowDragFrom)
                    target--;
                rows.Insert(target, moved);

                preset.RowOrder = rows.Select(r => r.Family).ToList();
                dirty = true;
                rowDragFrom = -1;
            }
        }
        else
        {
            rowDragFrom = -1;
        }

        DrawRowMenu(preset, rows, ref dirty);
    }

    private void DrawRowMenu(Preset preset, List<Row> rows, ref bool dirty)
    {
        using var popup = ImRaii.Popup("RowMenu");
        if (!popup.Success)
            return;

        var index = rows.FindIndex(r => r.Family == menuRow);
        if (index < 0)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.TextDisabled(GameData.ActionName(rows[index].ActionId) ?? "No ability picked");
        ImGui.Separator();

        using (ImRaii.Disabled(preset.RowOrder.Count == 0))
        {
            if (ImGui.Selectable("Reset row order (shortest cooldown first)"))
            {
                preset.RowOrder.Clear();
                dirty = true;
            }
        }

        // Clearing a row deletes its reminders; the row itself stays
        var count = preset.EntriesIn(shownPhase).Count(e => FamilyOf(e) == menuRow);
        if (count == 0)
            return;

        var label = confirmRemoveRow
            ? $"Click again to delete all {count} reminder(s) in this row (this phase only)"
            : "Clear row in this phase...";
        if (ImGui.Button(label))
        {
            if (confirmRemoveRow)
            {
                preset.Entries.RemoveAll(e => FamilyOf(e) == menuRow && preset.PhaseIndexOf(e) == shownPhase);
                dirty = true;
                ImGui.CloseCurrentPopup();
            }
            else
            {
                confirmRemoveRow = true;
            }
        }
    }

    private bool DrawTrack(Preset preset, List<Row> rows, Layout layout, (int PhaseIndex, double Seconds)? playhead,
                           float pps, float headerHeight, float rulerHeight, float rowHeight, float canvasHeight,
                           BossArea boss, float scale)
    {
        var dirty = false;
        var config = plugin.Configuration;
        var editor = plugin.ReminderEditor;
        var io = ImGui.GetIO();
        var phases = preset.EnsurePhases();

        var origin = ImGui.GetCursorScreenPos();
        var width = (float)(layout.Total * pps);
        var rulerTop = origin.Y + headerHeight;

        // Screen x of a time inside a phase
        float X(int phase, double seconds) => origin.X + (float)((layout.Start[phase] + seconds) * pps);

        // Where to draw the boss guide line this frame, if anywhere
        float? guideX = null;

        ImGui.InvisibleButton("##canvas", new Vector2(Math.Max(width, 1), canvasHeight),
            ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        var hovered = ImGui.IsItemHovered();
        var activated = ImGui.IsItemActivated();
        trackHovered = hovered;

        var mouse = ImGui.GetMousePos();
        var drawList = ImGui.GetWindowDrawList();
        var bossTop = rulerTop + rulerHeight;
        var trackTop = bossTop + boss.Height;
        var bottom = origin.Y + canvasHeight;

        // Mouse wheel: Ctrl zooms around the mouse, Shift (or a sideways wheel) scrolls
        if (hovered)
        {
            if (io.KeyCtrl && io.MouseWheel != 0)
            {
                var timeAtMouse = (mouse.X - origin.X) / pps;
                var mouseInView = mouse.X - ImGui.GetWindowPos().X;
                zoom = Math.Clamp(zoom * MathF.Pow(1.2f, io.MouseWheel), MinPixelsPerSecond, MaxPixelsPerSecond);
                ImGui.SetScrollX(Math.Max(0, timeAtMouse * zoom * scale - mouseInView));
            }
            else if (io.KeyShift && io.MouseWheel != 0)
            {
                ImGui.SetScrollX(ImGui.GetScrollX() - io.MouseWheel * 60 * scale);
            }

            if (io.MouseWheelH != 0)
                ImGui.SetScrollX(ImGui.GetScrollX() - io.MouseWheelH * 60 * scale);
        }

        // Background, rows and grid
        drawList.AddRectFilled(origin, new Vector2(origin.X + width, trackTop), Color(RulerBg));
        drawList.AddRectFilled(new Vector2(origin.X, trackTop), new Vector2(origin.X + width, bottom), Color(TrackBg));
        for (var i = 1; i < rows.Count; i += 2)
        {
            var y = trackTop + i * rowHeight;
            drawList.AddRectFilled(new Vector2(origin.X, y), new Vector2(origin.X + width, y + rowHeight),
                Color(RowAltBg));
        }

        // Each phase: a header with its name, then a ruler that starts again at 0:00
        var labelStep = pps * 30 >= 70 * scale ? 30 : pps * 60 >= 70 * scale ? 60 : 120;
        var gridStep = pps * 10 >= 8 * scale ? 10 : 30;
        for (var p = 0; p < phases.Count; p++)
        {
            if (!layout.Visible[p])
                continue;
            var left = X(p, 0);
            var right = X(p, layout.Length[p]);

            var headerColor = p == shownPhase ? PhaseHeaderSelected : p % 2 == 0 ? PhaseHeaderA : PhaseHeaderB;
            drawList.AddRectFilled(new Vector2(left, origin.Y), new Vector2(right, rulerTop), Color(headerColor));
            drawList.PushClipRect(new Vector2(left, origin.Y), new Vector2(right, rulerTop), true);
            drawList.AddText(new Vector2(left + 6 * scale, origin.Y + (headerHeight - ImGui.GetTextLineHeight()) / 2),
                Color(RulerText), $"P{p + 1} · {phases[p].Name}");
            drawList.PopClipRect();

            if (boss.Height > 0)
                drawList.AddRectFilled(new Vector2(left, bossTop), new Vector2(right, trackTop), Color(BossSectionBg));

            for (var s = 0; s <= layout.Length[p]; s += gridStep)
            {
                var x = X(p, s);
                var major = s % 30 == 0;
                drawList.AddLine(new Vector2(x, bossTop), new Vector2(x, bottom), Color(major ? GridMajor : GridMinor));
                drawList.AddLine(new Vector2(x, bossTop - (major ? 8 : 4) * scale), new Vector2(x, bossTop),
                    Color(RulerText, 0.5f));
                if (s % labelStep == 0)
                    drawList.AddText(new Vector2(x + 4 * scale, rulerTop + 2 * scale), Color(RulerText),
                        TimeText.Format(s));
            }
        }

        // Boss abilities: a bar for the cast, and a marker where it hits
        (int Phase, BossCast Cast)? hoveredBoss = null;
        if (boss.Height > 0)
        {
            // The folded/unfolded strip
            drawList.AddLine(new Vector2(origin.X, bossTop + boss.HeaderHeight), new Vector2(origin.X + width, bossTop + boss.HeaderHeight),
                Color(GridMajor));

            for (var r = 0; r < boss.Rows && r < bossRows.Count; r++)
            {
                var y0 = bossTop + boss.HeaderHeight + r * boss.RowHeight + 3 * scale;
                var y1 = y0 + boss.RowHeight - 6 * scale;
                foreach (var (phase, cast) in bossRows[r].Casts)
                {
                    var (color, _) = BossHitKind(cast);
                    var xStart = X(phase, cast.TimeSeconds);
                    var xHit = X(phase, cast.HitSeconds);
                    if (xHit > xStart)
                        drawList.AddRectFilled(new Vector2(xStart, y0), new Vector2(xHit, y1), Color(color, 0.3f), 2 * scale);
                    drawList.AddRectFilled(new Vector2(xHit - 2 * scale, y0 - 1), new Vector2(xHit + 2 * scale, y1 + 1),
                        Color(color));

                    if (hovered && mouse.Y >= y0 && mouse.Y <= y1 &&
                        mouse.X >= Math.Min(xStart, xHit - 5 * scale) && mouse.X <= xHit + 5 * scale)
                        hoveredBoss = (phase, cast);
                }
            }

            // Collapsed: show every hit as a thin tick on the strip, so they're still visible
            if (boss.Rows == 0)
            {
                foreach (var row in bossRows)
                {
                    foreach (var (phase, cast) in row.Casts)
                    {
                        var x = X(phase, cast.HitSeconds);
                        drawList.AddLine(new Vector2(x, bossTop + 4 * scale), new Vector2(x, bossTop + boss.HeaderHeight - 4 * scale),
                            Color(BossHitKind(cast).Color, 0.8f), 1.5f * scale);
                    }
                }
            }
        }

        // Enrage: a red line where each phase's enrage hits (the phase can't last longer than this)
        for (var p = 0; p < phases.Count; p++)
        {
            var enrage = phases[p].EnrageSeconds;
            if (!layout.Visible[p] || enrage <= 0 || enrage > layout.Length[p] + 0.5)
                continue;
            var x = X(p, enrage);
            drawList.AddLine(new Vector2(x, origin.Y), new Vector2(x, bottom), Color(EnrageColor), 2f * scale);
            var label = "ENRAGE";
            var labelSize = ImGui.CalcTextSize(label);
            var labelPos = new Vector2(x - labelSize.X - 4 * scale, rulerTop + 2 * scale);
            drawList.AddRectFilled(labelPos - new Vector2(2 * scale, 0), labelPos + labelSize + new Vector2(2 * scale, 0),
                Color(EnrageColor, 0.85f), 2 * scale);
            drawList.AddText(labelPos, Color(new Vector4(1, 1, 1, 1)), label);

            if (hovered && Math.Abs(mouse.X - x) <= 4 * scale)
                ImGui.SetTooltip($"P{p + 1} enrage at {TimeText.Format(enrage)}\nThe phase can't last longer than this.");
        }

        // Dividers between phases
        for (var p = 1; p < phases.Count; p++)
        {
            if (!layout.HasDividerBefore(p))
                continue;
            var x = X(p, 0);
            var color = p == dividerDrag ? PlayheadColor : DividerColor;
            drawList.AddLine(new Vector2(x, origin.Y), new Vector2(x, bottom), Color(color), 2.5f * scale);
        }

        var phaseIds = phases.Select(ph => ph.Id).ToList();

        // Cooldown bars: striped area after each use where the ability is recharging
        // Only reminders of the phases being shown
        var shownEntries = preset.ShownEntries.Where(e => layout.Visible[preset.PhaseIndexOf(e)]).ToList();

        foreach (var entry in shownEntries)
        {
            var row = RowIndex(rows, entry);
            var info = row < 0 ? default : Cooldowns.Get(rows[row].ActionId);
            if (row < 0 || info.RecastSeconds < 1)
                continue;

            var rowTop = trackTop + row * rowHeight;
            // Abilities with charges get a thinner bar, since another charge may still be ready
            var barTop = info.MaxCharges > 1 ? rowTop + rowHeight * 0.65f : rowTop + 3 * scale;
            var min = new Vector2(X(preset.PhaseIndexOf(entry), entry.TimeSeconds), barTop);
            var max = new Vector2(min.X + (float)(info.RecastSeconds * pps), rowTop + rowHeight - 3 * scale);
            DrawStripes(drawList, min, max, scale);
        }

        // Reminders planned while their ability is still on cooldown (red), and ones that might be
        // if the phase before is pushed early (yellow)
        var conflicts = Cooldowns.AllConflicts(preset);
        var crossPhase = Cooldowns.CrossPhaseWarnings(preset);

        // Reminder blocks: warning (before), press line, linger (after)
        MitigationEntry? hoveredEntry = null;
        var bestDistance = float.MaxValue;
        foreach (var entry in shownEntries)
        {
            var row = RowIndex(rows, entry);
            if (row < 0)
                continue;

            var y0 = trackTop + row * rowHeight + 5 * scale;
            var y1 = trackTop + (row + 1) * rowHeight - 5 * scale;
            var xPress = X(preset.PhaseIndexOf(entry), entry.TimeSeconds);
            var xStart = xPress - config.DurationFor(entry) * pps;
            var xEnd = xPress + config.LingerFor(entry) * pps;
            var color = conflicts.ContainsKey(entry) ? ConflictRed : entry.Color ?? DefaultBlockColor;
            var rounding = 3 * scale;

            if (!conflicts.ContainsKey(entry) && crossPhase.ContainsKey(entry))
                drawList.AddRect(new Vector2(xStart - 2, y0 - 2), new Vector2(xEnd + 2, y1 + 2),
                    Color(CautionYellow), rounding, ImDrawFlags.None, 1.5f * scale);

            if (xPress > xStart)
                drawList.AddRectFilled(new Vector2(xStart, y0), new Vector2(xPress, y1), Color(color, 0.35f),
                    rounding, ImDrawFlags.RoundCornersLeft);
            if (xEnd > xPress)
                drawList.AddRectFilled(new Vector2(xPress, y0), new Vector2(xEnd, y1), Color(color, 0.14f),
                    rounding, ImDrawFlags.RoundCornersRight);
            drawList.AddRectFilled(new Vector2(xPress - 1.5f * scale, y0 - 2 * scale),
                new Vector2(xPress + 1.5f * scale, y1 + 2 * scale), Color(color));

            if (entry == editor.EditingEntry || entry == dragEntry)
                drawList.AddRect(new Vector2(xStart - 1, y0 - 1), new Vector2(xEnd + 1, y1 + 1),
                    Color(PlayheadColor), rounding, ImDrawFlags.None, 1.5f * scale);

            var hitLeft = Math.Min(xStart, xPress - 5 * scale);
            var hitRight = Math.Max(xEnd, xPress + 5 * scale);
            if (hovered && mouse.Y >= y0 && mouse.Y <= y1 && mouse.X >= hitLeft && mouse.X <= hitRight)
            {
                var distance = Math.Abs(mouse.X - xPress);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    hoveredEntry = entry;
                }
            }
        }

        // Where the mouse is: which phase, and how far into it
        var mouseContent = Math.Max(0, (mouse.X - origin.X) / pps);
        var mousePhase = layout.PhaseAt(mouseContent);
        var mouseTime = Math.Max(0, mouseContent - layout.Start[mousePhase]);
        var inHeader = mouse.Y < rulerTop;
        var inRuler = mouse.Y < bossTop;
        var inBoss = !inRuler && mouse.Y < trackTop;
        var rowUnderMouse = inRuler || inBoss ? -1 : (int)((mouse.Y - trackTop) / rowHeight);
        if (rowUnderMouse >= rows.Count)
            rowUnderMouse = -1;

        // A divider under the mouse (in the header or ruler), if any
        var dividerUnderMouse = -1;
        if (hovered && inRuler)
        {
            for (var p = 1; p < phases.Count; p++)
            {
                if (layout.HasDividerBefore(p) && Math.Abs(mouse.X - X(p, 0)) <= 5 * scale)
                    dividerUnderMouse = p;
            }
        }

        // Left mouse down: grab a divider, select a phase, preview from the ruler, or grab a block
        if (activated && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            if (dividerUnderMouse > 0)
            {
                dividerDrag = dividerUnderMouse;
            }
            else if (inHeader)
            {
                shownPhase = mousePhase;
                confirmDeletePhase = false;
            }
            else if (inRuler)
            {
                plugin.Preview.Play(preset, mousePhase, Snap(mouseTime, io.KeyShift));
            }
            else if (hoveredEntry != null)
            {
                dragEntry = hoveredEntry;
                dragStartTime = hoveredEntry.TimeSeconds;
                dragStartPhase = hoveredEntry.PhaseId;
                dragStartContent = layout.Start[preset.PhaseIndexOf(hoveredEntry)] + hoveredEntry.TimeSeconds;
                dragMouseStartX = mouse.X;
                dragMoved = false;
            }
        }

        // Dragging a divider: changes the planned length of the phase before it
        if (dividerDrag > 0)
        {
            var before = dividerDrag - 1;
            if (dividerDrag < phases.Count && ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var minimum = Math.Max(5, config.EndOf(preset, before));
                var wanted = Snap(mouseContent - layout.Start[before], io.KeyShift);
                phases[before].LengthSeconds = Math.Max(minimum, wanted);
                ShowTooltip($"P{before + 1} planned length: {TimeText.Format(phases[before].LengthSeconds)}",
                    wanted < minimum ? "Can't be shorter than its last reminder. Move reminders first." : null);
            }
            else
            {
                dividerDrag = -1;
                dirty = true;
            }
        }

        // Dragging a block left or right, possibly across a divider into another phase
        if (dragEntry != null)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var dx = mouse.X - dragMouseStartX;
                if (!dragMoved && Math.Abs(dx) >= DragThreshold * scale)
                    dragMoved = true;

                if (dragMoved)
                {
                    var content = Math.Max(0, dragStartContent + dx / pps);
                    var target = layout.PhaseAt(content);
                    dragEntry.PhaseId = phaseIds[target];
                    dragEntry.TimeSeconds = SnapToBossHit(preset, target,
                        Snap(Math.Max(0, content - layout.Start[target]), io.KeyShift), pps, scale, io.KeyShift);
                    if (snappedToBoss)
                        guideX = X(target, dragEntry.TimeSeconds);

                    var conflict = Cooldowns.Check(preset, dragEntry, dragEntry.TimeSeconds, dragEntry);
                    ShowTooltip($"P{target + 1} {TimeText.Format(dragEntry.TimeSeconds)}  (hold Shift to move freely)",
                        conflict == null ? null : Cooldowns.Describe(conflict.Value, dragEntry) +
                                                  "\nLet go here and it goes back where it was.");
                }
            }
            else
            {
                if (dragMoved)
                {
                    // Dropped where the ability would still be on cooldown: put it back
                    if (Cooldowns.Check(preset, dragEntry, dragEntry.TimeSeconds, dragEntry) != null)
                    {
                        dragEntry.TimeSeconds = dragStartTime;
                        dragEntry.PhaseId = dragStartPhase;
                    }

                    preset.Entries.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
                    dirty = true;
                }
                dragEntry = null;
            }
        }

        // What a new reminder in the row under the mouse would run into
        CooldownConflict? addConflict = null;
        var addTime = Snap(mouseTime, false);
        if (rowUnderMouse >= 0 && hoveredEntry == null && dragEntry == null)
        {
            addTime = SnapToBossHit(preset, mousePhase, addTime, pps, scale, io.KeyShift);
            if (snappedToBoss)
                guideX = X(mousePhase, addTime);
        }
        if (hovered && !inRuler && rowUnderMouse >= 0 && hoveredEntry == null && dragEntry == null)
        {
            var probe = new MitigationEntry
            {
                ActionId = rows[rowUnderMouse].ActionId,
                TimeSeconds = addTime,
                PhaseId = phaseIds[mousePhase],
            };
            addConflict = Cooldowns.Check(preset, probe, addTime, null);
        }

        // Double-click: edit a block, or add a reminder on an empty spot
        if (hovered && !inRuler && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            if (hoveredEntry != null)
                editor.Edit(preset, hoveredEntry);
            else if (rowUnderMouse >= 0 && addConflict == null)
                editor.New(preset, addTime, rows[rowUnderMouse].ActionId, phaseIds[mousePhase]);
        }
        else if (dragEntry == null && dividerDrag < 0 && hovered)
        {
            if (dividerUnderMouse > 0)
            {
                ImGui.SetTooltip($"Drag to change P{dividerUnderMouse}'s planned length");
            }
            else if (hoveredEntry != null)
            {
                ShowTooltip(Describe(hoveredEntry),
                    conflicts.TryGetValue(hoveredEntry, out var c) ? Cooldowns.Describe(c, hoveredEntry) : null,
                    crossPhase.TryGetValue(hoveredEntry, out var w) ? w : null);
            }
            else if (hoveredBoss is { } b)
            {
                var (_, kind) = BossHitKind(b.Cast);
                var cast = b.Cast.CastSeconds > 0
                    ? $"Cast starts P{b.Phase + 1} {TimeText.Format(b.Cast.TimeSeconds)} ({b.Cast.CastSeconds:0.#}s cast), "
                    : "";
                var damage = b.Cast.BiggestHit > 0 ? $"\nBiggest hit on one player: {b.Cast.BiggestHit:N0} (before mitigation)" : "";
                ImGui.SetTooltip($"{b.Cast.Name}\n{cast}hits at P{b.Phase + 1} {TimeText.Format(b.Cast.HitSeconds)}\n" +
                                 $"{kind}{damage}");
                guideX = X(b.Phase, b.Cast.HitSeconds);
            }
            else if (inBoss)
            {
                ImGui.SetTooltip("Boss abilities from FFLogs. Hover one to line it up with your mitigation.");
            }
            else if (inHeader)
            {
                ImGui.SetTooltip($"P{mousePhase + 1} · {phases[mousePhase].Name}\nClick to show its settings");
            }
            else if (inRuler)
            {
                ImGui.SetTooltip($"Click to preview from P{mousePhase + 1} {TimeText.Format(addTime)}");
            }
            else if (rowUnderMouse >= 0)
            {
                if (addConflict is { } conflict)
                    ShowTooltip($"Can't add a reminder at {TimeText.Format(addTime)}",
                        Cooldowns.Describe(conflict, conflict.Blocked));
                else
                    ImGui.SetTooltip($"Double-click to add a reminder at {TimeText.Format(addTime)}");
            }
        }

        // Right-click a block
        if (hovered && hoveredEntry != null && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            menuEntry = hoveredEntry;
            ImGui.OpenPopup("BlockMenu");
        }
        dirty |= DrawBlockMenu(preset);

        // Guide line: from a hovered boss hit (or a snap onto one) down through your mitigation rows
        if (guideX is { } gx)
        {
            for (var y = bossTop; y < bottom; y += 8 * scale)
                drawList.AddLine(new Vector2(gx, y), new Vector2(gx, Math.Min(y + 4 * scale, bottom)),
                    Color(BossRaidwide, 0.9f), 1.5f * scale);
        }

        // Playhead
        if (playhead is { } head && head.PhaseIndex < phases.Count && layout.Visible[head.PhaseIndex])
        {
            var now = head.Seconds;
            var x = X(head.PhaseIndex, now);
            drawList.AddLine(new Vector2(x, origin.Y), new Vector2(x, bottom), Color(PlayheadColor), 2 * scale);

            var label = TimeText.Format(Math.Floor(now));
            var size = ImGui.CalcTextSize(label);
            var boxMin = new Vector2(x - size.X / 2 - 4 * scale, origin.Y);
            var boxMax = new Vector2(x + size.X / 2 + 4 * scale, origin.Y + size.Y + 4 * scale);
            drawList.AddRectFilled(boxMin, boxMax, Color(new Vector4(0, 0, 0, 0.85f)), 3 * scale);
            drawList.AddText(boxMin + new Vector2(4 * scale, 2 * scale), Color(PlayheadColor), label);

            // Keep the playhead in view while it moves
            var paused = plugin.Preview.Preset == preset && plugin.Preview.IsPaused;
            if (!paused && dragEntry == null)
            {
                var viewLeft = ImGui.GetScrollX();
                var viewWidth = ImGui.GetWindowWidth();
                var contentX = x - origin.X;
                if (contentX < viewLeft || contentX > viewLeft + viewWidth - 40 * scale)
                    ImGui.SetScrollX(Math.Max(0, contentX - viewWidth * 0.2f));
            }
        }

        return dirty;
    }

    private bool DrawBlockMenu(Preset preset)
    {
        using var popup = ImRaii.Popup("BlockMenu");
        if (!popup.Success || menuEntry == null)
            return false;

        if (!preset.Entries.Contains(menuEntry))
        {
            ImGui.CloseCurrentPopup();
            return false;
        }

        ImGui.TextDisabled($"{DisplayName(menuEntry)} at {TimeText.Format(menuEntry.TimeSeconds)}");
        ImGui.Separator();

        if (ImGui.Selectable("Edit"))
            plugin.ReminderEditor.Edit(preset, menuEntry);

        if (ImGui.Selectable("Duplicate (next time it's ready)"))
        {
            var copy = menuEntry.Clone();
            copy.TimeSeconds = Cooldowns.NextFreeTime(preset, copy, menuEntry.TimeSeconds + 0.5);
            preset.Entries.Add(copy);
            preset.Entries.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
            return true;
        }

        if (ImGui.Selectable("Delete"))
        {
            preset.Entries.Remove(menuEntry);
            return true;
        }

        return false;
    }

    private bool DrawControls(Preset preset, float scale)
    {
        var dirty = false;

        // Play / Pause / Stop
        var preview = plugin.Preview;
        var mine = preview.Preset == preset;

        if (!mine || preview.IsPaused)
        {
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Play, PlayGreen))
            {
                if (mine)
                    preview.Resume();
                else
                    preview.Play(preset, shownPhase, 0);
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Play this phase (and the ones after it) through the overlay, without being in combat");
        }
        else
        {
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Pause))
                preview.Pause();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Pause");
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(!mine))
        {
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Stop))
                preview.Stop();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Stop");

        // Act out an early push: jump straight to the next phase
        ImGui.SameLine();
        var hasNext = mine && preview.PhaseIndex + 1 < preset.EnsurePhases().Count;
        using (ImRaii.Disabled(!hasNext))
        {
            if (ImGuiComponents.IconButton(FontAwesomeIcon.StepForward))
                preview.NextPhase();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Skip to the next phase (like pushing the boss early)");

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        if (mine)
            ImGui.Text($"Preview P{preview.PhaseIndex + 1} {TimeText.Format(Math.Floor(preview.Seconds))}" +
                       $"{(preview.IsPaused ? " (paused)" : "")}");
        else
            ImGui.TextDisabled("Click the time ruler to play from any point");

        // Zoom
        ImGui.SameLine(0, 20 * scale);
        if (ImGui.Button("Reset zoom"))
            zoom = DefaultPixelsPerSecond;
        ImGui.SameLine();
        ImGui.TextDisabled("Ctrl+wheel: zoom   Shift+wheel: scroll");

        // Boss ability options (only once something was imported)
        if (preset.BossCasts.Count > 0)
        {
            var config = plugin.Configuration;
            var showAll = config.ShowAllBossAbilities;
            if (ImGui.Checkbox("Show all boss abilities", ref showAll))
            {
                config.ShowAllBossAbilities = showAll;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Off: only abilities that did damage. On: also untargetable phases, adds, movement, etc.");

            ImGui.SameLine(0, 20 * scale);
            var snap = config.SnapToBossHits;
            if (ImGui.Checkbox("Snap reminders to boss hits", ref snap))
            {
                config.SnapToBossHits = snap;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Adding or dragging a reminder near a boss hit puts it exactly on the hit.\n" +
                                 "Hold Shift to place it freely.");

            ImGui.SameLine(0, 20 * scale);
            ImGui.TextDisabled("Colors:");
            ImGui.SameLine();
            ImGui.TextColored(BossRaidwide, "raidwide");
            ImGui.SameLine();
            ImGui.TextColored(BossTankbuster, "tankbuster/targeted");
            ImGui.SameLine();
            ImGui.TextColored(BossSpread, "several players");
            ImGui.SameLine();
            ImGui.TextColored(BossNoDamage, "no damage");
        }

        return dirty;
    }

    private string Describe(MitigationEntry entry)
    {
        var config = plugin.Configuration;
        var lines = new List<string>
        {
            $"{DisplayName(entry)}  at {TimeText.Format(entry.TimeSeconds)}",
            $"Warning {config.DurationFor(entry)}s before, linger {config.LingerFor(entry)}s after",
            Cooldowns.Summary(AbilityRanks.ForLevel(entry.ActionId, planningLevel))
        };

        var options = new List<string>();
        if (entry.ShowCountdown) options.Add("countdown");
        if (entry.PlaySound) options.Add($"sound <se.{entry.SoundId}>");
        if (entry.Glow) options.Add("glow");
        if (options.Count > 0)
            lines.Add(string.Join(", ", options));

        lines.Add("Drag to move, double-click to edit, right-click for more");
        return string.Join("\n", lines);
    }

    // A tooltip with an optional red warning and an optional yellow caution underneath
    private static void ShowTooltip(string text, string? warning, string? caution = null)
    {
        using var tooltip = ImRaii.Tooltip();
        ImGui.Text(text);
        if (warning != null)
            ImGui.TextColored(ConflictRed, warning);
        if (caution != null)
            ImGui.TextColored(CautionYellow, caution);
    }

    // Diagonal stripes, like a "not available" area
    private static void DrawStripes(ImDrawListPtr drawList, Vector2 min, Vector2 max, float scale)
    {
        drawList.AddRectFilled(min, max, Color(CooldownGray, 0.10f));
        drawList.PushClipRect(min, max, true);
        var height = max.Y - min.Y;
        for (var x = min.X - height; x < max.X; x += 7 * scale)
            drawList.AddLine(new Vector2(x, max.Y), new Vector2(x + height, min.Y), Color(CooldownGray, 0.22f), scale);
        drawList.PopClipRect();
    }

    private string DisplayName(MitigationEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.Text)
            ? entry.Text
            : GameData.ActionName(AbilityRanks.ForLevel(entry.ActionId, planningLevel)) ?? "No ability";

    // Half-second steps, or tenths when moving freely
    private static double Snap(double seconds, bool free) =>
        free ? Math.Round(seconds, 1) : Math.Round(seconds * 2) / 2;

    private static uint Color(Vector4 color, float alpha) =>
        ImGui.GetColorU32(new Vector4(color.X, color.Y, color.Z, color.W * alpha));

    private static uint Color(Vector4 color) => ImGui.GetColorU32(color);
}
