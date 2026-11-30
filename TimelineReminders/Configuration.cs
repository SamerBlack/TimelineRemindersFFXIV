using Dalamud.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace TimelineReminders;

[Serializable]
public class MitigationEntry
{
    // When to use it, in seconds from the start of the fight (tenths allowed, e.g. 27.1)
    public double TimeSeconds { get; set; }

    // Game action ID (from the Action sheet) of the mitigation ability
    public uint ActionId { get; set; }

    // Custom text shown instead of the ability name. Empty = ability name
    public string Text { get; set; } = string.Empty;

    // "Warning" in the UI: seconds of countdown before the time. null = use the default
    public int? DurationSeconds { get; set; }

    // Seconds the reminder stays after the time. null = use the default
    public int? LingerSeconds { get; set; }

    // Text color. null = yellow while counting down, green at the time
    public Vector4? Color { get; set; }

    // Show "in 5s" while counting down
    public bool ShowCountdown { get; set; } = true;

    // Play a game sound effect (same as <se.1> to <se.16>) when the reminder appears
    public bool PlaySound { get; set; }
    public int SoundId { get; set; } = 1;

    // Pulse the reminder when it's time to press
    public bool Glow { get; set; }

    // A separate copy, used by the editor so changes only apply when saved
    public MitigationEntry Clone() => (MitigationEntry)MemberwiseClone();

    // The phase this reminder belongs to. TimeSeconds counts from that phase's start.
    // Empty (or a deleted phase) = the first phase.
    public Guid PhaseId { get; set; }
}

public enum TriggerKind
{
    Pull,               // the first phase: starts when combat starts
    Manual,             // only /tr phase N or /tr next
    EnemyAppears,       // an enemy becomes targetable for the first time this pull
    EnemyTargetable,    // an enemy becomes targetable for the Nth time
    EnemyUntargetable,  // an enemy becomes untargetable for the Nth time
    EnemyCasts,         // an enemy starts casting an ability
    EnemyHpBelow,       // an enemy's HP drops below a percentage
}

// What starts a phase. Enemies and abilities are stored by their game IDs so any game language works.
[Serializable]
public class PhaseTrigger
{
    public TriggerKind Kind { get; set; } = TriggerKind.Manual;

    public uint EnemyNameId { get; set; }
    public string EnemyName { get; set; } = string.Empty;

    public uint ActionId { get; set; }
    public string ActionName { get; set; } = string.Empty;

    // For "Nth time" triggers
    public int Occurrence { get; set; } = 1;

    public float HpPercent { get; set; } = 50;

    // Set by an FFLogs import (a later import may replace it). Changing it yourself clears this.
    public bool FromImport { get; set; }
}

// One boss ability use from a log: when its cast starts (phase-relative) and how it hit
[Serializable]
public class BossCast
{
    public Guid PhaseId { get; set; }
    public double TimeSeconds { get; set; }      // cast bar starts (or the hit, for instant abilities)
    public double CastSeconds { get; set; }      // 0 = instant
    public uint ActionId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int PlayersHit { get; set; }          // 0 = didn't hit anyone (or unknown)
    public double BiggestHit { get; set; }       // largest unmitigated hit on one player

    // Added from one of your own recordings (damage isn't known, so it's always shown)
    public bool FromRecording { get; set; }

    // The phase's enrage: the hit that wipes the party when time runs out
    public bool IsEnrage { get; set; }

    [Newtonsoft.Json.JsonIgnore]
    public double HitSeconds => TimeSeconds + CastSeconds;

    // Reminders saved more than once by the old ShownEntries bug: keep one of each
    public static int RemoveDuplicates(Preset preset)
    {
        var seen = new HashSet<string>();
        var before = preset.Entries.Count;
        preset.Entries = preset.Entries
            .Where(e => seen.Add(Newtonsoft.Json.JsonConvert.SerializeObject(e)))
            .ToList();
        return before - preset.Entries.Count;
    }
}

[Serializable]
public class Phase
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Phase";
    public PhaseTrigger Trigger { get; set; } = new();

    // Shifts this phase's clock (positive = reminders come earlier), e.g. to line up with a guide's timeline
    public double OffsetSeconds { get; set; }

    // How long the phase usually lasts, for the timeline and the preview. 0 = automatic
    public double LengthSeconds { get; set; }

    // When the enrage hits, on this phase's clock: the longest the phase can ever last. 0 = not known
    public double EnrageSeconds { get; set; }

    // "P1: Fatebreaker" -> "Fatebreaker" (the plugin already shows "P1:" in front of every name)
    public static string CleanName(string name)
    {
        var cleaned = System.Text.RegularExpressions.Regex.Replace(name.Trim(), @"^(P|Phase\s*)\d+\s*[:\-–]\s*", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return cleaned.Length > 0 ? cleaned : name.Trim();
    }
}

[Serializable]
public class Preset
{
    // Territory (zone) ID of the fight. 0 = any zone (for testing)
    public uint TerritoryId { get; set; }

    // The duty (ContentFinderCondition row), so Normal and Savage can have separate plans
    // even when they share a zone. 0 = any duty in that zone (older presets).
    public uint DutyId { get; set; }

    // ClassJob row ID. 0 = any job
    public uint JobId { get; set; }

    // The preset's name in the list (starts as the fight's name; can be renamed)
    public string FightName { get; set; } = string.Empty;

    // Not used in fights: a copy kept aside. Only one preset per fight and job is used at a time.
    public bool Inactive { get; set; }

    // A full, separate copy (its phases get new IDs, and its reminders and boss abilities follow them)
    public Preset Copy()
    {
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(this);
        var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<Preset>(json)!;

        var newIds = new Dictionary<Guid, Guid>();
        foreach (var phase in copy.Phases)
        {
            var id = Guid.NewGuid();
            newIds[phase.Id] = id;
            phase.Id = id;
        }
        foreach (var entry in copy.Entries)
            entry.PhaseId = newIds.GetValueOrDefault(entry.PhaseId, entry.PhaseId);
        foreach (var cast in copy.BossCasts)
            cast.PhaseId = newIds.GetValueOrDefault(cast.PhaseId, cast.PhaseId);
        return copy;
    }

    public List<MitigationEntry> Entries { get; set; } = new();

    // Phases in order. Use EnsurePhases() rather than this directly: it's empty in a brand-new preset.
    public List<Phase> Phases { get; set; } = new();

    // Makes sure there is at least "Phase 1" (started by the pull) and returns the phases
    public List<Phase> EnsurePhases()
    {
        if (Phases.Count == 0)
            Phases.Add(new Phase { Name = "Phase 1", Trigger = new PhaseTrigger { Kind = TriggerKind.Pull } });
        return Phases;
    }

    public int PhaseIndexOf(MitigationEntry entry)
    {
        var index = EnsurePhases().FindIndex(p => p.Id == entry.PhaseId);
        return index < 0 ? 0 : index;
    }

    // The reminders to show and play. An "Any job" preset only shows the ones for abilities the job
    // you're on can use; the others stay saved and come back when you switch back to their job.
    // Not saved: it's worked out from Entries. (Saving it made loading add every reminder a second time.)
    [Newtonsoft.Json.JsonIgnore]
    public IEnumerable<MitigationEntry> ShownEntries =>
        JobId != 0 ? Entries : Entries.Where(e => Windows.GameData.CurrentJobCanUse(e.ActionId));

    public IEnumerable<MitigationEntry> EntriesIn(int phaseIndex) =>
        ShownEntries.Where(e => PhaseIndexOf(e) == phaseIndex);

    // Timeline row order chosen by dragging, top to bottom, by ability family name (e.g. "Shadow Wall")
    public List<string> RowOrder { get; set; } = new();

    // Plan for this level instead of the automatic one. null = automatic
    public int? LevelOverride { get; set; }

    // Boss abilities imported from FFLogs, shown as rows on the timeline
    public List<BossCast> BossCasts { get; set; } = new();

    // Which log they came from, e.g. "AbC123 fight 12 (Kill, 14:32)"
    public string FflogsSource { get; set; } = string.Empty;
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    // The settings format (required by Dalamud). Bump it if the saved format ever changes.
    public int Version { get; set; } = 2;

    public bool IsConfigWindowMovable { get; set; } = true;

    public List<Preset> Presets { get; set; } = new();

    // Fight recorder: off unless turned on, stays on until turned off
    public bool RecordFights { get; set; }

    // FFLogs: off unless turned on. The API key is the user's own, saved only in this settings file.
    public bool UseFflogs { get; set; }
    public string FflogsClientId { get; set; } = string.Empty;
    public string FflogsClientSecret { get; set; } = string.Empty;

    // How the reminder overlay looks
    public float OverlayTextScale { get; set; } = 1f;        // 1 = normal size
    public int OverlayIconSize { get; set; } = 32;           // pixels (before UI scaling)
    public bool OverlayShowIcons { get; set; } = true;
    public int OverlayMaxShown { get; set; } = 5;            // 1 = only the next reminder
    public bool OverlayHorizontal { get; set; }              // false = list, true = side by side
    public float OverlayBackground { get; set; } = 0.6f;     // 0 = invisible, 1 = solid
    public bool OverlayShowClock { get; set; } = true;
    public bool OverlayHideWhenEmpty { get; set; }

    // Boss-ability rows on the timeline
    public bool BossRowsCollapsed { get; set; } = true;   // folded away until opened
    public bool ShowAllBossAbilities { get; set; }     // false = only abilities that did damage
    public bool SnapToBossHits { get; set; } = true;   // reminders snap to boss hits (Shift = no snap)

    // Defaults for reminders that don't set their own
    public int DefaultDurationSeconds { get; set; } = 5;
    public int DefaultLingerSeconds { get; set; } = 3;

    public int DurationFor(MitigationEntry entry) => entry.DurationSeconds ?? DefaultDurationSeconds;
    public int LingerFor(MitigationEntry entry) => entry.LingerSeconds ?? DefaultLingerSeconds;

    // When the last reminder of a phase disappears (seconds from the phase start)
    public double EndOf(Preset preset, int phaseIndex)
    {
        var end = 0.0;
        foreach (var entry in preset.EntriesIn(phaseIndex))
            end = Math.Max(end, entry.TimeSeconds + LingerFor(entry));
        return end;
    }

    // How long a phase usually lasts: the length the user set, or 10 seconds past its last reminder
    public double PhaseLength(Preset preset, int phaseIndex)
    {
        var phases = preset.EnsurePhases();
        if (phaseIndex >= 0 && phaseIndex < phases.Count && phases[phaseIndex].LengthSeconds > 0)
            return phases[phaseIndex].LengthSeconds;
        return Math.Max(30, EndOf(preset, phaseIndex) + 10);
    }

    // How long the timeline view of a phase is: at least 2:00, and 30 seconds past the phase
    public double TimelineLength(Preset preset, int phaseIndex) =>
        Math.Max(120, Math.Max(PhaseLength(preset, phaseIndex), EndOf(preset, phaseIndex) + 30));

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
