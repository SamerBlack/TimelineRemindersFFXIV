using System;
using System.Diagnostics;

namespace MitigationTimeline;

// Plays a preset's timeline through the overlay without being in combat (the Play button).
// Phases play one after another, each lasting its planned length.
public class PreviewPlayer
{
    private readonly Stopwatch stopwatch = new();
    private double startAt;

    public Preset? Preset { get; private set; }
    public int PhaseIndex { get; private set; }

    public bool IsActive => Preset != null;
    public bool IsPaused => IsActive && !stopwatch.IsRunning;

    // Seconds into the current phase (preview time is the plan's own time, without the phase offset)
    public double Seconds => startAt + stopwatch.Elapsed.TotalSeconds;

    // Where this phase's preview started, in seconds
    public double StartedAt => startAt;

    public void Play(Preset preset, int phaseIndex, double fromSeconds)
    {
        Preset = preset;
        PhaseIndex = Math.Max(0, phaseIndex);
        startAt = Math.Max(0, fromSeconds);
        stopwatch.Restart();
    }

    // Jump to the start of the next phase, like an early push. Returns false if there is none.
    public bool NextPhase()
    {
        if (Preset == null || PhaseIndex + 1 >= Preset.EnsurePhases().Count)
            return false;

        var paused = IsPaused;
        PhaseIndex++;
        startAt = 0;
        stopwatch.Restart();
        if (paused)
            stopwatch.Stop();
        return true;
    }

    public void Pause() => stopwatch.Stop();

    public void Resume()
    {
        if (IsActive)
            stopwatch.Start();
    }

    public void Stop()
    {
        Preset = null;
        PhaseIndex = 0;
        startAt = 0;
        stopwatch.Reset();
    }
}
