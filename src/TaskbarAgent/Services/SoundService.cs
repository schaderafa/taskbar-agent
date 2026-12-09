using System.Media;
using TaskbarAgent.Models;

namespace TaskbarAgent.Services;

public static class SoundService
{
    private static DateTimeOffset _lastPlayedUtc = DateTimeOffset.MinValue;

    public static void NotifyTransition(
        AgentState previousState,
        AgentState nextState,
        TimeSpan activeDuration,
        bool enabled)
    {
        if (!enabled || previousState == nextState) return;
        if (DateTimeOffset.UtcNow - _lastPlayedUtc < TimeSpan.FromSeconds(3)) return;

        try
        {
            if (nextState == AgentState.WaitingInput)
            {
                _lastPlayedUtc = DateTimeOffset.UtcNow;
                SystemSounds.Exclamation.Play();
            }
            else if (nextState == AgentState.Error)
            {
                _lastPlayedUtc = DateTimeOffset.UtcNow;
                SystemSounds.Hand.Play();
            }
            else if (nextState == AgentState.Done
                && previousState is AgentState.Working or AgentState.Thinking or AgentState.RunningTool
                && activeDuration >= TimeSpan.FromSeconds(4))
            {
                _lastPlayedUtc = DateTimeOffset.UtcNow;
                SystemSounds.Asterisk.Play();
            }
        }
        catch
        {
            // Ignore audio device errors on headless/muted systems
        }
    }
}
