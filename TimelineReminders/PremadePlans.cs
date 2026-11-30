using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using TimelineReminders.Windows;

namespace TimelineReminders;

// Mitigation plans that come with the plugin (Plans/*.json), turned into a preset for one slot and job.
//
// A plan lists each mechanic (phase, when it hits, its name) and, per slot, what to press, written the
// way mit sheets write it: "Rep/Party Mit", "Concit/Soil", "Zoe EukProg/Kera", "(Early) Soil".
// A code can carry its own time and a hint: "Feint@21.9|at the start of the Mirror Image cast".
public static class PremadePlans
{
    public sealed class PlanPhase
    {
        public string Name { get; set; } = string.Empty;
        public double Length { get; set; }
        public string? Enemy { get; set; }        // the phase starts when this enemy appears
        public int Occurrence { get; set; } = 1;

        // ...or when this ability starts casting (any caster)
        public uint CastId { get; set; }
        public string CastName { get; set; } = string.Empty;

        // How far into the phase the trigger happens, so the clock still matches the reference log
        public double Offset { get; set; }

        // When the phase's enrage hits (0 = none known)
        public double Enrage { get; set; }
    }

    public sealed class Mechanic
    {
        public int Phase { get; set; }            // 1-based
        public string Name { get; set; } = string.Empty;
        public double Hit { get; set; }           // seconds into the phase
        public string? Option { get; set; }       // tank rows: "standard"/"alt" (P1 invulns), "71" (7/1 Akh Morn)

        // Tank rows split by job priority instead of main/off tank: the tank whose job comes first
        // in this list takes the "First" column, the other one the "Second"
        public List<string>? Priority { get; set; }

        public Dictionary<string, string> Cells { get; set; } = new();
    }

    // Choices for a tank's personal cooldowns (the tank-combo sheets)
    public sealed record TankChoice(string CoTank, bool MainTank, bool AltInvuln, bool SevenOne);

    public sealed class PlanCast
    {
        public int Phase { get; set; }
        public double Start { get; set; }
        public double Cast { get; set; }
        public uint Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Hit { get; set; }
        public double Big { get; set; }
    }

    public sealed class Plan
    {
        public string Name { get; set; } = string.Empty;
        public string DutyName { get; set; } = string.Empty;

        // false: the tank sheets don't split main and off tank (each job has one column)
        public bool TankRoles { get; set; } = true;

        public List<PlanPhase> Phases { get; set; } = new();
        public List<Mechanic> Mechanics { get; set; } = new();

        // Tank personal cooldowns. Cells are keyed "<main tank job>/<off tank job> MT|OT"
        public List<Mechanic> TankMechanics { get; set; } = new();

        public List<PlanCast> BossCasts { get; set; } = new();
    }

    // The slots a sheet has columns for
    public static readonly (string Key, string Label)[] Slots =
    {
        ("T1", "Tank 1"), ("T2", "Tank 2"), ("SCH", "Scholar"), ("SGE", "Sage"), ("WHM", "White Mage"),
        ("AST", "Astrologian"), ("M1", "Melee 1"), ("M2", "Melee 2"), ("PR", "Physical ranged"),
        ("PR2", "Second physical ranged"), ("CA", "Caster"), ("CA2", "Second caster"),
    };

    // The slots a plan has columns for
    public static IEnumerable<(string Key, string Label)> SlotsIn(Plan plan)
    {
        var used = plan.Mechanics.SelectMany(m => m.Cells.Keys).ToHashSet();
        if (plan.TankMechanics.Count > 0)
            used.UnionWith(new[] { "T1", "T2" });
        return Slots.Where(s => used.Contains(s.Key));
    }

    private static readonly string[] Tanks = { "PLD", "WAR", "DRK", "GNB" };
    private static readonly string[] Melee = { "MNK", "DRG", "NIN", "SAM", "RPR", "VPR" };
    private static readonly string[] Ranged = { "BRD", "MCH", "DNC" };
    private static readonly string[] Casters = { "BLM", "SMN", "RDM", "PCT" };

    // Which jobs can fill a slot
    public static string[] JobsFor(string slot) => slot switch
    {
        "T1" or "T2" => Tanks,
        "M1" or "M2" => Melee,
        "PR" or "PR2" => Ranged,
        "CA" or "CA2" => Casters,
        _ => new[] { slot },
    };

    // Which slots a job can fill
    public static IEnumerable<(string Key, string Label)> SlotsFor(string jobAbbr) =>
        Slots.Where(s => JobsFor(s.Key).Contains(jobAbbr));

    // Sheet codes -> English ability names. Codes that differ by job list one name per job.
    private static readonly Dictionary<string, Dictionary<string, string>> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Rep"] = Any("Reprisal"),
        ["Feint"] = Any("Feint"),
        ["Addle"] = Any("Addle"),
        ["Party Mit"] = new()
        {
            ["PLD"] = "Divine Veil", ["WAR"] = "Shake It Off", ["DRK"] = "Dark Missionary", ["GNB"] = "Heart of Light",
            ["BRD"] = "Troubadour", ["MCH"] = "Tactician", ["DNC"] = "Shield Samba",
        },
        ["Short CD M1"] = ShortTankCd(),
        ["Short CD M2"] = ShortTankCd(),
        ["Dismantle"] = new() { ["MCH"] = "Dismantle" },
        ["Barrier"] = new() { ["RDM"] = "Magick Barrier" },

        ["Concit"] = Any("Succor"),               // shown as Concitation once learned
        ["Soil"] = Any("Sacred Soil"),
        ["Spread-Lo"] = Any("Deployment Tactics"),
        ["Exp"] = Any("Expedient"),
        ["Fey"] = Any("Fey Illumination"),
        ["Seraph"] = Any("Summon Seraph"),
        ["Seraphism"] = Any("Seraphism"),
        ["ism"] = Any("Seraphism"),               // "Seraph/ism" = Seraph, then Seraphism
        ["Consolation"] = Any("Consolation"),
        ["Recit"] = Any("Recitation"),

        ["EukProg"] = Any("Eukrasian Prognosis"),
        ["Zoe"] = Any("Zoe"),
        ["Kera"] = Any("Kerachole"),
        ["Holos"] = Any("Holos"),
        ["Panhaima"] = Any("Panhaima"),
        ["Sophia"] = Any("Philosophia"),
        ["Philosophia"] = Any("Philosophia"),

        ["Confession"] = Any("Plenary Indulgence"),
        ["Temp"] = Any("Temperance"),
        ["Caress"] = Any("Divine Caress"),
        ["Bell"] = Any("Liturgy of the Bell"),

        ["CU"] = Any("Collective Unconscious"),
        ["Neutral"] = Any("Neutral Sect"),
        ["Sun"] = Any("Sun Sign"),
        ["Macro"] = Any("Macrocosmos"),

        // Tank personal cooldowns (lowest rank; shown as the rank you have)
        ["Rampart"] = Any("Rampart"),
        ["Provoke"] = Any("Provoke"),
        ["Holmgang"] = Any("Holmgang"),
        ["Thrill"] = Any("Thrill of Battle"),
        ["Bloodwhetting"] = Any("Raw Intuition"),
        ["Damnation"] = Any("Vengeance"),
        ["Nascent"] = Any("Nascent Flash"),
        ["Bolide"] = Any("Superbolide"),
        ["Camo"] = Any("Camouflage"),
        ["HoC"] = Any("Heart of Stone"),
        ["Great Nebula"] = Any("Nebula"),
        ["Hallowed"] = Any("Hallowed Ground"),
        ["Hallowed Ground"] = Any("Hallowed Ground"),
        ["Bulwark"] = Any("Bulwark"),
        ["Sheltron"] = Any("Sheltron"),
        ["Guardian"] = Any("Sentinel"),
        ["Intervention"] = Any("Intervention"),
        ["Living Dead"] = Any("Living Dead"),
        ["Dark Mind"] = Any("Dark Mind"),
        ["TBN"] = Any("The Blackest Night"),
        ["Oblation"] = Any("Oblation"),
        ["Shadowed Vigil"] = Any("Shadow Wall"),
        ["Shadow Wall"] = Any("Shadow Wall"),
        ["Reprisal"] = Any("Reprisal"),
        ["Vengeance"] = Any("Vengeance"),
        ["Nebula"] = Any("Nebula"),
        ["Sentinel"] = Any("Sentinel"),
        ["Star"] = Any("Earthly Star"),
        ["Whispering Dawn"] = Any("Whispering Dawn"),
        ["Horo"] = Any("Horoscope"),
        ["Physis"] = Any("Physis"),
        ["Equilibrium"] = Any("Equilibrium"),

        // Generic tank cooldowns ("Omnitank" sheets), one per tank job
        ["Invuln"] = new() { ["WAR"] = "Holmgang", ["PLD"] = "Hallowed Ground", ["DRK"] = "Living Dead", ["GNB"] = "Superbolide" },
        ["40%"] = new() { ["WAR"] = "Vengeance", ["PLD"] = "Sentinel", ["DRK"] = "Shadow Wall", ["GNB"] = "Nebula" },
        ["90s"] = new() { ["WAR"] = "Thrill of Battle", ["PLD"] = "Bulwark", ["DRK"] = "Dark Mind", ["GNB"] = "Camouflage" },
        ["Short Mit"] = new() { ["WAR"] = "Raw Intuition", ["PLD"] = "Sheltron", ["DRK"] = "The Blackest Night", ["GNB"] = "Heart of Stone" },
        ["Buddy"] = new() { ["WAR"] = "Nascent Flash", ["PLD"] = "Intervention", ["DRK"] = "The Blackest Night", ["GNB"] = "Heart of Stone" },
    };

    // Codes that are only a note (no ability), shown as text
    private static readonly HashSet<string> TextOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tank LB", "Healer LB", "Everything", "Buddy Mit", "Personals M1", "Personals M2", "Assist Tanks",
    };

    // "Kitchen Sink": every personal mitigation the tank has, used on themselves (not the invuln)
    private static readonly Dictionary<string, string[]> KitchenSink = new()
    {
        ["WAR"] = new[] { "Rampart", "Vengeance", "Thrill of Battle", "Raw Intuition" },
        ["PLD"] = new[] { "Rampart", "Sentinel", "Bulwark", "Sheltron" },
        ["DRK"] = new[] { "Rampart", "Shadow Wall", "Dark Mind", "The Blackest Night", "Oblation" },
        ["GNB"] = new[] { "Rampart", "Nebula", "Camouflage", "Heart of Stone" },
    };

    // Short labels for codes whose ability name doesn't say what to do
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Spread-Lo"] = "Spread Adlo (Deployment)",
        ["Short CD M1"] = "short CD on Melee 1",
        ["Short CD M2"] = "short CD on Melee 2",
        ["Kitchen Sink"] = "Kitchen sink (every personal mit)",
        ["Everything"] = "Everything (all your healing cooldowns)",
        ["Buddy Mit"] = "Buddy mit on your co-tank",
        ["Personals M1"] = "Personal mits on Melee 1",
        ["Personals M2"] = "Personal mits on Melee 2",
        ["Assist Tanks"] = "Help the tanks",
    };

    // Does the plan have tank rows with this option? ("alt", "71")
    public static bool HasOption(Plan plan, string option) => plan.TankMechanics.Any(m => m.Option == option);

    // The tank jobs a plan has personal cooldowns for, as a co-tank of `job`
    public static IEnumerable<string> CoTanksFor(Plan plan, string job)
    {
        if (!Tanks.Contains(job))
            return Enumerable.Empty<string>();

        // Generic tank sheets (main/off tank or priority columns) work with any co-tank
        var keys = plan.TankMechanics.SelectMany(m => m.Cells.Keys).ToList();
        if (keys.Any(k => !k.Contains('/')))
            return Tanks.OrderBy(j => j);

        return keys
            .Select(k => k.Split(' ')[0].Split('/'))
            .Where(p => p.Length == 2 && (p[0] == job || p[1] == job))
            .Select(p => p[0] == job ? p[1] : p[0])
            .Distinct()
            .OrderBy(j => j);
    }

    private static Dictionary<string, string> Any(string name) => new() { ["*"] = name };

    private static Dictionary<string, string> ShortTankCd() => new()
    {
        ["PLD"] = "Intervention", ["WAR"] = "Nascent Flash", ["DRK"] = "The Blackest Night", ["GNB"] = "Heart of Stone",
    };

    // How many seconds before the hit a reminder says "press now"
    private const double Lead = 3, EarlyLead = 8, LateLead = 1;

    // A use of the same ability by this slot within this many seconds is the sheet showing it still active
    private const double StillActive = 25;

    private static List<Plan>? plans;

    public static IReadOnlyList<Plan> All()
    {
        if (plans != null)
            return plans;

        plans = new List<Plan>();
        var assembly = typeof(PremadePlans).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Plans.")).OrderBy(n => n))
        {
            try
            {
                using var stream = assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                if (JsonSerializer.Deserialize<Plan>(reader.ReadToEnd()) is { } plan)
                    plans.Add(plan);
            }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, $"Couldn't read the premade plan {resource}");
            }
        }
        return plans;
    }

    // The duty a plan is for (0 if the game doesn't have it)
    public static (uint DutyId, uint TerritoryId, string Name) DutyOf(Plan plan)
    {
        var duty = Duty.All.FirstOrDefault(d => d.Name.Contains(plan.DutyName, StringComparison.OrdinalIgnoreCase));
        return (duty.DutyId, duty.TerritoryId, duty.Name ?? plan.DutyName);
    }

    // Fills `preset` with the plan for one slot and job: phases, triggers, boss abilities and reminders.
    // Returns how many reminders were made.
    public static int Apply(Plan plan, Preset preset, string slot, string jobAbbr, TankChoice? tank = null)
    {
        // Phases, started by the boss of each phase appearing
        preset.Phases = plan.Phases.Select((p, i) => new Phase
        {
            Name = p.Name,
            LengthSeconds = p.Length,
            OffsetSeconds = p.Offset,
            EnrageSeconds = p.Enrage,
            Trigger = i == 0
                ? new PhaseTrigger { Kind = TriggerKind.Pull }
                : p.CastId != 0
                    ? new PhaseTrigger { Kind = TriggerKind.EnemyCasts, ActionId = p.CastId, ActionName = p.CastName, FromImport = true }
                : p.Enemy != null
                    ? new PhaseTrigger { Kind = TriggerKind.EnemyAppears, EnemyName = p.Enemy, Occurrence = p.Occurrence, FromImport = true }
                    : new PhaseTrigger { Kind = TriggerKind.Manual },
        }).ToList();
        var phases = preset.Phases;

        // Boss abilities from the reference kill
        preset.BossCasts = plan.BossCasts
            .Where(c => c.Phase >= 1 && c.Phase <= phases.Count)
            .Select(c => new BossCast
            {
                PhaseId = phases[c.Phase - 1].Id,
                TimeSeconds = c.Start,
                CastSeconds = c.Cast,
                ActionId = c.Id,
                Name = GameData.ActionName(c.Id) is { Length: > 0 } local ? local : c.Name,
                PlayersHit = c.Hit,
                BiggestHit = c.Big,
            }).ToList();
        preset.FflogsSource = $"{plan.Name} (premade plan)";

        // Reminders for this slot (plus the Extras column, for the jobs it names)
        var level = Planning.LevelFor(preset).Level;
        var entries = new List<MitigationEntry>();
        var lastUse = new Dictionary<(int Phase, uint Action), double>();

        // Tanks: their personal cooldowns for this tank combo, from the main or off tank's column
        var tankKey = tank == null ? null
            : tank.MainTank ? $"{jobAbbr}/{tank.CoTank} MT" : $"{tank.CoTank}/{jobAbbr} OT";
        var tankRows = tankKey == null ? Enumerable.Empty<Mechanic>()
            : plan.TankMechanics
                .Where(m => m.Option switch
                {
                    "standard" => !tank!.AltInvuln,
                    "alt" => tank!.AltInvuln,
                    "71" => tank!.SevenOne,
                    _ => true,
                })
                .Select(m => new Mechanic
                {
                    Phase = m.Phase, Name = m.Name, Hit = m.Hit,
                    Cells = TankCell(m, tankKey, jobAbbr, tank!) is { } cell ? new() { [slot] = cell } : new(),
                });

        foreach (var mechanic in plan.Mechanics.Concat(tankRows).OrderBy(m => m.Phase).ThenBy(m => m.Hit))
        {
            if (mechanic.Phase < 1 || mechanic.Phase > phases.Count)
                continue;
            var phaseId = phases[mechanic.Phase - 1].Id;

            foreach (var column in new[] { slot, "EX" })
            {
                if (!mechanic.Cells.TryGetValue(column, out var cell))
                    continue;

                foreach (var (fullCode, time, hint) in Parse(cell, mechanic.Hit))
                {
                    // "Party Mit~GNB,DRK": only for those jobs
                    var code = fullCode;
                    var tilde = code.IndexOf('~');
                    if (tilde >= 0)
                    {
                        var jobs = code[(tilde + 1)..].Split(',', StringSplitOptions.TrimEntries);
                        code = code[..tilde].Trim();
                        if (!jobs.Contains(jobAbbr, StringComparer.OrdinalIgnoreCase))
                            continue;
                    }

                    var label = Labels.GetValueOrDefault(code);

                    // Kitchen sink: a reminder for each personal mit, all on yourself
                    if (code.Equals("Kitchen Sink", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!KitchenSink.TryGetValue(jobAbbr, out var personals))
                        {
                            entries.Add(Entry(phaseId, time, 0, Text("Every personal mit", mechanic.Name, hint)));
                            continue;
                        }
                        // Abilities the cell also lists on their own (e.g. "TBN on the 2nd hit") keep their own timing
                        var listedSeparately = Parse(cell, mechanic.Hit)
                            .Select(p => NameFor(p.Code.Split('~')[0].Trim(), jobAbbr))
                            .Where(n => n != null)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);

                        foreach (var personal in personals)
                        {
                            if (listedSeparately.Contains(personal))
                                continue;
                            var id = GameData.ActionIdFor(personal, jobAbbr);
                            if (id == 0)
                                continue;
                            if (lastUse.TryGetValue((mechanic.Phase, id), out var used) && time - used < StillActive)
                                continue;
                            lastUse[(mechanic.Phase, id)] = time;
                            var shown = GameData.ActionName(AbilityRanks.ForLevel(id, level)) ?? personal;
                            entries.Add(Entry(phaseId, time, id, Text(shown, mechanic.Name, hint ?? "on yourself")));
                        }
                        continue;
                    }

                    if (TextOnly.Contains(code))
                    {
                        entries.Add(Entry(phaseId, time, 0, Text(label ?? code, mechanic.Name, hint)));
                        continue;
                    }

                    var english = NameFor(code, jobAbbr);
                    if (english == null)
                    {
                        // Extras for other jobs (e.g. Dismantle on a Bard) just don't apply
                        if (column == slot && !Codes.ContainsKey(code))
                            entries.Add(Entry(phaseId, time, 0, Text(code, mechanic.Name, hint)));
                        continue;
                    }

                    var actionId = GameData.ActionIdFor(english, jobAbbr);
                    if (actionId == 0)
                    {
                        Plugin.Log.Warning($"Premade plan: no {jobAbbr} ability named {english} (code \"{code}\")");
                        continue;
                    }

                    // Listed again while it's still up: the sheet showing it lasting, not a second use
                    if (lastUse.TryGetValue((mechanic.Phase, actionId), out var last) && time - last < StillActive)
                        continue;
                    lastUse[(mechanic.Phase, actionId)] = time;

                    var name = label ?? GameData.ActionName(AbilityRanks.ForLevel(actionId, level)) ?? english;
                    entries.Add(Entry(phaseId, time, actionId, Text(name, mechanic.Name, hint)));
                }
            }
        }

        preset.Entries = entries.OrderBy(e => preset.Phases.FindIndex(p => p.Id == e.PhaseId)).ThenBy(e => e.TimeSeconds).ToList();
        return entries.Count;
    }

    // A tank row's cell for this tank: the exact combo first, then the generic main/off tank column,
    // then (for rows split by job priority) the "First" or "Second" column
    private static string? TankCell(Mechanic row, string comboKey, string job, TankChoice tank)
    {
        if (row.Cells.TryGetValue(comboKey, out var cell))
            return cell;
        if (row.Cells.TryGetValue(tank.MainTank ? "MT" : "OT", out cell))
            return cell;
        if (row.Priority is { Count: > 0 } order)
        {
            var mine = order.IndexOf(job);
            var theirs = order.IndexOf(tank.CoTank);
            var first = mine >= 0 && (theirs < 0 || mine < theirs || (mine == theirs && tank.MainTank));
            if (row.Cells.TryGetValue(first ? "First" : "Second", out cell))
                return cell;
        }
        return null;
    }

    private static MitigationEntry Entry(Guid phaseId, double time, uint actionId, string text) => new()
    {
        PhaseId = phaseId,
        TimeSeconds = Math.Max(0, Math.Round(time, 1)),
        ActionId = actionId,
        Text = text,
    };

    private static string Text(string what, string mechanic, string? hint) =>
        hint == null ? $"{what} – {mechanic}" : $"{what} – {mechanic} ({hint})";

    // The English ability name for a code on this job (null if the job has no such thing)
    private static string? NameFor(string code, string jobAbbr)
    {
        if (!Codes.TryGetValue(code, out var byJob))
            return null;
        return byJob.TryGetValue(jobAbbr, out var name) ? name : byJob.GetValueOrDefault("*");
    }

    // "Rep@5|hint/(Early) Soil/Zoe EukProg" -> each ability with the time to press it and its hint
    private static IEnumerable<(string Code, double Time, string? Hint)> Parse(string cell, double hit)
    {
        foreach (var raw in cell.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = raw;
            string? hint = null;
            var bar = token.IndexOf('|');
            if (bar >= 0)
            {
                hint = token[(bar + 1)..].Trim();
                token = token[..bar].Trim();
            }

            double? at = null;
            var atSign = token.IndexOf('@');
            if (atSign >= 0)
            {
                if (double.TryParse(token[(atSign + 1)..], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var t))
                    at = t;
                token = token[..atSign].Trim();
            }

            var lead = Lead;
            var timing = Regex.Match(token, @"^\((Early|Late)\)\s*", RegexOptions.IgnoreCase);
            if (timing.Success)
            {
                lead = timing.Groups[1].Value.Equals("Early", StringComparison.OrdinalIgnoreCase) ? EarlyLead : LateLead;
                token = token[timing.Length..];
            }
            token = token.TrimEnd('*').Trim();
            var time = at ?? hit - lead;

            // "Zoe EukProg", "Recit Concit": a buff, then the ability it boosts
            var words = token.Split(' ', 2);
            if (words.Length == 2 && (words[0].Equals("Zoe", StringComparison.OrdinalIgnoreCase) ||
                                      words[0].Equals("Recit", StringComparison.OrdinalIgnoreCase)))
            {
                yield return (words[0], time - 1, hint);
                yield return (words[1], time, hint);
                continue;
            }

            yield return (token, time, hint);
        }
    }
}
