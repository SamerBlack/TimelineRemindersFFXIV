using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using LAction = Lumina.Excel.Sheets.Action;

namespace MitigationTimeline;

// Watches the enemies around you during a pull and starts the next phase when its trigger happens.
//
// Each enemy is followed as one specific game object for the whole pull, so:
// - "Enemy appears" only counts the first time each enemy becomes targetable. A boss that goes
//   untargetable for a mechanic and comes back is the same enemy, so it doesn't count again.
// - "Nth time" triggers count every targetable/untargetable change of enemies with that name.
// Triggers only move forward, and each phase starts at most once per pull.
//
// Enemies and abilities are matched by game ID or by name, because bosses often exist under
// several IDs that share one name.
public class TriggerWatcher
{
    private class EnemyTrack
    {
        public bool Targetable;
        public bool Appeared;       // has been targetable at least once this pull
        public bool Casting;
        public uint CastActionId;
    }

    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;

    private readonly Dictionary<ulong, EnemyTrack> enemies = new();
    private readonly Dictionary<string, int> appearCount = new(NameComparer);
    private readonly Dictionary<string, int> targetableCount = new(NameComparer);
    private readonly Dictionary<string, int> untargetableCount = new(NameComparer);
    private readonly Dictionary<string, float> lowestHp = new(NameComparer);
    private readonly Dictionary<string, int> hpStep = new(NameComparer);  // HP in 10% steps, for the recorder
    private int pullNumber = -1;
    private double lastSeconds;

    // Something that happened this frame
    private readonly record struct Seen(TriggerKind Kind, uint NameId, string Name, int Count,
                                        uint ActionId, string ActionName, string What, float HpPercent = 0);

    public void Update(Plugin plugin)
    {
        var timer = plugin.Timer;
        var recorder = plugin.Recorder;
        if (!timer.IsRunning || plugin.Preview.IsActive)
        {
            // The pull just ended: finish its recording
            if (pullNumber != -1)
                recorder.End(lastSeconds);
            pullNumber = -1;
            return;
        }

        // New pull: forget everything. Enemies already targetable at the pull count as appeared
        // (without starting anything).
        var firstFrame = timer.PullNumber != pullNumber;
        if (firstFrame)
        {
            if (pullNumber != -1)
                recorder.End(lastSeconds);
            recorder.Begin();

            pullNumber = timer.PullNumber;
            enemies.Clear();
            appearCount.Clear();
            targetableCount.Clear();
            untargetableCount.Clear();
            lowestHp.Clear();
            hpStep.Clear();
        }
        lastSeconds = timer.Seconds;

        var seen = new List<Seen>();
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj is not IBattleNpc npc || npc.BattleNpcKind != BattleNpcSubKind.Combatant)
                continue;

            var name = npc.Name.TextValue;
            if (name.Length == 0)
                continue;

            if (!enemies.TryGetValue(npc.GameObjectId, out var track))
            {
                track = new EnemyTrack();
                enemies[npc.GameObjectId] = track;
            }

            // Targetable / untargetable changes
            var targetable = npc.IsTargetable;
            if (targetable && !track.Targetable)
            {
                var count = Add(targetableCount, name);
                seen.Add(new Seen(TriggerKind.EnemyTargetable, npc.NameId, name, count, 0, "",
                    $"{name} became targetable ({Ordinal(count)} time)"));

                if (!track.Appeared)
                {
                    track.Appeared = true;
                    var appeared = Add(appearCount, name);
                    seen.Add(new Seen(TriggerKind.EnemyAppears, npc.NameId, name, appeared, 0, "",
                        appeared == 1 ? $"{name} appeared" : $"{name} appeared ({Ordinal(appeared)} one)"));
                }
            }
            else if (!targetable && track.Targetable)
            {
                var count = Add(untargetableCount, name);
                seen.Add(new Seen(TriggerKind.EnemyUntargetable, npc.NameId, name, count, 0, "",
                    $"{name} became untargetable ({Ordinal(count)} time)"));
            }
            track.Targetable = targetable;

            // Cast starts
            var casting = npc.IsCasting;
            if (casting && (!track.Casting || npc.CastActionId != track.CastActionId))
            {
                var actionName = ActionName(npc.CastActionId);
                seen.Add(new Seen(TriggerKind.EnemyCasts, npc.NameId, name, 0, npc.CastActionId, actionName,
                    $"{name} started casting {actionName}"));
            }
            track.Casting = casting;
            track.CastActionId = casting ? npc.CastActionId : 0;

            // HP
            if (npc.MaxHp > 0 && targetable)
            {
                var hp = 100f * npc.CurrentHp / npc.MaxHp;
                if (!lowestHp.TryGetValue(name, out var lowest) || hp < lowest)
                    lowestHp[name] = hp;

                // For the recorder: note every 10% step the enemy drops below
                var step = (int)Math.Ceiling(hp / 10f);   // 95% -> 10, 89% -> 9
                if (!hpStep.TryGetValue(name, out var previousStep))
                {
                    hpStep[name] = step;
                }
                else if (step < previousStep)
                {
                    for (var s = previousStep - 1; s >= step && s > 0; s--)
                        seen.Add(new Seen(TriggerKind.EnemyHpBelow, npc.NameId, name, 0, 0, "",
                            $"{name} HP dropped below {s * 10}%", s * 10));
                    hpStep[name] = step;
                }
            }
        }

        // Record what happened (the recorder ignores this when "Record fights" is off)
        foreach (var s in seen)
        {
            recorder.Add(timer.Seconds, new RecordedEvent
            {
                Kind = s.Kind,
                NameId = s.NameId,
                Name = s.Name,
                Count = s.Count,
                ActionId = s.ActionId,
                ActionName = s.ActionName,
                HpPercent = s.HpPercent,
                Text = firstFrame ? $"{s.What} (already there at the pull)" : s.What,
            });
        }

        if (firstFrame)
            return;

        var preset = plugin.GetActivePreset();
        if (preset == null)
            return;

        // Check the phases after the current one, in order; the first match starts
        var phases = preset.EnsurePhases();
        for (var i = timer.PhaseIndex + 1; i < phases.Count; i++)
        {
            var reason = Matches(phases[i].Trigger, seen);
            if (reason == null)
                continue;

            timer.StartPhase(i);
            Plugin.Log.Information($"Phase {i + 1} ({phases[i].Name}) started: {reason}");
            recorder.Add(timer.Seconds, new RecordedEvent
            {
                Kind = TriggerKind.Manual,
                Text = $"— Phase {i + 1} ({phases[i].Name}) started —",
            });
            break;
        }
    }

    // Returns a description of what started the phase, or null if its trigger didn't happen
    private string? Matches(PhaseTrigger trigger, List<Seen> seen)
    {
        if (trigger.Kind == TriggerKind.EnemyHpBelow)
        {
            return trigger.EnemyName.Length > 0 && lowestHp.TryGetValue(trigger.EnemyName, out var hp) &&
                   hp < trigger.HpPercent
                ? $"{trigger.EnemyName} HP below {trigger.HpPercent:0}%"
                : null;
        }

        foreach (var s in seen)
        {
            if (s.Kind != trigger.Kind)
                continue;

            switch (trigger.Kind)
            {
                case TriggerKind.EnemyAppears:
                case TriggerKind.EnemyTargetable:
                case TriggerKind.EnemyUntargetable:
                    if (IsEnemy(trigger, s) && s.Count == Math.Max(1, trigger.Occurrence))
                        return s.What;
                    break;

                case TriggerKind.EnemyCasts:
                    // Any caster, unless one was chosen
                    var sameAbility = s.ActionId == trigger.ActionId ||
                                      trigger.ActionName.Length > 0 && NameComparer.Equals(s.ActionName, trigger.ActionName);
                    var anyCaster = trigger.EnemyNameId == 0 && trigger.EnemyName.Length == 0;
                    if (sameAbility && (anyCaster || IsEnemy(trigger, s)))
                        return s.What;
                    break;
            }
        }

        return null;
    }

    private static bool IsEnemy(PhaseTrigger trigger, Seen s) =>
        (trigger.EnemyNameId != 0 && s.NameId == trigger.EnemyNameId) ||
        (trigger.EnemyName.Length > 0 && NameComparer.Equals(s.Name, trigger.EnemyName));

    private static string ActionName(uint id)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<LAction>();
        return sheet.TryGetRow(id, out var row) ? row.Name.ToString() : $"ability {id}";
    }

    public static string Ordinal(int n) => n switch
    {
        1 => "1st",
        2 => "2nd",
        3 => "3rd",
        _ => $"{n}th",
    };

    private static int Add(Dictionary<string, int> counts, string key)
    {
        counts.TryGetValue(key, out var count);
        counts[key] = ++count;
        return count;
    }
}
