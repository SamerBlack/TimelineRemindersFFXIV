using FFXIVClientStructs.FFXIV.Client.UI;

namespace MitigationTimeline;

public static class GameSound
{
    // Plays the same sound as <se.1> to <se.16> in a chat macro
    public static void Play(int id)
    {
        if (id < 1 || id > 16)
            return;

        // Game functions must be called on the game's main thread
        Plugin.Framework.RunOnFrameworkThread(() => UIGlobals.PlayChatSoundEffect((uint)id));
    }
}
