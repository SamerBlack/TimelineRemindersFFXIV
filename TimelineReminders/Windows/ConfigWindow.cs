using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;
using LAction = Lumina.Excel.Sheets.Action;

namespace TimelineReminders.Windows;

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
    private List<(uint Id, string Abbr)>? jobs;
    private string dutySearch = string.Empty;
    private bool showAllDuties;
    private uint newTerritoryId;
    private uint newDutyId;
    private string newFightName = string.Empty;
    private uint newJobId;

    public ConfigWindow(Plugin plugin) : base("Timeline Reminders###MitiReminderConfig")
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

    // The four tabs of the main window
    public enum MainTab { Timeline, Fflogs, Recordings, Config }

    private MainTab? requestedTab;

    // Open the window on a given tab
    public void ShowTab(MainTab tab)
    {
        IsOpen = true;
        requestedTab = tab;
    }

    private Preset? SelectedPreset =>
        selected >= 0 && selected < configuration.Presets.Count && IsVisible(configuration.Presets[selected])
            ? configuration.Presets[selected]
            : null;

    // Inside a duty only that duty's presets are listed; outside one, every preset is
    private static bool InInstance => Plugin.Condition[ConditionFlag.BoundByDuty];

    private static bool IsVisible(Preset p) => !InInstance || Duty.IsHere(p);

    // If the selected preset is hidden (e.g. you just entered a duty), switch to one that is shown
    private void KeepSelectionVisible()
    {
        if (selected >= 0 && selected < configuration.Presets.Count && IsVisible(configuration.Presets[selected]))
            return;

        var first = configuration.Presets.FindIndex(IsVisible);
        if (first >= 0)
        {
            selected = first;
            confirmDelete = false;
        }
    }

    // The job the player had last frame, to notice a job change
    private uint lastJobId;

    // Switched jobs: show the same fight's preset for the new job, if there is one.
    // (Testing presets are "Any job": they stay selected and show the new job's abilities.)
    private void FollowJobChange()
    {
        var player = Plugin.PlayerState;
        if (!player.IsLoaded || !player.ClassJob.IsValid)
            return;

        var job = player.ClassJob.RowId;
        if (job == lastJobId)
            return;
        lastJobId = job;
        if (SelectedPreset is not { } current || current.JobId == 0 || current.JobId == job)
            return;

        var match = configuration.Presets.FindIndex(p =>
            p.TerritoryId == current.TerritoryId && p.DutyId == current.DutyId && p.JobId == job && !p.Inactive);
        if (match >= 0)
        {
            selected = match;
            confirmDelete = false;
        }
    }

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;
        FollowJobChange();
        KeepSelectionVisible();

        using (var tabs = ImRaii.TabBar("##mainTabs"))
        {
            if (tabs.Success)
            {
                using (var tab = ImRaii.TabItem("Timeline", TabFlags(MainTab.Timeline)))
                {
                    if (tab.Success)
                        DrawTimelineTab(scale);
                }

                using (var tab = ImRaii.TabItem("Import from FFLogs", TabFlags(MainTab.Fflogs)))
                {
                    if (tab.Success)
                        plugin.FflogsImporter.Draw(SelectedPreset);
                }

                using (var tab = ImRaii.TabItem("Recordings", TabFlags(MainTab.Recordings)))
                {
                    if (tab.Success)
                        plugin.Recordings.Draw(SelectedPreset);
                }

                using (var tab = ImRaii.TabItem("Config", TabFlags(MainTab.Config)))
                {
                    if (tab.Success)
                        DrawConfigTab(scale);
                }
            }
        }
        requestedTab = null;

        if (dirty)
        {
            configuration.Save();
            dirty = false;
        }
    }

    // A tab that can also be selected from code (ShowTab)
    private ImGuiTabItemFlags TabFlags(MainTab tab) =>
        requestedTab == tab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;

    private void DrawTimelineTab(float scale)
    {
        DrawPresetSelector(scale);

        var active = plugin.GetActivePreset();
        ImGui.TextDisabled(active == null
            ? "Active now: none (no preset matches this zone and job)"
            : $"Active now: {PresetLabel(active)}");

        if (SelectedPreset is { } preset)
        {
            ImGui.Separator();
            DrawPresetEditor(preset, scale);
        }
        else
        {
            ImGui.TextDisabled(InInstance
                ? "No presets for this duty yet. Click New preset to create one."
                : "No preset selected. Click New preset to create one.");
        }

        DrawNewPresetPopup(scale);
    }

    private void DrawConfigTab(float scale)
    {
        ImGui.TextDisabled("Window");
        var movable = configuration.IsConfigWindowMovable;
        if (ImGui.Checkbox("Movable window", ref movable))
        {
            configuration.IsConfigWindowMovable = movable;
            dirty = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        DrawOverlaySettings(scale);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextDisabled("Defaults for reminders that don't set their own");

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
    }

    // How the reminder overlay looks. "Show sample reminders" puts made-up reminders on screen,
    // so every change can be seen right away.
    private void DrawOverlaySettings(float scale)
    {
        ImGui.TextDisabled("Overlay");

        var unlocked = plugin.OverlayUnlocked;
        if (ImGui.Checkbox("Unlock overlay (drag it where you want it)", ref unlocked))
            plugin.OverlayUnlocked = unlocked;

        var samples = plugin.OverlaySamples;
        if (ImGui.Checkbox("Show sample reminders", ref samples))
            plugin.OverlaySamples = samples;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Puts three made-up reminders on screen so you can see each change below.\n" +
                             "Turns off when this window closes.");

        var labelWidth = 150 * scale;

        void Label(string text)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.Text(text);
            ImGui.SameLine(labelWidth);
            ImGui.SetNextItemWidth(200 * scale);
        }

        var textSize = (int)Math.Round(configuration.OverlayTextScale * 100);
        Label("Text size");
        if (ImGui.SliderInt("##overlayText", ref textSize, 50, 300, "%d%%"))
        {
            configuration.OverlayTextScale = textSize / 100f;
            dirty = true;
        }

        var showIcons = configuration.OverlayShowIcons;
        if (ImGui.Checkbox("Show ability icons", ref showIcons))
        {
            configuration.OverlayShowIcons = showIcons;
            dirty = true;
        }
        if (configuration.OverlayShowIcons)
        {
            var iconSize = configuration.OverlayIconSize;
            Label("Icon size");
            if (ImGui.SliderInt("##overlayIcon", ref iconSize, 16, 96, "%d px"))
            {
                configuration.OverlayIconSize = iconSize;
                dirty = true;
            }
        }

        var maxShown = configuration.OverlayMaxShown;
        Label("Reminders at once");
        if (ImGui.SliderInt("##overlayMax", ref maxShown, 1, 10))
        {
            configuration.OverlayMaxShown = maxShown;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("1 = only the next reminder. Soonest reminders are shown first.");

        Label("Layout");
        var horizontal = configuration.OverlayHorizontal;
        if (ImGui.RadioButton("List", !horizontal))
        {
            configuration.OverlayHorizontal = false;
            dirty = true;
        }
        ImGui.SameLine();
        if (ImGui.RadioButton("Side by side", horizontal))
        {
            configuration.OverlayHorizontal = true;
            dirty = true;
        }

        var background = (int)Math.Round(configuration.OverlayBackground * 100);
        Label("Background");
        if (ImGui.SliderInt("##overlayBg", ref background, 0, 100, "%d%%"))
        {
            configuration.OverlayBackground = background / 100f;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("0% = no background, 100% = solid");

        var clock = configuration.OverlayShowClock;
        if (ImGui.Checkbox("Show the fight clock", ref clock))
        {
            configuration.OverlayShowClock = clock;
            dirty = true;
        }

        var hide = configuration.OverlayHideWhenEmpty;
        if (ImGui.Checkbox("Hide the overlay when nothing is coming up", ref hide))
        {
            configuration.OverlayHideWhenEmpty = hide;
            dirty = true;
        }

        if (ImGui.SmallButton("Reset overlay look"))
        {
            configuration.OverlayTextScale = 1f;
            configuration.OverlayIconSize = 32;
            configuration.OverlayShowIcons = true;
            configuration.OverlayMaxShown = 5;
            configuration.OverlayHorizontal = false;
            configuration.OverlayBackground = 0.6f;
            configuration.OverlayShowClock = true;
            configuration.OverlayHideWhenEmpty = false;
            dirty = true;
        }
    }

    // Closing the window also clears the sample reminders
    public override void OnClose() => plugin.OverlaySamples = false;

    private void DrawPresetSelector(float scale)
    {
        var preview = SelectedPreset is { } current
            ? PresetLabel(current)
            : InInstance ? "No presets for this duty" : "No presets";

        ImGui.SetNextItemWidth(340 * scale);
        using (var combo = ImRaii.Combo("##presetCombo", preview))
        {
            if (combo.Success)
            {
                for (var i = 0; i < configuration.Presets.Count; i++)
                {
                    if (!IsVisible(configuration.Presets[i]))
                        continue;

                    if (ImGui.Selectable($"{PresetLabel(configuration.Presets[i])}##preset{i}", i == selected))
                    {
                        selected = i;
                        confirmDelete = false;
                    }
                }
            }
        }

        if (InInstance)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("(?)");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("You're in a duty, so only this duty's presets are listed.\nLeave the duty to see all of them.");
        }

        ImGui.SameLine();
        if (ImGui.Button("New preset"))
        {
            dutySearch = string.Empty;
            newTerritoryId = 0;
            newDutyId = 0;
            newFightName = string.Empty;
            if (InInstance)
                PickCurrentZone(); // in a duty, a new preset is for this duty by default
            newJobId = Plugin.PlayerState.IsLoaded && Plugin.PlayerState.ClassJob.IsValid
                ? Plugin.PlayerState.ClassJob.RowId
                : 0;
            ImGui.OpenPopup("NewPreset");
        }

        ImGui.SameLine();
        if (ImGui.Button("Premade plan"))
        {
            var playerJob = Plugin.PlayerState.IsLoaded && Plugin.PlayerState.ClassJob.IsValid
                ? Plugin.PlayerState.ClassJob.Value.Abbreviation.ToString()
                : "WAR";
            premadeJob = playerJob;
            premadeSlot = PremadePlans.SlotsFor(playerJob).Select(s => s.Key).FirstOrDefault() ?? "T1";
            if (!PremadePlans.JobsFor(premadeSlot).Contains(premadeJob))
                premadeJob = PremadePlans.JobsFor(premadeSlot)[0];
            premadeConfirm = false;
            premadeStatus = string.Empty;
            premadeMainTank = premadeSlot != "T2";
            ImGui.OpenPopup("PremadePlan");
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Start from a mitigation plan that comes with the plugin (e.g. FRU - FMBG)");
        DrawPremadePopup(scale);
    }

    // "Premade plan" popup: pick a plan, your slot and job, and get a ready-made preset
    private int premadeIndex;
    private string premadeSlot = "T1";
    private string premadeJob = "WAR";
    private bool premadeConfirm;
    private string premadeStatus = string.Empty;
    private string premadeCoTank = string.Empty;
    private bool premadeMainTank = true;
    private bool premadeAltInvuln;
    private bool premadeSevenOne;

    private void DrawPremadePopup(float scale)
    {
        using var popup = ImRaii.Popup("PremadePlan");
        if (!popup.Success)
            return;

        var plans = PremadePlans.All();
        if (plans.Count == 0)
        {
            ImGui.TextDisabled("No premade plans found.");
            return;
        }
        premadeIndex = Math.Clamp(premadeIndex, 0, plans.Count - 1);

        void Label(string text)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.Text(text);
            ImGui.SameLine(90 * scale);
            ImGui.SetNextItemWidth(220 * scale);
        }

        Label("Plan");
        using (var combo = ImRaii.Combo("##premadePlan", plans[premadeIndex].Name))
        {
            if (combo.Success)
            {
                for (var i = 0; i < plans.Count; i++)
                {
                    if (ImGui.Selectable($"{plans[i].Name}##plan{i}", i == premadeIndex))
                    {
                        premadeIndex = i;
                        premadeConfirm = false;
                    }
                }
            }
        }

        // Only the slots this plan has (e.g. "Second caster" only where the sheet has that column)
        var planSlots = PremadePlans.SlotsIn(plans[premadeIndex]).ToList();
        if (planSlots.Count > 0 && planSlots.All(s => s.Key != premadeSlot))
        {
            premadeSlot = planSlots[0].Key;
            if (!PremadePlans.JobsFor(premadeSlot).Contains(premadeJob))
                premadeJob = PremadePlans.JobsFor(premadeSlot)[0];
        }

        Label("Your slot");
        var slotLabel = PremadePlans.Slots.FirstOrDefault(s => s.Key == premadeSlot).Label ?? premadeSlot;
        using (var combo = ImRaii.Combo("##premadeSlot", slotLabel))
        {
            if (combo.Success)
            {
                foreach (var (key, label) in planSlots)
                {
                    if (ImGui.Selectable(label, key == premadeSlot))
                    {
                        premadeSlot = key;
                        premadeMainTank = key != "T2";   // Tank 1 usually main tanks
                        if (!PremadePlans.JobsFor(key).Contains(premadeJob))
                            premadeJob = PremadePlans.JobsFor(key)[0];
                        premadeConfirm = false;
                    }
                }
            }
        }

        Label("Your job");
        using (var combo = ImRaii.Combo("##premadeJob", premadeJob))
        {
            if (combo.Success)
            {
                foreach (var abbr in PremadePlans.JobsFor(premadeSlot))
                {
                    if (ImGui.Selectable(abbr, abbr == premadeJob))
                    {
                        premadeJob = abbr;
                        premadeConfirm = false;
                    }
                }
            }
        }

        var plan = plans[premadeIndex];

        // Tanks: personal cooldowns depend on the co-tank's job and who's main tank
        PremadePlans.TankChoice? tankChoice = null;
        var isTank = premadeSlot is "T1" or "T2";
        var coTanks = isTank ? PremadePlans.CoTanksFor(plan, premadeJob).ToList() : new List<string>();
        if (coTanks.Count > 0)
        {
            if (!coTanks.Contains(premadeCoTank))
                premadeCoTank = coTanks[0];

            Label("Co-tank");
            using (var combo = ImRaii.Combo("##premadeCoTank", premadeCoTank))
            {
                if (combo.Success)
                {
                    foreach (var abbr in coTanks)
                    {
                        if (ImGui.Selectable(abbr, abbr == premadeCoTank))
                            premadeCoTank = abbr;
                    }
                }
            }

            // Only for plans whose tank sheets split main and off tank, and only the options they have
            if (plan.TankRoles)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.Text("You are");
                ImGui.SameLine(90 * scale);
                if (ImGui.RadioButton("Main tank", premadeMainTank))
                    premadeMainTank = true;
                ImGui.SameLine();
                if (ImGui.RadioButton("Off tank", !premadeMainTank))
                    premadeMainTank = false;
            }

            if (PremadePlans.HasOption(plan, "alt"))
            {
                ImGui.Checkbox("P1: alternative invulns", ref premadeAltInvuln);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("The sheet's other P1 plan: the invulns go on the other Powder Mark Trail");
            }
            if (PremadePlans.HasOption(plan, "71"))
            {
                ImGui.Checkbox("P4: 7/1 Akh Morn", ref premadeSevenOne);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Adds the mits for 7/1 Akh Morn (the sheet's first choice for each tank).\n" +
                                     "Discuss with your co-tank who takes which one.");
            }

            tankChoice = new PremadePlans.TankChoice(premadeCoTank, premadeMainTank, premadeAltInvuln, premadeSevenOne);
        }
        else if (isTank)
        {
            ImGui.TextDisabled("This plan has no personal cooldowns for this tank.");
        }

        var (dutyId, territoryId, dutyName) = PremadePlans.DutyOf(plan);
        var jobId = GetJobs().FirstOrDefault(j => j.Abbr == premadeJob).Id;
        var existing = configuration.Presets.FindIndex(p => p.DutyId == dutyId && p.TerritoryId == territoryId && p.JobId == jobId && !p.Inactive);

        ImGui.Spacing();
        if (dutyId == 0)
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), $"Couldn't find the duty \"{plan.DutyName}\" in the game data.");
            return;
        }
        ImGui.TextDisabled($"{dutyName} - {premadeJob}");
        if (existing >= 0)
            ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f),
                "You already have a preset for this fight and job.\nUsing the plan replaces its phases, boss abilities and reminders.");

        var buttonText = existing < 0 ? "Create preset" : premadeConfirm ? "Click again to replace it" : "Replace my preset";
        if (ImGui.Button(buttonText))
        {
            if (existing >= 0 && !premadeConfirm)
            {
                premadeConfirm = true;
            }
            else
            {
                Preset preset;
                if (existing >= 0)
                {
                    preset = configuration.Presets[existing];
                }
                else
                {
                    preset = new Preset { TerritoryId = territoryId, DutyId = dutyId, JobId = jobId, FightName = dutyName };
                    configuration.Presets.Add(preset);
                    existing = configuration.Presets.Count - 1;
                }

                var count = PremadePlans.Apply(plan, preset, premadeSlot, premadeJob, tankChoice);
                selected = existing;
                confirmDelete = false;
                premadeConfirm = false;
                dirty = true;
                premadeStatus = $"Made {count} reminders for {slotLabel} ({premadeJob}).";
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
    }

    // Rename the preset, copy it, and choose whether it's the one used in fights
    private void DrawNameAndCopy(Preset preset, float scale)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.Text("Name");
        ImGui.SameLine();
        var name = preset.FightName;
        ImGui.SetNextItemWidth(300 * scale);
        if (ImGui.InputText("##presetName", ref name, 80))
        {
            preset.FightName = name;
            dirty = true;
        }

        ImGui.SameLine();
        if (ImGui.Button("Make a copy"))
        {
            var copy = preset.Copy();
            copy.FightName = $"{preset.FightName} (copy)";
            copy.Inactive = true;   // the original stays the one used in fights
            configuration.Presets.Insert(selected + 1, copy);
            selected++;
            confirmDelete = false;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Copies everything: phases, triggers, reminders and boss abilities.\n" +
                             "Edit the copy freely; the original stays the one used in fights.");

        // Several presets for the same fight and job: pick the one the fight uses
        var siblings = configuration.Presets.Where(p => p != preset && SameSlot(p, preset)).ToList();
        if (siblings.Count > 0 || preset.Inactive)
        {
            ImGui.SameLine();
            var used = !preset.Inactive;
            if (ImGui.Checkbox("Use in fights", ref used))
            {
                preset.Inactive = !used;
                if (used)
                    foreach (var other in siblings)
                        other.Inactive = true;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("You have more than one preset for this fight and job.\n" +
                                 "Only the one ticked here gives reminders in the fight.");
        }
    }

    // Same fight and job (so only one of them can be used in fights)
    private static bool SameSlot(Preset a, Preset b) =>
        a.TerritoryId == b.TerritoryId && a.DutyId == b.DutyId && a.JobId == b.JobId;

    private void DrawPresetEditor(Preset preset, float scale)
    {
        // (The timeline offset is now set per phase, on the Timeline tab.)

        DrawNameAndCopy(preset, scale);
        DrawDutyChoice(preset, scale);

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

        // Where the boss abilities came from (imports happen on the "Import from FFLogs" tab)
        if (preset.FflogsSource.Length > 0)
            ImGui.TextDisabled($"Boss abilities from FFLogs log {preset.FflogsSource}");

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

    // An older preset whose zone is shared by several duties (e.g. Normal and Savage) doesn't know
    // which one it's for yet; let the player pick, so each difficulty can have its own plan
    private void DrawDutyChoice(Preset preset, float scale)
    {
        if (preset.TerritoryId == 0 || preset.DutyId != 0)
            return;

        var choices = Duty.All.Where(d => d.TerritoryId == preset.TerritoryId).ToList();
        if (choices.Count < 2)
            return;

        ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), "Which duty is this plan for?");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(320 * scale);
        using (var combo = ImRaii.Combo("##dutyChoice", "Any duty in this zone"))
        {
            if (combo.Success)
            {
                foreach (var d in choices)
                {
                    if (ImGui.Selectable($"{d.Name}##dutyChoice{d.DutyId}"))
                    {
                        preset.DutyId = d.DutyId;
                        preset.FightName = d.Name;
                        dirty = true;
                    }
                }
            }
        }
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("These duties share the same zone. Until you pick one,\nthis plan is used in all of them.");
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
        var ordered = preset.ShownEntries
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
                    newDutyId = 0;
                    newFightName = "Any zone (testing)";
                }

                if (ImGui.Selectable("Use the zone I'm standing in now"))
                    PickCurrentZone();

                ImGui.Separator();

                var rowIndex = 0;
                var shown = 0;
                foreach (var (dutyId, territoryId, name, highEnd) in Duty.All)
                {
                    rowIndex++;
                    if (!showAllDuties && !highEnd)
                        continue;
                    if (dutySearch.Length >= 2 &&
                        !name.Contains(dutySearch, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (ImGui.Selectable($"{name}##duty{rowIndex}", newDutyId == dutyId))
                    {
                        newTerritoryId = territoryId;
                        newDutyId = dutyId;
                        newFightName = name;
                    }

                    if (++shown >= 150)
                        break;
                }
            }
        }

        // A testing preset is always "Any job": it shows the abilities of whatever job you're on
        var testing = newTerritoryId == 0 && newFightName.Length > 0;
        if (testing)
            newJobId = 0;

        ImGui.Text("Job");
        ImGui.SetNextItemWidth(160 * scale);
        using (ImRaii.Disabled(testing))
        using (var combo = ImRaii.Combo("##newJob", testing ? "Any job (follows your job)" : JobAbbr(newJobId)))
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
                    p.TerritoryId == newTerritoryId && p.DutyId == newDutyId && p.JobId == newJobId);

                if (existing >= 0)
                {
                    selected = existing;
                }
                else
                {
                    configuration.Presets.Add(new Preset
                    {
                        TerritoryId = newTerritoryId,
                        DutyId = newDutyId,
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

    // Fill the new-preset fight with the zone the player is in (the duty's name if it is one)
    private void PickCurrentZone()
    {
        var territory = Plugin.ClientState.TerritoryType;
        newTerritoryId = territory;

        // In a duty: use the duty's own name (e.g. "... (Savage)"), not the zone's
        newDutyId = Duty.CurrentId;
        if (Duty.NameOf(newDutyId) is { } dutyName)
        {
            newFightName = dutyName;
            return;
        }
        newDutyId = 0;

        var sheet = Plugin.DataManager.GetExcelSheet<TerritoryType>();
        newFightName = sheet.TryGetRow(territory, out var row)
            ? row.PlaceName.Value.Name.ToString()
            : $"Zone {territory}";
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
        return p.Inactive ? $"{fight} - {JobAbbr(p.JobId)} (not used)" : $"{fight} - {JobAbbr(p.JobId)}";
    }
}
