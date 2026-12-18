using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

internal sealed record QuestBoardEntry(Guid Key, QuestBoardQuest Quest)
{
    public string RegionId => Quest.Dungeon;
}

internal static class QuestBoardPreviewData
{
    internal static string CategoryName(QuestBoardCategory category) => category switch
    {
        QuestBoardCategory.Explore => EditorText.Get("QuestBoard_CategoryExplore"),
        QuestBoardCategory.Cleanse => EditorText.Get("QuestBoard_CategoryCleanse"),
        QuestBoardCategory.Gather => EditorText.Get("QuestBoard_CategoryGather"),
        QuestBoardCategory.InventoryActivate => EditorText.Get("QuestBoard_CategoryInventoryActivate"),
        QuestBoardCategory.Activate => EditorText.Get("QuestBoard_CategoryActivate"),
        QuestBoardCategory.KillBoss => EditorText.Get("QuestBoard_CategoryKillBoss"),
        QuestBoardCategory.Wave => EditorText.Get("QuestBoard_CategoryWave"),
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    internal static string Difficulty(int value) => value switch
    {
        1 => EditorText.Get("QuestBoard_Difficulty_1"),
        3 => EditorText.Get("QuestBoard_Difficulty_3"),
        5 => EditorText.Get("QuestBoard_Difficulty_5"),
        6 => EditorText.Get("QuestBoard_Difficulty_6"),
        _ => EditorText.Format("QuestBoard_DifficultyOther", value)
    };
    internal static string Length(int value) => value switch
    {
        1 => EditorText.Get("QuestBoard_Length_1"),
        2 => EditorText.Get("QuestBoard_Length_2"),
        3 => EditorText.Get("QuestBoard_Length_3"),
        4 => EditorText.Get("QuestBoard_Length_4"),
        5 => EditorText.Get("QuestBoard_Length_5"),
        _ => EditorText.Format("QuestBoard_LengthOther", value)
    };
}
