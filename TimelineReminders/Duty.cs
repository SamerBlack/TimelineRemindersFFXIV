using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace TimelineReminders;

// Which duty (ContentFinderCondition) the player is in, and which presets belong to it.
// Normal and Savage versions of a fight can share a zone, so presets remember the duty too.
public static class Duty
{
    private static List<(uint DutyId, uint TerritoryId, string Name, bool HighEnd)>? all;

    // Every duty in the game: its ID, zone, display name and whether it's high-end
    public static List<(uint DutyId, uint TerritoryId, string Name, bool HighEnd)> All
    {
        get
        {
            if (all != null)
                return all;

            var list = new List<(uint, uint, string, bool)>();
            foreach (var row in Plugin.DataManager.GetExcelSheet<ContentFinderCondition>())
            {
                var name = row.Name.ToString();
                if (string.IsNullOrEmpty(name) || row.TerritoryType.RowId == 0)
                    continue;

                name = char.ToUpper(name[0]) + name[1..];
                list.Add((row.RowId, row.TerritoryType.RowId, name, row.HighEndDuty));
            }

            all = list.OrderBy(d => d.Item3).ToList();
            return all;
        }
    }

    // The duty the player is in right now (0 = not in a duty)
    public static unsafe uint CurrentId
    {
        get
        {
            var game = GameMain.Instance();
            return game == null ? 0u : game->CurrentContentFinderConditionId;
        }
    }

    public static string? NameOf(uint dutyId) =>
        dutyId == 0 ? null : All.FirstOrDefault(d => d.DutyId == dutyId).Name;

    // The duty for a zone, if only one duty uses that zone (0 if none or several)
    public static uint OnlyDutyIn(uint territoryId)
    {
        var matches = All.Where(d => d.TerritoryId == territoryId).Take(2).ToList();
        return matches.Count == 1 ? matches[0].DutyId : 0;
    }

    // Does this preset belong to where the player is now? (false for "any zone" presets)
    public static bool IsHere(Preset p)
    {
        if (p.TerritoryId == 0 || p.TerritoryId != Plugin.ClientState.TerritoryType)
            return false;

        // Older presets without a duty match every duty in their zone
        var current = CurrentId;
        return p.DutyId == 0 || current == 0 || p.DutyId == current;
    }
}
