using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using LAction = Lumina.Excel.Sheets.Action;

namespace TimelineReminders;

// How often an ability can be used.
// ShareKey: abilities with the same key share one cooldown (e.g. Bloodwhetting and Nascent Flash).
public readonly record struct CooldownInfo(double RecastSeconds, int MaxCharges, long ShareKey);

// A reminder that can't happen because the ability isn't ready yet
// ShownActionId is the rank of the blocked ability at the plan's level (for messages).
public readonly record struct CooldownConflict(MitigationEntry Blocked, double BlockedTime, double ReadyAt,
                                               uint ShownActionId = 0);

public static class Cooldowns
{
    private const byte GcdGroup = 58;

    private static readonly Dictionary<uint, CooldownInfo> Cache = new();
    private static (uint Job, int Level) cacheFor;

    public static CooldownInfo Get(uint actionId)
    {
        if (actionId == 0)
            return new CooldownInfo(0, 1, 0);

        // Cooldowns change with level and traits, so recheck after a job or level change
        var player = Plugin.PlayerState;
        var now = player.IsLoaded && player.ClassJob.IsValid ? (player.ClassJob.RowId, (int)player.Level) : (0u, 0);
        if (now != cacheFor)
        {
            Cache.Clear();
            cacheFor = now;
        }

        if (Cache.TryGetValue(actionId, out var cached))
            return cached;

        var sheet = Plugin.DataManager.GetExcelSheet<LAction>();
        if (!sheet.TryGetRow(actionId, out var row))
            return new CooldownInfo(0, 1, -actionId);

        // Base values from the game data
        var recast = row.Recast100ms / 10.0;
        var charges = Math.Max(1, (int)row.MaxCharges);

        // The real values for your character, with traits applied
        if (player.IsLoaded)
        {
            var ms = ActionManager.GetAdjustedRecastTime(ActionType.Action, actionId, true);
            if (ms > 0)
                recast = ms / 1000.0;

            var maxCharges = ActionManager.GetMaxCharges(actionId, 0);
            if (maxCharges > 0)
                charges = maxCharges;
        }

        // Same cooldown group + same job = shared cooldown. Base classes count as their job.
        long shareKey = -actionId;
        if (row.CooldownGroup != GcdGroup && row.CooldownGroup != 0)
        {
            var job = row.ClassJob.ValueNullable;
            var jobKey = job == null ? 0u : job.Value.ClassJobParent.RowId;
            shareKey = row.CooldownGroup * 10000L + jobKey;
        }

        var info = new CooldownInfo(recast, charges, shareKey);
        Cache[actionId] = info;
        return info;
    }

    // Checks the preset as if `candidate` were at `time`. `ignore` is left out (the reminder being moved or edited).
    // Returns the first reminder that would be used while the ability is still on cooldown.
    public static CooldownConflict? Check(Preset preset, MitigationEntry candidate, double time, MitigationEntry? ignore)
    {
        var level = Planning.LevelFor(preset).Level;
        var info = Get(AbilityRanks.ForLevel(candidate.ActionId, level));
        if (info.RecastSeconds < 1)
            return null;

        // Only the same phase: the time between phases isn't fixed (warnings across phases come later)
        var phase = preset.PhaseIndexOf(candidate);
        var uses = preset.ShownEntries
            .Where(e => e != ignore && e != candidate && preset.PhaseIndexOf(e) == phase &&
                        Get(AbilityRanks.ForLevel(e.ActionId, level)).ShareKey == info.ShareKey)
            .Select(e => (Entry: e, Time: e.TimeSeconds))
            .Append((Entry: candidate, Time: time))
            .OrderBy(u => u.Time)
            .ToList();

        return Simulate(uses, info).FirstOrDefault() is { Blocked: not null } c
            ? c with { ShownActionId = AbilityRanks.ForLevel(c.Blocked.ActionId, level) }
            : null;
    }

    // Every reminder in the preset that is planned while its ability is still on cooldown
    public static Dictionary<MitigationEntry, CooldownConflict> AllConflicts(Preset preset)
    {
        var result = new Dictionary<MitigationEntry, CooldownConflict>();
        var level = Planning.LevelFor(preset).Level;
        foreach (var group in preset.ShownEntries.GroupBy(e =>
                     (preset.PhaseIndexOf(e), Get(AbilityRanks.ForLevel(e.ActionId, level)).ShareKey)))
        {
            var info = Get(AbilityRanks.ForLevel(group.First().ActionId, level));
            if (info.RecastSeconds < 1)
                continue;

            var uses = group.Select(e => (Entry: e, Time: e.TimeSeconds)).OrderBy(u => u.Time).ToList();
            foreach (var conflict in Simulate(uses, info))
                result[conflict.Blocked] = conflict with
                {
                    ShownActionId = AbilityRanks.ForLevel(conflict.Blocked.ActionId, level)
                };
        }
        return result;
    }

    // The first time at or after `from` where this ability could be used without breaking the plan
    public static double NextFreeTime(Preset preset, MitigationEntry entry, double from, MitigationEntry? ignore = null)
    {
        var t = Math.Max(0, Math.Round(from * 2) / 2);
        for (var i = 0; i < 2400; i++, t += 0.5)
        {
            if (Check(preset, entry, t, ignore) == null)
                return t;
        }
        return t;
    }

    // Reminders that might still be on cooldown when their phase starts sooner than planned.
    // The time between phases isn't fixed, so this is a yellow warning instead of a block.
    public static Dictionary<MitigationEntry, string> CrossPhaseWarnings(Preset preset) =>
        CrossPhaseWarnings(preset, preset.ShownEntries);

    public static Dictionary<MitigationEntry, string> CrossPhaseWarnings(Preset preset, IEnumerable<MitigationEntry> entries)
    {
        var result = new Dictionary<MitigationEntry, string>();
        var phases = preset.EnsurePhases();
        if (phases.Count < 2)
            return result;

        var level = Planning.LevelFor(preset).Level;
        var config = Plugin.Config;

        foreach (var group in entries.GroupBy(e => Get(AbilityRanks.ForLevel(e.ActionId, level)).ShareKey))
        {
            var shownId = AbilityRanks.ForLevel(group.First().ActionId, level);
            var info = Get(shownId);
            // Abilities with charges usually have one ready anyway, so they're left out
            if (info.RecastSeconds < 1 || info.MaxCharges > 1)
                continue;

            var uses = group.Select(e => (Entry: e, Phase: preset.PhaseIndexOf(e))).ToList();
            for (var phase = 1; phase < phases.Count; phase++)
            {
                var first = uses.Where(u => u.Phase == phase).OrderBy(u => u.Entry.TimeSeconds).FirstOrDefault();
                if (first.Entry == null)
                    continue;

                // The latest use in any earlier phase
                var previous = uses.Where(u => u.Phase < phase)
                    .OrderByDescending(u => u.Phase).ThenByDescending(u => u.Entry.TimeSeconds)
                    .FirstOrDefault();
                if (previous.Entry == null)
                    continue;

                // Fastest case: the earlier phase ends right after that use
                var timeIntoPhase = first.Entry.TimeSeconds;
                if (timeIntoPhase >= info.RecastSeconds)
                    continue;

                // At the planned pace
                var plannedGap = config.PhaseLength(preset, previous.Phase) - previous.Entry.TimeSeconds + timeIntoPhase;
                for (var between = previous.Phase + 1; between < phase; between++)
                    plannedGap += config.PhaseLength(preset, between);

                var name = Windows.GameData.ActionName(shownId) ?? "This ability";
                var usedAt = $"P{previous.Phase + 1} {TimeText.Format(previous.Entry.TimeSeconds)}";
                result[first.Entry] = plannedGap < info.RecastSeconds
                    ? $"{name} was used at {usedAt}. Even at the planned pace it's still on cooldown here."
                    : $"{name} was used at {usedAt}. If P{previous.Phase + 1} ends less than " +
                      $"{Math.Ceiling(info.RecastSeconds - timeIntoPhase)}s after that, it will still be on cooldown here.";
            }
        }

        return result;
    }

    // A short explanation for the user
    public static string Describe(CooldownConflict conflict, MitigationEntry candidate)
    {
        var shown = conflict.ShownActionId != 0 ? conflict.ShownActionId : conflict.Blocked.ActionId;
        var name = Windows.GameData.ActionName(shown) ?? "This ability";
        return conflict.Blocked == candidate
            ? $"{name} is on cooldown here. Ready again at {TimeText.Format(conflict.ReadyAt)}."
            : $"This would put the {name} at {TimeText.Format(conflict.BlockedTime)} on cooldown " +
              $"(ready at {TimeText.Format(conflict.ReadyAt)}).";
    }

    // "90s cooldown" or "2 charges, 60s each"
    public static string Summary(uint actionId)
    {
        var info = Get(actionId);
        if (info.RecastSeconds < 1)
            return "No cooldown";
        var seconds = Math.Round(info.RecastSeconds, 1);
        return info.MaxCharges > 1 ? $"{info.MaxCharges} charges, {seconds}s each" : $"{seconds}s cooldown";
    }

    // Plays through the uses with charges that refill one at a time, like the game does
    private static IEnumerable<CooldownConflict> Simulate(List<(MitigationEntry Entry, double Time)> uses, CooldownInfo info)
    {
        var charges = info.MaxCharges;
        double? nextCharge = null;

        foreach (var (entry, time) in uses)
        {
            while (nextCharge is { } ready && ready <= time + 0.001)
            {
                charges++;
                nextCharge = charges < info.MaxCharges ? ready + info.RecastSeconds : null;
            }

            if (charges == 0)
            {
                // Not ready: report it and leave it out, then keep checking the rest
                yield return new CooldownConflict(entry, time, nextCharge ?? time);
                continue;
            }

            charges--;
            nextCharge ??= time + info.RecastSeconds;
        }
    }
}
