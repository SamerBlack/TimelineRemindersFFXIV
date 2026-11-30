using Dalamud.Game.Command;
using Dalamud.Game.DutyState;
using Dalamud.IoC;
using Dalamud.Plugin;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using TimelineReminders.Windows;

namespace TimelineReminders;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IDutyState DutyState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/tr";

    public Configuration Configuration { get; init; }

    // The settings, for code that has no Plugin at hand
    internal static Configuration Config { get; private set; } = null!;
    public CombatTimer Timer { get; } = new();
    public PreviewPlayer Preview { get; } = new();
    private readonly TriggerWatcher triggerWatcher = new();
    public FightRecorder Recorder { get; }
    public FflogsClient Fflogs { get; }

    // While true the overlay always shows and can be dragged. Not saved, so it starts locked.
    public bool OverlayUnlocked { get; set; }

    // While true the overlay shows sample reminders, for tuning its look. Not saved.
    public bool OverlaySamples { get; set; }

    public readonly WindowSystem WindowSystem = new("TimelineReminders");
    private ConfigWindow ConfigWindow { get; init; }
    private ReminderWindow ReminderWindow { get; init; }
    public ReminderEditorWindow ReminderEditor { get; init; }
    // Contents of the main window's "Recordings" and "Import from FFLogs" tabs
    public RecordingsTab Recordings { get; init; }
    public FflogsTab FflogsImporter { get; init; }

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config = Configuration;

        // Testing ("any zone") presets follow whatever job you're on. Older ones were made per job:
        // make them "Any job", and fold extra copies into the first one (their reminders kept).
        var testing = Configuration.Presets.Where(p => p.TerritoryId == 0).ToList();
        foreach (var extra in testing.Skip(1))
        {
            testing[0].Entries.AddRange(extra.Entries);
            Configuration.Presets.Remove(extra);
        }
        if (testing.Count > 0)
            testing[0].JobId = 0;

        foreach (var preset in Configuration.Presets)
        {
            // Undo the doubled reminders older versions saved (see Preset.ShownEntries)
            var removed = BossCast.RemoveDuplicates(preset);
            if (removed > 0)
                Log.Information($"Removed {removed} duplicate reminders from \"{preset.FightName}\"");

            // Presets made before duties were tracked: if only one duty uses the zone, it's that one,
            // and it gets the duty's name instead of the zone's. (Zones shared by several duties,
            // like Normal and Savage, stay as "any duty here" until you pick the duty yourself.)
            if (preset.TerritoryId != 0 && preset.DutyId == 0)
            {
                var duty = Duty.OnlyDutyIn(preset.TerritoryId);
                if (Duty.NameOf(duty) is { } name)
                {
                    preset.DutyId = duty;
                    preset.FightName = name;
                }
            }
        }
        Configuration.Save();

        ConfigWindow = new ConfigWindow(this);
        ReminderWindow = new ReminderWindow(this);
        ReminderEditor = new ReminderEditorWindow(this);
        Recorder = new FightRecorder(this);
        Fflogs = new FflogsClient(Configuration);
        Recordings = new RecordingsTab(this);
        FflogsImporter = new FflogsTab(this);

        WindowSystem.AddWindow(ConfigWindow);
        WindowSystem.AddWindow(ReminderWindow);
        WindowSystem.AddWindow(ReminderEditor);

        // The overlay is always "open"; it decides for itself when to draw
        ReminderWindow.IsOpen = true;

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Opens the Timeline Reminders window. '/tr start' or 'stop' tests the timer. " +
                          "'/tr phase 2' jumps to phase 2, '/tr next' to the next phase."
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        Framework.Update += OnFrameworkUpdate;

        // Timeline resets: whole party wiped, duty cleared, or left the zone
        DutyState.DutyWiped += OnDutyWiped;
        DutyState.DutyCompleted += OnDutyCompleted;
        ClientState.TerritoryChanged += OnTerritoryChanged;

        Log.Information($"{PluginInterface.Manifest.Name} loaded");
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        DutyState.DutyWiped -= OnDutyWiped;
        DutyState.DutyCompleted -= OnDutyCompleted;
        ClientState.TerritoryChanged -= OnTerritoryChanged;

        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;

        WindowSystem.RemoveAllWindows();

        ConfigWindow.Dispose();
        ReminderWindow.Dispose();
        ReminderEditor.Dispose();
        Fflogs.Dispose();

        CommandManager.RemoveHandler(CommandName);
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        Timer.Update(Condition);
        triggerWatcher.Update(this);

        if (Preview.IsActive)
        {
            var preset = Preview.Preset!;
            // A real pull always wins over the preview
            if (Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat] ||
                !Configuration.Presets.Contains(preset))
            {
                Preview.Stop();
            }
            else if (Preview.Seconds > System.Math.Max(Configuration.PhaseLength(preset, Preview.PhaseIndex),
                                                       Preview.StartedAt + 30))
            {
                // End of this phase's planned length: on to the next one, or stop after the last
                if (!Preview.NextPhase())
                    Preview.Stop();
            }
        }
    }

    // What the overlay shows right now: the preview if one is playing, otherwise the real fight.
    // Seconds count from the start of the current phase.
    public (Preset Preset, int PhaseIndex, double Seconds, bool IsPreview)? GetOverlayState()
    {
        if (Preview.IsActive)
            return (Preview.Preset!, Preview.PhaseIndex, Preview.Seconds, true);

        if (Timer.IsRunning && GetActivePreset() is { } preset)
        {
            var phases = preset.EnsurePhases();
            var index = System.Math.Clamp(Timer.PhaseIndex, 0, phases.Count - 1);
            return (preset, index, Timer.PhaseSeconds + phases[index].OffsetSeconds, false);
        }

        return null;
    }

    // Where the playhead sits on this preset's timeline (phase and seconds), or null if it isn't playing
    public (int PhaseIndex, double Seconds)? GetPlayhead(Preset preset)
    {
        var state = GetOverlayState();
        return state != null && state.Value.Preset == preset
            ? (state.Value.PhaseIndex, state.Value.Seconds)
            : null;
    }

    // /tr phase N (1-based) and /tr next.
    // Works on the preview if one is playing, otherwise on the real fight (starting the timer if needed).
    private void JumpToPhase(int index, bool relative)
    {
        if (Preview.IsActive)
        {
            var phases = Preview.Preset!.EnsurePhases();
            var target = relative ? Preview.PhaseIndex + 1 : index;
            if (target >= 0 && target < phases.Count)
                Preview.Play(Preview.Preset!, target, 0);
            return;
        }

        if (!Timer.IsRunning)
            Timer.StartManual();

        var preset = GetActivePreset();
        var count = preset?.EnsurePhases().Count ?? 1;
        var next = relative ? Timer.PhaseIndex + 1 : index;
        if (next >= 0 && next < count)
            Timer.StartPhase(next);
    }

    private void OnDutyWiped(IDutyStateEventArgs args)
    {
        Log.Debug("Party wiped, resetting the timeline");
        Timer.Reset();
    }

    private void OnDutyCompleted(IDutyStateEventArgs args)
    {
        Log.Debug("Duty completed, resetting the timeline");
        Timer.Reset();
    }

    private void OnTerritoryChanged(uint territoryId)
    {
        Timer.Reset();
    }

    private void OnCommand(string command, string args)
    {
        var parts = args.Trim().ToLowerInvariant().Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        switch (parts.Length > 0 ? parts[0] : string.Empty)
        {
            case "start":
                Timer.StartManual();
                break;
            case "stop":
                Timer.Reset();
                Preview.Stop();
                break;
            case "next":
                JumpToPhase(0, relative: true);
                break;
            case "phase" when parts.Length > 1 && int.TryParse(parts[1], out var number):
                JumpToPhase(number - 1, relative: false);
                break;
            default:
                ConfigWindow.Toggle();
                break;
        }
    }

    // Picks the preset that matches the current zone and job.
    // An exact zone and job match wins over "any zone" or "any job".
    public Preset? GetActivePreset()
    {
        if (!PlayerState.IsLoaded || !PlayerState.ClassJob.IsValid)
            return null;

        var job = PlayerState.ClassJob.RowId;
        var duty = Duty.CurrentId;

        Preset? best = null;
        var bestScore = -1;
        foreach (var p in Configuration.Presets)
        {
            // Copies kept aside aren't used in fights
            if (p.Inactive) continue;

            // Same zone and same duty (so Savage and Normal plans stay apart)
            var zoneExact = Duty.IsHere(p);
            if (p.TerritoryId != 0 && !zoneExact) continue;

            var jobExact = p.JobId == job;
            if (p.JobId != 0 && !jobExact) continue;

            // A preset made for this exact duty beats an older one that only knows the zone
            var dutyExact = zoneExact && p.DutyId != 0 && p.DutyId == duty;
            var score = (dutyExact ? 4 : 0) + (zoneExact ? 2 : 0) + (jobExact ? 1 : 0);
            if (score > bestScore)
            {
                best = p;
                bestScore = score;
            }
        }

        return best;
    }

    public void ToggleConfigUi() => ConfigWindow.Toggle();

    // Opens the main window on one of its tabs
    public void ShowTab(ConfigWindow.MainTab tab) => ConfigWindow.ShowTab(tab);
    // The plugin has one main window: the timeline/settings window
    public void ToggleMainUi() => ConfigWindow.Toggle();
}
