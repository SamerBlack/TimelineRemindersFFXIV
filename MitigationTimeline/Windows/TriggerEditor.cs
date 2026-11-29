using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using LAction = Lumina.Excel.Sheets.Action;

namespace MitigationTimeline.Windows;

// The "Starts when ..." settings of a phase
public class TriggerEditor
{
    private static readonly Vector4 Caution = new(1f, 0.8f, 0.3f, 1f);
    private const int MaxResults = 60;

    private static readonly (TriggerKind Kind, string Label)[] Kinds =
    {
        (TriggerKind.Manual, "Manually (command only)"),
        (TriggerKind.EnemyAppears, "An enemy appears"),
        (TriggerKind.EnemyTargetable, "An enemy becomes targetable (Nth time)"),
        (TriggerKind.EnemyUntargetable, "An enemy becomes untargetable (Nth time)"),
        (TriggerKind.EnemyCasts, "An enemy starts casting"),
        (TriggerKind.EnemyHpBelow, "An enemy's HP drops below"),
    };

    private string enemySearch = string.Empty;
    private string abilitySearch = string.Empty;

    // Returns true when the trigger changed
    public bool Draw(PhaseTrigger trigger, int phaseIndex, float scale)
    {
        var dirty = false;

        Label("Starts when");
        ImGui.SetNextItemWidth(280 * scale);
        var current = Kinds.FirstOrDefault(k => k.Kind == trigger.Kind).Label ?? Kinds[0].Label;
        using (var combo = ImRaii.Combo("##triggerKind", current))
        {
            if (combo.Success)
            {
                foreach (var (kind, label) in Kinds)
                {
                    if (ImGui.Selectable(label, kind == trigger.Kind))
                    {
                        trigger.Kind = kind;
                        dirty = true;
                    }
                }
            }
        }

        if (trigger.Kind != TriggerKind.Manual)
        {
            // Enemy
            ImGui.SameLine(0, 16 * scale);
            Label(trigger.Kind == TriggerKind.EnemyCasts ? "Caster" : "Enemy");
            var anyAllowed = trigger.Kind == TriggerKind.EnemyCasts;
            var enemyLabel = trigger.EnemyName.Length > 0 ? trigger.EnemyName : anyAllowed ? "Any enemy" : "Pick enemy...";
            if (ImGui.Button($"{enemyLabel}###enemy", new Vector2(200 * scale, 0)))
            {
                enemySearch = string.Empty;
                ImGui.OpenPopup("PickEnemy");
            }
            dirty |= DrawEnemyPopup(trigger, anyAllowed, scale);

            // Kind-specific setting
            switch (trigger.Kind)
            {
                case TriggerKind.EnemyAppears:
                case TriggerKind.EnemyTargetable:
                case TriggerKind.EnemyUntargetable:
                {
                    ImGui.SameLine(0, 16 * scale);
                    Label(trigger.Kind == TriggerKind.EnemyAppears ? "Which one" : "Time #");
                    var occurrence = trigger.Occurrence;
                    ImGui.SetNextItemWidth(90 * scale);
                    if (ImGui.InputInt("##occurrence", ref occurrence))
                    {
                        trigger.Occurrence = Math.Max(1, occurrence);
                        dirty = true;
                    }
                    break;
                }

                case TriggerKind.EnemyCasts:
                {
                    ImGui.SameLine(0, 16 * scale);
                    Label("Ability");
                    var abilityLabel = trigger.ActionName.Length > 0 ? trigger.ActionName : "Pick ability...";
                    if (ImGui.Button($"{abilityLabel}###castAbility", new Vector2(200 * scale, 0)))
                    {
                        abilitySearch = string.Empty;
                        ImGui.OpenPopup("PickCast");
                    }
                    dirty |= DrawCastPopup(trigger, scale);
                    break;
                }

                case TriggerKind.EnemyHpBelow:
                {
                    ImGui.SameLine(0, 16 * scale);
                    Label("HP below");
                    var hp = trigger.HpPercent;
                    ImGui.SetNextItemWidth(140 * scale);
                    if (ImGui.SliderFloat("##hp", ref hp, 1, 99, "%.0f%%"))
                    {
                        trigger.HpPercent = hp;
                        dirty = true;
                    }
                    break;
                }
            }
        }

        // What it means, in plain words
        var enemy = trigger.EnemyName.Length > 0 ? trigger.EnemyName : "the enemy";
        var nth = TriggerWatcher.Ordinal(Math.Max(1, trigger.Occurrence));
        switch (trigger.Kind)
        {
            case TriggerKind.Manual:
                ImGui.TextDisabled($"Only starts when you type /mitigation phase {phaseIndex + 1} or /mitigation next.");
                break;
            case TriggerKind.EnemyAppears:
                ImGui.TextDisabled(trigger.Occurrence <= 1
                    ? $"Starts the first time {enemy} becomes targetable this pull. If it vanishes for a mechanic " +
                      "and comes back, that doesn't count."
                    : $"Starts when the {nth} {enemy} appears (a new one, not one coming back from a mechanic).");
                break;
            case TriggerKind.EnemyTargetable:
                ImGui.TextColored(Caution,
                    $"Starts the {nth} time {enemy} becomes targetable, counting returns from mechanics. " +
                    "\"An enemy appears\" is usually safer.");
                break;
            case TriggerKind.EnemyUntargetable:
                ImGui.TextColored(Caution,
                    $"Starts the {nth} time {enemy} becomes untargetable. Bosses often go untargetable during " +
                    "mechanics, so check the count.");
                break;
            case TriggerKind.EnemyCasts:
                ImGui.TextDisabled(trigger.ActionName.Length > 0
                    ? $"Starts when {(trigger.EnemyName.Length > 0 ? enemy : "any enemy")} begins casting {trigger.ActionName}."
                    : "Pick the ability whose cast bar starts this phase.");
                break;
            case TriggerKind.EnemyHpBelow:
                ImGui.TextDisabled($"Starts when {enemy}'s HP drops below {trigger.HpPercent:0}%.");
                break;
        }

        if (trigger.Kind != TriggerKind.Manual)
            ImGui.TextDisabled($"Backup: /mitigation phase {phaseIndex + 1} always works too.");

        return dirty;
    }

    private bool DrawEnemyPopup(PhaseTrigger trigger, bool anyAllowed, float scale)
    {
        using var popup = ImRaii.Popup("PickEnemy");
        if (!popup.Success)
            return false;

        ImGui.SetNextItemWidth(320 * scale);
        ImGui.InputTextWithHint("##enemySearch", "Search all enemies (3+ letters)", ref enemySearch, 64);

        using var child = ImRaii.Child("##enemyResults", new Vector2(320 * scale, 260 * scale), true);
        if (!child.Success)
            return false;

        if (anyAllowed && ImGui.Selectable("Any enemy"))
        {
            trigger.EnemyNameId = 0;
            trigger.EnemyName = string.Empty;
            ImGui.CloseCurrentPopup();
            return true;
        }

        // Enemies around you right now
        var nearby = Plugin.ObjectTable
            .OfType<IBattleNpc>()
            .Where(n => n.BattleNpcKind == BattleNpcSubKind.Combatant && n.Name.TextValue.Length > 0)
            .GroupBy(n => n.Name.TextValue)
            .Select(g => g.First())
            .ToList();
        if (nearby.Count > 0)
        {
            ImGui.TextDisabled("Near you now");
            foreach (var npc in nearby)
            {
                if (ImGui.Selectable($"{npc.Name.TextValue}##near{npc.GameObjectId}"))
                {
                    trigger.EnemyNameId = npc.NameId;
                    trigger.EnemyName = npc.Name.TextValue;
                    ImGui.CloseCurrentPopup();
                    return true;
                }
            }
            ImGui.Separator();
        }

        if (enemySearch.Length < 3)
        {
            ImGui.TextDisabled("Type 3+ letters to search every enemy in the game.");
            return false;
        }

        // Search the game data (only when the text changes). Names repeat under several IDs;
        // the plugin matches by name too.
        if (enemySearch != enemyResultsFor)
        {
            enemyResultsFor = enemySearch;
            enemyResults.Clear();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Plugin.DataManager.GetExcelSheet<BNpcName>())
            {
                var name = row.Singular.ToString();
                if (name.Length == 0 || !name.Contains(enemySearch, StringComparison.OrdinalIgnoreCase) ||
                    !seenNames.Add(name))
                    continue;
                enemyResults.Add((row.RowId, Capitalize(name)));
                if (enemyResults.Count > MaxResults)
                    break;
            }
        }

        foreach (var (rowId, display) in enemyResults.Take(MaxResults))
        {
            if (ImGui.Selectable($"{display}##bnpc{rowId}"))
            {
                trigger.EnemyNameId = rowId;
                trigger.EnemyName = display;
                ImGui.CloseCurrentPopup();
                return true;
            }
        }
        if (enemyResults.Count > MaxResults)
            ImGui.TextDisabled("More results: keep typing to narrow it down.");

        return false;
    }

    private string? enemyResultsFor;
    private readonly List<(uint RowId, string Name)> enemyResults = new();
    private string? castResultsFor;
    private readonly List<(uint RowId, string Name, uint Icon)> castResults = new();

    private bool DrawCastPopup(PhaseTrigger trigger, float scale)
    {
        using var popup = ImRaii.Popup("PickCast");
        if (!popup.Success)
            return false;

        ImGui.SetNextItemWidth(320 * scale);
        ImGui.InputTextWithHint("##castSearch", "Search abilities (3+ letters)", ref abilitySearch, 64);

        using var child = ImRaii.Child("##castResults", new Vector2(320 * scale, 260 * scale), true);
        if (!child.Success)
            return false;

        if (abilitySearch.Length < 3)
        {
            ImGui.TextDisabled("Type 3+ letters of the boss ability's name.");
            return false;
        }

        // Search the game data only when the text changes
        if (abilitySearch != castResultsFor)
        {
            castResultsFor = abilitySearch;
            castResults.Clear();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Plugin.DataManager.GetExcelSheet<LAction>())
            {
                if (row.IsPlayerAction || row.IsPvP)
                    continue;
                var name = row.Name.ToString();
                if (name.Length == 0 || !name.Contains(abilitySearch, StringComparison.OrdinalIgnoreCase) ||
                    !seenNames.Add(name))
                    continue;
                castResults.Add((row.RowId, name, row.Icon));
                if (castResults.Count > MaxResults)
                    break;
            }
        }

        var iconSize = 24 * scale;
        foreach (var (rowId, name, iconId) in castResults.Take(MaxResults))
        {
            using var id = ImRaii.PushId((int)rowId);
            var icon = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrEmpty();
            ImGui.Image(icon.Handle, new Vector2(iconSize, iconSize));
            ImGui.SameLine();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (iconSize - ImGui.GetTextLineHeight()) / 2);
            if (ImGui.Selectable(name))
            {
                trigger.ActionId = rowId;
                trigger.ActionName = name;
                ImGui.CloseCurrentPopup();
                return true;
            }
        }
        if (castResults.Count > MaxResults)
            ImGui.TextDisabled("More results: keep typing to narrow it down.");

        return false;
    }

    private static void Label(string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.Text(text);
        ImGui.SameLine();
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];
}
