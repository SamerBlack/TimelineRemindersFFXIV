using System;
using System.Collections.Generic;
using Lumina.Excel.Sheets;
using LAction = Lumina.Excel.Sheets.Action;

namespace TimelineReminders;

// Ability ranks: e.g. Shadow Wall (learned at 38) becomes Shadowed Vigil at 92.
// A reminder belongs to the whole family, and shows whichever rank you have at a given level.
public static class AbilityRanks
{
    public const int MaxLevel = 100;

    private static Dictionary<string, uint>? idByEnglishName;

    public static string EnglishName(uint actionId)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<LAction>(Dalamud.Game.ClientLanguage.English);
        return sheet.TryGetRow(actionId, out var row) ? row.Name.ToString() : string.Empty;
    }

    // The level the ability is learned at
    public static int LearnedLevel(uint actionId)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<LAction>();
        return sheet.TryGetRow(actionId, out var row) ? row.ClassJobLevel : 0;
    }

    public static bool IsLearned(uint actionId, int level) => LearnedLevel(actionId) <= level;

    // True when no higher rank of this ability is learned by `level` (compared by name, since some
    // abilities exist as more than one row in the game data)
    public static bool IsBestRank(uint actionId, int level) =>
        EnglishName(ForLevel(actionId, level)).Equals(EnglishName(actionId), StringComparison.OrdinalIgnoreCase);

    // The family name shared by every rank ("Shadowed Vigil" -> "Shadow Wall")
    public static string FamilyOf(uint actionId) => MitigationList.FamilyOf(EnglishName(actionId));

    // The rank of this ability you have at `level`. If none is learned yet, the lowest rank.
    public static uint ForLevel(uint actionId, int level)
    {
        if (actionId == 0)
            return 0;

        var ranks = MitigationList.RanksOf(FamilyOf(actionId));
        if (ranks.Count < 2)
            return actionId;

        uint? best = null;
        uint? lowest = null;
        foreach (var name in ranks)
        {
            if (!IdByEnglishName().TryGetValue(name, out var id))
                continue;
            lowest ??= id;
            if (LearnedLevel(id) <= level)
                best = id;
        }

        return best ?? lowest ?? actionId;
    }

    private static Dictionary<string, uint> IdByEnglishName()
    {
        if (idByEnglishName != null)
            return idByEnglishName;

        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var sheet = Plugin.DataManager.GetExcelSheet<LAction>(Dalamud.Game.ClientLanguage.English);
        foreach (var row in sheet)
        {
            if (!row.IsPlayerAction || row.IsPvP)
                continue;
            var name = row.Name.ToString();
            if (name.Length > 0)
                map.TryAdd(name, row.RowId);
        }

        idByEnglishName = map;
        return map;
    }
}

// Which level a preset is planned for
public static class Planning
{
    private static readonly Dictionary<uint, int> SyncByTerritory = new();

    public static (int Level, string Reason) LevelFor(Preset preset)
    {
        if (preset.LevelOverride is { } chosen)
            return (chosen, "set by you");

        var sync = preset.DutyId != 0 ? DutyIdLevelSync(preset.DutyId) : DutyLevelSync(preset.TerritoryId);
        if (sync > 0)
            return (sync, "this duty syncs you to it");

        var player = Plugin.PlayerState;
        if (player.IsLoaded)
        {
            var jobId = preset.JobId != 0 ? preset.JobId : player.ClassJob.RowId;
            var jobs = Plugin.DataManager.GetExcelSheet<ClassJob>();
            if (jobId != 0 && jobs.TryGetRow(jobId, out var job))
            {
                var level = player.GetClassJobLevel(job);
                if (level > 0)
                    return (level, $"your {job.Abbreviation} level");
            }
        }

        return (AbilityRanks.MaxLevel, "max level");
    }

    // The level a duty syncs you to (0 = no sync)
    private static int DutyLevelSync(uint territoryId)
    {
        if (territoryId == 0)
            return 0;
        if (SyncByTerritory.TryGetValue(territoryId, out var cached))
            return cached;

        var sync = 0;
        foreach (var row in Plugin.DataManager.GetExcelSheet<ContentFinderCondition>())
        {
            if (row.TerritoryType.RowId == territoryId && row.ClassJobLevelSync > 0)
            {
                sync = row.ClassJobLevelSync;
                break;
            }
        }

        // Duties synced to the level cap don't change anything
        if (sync >= AbilityRanks.MaxLevel)
            sync = 0;

        SyncByTerritory[territoryId] = sync;
        return sync;
    }

    // The level one specific duty syncs you to (0 = no sync)
    private static int DutyIdLevelSync(uint dutyId)
    {
        if (!Plugin.DataManager.GetExcelSheet<ContentFinderCondition>().TryGetRow(dutyId, out var row))
            return 0;

        var sync = (int)row.ClassJobLevelSync;
        return sync >= AbilityRanks.MaxLevel ? 0 : sync;
    }
}
