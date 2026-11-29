using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace TimelineReminders.Windows;

// The "Import from FFLogs" tab: the API key, then paste a link, pick a pull, see what was found,
// and choose what to apply to the preset selected on the Timeline tab
public class FflogsTab
{
    private static readonly Vector4 Red = new(1f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 Green = new(0.4f, 1f, 0.5f, 1f);

    private readonly Plugin plugin;
    private Preset? target;

    private string link = string.Empty;
    private int? wantedFight;
    private bool wantedLast;

    // Results of the background work (set from another thread, read while drawing)
    private volatile bool busy;
    private volatile string status = string.Empty;
    private volatile bool statusIsError;
    private volatile FflogsImport.ReportSummary? report;
    private volatile FflogsImport.ImportedFight? fight;

    private bool applyPhases = true, applyTriggers = true, applyBoss = true;

    public FflogsTab(Plugin plugin)
    {
        this.plugin = plugin;
    }

    // Draws the tab, importing into the preset selected in the main window
    public void Draw(Preset? preset)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var config = plugin.Configuration;

        if (preset != target)
        {
            fight = null;
            status = string.Empty;
            target = preset;
        }

        // Turn FFLogs on and enter the API key (folded away once it's set up)
        var use = config.UseFflogs;
        if (ImGui.Checkbox("Use FFLogs", ref use))
        {
            config.UseFflogs = use;
            config.Save();
        }
        if (!config.UseFflogs)
        {
            ImGui.TextDisabled("Import phase timings and boss abilities from FFLogs logs. Needs your own free FFLogs API key.");
            return;
        }

        ImGui.SetNextItemOpen(!plugin.Fflogs.HasKey, ImGuiCond.Appearing);
        if (ImGui.CollapsingHeader(plugin.Fflogs.HasKey ? "FFLogs API key (set)" : "FFLogs API key"))
        {
            using var indent = ImRaii.PushIndent();
            DrawKeySettings(scale);
        }

        ImGui.Separator();

        if (target == null || !config.Presets.Contains(target))
        {
            ImGui.TextDisabled("Pick or create a preset on the Timeline tab first.");
            return;
        }

        ImGui.TextDisabled($"Importing into: {target.FightName}");

        if (!plugin.Fflogs.HasKey)
        {
            ImGui.TextWrapped("Enter your FFLogs API key above first.");
            return;
        }

        // 1. The link
        ImGui.AlignTextToFramePadding();
        ImGui.Text("FFLogs link");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-110 * scale);
        ImGui.InputTextWithHint("##link", "https://www.fflogs.com/reports/AbC123#fight=12", ref link, 256);
        ImGui.SameLine();
        using (ImRaii.Disabled(busy || link.Trim().Length == 0))
        {
            if (ImGui.Button(busy ? "Loading..." : "Load", new Vector2(-1, 0)))
                LoadReport();
        }
        ImGui.TextDisabled("Paste a link to a public log. Add #fight=N to go straight to one pull.");

        if (status.Length > 0)
            ImGui.TextColored(statusIsError ? Red : Green, status);

        var loadedReport = report;
        if (loadedReport == null)
            return;

        ImGui.Separator();
        ImGui.Text(loadedReport.Title);

        // 2. Pick a pull
        if (loadedReport.Fights.Count == 0)
        {
            ImGui.TextDisabled("No boss pulls in this log.");
            return;
        }

        using (var table = ImRaii.Table("##fights", 2, ImGuiTableFlags.BordersInnerV))
        {
            if (!table.Success)
                return;

            ImGui.TableSetupColumn("Pulls", ImGuiTableColumnFlags.WidthFixed, 230 * scale);
            ImGui.TableSetupColumn("Found", ImGuiTableColumnFlags.WidthStretch);

            ImGui.TableNextColumn();
            using (var child = ImRaii.Child("##fightList", new Vector2(-1, -1), false))
            {
                if (child.Success)
                {
                    foreach (var f in loadedReport.Fights)
                    {
                        var length = TimeText.Format(Math.Floor((f.EndMs - f.StartMs) / 1000));
                        var outcome = f.Kill ? "Kill" : $"Wipe {f.Furthest} ({f.Percent:0.#}%)";
                        var isSelected = fight?.Fight.Id == f.Id;
                        if (ImGui.Selectable($"#{f.Id}  {outcome}  ·  {length}##fight{f.Id}", isSelected) && !busy)
                            LoadFight(loadedReport, f);
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(f.Name);
                    }
                }
            }

            // 3. What was found, and what to apply
            ImGui.TableNextColumn();
            DrawSummary(scale);
        }
    }

    private void DrawSummary(float scale)
    {
        var loaded = fight;
        if (loaded == null)
        {
            ImGui.TextDisabled(busy ? "Loading the pull..." : "Pick a pull on the left.");
            return;
        }

        using var child = ImRaii.Child("##summary", new Vector2(-1, -1), false);
        if (!child.Success)
            return;

        // Parts that couldn't be read (the rest still imports)
        foreach (var warning in loaded.Warnings)
            ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), warning);

        ImGui.Text($"#{loaded.Fight.Id}  {loaded.Fight.Name}");
        ImGui.Text("Phases");
        foreach (var (p, i) in loaded.Phases.Select((p, i) => (p, i)))
        {
            ImGui.BulletText($"P{i + 1}: {p.Name}   {TimeText.Format(Math.Floor(p.StartSeconds))} – " +
                             $"{TimeText.Format(Math.Floor(p.StartSeconds + p.LengthSeconds))}  " +
                             $"({TimeText.Format(Math.Round(p.LengthSeconds))} long)");
            if (p.SuggestedEnemy != null)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(p.SuggestedOccurrence <= 1
                    ? $"starts when {p.SuggestedEnemy} appears"
                    : $"starts when the {TriggerWatcher.Ordinal(p.SuggestedOccurrence)} {p.SuggestedEnemy} appears");
            }
            if (p.EnrageSeconds > 0)
            {
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), $"Enrage at {TimeText.Format(p.EnrageSeconds)}");
            }
        }
        if (!loaded.Fight.Kill && loaded.Phases.Count > 0 && loaded.Phases[^1].EnrageSeconds <= 0)
            ImGui.TextDisabled("This pull was a wipe, so the last phase's length isn't used.");
        if (loaded.Phases.All(p => p.EnrageSeconds <= 0))
            ImGui.TextDisabled("No enrage in this pull. To find a phase's enrage, import a pull that wiped to it.");

        ImGui.Spacing();
        var distinct = loaded.Casts.Select(c => c.Cast.ActionId).Distinct().Count();
        var damaging = loaded.Casts.Count(c => c.Cast.PlayersHit > 0);
        ImGui.Text($"Boss abilities: {loaded.Casts.Count} uses of {distinct} abilities ({damaging} did damage)");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Text("Apply to this preset:");
        ImGui.Checkbox("Phases: names and planned lengths (adds missing phases; reminders stay as they are)", ref applyPhases);
        ImGui.Checkbox("Triggers: only for phases still set to \"Manually\"", ref applyTriggers);
        ImGui.Checkbox("Boss abilities on the timeline (replaces earlier imported ones)", ref applyBoss);

        ImGui.Spacing();
        using (ImRaii.Disabled(!applyPhases && !applyTriggers && !applyBoss))
        {
            if (ImGui.Button("Apply", new Vector2(120 * scale, 0)) && target != null)
            {
                var source = $"{report?.Code} fight {loaded.Fight.Id} ({(loaded.Fight.Kill ? "Kill" : "Wipe")}, " +
                             $"{TimeText.Format(Math.Floor((loaded.Fight.EndMs - loaded.Fight.StartMs) / 1000))})";
                status = FflogsImport.Apply(target, loaded, applyPhases, applyTriggers, applyBoss, source);
                statusIsError = false;
                plugin.Configuration.Save();
            }
        }
    }

    // The user's API key and a connection test
    private void DrawKeySettings(float scale)
    {
        var config = plugin.Configuration;

        if (ImGui.TreeNode("How to get an FFLogs API key"))
        {
            ImGui.TextWrapped("1. Sign in to fflogs.com and open the API clients page (button below).");
            ImGui.TextWrapped("2. Click \"Create Client\". Any name works, e.g. \"Timeline Reminders\". " +
                              "For the redirect URL you can enter https://localhost. Leave \"Public client\" unticked.");
            ImGui.TextWrapped("3. Copy the Client ID and Client Secret it shows into the boxes below, then press Test connection.");
            if (ImGui.Button("Open the FFLogs API clients page"))
                Dalamud.Utility.Util.OpenLink("https://www.fflogs.com/api/clients/");
            ImGui.TreePop();
        }

        ImGui.AlignTextToFramePadding();
        ImGui.Text("Client ID");
        ImGui.SameLine(110 * scale);
        var id = config.FflogsClientId;
        ImGui.SetNextItemWidth(320 * scale);
        if (ImGui.InputText("##fflogsId", ref id, 128))
        {
            config.FflogsClientId = id.Trim();
            config.Save();
        }

        ImGui.AlignTextToFramePadding();
        ImGui.Text("Client Secret");
        ImGui.SameLine(110 * scale);
        var secret = config.FflogsClientSecret;
        ImGui.SetNextItemWidth(320 * scale);
        if (ImGui.InputText("##fflogsSecret", ref secret, 128, ImGuiInputTextFlags.Password))
        {
            config.FflogsClientSecret = secret.Trim();
            config.Save();
        }

        using (ImRaii.Disabled(keyTesting || !plugin.Fflogs.HasKey))
        {
            if (ImGui.Button(keyTesting ? "Testing..." : "Test connection"))
            {
                keyTesting = true;
                keyStatus = string.Empty;
                Task.Run(async () =>
                {
                    try
                    {
                        keyStatus = await plugin.Fflogs.TestAsync();
                        keyOk = true;
                    }
                    catch (Exception e)
                    {
                        keyStatus = e.Message;
                        keyOk = false;
                    }
                    finally
                    {
                        keyTesting = false;
                    }
                });
            }
        }
        if (keyStatus.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(keyOk ? Green : Red, keyStatus);
        }

        ImGui.TextDisabled("Your key is saved only on this PC, in the plugin's settings file. Don't share that file. " +
                           "You can delete the key on FFLogs any time.");
    }

    private volatile bool keyTesting;
    private volatile bool keyOk;
    private volatile string keyStatus = string.Empty;

    private void LoadReport()
    {
        if (!FflogsImport.TryParseLink(link, out var code, out wantedFight, out wantedLast))
        {
            status = "That doesn't look like an FFLogs report link.";
            statusIsError = true;
            return;
        }

        busy = true;
        status = string.Empty;
        report = null;
        fight = null;
        Task.Run(async () =>
        {
            try
            {
                var loaded = await FflogsImport.LoadReportAsync(plugin.Fflogs, code);
                report = loaded;

                // Go straight to the pull from the link, if there was one
                var pick = wantedLast ? loaded.Fights.LastOrDefault()
                    : wantedFight is { } id ? loaded.Fights.FirstOrDefault(f => f.Id == id) : null;
                if (pick != null)
                    fight = await FflogsImport.LoadFightAsync(plugin.Fflogs, loaded, pick);

                status = $"Loaded {loaded.Fights.Count} boss pull(s).";
                statusIsError = false;
            }
            catch (Exception e)
            {
                status = e.Message;
                statusIsError = true;
            }
            finally
            {
                busy = false;
            }
        });
    }

    private void LoadFight(FflogsImport.ReportSummary loadedReport, FflogsImport.FightSummary chosen)
    {
        busy = true;
        fight = null;
        Task.Run(async () =>
        {
            try
            {
                fight = await FflogsImport.LoadFightAsync(plugin.Fflogs, loadedReport, chosen);
                status = $"Loaded pull #{chosen.Id}.";
                statusIsError = false;
            }
            catch (Exception e)
            {
                status = e.Message;
                statusIsError = true;
            }
            finally
            {
                busy = false;
            }
        });
    }
}
