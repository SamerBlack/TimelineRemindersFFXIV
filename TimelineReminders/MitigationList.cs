using System;
using System.Collections.Generic;

namespace TimelineReminders;

// The abilities the picker offers, by job. Names are the English in-game names.
// To add or remove an ability, edit the lists below.
public static class MitigationList
{
    private static readonly string[] TankRole = { "Rampart", "Reprisal" };
    private static readonly string[] MeleeRole = { "Feint" };
    private static readonly string[] CasterRole = { "Addle" };

    private static readonly Dictionary<string, string[]> ByJob = new()
    {
        // Tanks
        ["PLD"] = Combine(TankRole, "Sentinel", "Guardian", "Hallowed Ground", "Bulwark", "Divine Veil",
            "Passage of Arms", "Sheltron", "Holy Sheltron", "Intervention", "Cover"),
        ["WAR"] = Combine(TankRole, "Vengeance", "Damnation", "Holmgang", "Thrill of Battle", "Bloodwhetting",
            "Raw Intuition", "Shake It Off", "Nascent Flash"),
        ["DRK"] = Combine(TankRole, "Shadow Wall", "Shadowed Vigil", "Living Dead", "Dark Mind",
            "The Blackest Night", "Oblation", "Dark Missionary"),
        ["GNB"] = Combine(TankRole, "Camouflage", "Nebula", "Great Nebula", "Superbolide", "Heart of Stone",
            "Heart of Corundum", "Heart of Light"),

        // Healers: mitigation, then heals, then abilities that strengthen others (healing up, raid buffs)
        ["WHM"] = Combine(Array.Empty<string>(),
            "Temperance", "Divine Caress", "Divine Benison", "Aquaveil", "Liturgy of the Bell",
            "Cure", "Cure II", "Cure III", "Regen", "Medica", "Medica II", "Medica III",
            "Afflatus Solace", "Afflatus Rapture", "Tetragrammaton", "Benediction", "Asylum", "Assize",
            "Plenary Indulgence"),
        ["SCH"] = Combine(Array.Empty<string>(),
            "Sacred Soil", "Fey Illumination", "Seraphic Illumination", "Expedient", "Consolation",
            "Physick", "Adloquium", "Succor", "Concitation", "Lustrate", "Indomitability", "Excogitation",
            "Whispering Dawn", "Fey Blessing", "Aetherpact", "Summon Seraph", "Seraphism",
            "Protraction", "Deployment Tactics", "Emergency Tactics", "Recitation", "Dissipation",
            "Chain Stratagem"),
        ["AST"] = Combine(Array.Empty<string>(),
            "Collective Unconscious", "Neutral Sect", "Sun Sign", "Macrocosmos", "Celestial Intersection",
            "Exaltation",
            "Benefic", "Benefic II", "Aspected Benefic", "Helios", "Aspected Helios", "Helios Conjunction",
            "Essential Dignity", "Celestial Opposition", "Earthly Star", "Horoscope", "Lady of Crowns",
            "Synastry", "Divination", "The Balance", "The Spear", "The Arrow", "The Bole", "The Ewer", "The Spire"),
        ["SGE"] = Combine(Array.Empty<string>(),
            "Kerachole", "Holos", "Panhaima", "Haima", "Taurochole",
            "Diagnosis", "Prognosis", "Eukrasian Diagnosis", "Eukrasian Prognosis", "Eukrasian Prognosis II",
            "Physis", "Physis II", "Druochole", "Ixochole", "Pepsis", "Rhizomata", "Pneuma", "Zoe",
            "Krasis", "Soteria", "Kardia", "Philosophia"),

        // Melee DPS
        ["MNK"] = Combine(MeleeRole, "Riddle of Earth", "Mantra"),
        ["DRG"] = Combine(MeleeRole),
        ["NIN"] = Combine(MeleeRole, "Shade Shift"),
        ["SAM"] = Combine(MeleeRole, "Third Eye", "Tengentsu"),
        ["RPR"] = Combine(MeleeRole, "Arcane Crest"),
        ["VPR"] = Combine(MeleeRole),

        // Physical ranged DPS
        ["BRD"] = Combine(Array.Empty<string>(), "Troubadour"),
        ["MCH"] = Combine(Array.Empty<string>(), "Tactician", "Dismantle"),
        ["DNC"] = Combine(Array.Empty<string>(), "Shield Samba", "Curing Waltz", "Improvisation"),

        // Casters
        ["BLM"] = Combine(CasterRole, "Manaward"),
        ["SMN"] = Combine(CasterRole, "Radiant Aegis"),
        ["RDM"] = Combine(CasterRole, "Magick Barrier"),
        ["PCT"] = Combine(CasterRole, "Tempera Coat", "Tempera Grassa"),
    };

    // Upgrade chains, lowest rank first. The higher rank replaces the lower one once it's learned
    // (the level each one is learned at comes from the game data).
    private static readonly string[][] Chains =
    {
        new[] { "Sentinel", "Guardian" },
        new[] { "Sheltron", "Holy Sheltron" },
        new[] { "Vengeance", "Damnation" },
        new[] { "Raw Intuition", "Bloodwhetting" },
        new[] { "Shadow Wall", "Shadowed Vigil" },
        new[] { "Nebula", "Great Nebula" },
        new[] { "Heart of Stone", "Heart of Corundum" },
        new[] { "Third Eye", "Tengentsu" },

        // Healers
        new[] { "Medica II", "Medica III" },
        new[] { "Succor", "Concitation" },
        new[] { "Aspected Helios", "Helios Conjunction" },
        new[] { "Eukrasian Prognosis", "Eukrasian Prognosis II" },
        new[] { "Physis", "Physis II" },
    };

    // The name every rank of an ability shares (the lowest rank), e.g. "Shadowed Vigil" -> "Shadow Wall"
    public static string FamilyOf(string englishName)
    {
        foreach (var chain in Chains)
        {
            if (Array.FindIndex(chain, n => n.Equals(englishName, StringComparison.OrdinalIgnoreCase)) >= 0)
                return chain[0];
        }
        return englishName;
    }

    // All ranks of a family, lowest first (just the name itself if it has no upgrades)
    public static IReadOnlyList<string> RanksOf(string family)
    {
        foreach (var chain in Chains)
        {
            if (chain[0].Equals(family, StringComparison.OrdinalIgnoreCase))
                return chain;
        }
        return new[] { family };
    }

    private static string[] Combine(string[] role, params string[] job)
    {
        var all = new string[role.Length + job.Length];
        role.CopyTo(all, 0);
        job.CopyTo(all, role.Length);
        return all;
    }

    // Names for one job, by abbreviation (PLD, WHM, ...)
    public static IReadOnlyCollection<string> NamesFor(string jobAbbr) =>
        ByJob.TryGetValue(jobAbbr, out var names) ? names : Array.Empty<string>();

    // Every name for every job, used by "Any job" presets
    public static HashSet<string> AllNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var names in ByJob.Values)
            foreach (var name in names)
                set.Add(name);
        return set;
    }
}
