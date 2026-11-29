using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace MitigationTimeline;

// Counts up from the pull.
// - Starts the first time you enter combat (works with or without a countdown).
// - Inside a duty, dropping out of combat never resets it, so long downtime is safe.
//   Plugin.cs resets it on a wipe, when the duty is completed, or on a zone change.
// - Outside duties (training dummies), it resets after a while out of combat.
public class CombatTimer
{
    // Outside duties only: seconds out of combat before the timer resets
    private const double OpenWorldResetSeconds = 60;

    private readonly Stopwatch stopwatch = new();
    private readonly Stopwatch outOfCombat = new();

    // Started with /mitigation start: no automatic out-of-combat reset
    private bool manual;

    // After a reset, wait until the combat flag drops before the next pull can start the timer.
    // This stops a wipe from instantly restarting the timer while the party is still flagged in combat.
    private bool waitForCombatToEnd;

    public bool IsRunning => stopwatch.IsRunning;
    public double Seconds => stopwatch.Elapsed.TotalSeconds;

    // Which phase of the fight we're in (0 = first), and how long it has been running
    public int PhaseIndex { get; private set; }
    private double phaseStartedAt;
    public double PhaseSeconds => Seconds - phaseStartedAt;

    // Goes up by one on every new pull, so other parts can tell a new pull started
    public int PullNumber { get; private set; }

    // Switch to a phase now (from a trigger or /mitigation phase N)
    public void StartPhase(int index)
    {
        PhaseIndex = index;
        phaseStartedAt = Seconds;
    }

    // For testing outside combat
    public void StartManual()
    {
        Restart();
        outOfCombat.Reset();
        manual = true;
        waitForCombatToEnd = false;
    }

    // Wipe, duty complete, zone change or /mitigation stop
    public void Reset()
    {
        stopwatch.Reset();
        outOfCombat.Reset();
        manual = false;
        waitForCombatToEnd = true;
        PhaseIndex = 0;
        phaseStartedAt = 0;
    }

    // A new pull: back to the first phase
    private void Restart()
    {
        stopwatch.Restart();
        PhaseIndex = 0;
        phaseStartedAt = 0;
        PullNumber++;
    }

    public void Update(ICondition condition)
    {
        var inCombat = condition[ConditionFlag.InCombat];
        var inDuty = condition[ConditionFlag.BoundByDuty];

        if (!inCombat)
            waitForCombatToEnd = false;

        if (inCombat)
        {
            outOfCombat.Reset();
            if (!stopwatch.IsRunning && !waitForCombatToEnd)
                Restart();   // the pull
            return;
        }

        // Out of combat from here on
        if (!stopwatch.IsRunning || manual || inDuty)
            return;

        if (!outOfCombat.IsRunning)
            outOfCombat.Restart();
        else if (outOfCombat.Elapsed.TotalSeconds >= OpenWorldResetSeconds)
            Reset();
    }
}
