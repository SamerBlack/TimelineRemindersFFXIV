using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using LAction = Lumina.Excel.Sheets.Action;

namespace TimelineReminders;

// Reads one fight from an FFLogs report: its phases, boss casts, how hard they hit,
// and when enemies became targetable (to suggest phase triggers).
public static class FflogsImport
{
    public sealed record FightSummary(int Id, string Name, int EncounterId, double StartMs, double EndMs,
                                      bool Kill, string Furthest, double Percent);

    public sealed record ReportSummary(string Code, string Title, List<FightSummary> Fights,
                                       Dictionary<int, Dictionary<int, string>> PhaseNames);

    public sealed record ImportedPhase(string Name, double StartSeconds, double LengthSeconds,
                                       string? SuggestedEnemy, int SuggestedOccurrence)
    {
        // When this phase's enrage hit (on the phase's clock), if the pull reached it. 0 = not seen
        public double EnrageSeconds { get; set; }
    }

    // An enrage hit does absurd damage (the "9,999,999" kind); no normal mechanic comes close
    private const double EnrageDamage = 1_000_000;

    // Is this boss ability the phase's enrage?
    private static bool LooksLikeEnrage(BossCast cast, bool wipe) =>
        cast.Name.Contains("enrage", StringComparison.OrdinalIgnoreCase) ||
        (wipe && cast.BiggestHit >= EnrageDamage && cast.PlayersHit >= 4);

    public sealed record ImportedFight(FightSummary Fight, List<ImportedPhase> Phases,
                                       List<(int Phase, BossCast Cast)> Casts, List<string> Warnings);

    // Runs one part of the import and says which part failed
    private static async Task<T> Step<T>(string what, Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"While {what}: {e.Message}", e);
        }
    }

    // Runs an optional part of the import; if it fails, notes it and carries on
    private static async Task<List<JsonElement>> Optional(string what, List<string> warnings,
                                                          Func<Task<List<JsonElement>>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            warnings.Add(what == "targetable"
                ? "FFLogs couldn't say when enemies became targetable, so the suggested triggers are based on " +
                  "which new enemy starts casting first in each phase. Worth a quick check."
                : $"Couldn't read {what} ({e.Message}). Imported the rest without it.");
            Plugin.Log.Warning(e, $"FFLogs import: {what} failed");
            return new List<JsonElement>();
        }
    }

    // "https://www.fflogs.com/reports/AbC123#fight=12" -> ("AbC123", 12). Fight is null if not given or "last".
    public static bool TryParseLink(string link, out string code, out int? fightId, out bool lastFight)
    {
        code = string.Empty;
        fightId = null;
        lastFight = false;

        var codeMatch = Regex.Match(link, @"reports/([A-Za-z0-9]+)");
        if (!codeMatch.Success)
        {
            // A bare report code works too
            var bare = link.Trim();
            if (!Regex.IsMatch(bare, @"^[A-Za-z0-9]{10,}$"))
                return false;
            code = bare;
        }
        else
        {
            code = codeMatch.Groups[1].Value;
        }

        var fightMatch = Regex.Match(link, @"fight=(\d+|last)");
        if (fightMatch.Success)
        {
            if (fightMatch.Groups[1].Value == "last")
                lastFight = true;
            else
                fightId = int.Parse(fightMatch.Groups[1].Value);
        }
        return true;
    }

    public static async Task<ReportSummary> LoadReportAsync(FflogsClient client, string code)
    {
        const string query = @"query($code: String!) {
  reportData { report(code: $code) {
    title
    fights { id name encounterID startTime endTime kill lastPhase lastPhaseIsIntermission fightPercentage
             phaseTransitions { id startTime } }
    phases { encounterID phases { id name isIntermission } }
  } } }";

        var data = await client.QueryAsync(query, new { code }).ConfigureAwait(false);
        var report = data.GetProperty("reportData").GetProperty("report");
        if (report.ValueKind == JsonValueKind.Null)
            throw new InvalidOperationException("That log wasn't found, or it isn't public.");

        // Phase names per encounter
        var phaseNames = new Dictionary<int, Dictionary<int, string>>();
        if (report.TryGetProperty("phases", out var phaseSets) && phaseSets.ValueKind == JsonValueKind.Array)
        {
            foreach (var set in phaseSets.EnumerateArray())
            {
                var names = new Dictionary<int, string>();
                if (set.TryGetProperty("phases", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in list.EnumerateArray())
                        names[p.GetProperty("id").GetInt32()] = p.GetProperty("name").GetString() ?? "";
                }
                phaseNames[set.GetProperty("encounterID").GetInt32()] = names;
            }
        }

        var fights = new List<FightSummary>();
        foreach (var f in report.GetProperty("fights").EnumerateArray())
        {
            var encounter = f.GetProperty("encounterID").GetInt32();
            if (encounter == 0)
                continue; // trash

            var kill = f.TryGetProperty("kill", out var k) && k.ValueKind == JsonValueKind.True;
            var furthest = "";
            if (f.TryGetProperty("lastPhase", out var lp) && lp.ValueKind == JsonValueKind.Number)
            {
                var intermission = f.TryGetProperty("lastPhaseIsIntermission", out var li) &&
                                   li.ValueKind == JsonValueKind.True;
                furthest = intermission ? $"Intermission {lp.GetInt32()}" : $"P{lp.GetInt32()}";
            }
            var percent = f.TryGetProperty("fightPercentage", out var fp) && fp.ValueKind == JsonValueKind.Number
                ? fp.GetDouble()
                : 0;

            fights.Add(new FightSummary(f.GetProperty("id").GetInt32(), f.GetProperty("name").GetString() ?? "",
                encounter, f.GetProperty("startTime").GetDouble(), f.GetProperty("endTime").GetDouble(),
                kill, furthest, percent));
        }

        return new ReportSummary(code, report.GetProperty("title").GetString() ?? code, fights, phaseNames);
    }

    public static async Task<ImportedFight> LoadFightAsync(FflogsClient client, ReportSummary report,
                                                           FightSummary fight)
    {
        // Phase starts, from the fight's phase transitions
        const string phaseQuery = @"query($code: String!, $fight: Int!) {
  reportData { report(code: $code) {
    fights(fightIDs: [$fight]) { phaseTransitions { id startTime } }
    masterData { actors(type: ""NPC"") { id name subType } abilities { gameID name } }
  } } }";
        var warnings = new List<string>();
        var data = await Step("reading the pull's phases and enemies",
            () => client.QueryAsync(phaseQuery, new { code = report.Code, fight = fight.Id })).ConfigureAwait(false);
        var reportData = data.GetProperty("reportData").GetProperty("report");

        var transitions = new List<(int Id, double Start)>();
        var fightJson = reportData.GetProperty("fights")[0];
        if (fightJson.TryGetProperty("phaseTransitions", out var pts) && pts.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in pts.EnumerateArray())
                transitions.Add((t.GetProperty("id").GetInt32(), (t.GetProperty("startTime").GetDouble() - fight.StartMs) / 1000));
        }
        transitions = transitions.Where(t => t.Start >= -1).OrderBy(t => t.Start).ToList();
        if (transitions.Count == 0 || transitions[0].Start > 1)
            transitions.Insert(0, (transitions.Count == 0 ? 1 : 0, 0));

        report.PhaseNames.TryGetValue(fight.EncounterId, out var names);
        var duration = (fight.EndMs - fight.StartMs) / 1000;

        var actorNames = new Dictionary<int, string>();
        var bosses = new HashSet<int>();     // actors FFLogs marks as bosses (not adds)
        var master = reportData.GetProperty("masterData");
        foreach (var a in master.GetProperty("actors").EnumerateArray())
        {
            if (!a.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number)
                continue;
            actorNames[id.GetInt32()] = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            if (a.TryGetProperty("subType", out var sub) && sub.GetString() is { } kind &&
                kind.Equals("Boss", StringComparison.OrdinalIgnoreCase))
                bosses.Add(id.GetInt32());
        }
        var abilityNames = new Dictionary<uint, string>();
        foreach (var a in master.GetProperty("abilities").EnumerateArray())
        {
            if (a.TryGetProperty("gameID", out var g) && g.ValueKind == JsonValueKind.Number)
                abilityNames[(uint)g.GetDouble()] = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        }

        // Events: enemy casts, damage players took, and targetability changes
        var casts = await Step("reading boss casts",
            () => LoadEventsAsync(client, report.Code, fight, "Casts", "Enemies", null)).ConfigureAwait(false);
        var damage = await Optional("how hard each ability hit", warnings,
            () => LoadEventsAsync(client, report.Code, fight, "DamageTaken", "Friendlies", null)).ConfigureAwait(false);
        var targetability = await Optional("targetable", warnings,
            () => LoadEventsAsync(client, report.Code, fight, null, "Enemies",
                "type = \"targetabilityupdate\"")).ConfigureAwait(false);

        double Seconds(JsonElement e) => (Num(e, "timestamp") - fight.StartMs) / 1000;
        int PhaseAt(double seconds)
        {
            var index = 0;
            for (var i = 0; i < transitions.Count; i++)
            {
                if (seconds >= transitions[i].Start)
                    index = i;
            }
            return index;
        }

        // Boss casts: a cast bar start ("begincast") or an instant use ("cast" with no cast bar before it)
        var bossCasts = new List<(double Start, double CastSeconds, uint Ability)>();
        var pendingBars = new List<(double Start, double CastSeconds, uint Ability)>();
        foreach (var e in casts)
        {
            var type = Str(e, "type");
            var ability = (uint)Num(e, "abilityGameID");
            if (ability == 0)
                continue;
            var t = Seconds(e);

            if (type == "begincast")
            {
                var bar = Num(e, "duration") / 1000;
                pendingBars.Add((t, bar, ability));
                bossCasts.Add((t, bar, ability));
            }
            else if (type == "cast")
            {
                // A cast that finishes a cast bar was already counted at its start
                var fromBar = pendingBars.FindIndex(b => b.Ability == ability && t - b.Start <= b.CastSeconds + 2);
                if (fromBar >= 0)
                    pendingBars.RemoveAt(fromBar);
                else
                    bossCasts.Add((t, 0, ability));
            }
        }

        // Several copies of a boss casting the same thing at once count as one
        bossCasts = bossCasts.OrderBy(c => c.Start).ToList();
        var merged = new List<(double Start, double CastSeconds, uint Ability)>();
        foreach (var c in bossCasts)
        {
            if (merged.Any(m => m.Ability == c.Ability && Math.Abs(m.Start - c.Start) < 0.5))
                continue;
            merged.Add(c);
        }

        // How each cast hit: players hit and the biggest unmitigated hit, matched by ability and time
        var hits = damage
            .Select(e => (Time: Seconds(e), Ability: (uint)Num(e, "abilityGameID"), Target: (int)Num(e, "targetID"),
                          Amount: Math.Max(Num(e, "unmitigatedAmount"), Num(e, "amount"))))
            .Where(h => h.Ability != 0)
            .ToList();

        var result = new List<(int Phase, BossCast Cast)>();
        foreach (var c in merged)
        {
            var hitTime = c.Start + c.CastSeconds;
            var matching = hits.Where(h => h.Ability == c.Ability && h.Time >= hitTime - 1 && h.Time <= hitTime + 4).ToList();
            var phase = PhaseAt(c.Start);
            result.Add((phase, new BossCast
            {
                TimeSeconds = Math.Round(c.Start - transitions[phase].Start, 1),
                CastSeconds = Math.Round(c.CastSeconds, 1),
                ActionId = c.Ability,
                Name = AbilityName(c.Ability, abilityNames),
                PlayersHit = matching.Select(h => h.Target).Distinct().Count(),
                BiggestHit = matching.Count == 0 ? 0 : matching.Max(h => h.Amount),
            }));
        }

        // Instant hits that never showed up as casts (e.g. some raidwides), one per burst of hits
        foreach (var group in hits.GroupBy(h => h.Ability))
        {
            if (merged.Any(c => c.Ability == group.Key))
                continue;
            var name = AbilityName(group.Key, abilityNames);
            if (name.Equals("attack", StringComparison.OrdinalIgnoreCase) || name.Length == 0)
                continue; // auto-attacks

            double? burstStart = null;
            var burst = new List<(double Time, uint Ability, int Target, double Amount)>();
            foreach (var h in group.OrderBy(h => h.Time).Append((Time: double.MaxValue, Ability: 0u, Target: 0, Amount: 0d)))
            {
                if (burstStart != null && h.Time - burstStart > 2)
                {
                    var phase = PhaseAt(burstStart.Value);
                    result.Add((phase, new BossCast
                    {
                        TimeSeconds = Math.Round(burstStart.Value - transitions[phase].Start, 1),
                        ActionId = group.Key,
                        Name = name,
                        PlayersHit = burst.Select(b => b.Target).Distinct().Count(),
                        BiggestHit = burst.Max(b => b.Amount),
                    }));
                    burst.Clear();
                    burstStart = null;
                }
                if (h.Time == double.MaxValue)
                    break;
                burstStart ??= h.Time;
                burst.Add(h);
            }
        }

        // Phases, with a suggested "enemy appears" trigger for each phase after the first
        var targetableEvents = targetability
            .Where(e => Num(e, "targetable") >= 1)
            .Select(e => (Time: Seconds(e), Actor: (int)Num(e, "sourceID")))
            .OrderBy(e => e.Time)
            .ToList();

        // Who cast what and when (for the fallback trigger suggestion)
        var casterEvents = casts
            .Select(e => (Time: Seconds(e), Actor: (int)Num(e, "sourceID"), Instance: (int)Num(e, "sourceInstance")))
            .Where(c => c.Actor != 0)
            .OrderBy(c => c.Time)
            .ToList();

        var phases = new List<ImportedPhase>();
        for (var i = 0; i < transitions.Count; i++)
        {
            var start = transitions[i].Start;
            var end = i + 1 < transitions.Count ? transitions[i + 1].Start : duration;
            var name = names != null && names.TryGetValue(transitions[i].Id, out var n) && n.Length > 0
                ? Phase.CleanName(n)
                : $"Phase {i + 1}";

            string? suggested = null;
            var occurrence = 1;
            if (i > 0)
            {
                // The first enemy to become targetable for the first time around this phase's start
                var seenActors = new HashSet<int>(targetableEvents.Where(e => e.Time < start - 3).Select(e => e.Actor));
                var first = targetableEvents.FirstOrDefault(e => e.Time >= start - 3 && e.Time <= start + 15 &&
                                                                 !seenActors.Contains(e.Actor));
                if (first.Actor != 0 && actorNames.TryGetValue(first.Actor, out var enemy) && enemy.Length > 0)
                {
                    suggested = enemy;
                    // Which one of that name it is (a new one, not one coming back)
                    occurrence = targetableEvents
                        .Where(e => e.Time <= first.Time && actorNames.TryGetValue(e.Actor, out var other) && other == enemy)
                        .Select(e => e.Actor).Distinct().Count();
                }
                else
                {
                    // Fallback: the first boss (never an add) that starts casting in this phase and is a new
                    // copy - one that never cast anything before. A boss coming back as a new copy is the 2nd one.
                    var earlierCopies = new HashSet<(int, int)>(casterEvents
                        .Where(c => c.Time < start - 3)
                        .Select(c => (c.Actor, c.Instance)));
                    var newBoss = casterEvents
                        .Where(c => c.Time >= start - 3 && c.Time <= start + 30 && bosses.Contains(c.Actor))
                        .FirstOrDefault(c => !earlierCopies.Contains((c.Actor, c.Instance)));
                    if (newBoss.Actor != 0 && actorNames.TryGetValue(newBoss.Actor, out var bossName) && bossName.Length > 0)
                    {
                        suggested = bossName;
                        occurrence = casterEvents
                            .Where(c => c.Time <= newBoss.Time && actorNames.GetValueOrDefault(c.Actor, "") == bossName)
                            .Select(c => (c.Actor, c.Instance))
                            .Distinct()
                            .Count();
                    }
                }
            }

            phases.Add(new ImportedPhase(name, start, Math.Max(1, end - start), suggested, Math.Max(1, occurrence)));
        }

        // Enrages: the first enrage-looking hit in each phase marks how long that phase can last at most
        foreach (var (phase, cast) in result.OrderBy(r => r.Cast.HitSeconds))
        {
            if (!LooksLikeEnrage(cast, !fight.Kill))
                continue;
            cast.IsEnrage = true;
            if (phase < phases.Count && phases[phase].EnrageSeconds == 0)
                phases[phase].EnrageSeconds = Math.Round(cast.HitSeconds, 1);
        }

        return new ImportedFight(fight, phases, result.OrderBy(r => r.Phase).ThenBy(r => r.Cast.TimeSeconds).ToList(),
            warnings);
    }

    // Fetches every page of events for a fight
    private static async Task<List<JsonElement>> LoadEventsAsync(FflogsClient client, string code, FightSummary fight,
                                                                 string? dataType, string? hostility, string? filter)
    {
        const string query = @"query($code: String!, $fight: Int!, $start: Float, $end: Float,
                                     $type: EventDataType, $host: HostilityType, $filter: String) {
  reportData { report(code: $code) {
    events(fightIDs: [$fight], startTime: $start, endTime: $end, dataType: $type, hostilityType: $host,
           filterExpression: $filter, limit: 10000) { data nextPageTimestamp }
  } } }";

        var events = new List<JsonElement>();
        double? start = fight.StartMs;
        for (var page = 0; page < 30 && start != null; page++)
        {
            var data = await client.QueryAsync(query, new
            {
                code,
                fight = fight.Id,
                start,
                end = fight.EndMs,
                type = dataType,
                host = hostility,
                filter,
            }).ConfigureAwait(false);

            var result = data.GetProperty("reportData").GetProperty("report").GetProperty("events");
            if (result.TryGetProperty("data", out var list) && list.ValueKind == JsonValueKind.Array)
                events.AddRange(list.EnumerateArray().Select(e => e.Clone()));

            start = result.TryGetProperty("nextPageTimestamp", out var next) && next.ValueKind == JsonValueKind.Number
                ? next.GetDouble()
                : null;
        }
        return events;
    }

    // The ability name in the player's own game language when possible
    private static string AbilityName(uint id, Dictionary<uint, string> fromLog)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<LAction>();
        if (sheet.TryGetRow(id, out var row) && row.Name.ToString() is { Length: > 0 } local)
            return local;
        return fromLog.TryGetValue(id, out var name) ? name : $"Ability {id}";
    }

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // Puts an imported fight into a preset
    public static string Apply(Preset preset, ImportedFight fight, bool phasesToo, bool triggersToo, bool bossToo,
                               string source)
    {
        var phases = preset.EnsurePhases();
        var changes = new List<string>();
        var enrages = new List<string>();

        if (phasesToo)
        {
            for (var i = 0; i < fight.Phases.Count; i++)
            {
                var imported = fight.Phases[i];
                if (i >= phases.Count)
                {
                    phases.Add(new Phase { Trigger = new PhaseTrigger { Kind = TriggerKind.Manual } });
                    changes.Add($"added P{i + 1}");
                }
                phases[i].Name = imported.Name;

                if (imported.EnrageSeconds > 0)
                {
                    // The enrage is the longest the phase can last, so plan for that
                    phases[i].EnrageSeconds = imported.EnrageSeconds;
                    phases[i].LengthSeconds = Math.Ceiling(imported.EnrageSeconds);
                    enrages.Add($"P{i + 1} at {TimeText.Format(imported.EnrageSeconds)}");
                }
                // A phase whose enrage is known keeps that as its length (a kill is always shorter).
                // The last phase of a wipe was cut short, so don't use it as a planned length either.
                else if (phases[i].EnrageSeconds <= 0 && (i < fight.Phases.Count - 1 || fight.Fight.Kill))
                {
                    phases[i].LengthSeconds = Math.Round(imported.LengthSeconds);
                }
            }
            changes.Add("phase names and lengths");
            if (enrages.Count > 0)
                changes.Add("enrage for " + string.Join(", ", enrages));
        }

        if (triggersToo)
        {
            var set = 0;
            for (var i = 1; i < fight.Phases.Count && i < phases.Count; i++)
            {
                var imported = fight.Phases[i];
                var trigger = phases[i].Trigger;
                // Only phases still "Manually", or whose trigger an earlier import set (never your own)
                if (trigger.Kind != TriggerKind.Manual && !trigger.FromImport)
                    continue;
                if (imported.SuggestedEnemy == null)
                {
                    // A previous import's guess that this import can't back up: back to manual
                    if (trigger.FromImport)
                    {
                        trigger.Kind = TriggerKind.Manual;
                        trigger.FromImport = false;
                        set++;
                    }
                    continue;
                }
                trigger.Kind = TriggerKind.EnemyAppears;
                trigger.EnemyName = imported.SuggestedEnemy;
                trigger.EnemyNameId = 0;
                trigger.Occurrence = imported.SuggestedOccurrence;
                trigger.FromImport = true;
                set++;
            }
            if (set > 0)
                changes.Add($"{set} trigger(s)");
        }

        if (bossToo)
        {
            preset.BossCasts.Clear();
            foreach (var (phase, cast) in fight.Casts)
            {
                if (phase >= phases.Count)
                    continue;
                cast.PhaseId = phases[phase].Id;
                preset.BossCasts.Add(cast);
            }
            preset.FflogsSource = source;
            changes.Add($"{preset.BossCasts.Count} boss ability uses");
        }

        return changes.Count == 0 ? "Nothing was changed." : "Imported " + string.Join(", ", changes) + ".";
    }
}
