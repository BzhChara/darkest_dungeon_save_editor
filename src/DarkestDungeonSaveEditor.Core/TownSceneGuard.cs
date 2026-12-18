using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal static class TownSceneGuard
{
    internal static void RequireTown(ActiveContentSnapshot content)
    {
        if (ProfileGameState.Read(content).InRaid)
            throw new InvalidOperationException(EditorText.Get("TownOnlyOperation"));
    }

    internal static void RequireTown(JsonObject game)
    {
        if (ProfileGameState.ReadScene(game).InRaid)
            throw new InvalidOperationException(EditorText.Get("TownOnlyOperation"));
    }
}
