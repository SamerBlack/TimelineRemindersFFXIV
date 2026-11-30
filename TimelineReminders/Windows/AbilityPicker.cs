using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using LAction = Lumina.Excel.Sheets.Action;

namespace TimelineReminders.Windows;

// Small lookups into the game data used by several windows
public static class GameData
{
    public static string JobAbbr(uint id)
    {
        if (id == 0)
            return "Any job";

        var sheet = Plugin.DataManager.GetExcelSheet<ClassJob>();
        return sheet.TryGetRow(id, out var row) ? row.Abbreviation.ToString() : $"Job {id}";
    }

    public static string? ActionName(uint id)
    {
        if (id == 0)
            return null;

        var sheet = Plugin.DataManager.GetExcelSheet<LAction>();
        return sheet.TryGetRow(id, out var row) ? row.Name.ToString() : null;
    }

    private static readonly Dictionary<(uint Job, uint Action), bool> UsableCache = new();

    // Can the job you're playing right now use this ability? (true when it can't be told)
    public static bool CurrentJobCanUse(uint actionId)
    {
        var player = Plugin.PlayerState;
        if (actionId == 0 || !player.IsLoaded || !player.ClassJob.IsValid)
            return true;

        var key = (player.ClassJob.RowId, actionId);
        if (UsableCache.TryGetValue(key, out var cached))
            return cached;

        var usable = !Plugin.DataManager.GetExcelSheet<LAction>().TryGetRow(actionId, out var row) ||
                     AbilityPicker.UsableBy(row, player.ClassJob.Value.Abbreviation.ToString());
        UsableCache[key] = usable;
        return usable;
    }

    private static readonly Dictionary<(string Name, string Job), uint> IdByName = new();

    // The player ability with this English name that a job can use (0 if none)
    public static uint ActionIdFor(string englishName, string jobAbbr)
    {
        if (IdByName.TryGetValue((englishName, jobAbbr), out var cached))
            return cached;

        uint found = 0;
        foreach (var row in Plugin.DataManager.GetExcelSheet<LAction>(Dalamud.Game.ClientLanguage.English))
        {
            if (row.IsPvP || !row.Name.ToString().Equals(englishName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (AbilityPicker.UsableBy(row, jobAbbr))
            {
                found = row.RowId;
                break;
            }
        }
        IdByName[(englishName, jobAbbr)] = found;
        return found;
    }

    public static uint? ActionIcon(uint id)
    {
        if (id == 0)
            return null;

        var sheet = Plugin.DataManager.GetExcelSheet<LAction>();
        return sheet.TryGetRow(id, out var row) ? row.Icon : null;
    }
}

// The "pick a mitigation ability" button and its popup list with icons
public class AbilityPicker
{
    // Most abilities shown at once (keeps "Any job" lists manageable)
    private const int MaxShownAbilities = 300;

    private string search = string.Empty;
    private readonly Dictionary<uint, List<(uint Id, string Name, uint Icon)>> cache = new();

    // Draws the button. Returns true when the user picked a different ability.
    // `level` is the level being planned for: only abilities learned by then, highest rank only.
    public bool Draw(MitigationEntry entry, uint jobId, int level, float width, string? buttonLabel = null)
    {
        // "Any job" presets list the job you're playing right now
        if (jobId == 0 && Plugin.PlayerState.IsLoaded && Plugin.PlayerState.ClassJob.IsValid)
            jobId = Plugin.PlayerState.ClassJob.RowId;

        var shownId = AbilityRanks.ForLevel(entry.ActionId, level);
        var label = buttonLabel ?? GameData.ActionName(shownId) ?? "Pick ability...";
        if (ImGui.Button($"{label}###ability", new Vector2(width, 0)))
        {
            search = string.Empty;
            ImGui.OpenPopup("PickAbility");
        }

        return DrawPopup(entry, jobId, level, shownId);
    }

    private bool DrawPopup(MitigationEntry entry, uint jobId, int level, uint shownId)
    {
        using var popup = ImRaii.Popup("PickAbility");
        if (!popup.Success)
            return false;

        var scale = ImGuiHelpers.GlobalScale;
        var iconSize = 32 * scale;

        ImGui.SetNextItemWidth(340 * scale);
        ImGui.InputText("##search", ref search, 64);
        ImGui.TextDisabled(jobId == 0
            ? $"All jobs, level {level}. Scroll and click, or type to filter."
            : $"{GameData.JobAbbr(jobId)} mitigation at level {level}. Scroll and click, or type to filter.");

        using var child = ImRaii.Child("##results", new Vector2(340 * scale, 300 * scale), true);
        if (!child.Success)
            return false;

        var shown = 0;
        var capped = false;
        foreach (var (id, name, iconId) in MitigationFor(jobId, level))
        {
            if (search.Length > 0 && !name.Contains(search, StringComparison.OrdinalIgnoreCase))
                continue;

            if (shown >= MaxShownAbilities)
            {
                capped = true;
                break;
            }
            shown++;

            using var rowId = ImRaii.PushId((int)id);

            // Icon, then the name vertically centered next to it
            var icon = Plugin.TextureProvider
                .GetFromGameIcon(new GameIconLookup(iconId))
                .GetWrapOrEmpty();
            ImGui.Image(icon.Handle, new Vector2(iconSize, iconSize));
            ImGui.SameLine();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (iconSize - ImGui.GetTextLineHeight()) / 2);

            if (ImGui.Selectable($"{name}###ability", shownId == id))
            {
                var changed = shownId != id;
                entry.ActionId = id;
                ImGui.CloseCurrentPopup();
                return changed;
            }
        }

        if (shown == 0)
            ImGui.TextDisabled("No abilities match.");
        else if (capped)
            ImGui.TextDisabled($"Showing the first {MaxShownAbilities}. Type to narrow it down.");

        return false;
    }

    // The mitigation a job has at `level` (jobId 0 = all jobs): learned by then, highest rank only, sorted by name
    public IReadOnlyList<(uint Id, string Name, uint Icon)> MitigationFor(uint jobId, int level)
    {
        var key = (jobId, level);
        if (levelCache.TryGetValue(key, out var cached))
            return cached;

        var list = GetActions(jobId)
            .Where(a => AbilityRanks.IsLearned(a.Id, level) && AbilityRanks.IsBestRank(a.Id, level))
            .ToList();
        levelCache[key] = list;
        return list;
    }

    private readonly Dictionary<(uint, int), List<(uint Id, string Name, uint Icon)>> levelCache = new();

    private List<(uint Id, string Name, uint Icon)> GetActions(uint jobId)
    {
        if (cache.TryGetValue(jobId, out var cached))
            return cached;

        var abbr = GameData.JobAbbr(jobId);
        var wanted = new HashSet<string>(
            jobId == 0 ? MitigationList.AllNames() : MitigationList.NamesFor(abbr),
            StringComparer.OrdinalIgnoreCase);

        // Match on the English names, but show names in the player's own language
        var english = Plugin.DataManager.GetExcelSheet<LAction>(Dalamud.Game.ClientLanguage.English);
        var local = Plugin.DataManager.GetExcelSheet<LAction>();

        var seen = new HashSet<string>();
        var list = new List<(uint Id, string Name, uint Icon)>();
        foreach (var row in english)
        {
            if (row.IsPvP)
                continue;

            var englishName = row.Name.ToString();
            if (!wanted.Contains(englishName) || seen.Contains(englishName))
                continue;

            if (jobId == 0)
            {
                if (!row.IsPlayerAction)
                    continue;
            }
            else if (!UsableBy(row, abbr))
            {
                continue;
            }

            seen.Add(englishName);
            var shownName = local.TryGetRow(row.RowId, out var localRow)
                ? localRow.Name.ToString()
                : englishName;
            list.Add((row.RowId, shownName, (uint)row.Icon));
        }

        // A name in MitigationList that matched nothing is probably misspelled
        if (jobId != 0)
        {
            var missing = wanted.Where(n => !seen.Contains(n)).ToList();
            if (missing.Count > 0)
                Plugin.Log.Warning($"{abbr}: no ability found named {string.Join(", ", missing)} (check MitigationList)");
        }

        var sorted = list.OrderBy(a => a.Name).ToList();
        cache[jobId] = sorted;
        return sorted;
    }

    // The ClassJobCategory sheet has one true/false column per job, named by abbreviation (PLD, WAR, ...)
    internal static bool UsableBy(LAction row, string jobAbbr)
    {
        var category = row.ClassJobCategory.ValueNullable;
        if (category == null)
            return false;

        var prop = typeof(ClassJobCategory).GetProperty(jobAbbr);
        if (prop == null)
            return true; // can't tell, so don't hide it

        return prop.GetValue(category.Value) is true;
    }
}

// Shared input widgets
public static class Widgets
{
    // A 0..max slider that shows the default until the user moves it.
    // Returns true when the value changed (including going back to the default).
    public static bool OverrideSlider(string id, ref int? value, int fallback, int max)
    {
        var changed = false;
        var current = value ?? fallback;

        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderInt(id, ref current, 0, max))
        {
            value = current;
            changed = true;
        }

        if (value == null)
        {
            ImGui.TextDisabled("default");
        }
        else if (ImGui.SmallButton($"Use default{id}"))
        {
            value = null;
            changed = true;
        }

        return changed;
    }
}
