namespace DarkestDungeonSaveEditor.Core;

public static class SaveEditLogFormatter
{
    public static string Describe(PreparedQuantityItemEdit edit) =>
        Context(edit.SessionId, edit.Profile) + string.Join(Environment.NewLine, edit.Changes.Select(c =>
            EditorText.Format("SaveEditLogFormatter_001", c.Item.InventoryType, c.Item.ItemId) +
            EditorText.Format("SaveEditLogFormatter_002", FormatStorage(c.Preview.StorageKind), c.Preview.ExistingAmount, c.Preview.TargetAmount) +
            EditorText.Format("SaveEditLogFormatter_003", c.Preview.MatchingEntries, c.Preview.ResultingMatchingEntries)));

    public static string Describe(PreparedTrinketEdit edit) =>
        Context(edit.SessionId, edit.Profile) + string.Join(Environment.NewLine, edit.Changes.Select(c =>
            EditorText.Format("SaveEditLogFormatter_004", c.Trinket.Id) +
            EditorText.Format("SaveEditLogFormatter_005", c.Preview.ExistingCopies, c.Preview.ResultingCopies, c.Preview.RequestedCopies)));

    public static string Describe(PreparedStagecoachHeroEdit edit) =>
        Context(edit.SessionId, edit.Profile) + string.Join(Environment.NewLine, edit.Changes.Select(c =>
            EditorText.Format("SaveEditLogFormatter_006", c.Preview.HeroClass) +
            EditorText.Format("SaveEditLogFormatter_008", c.Candidate.Name, c.Candidate.ResolveLevel, c.Preview.CandidateGuid) +
            EditorText.Format("SaveEditLogFormatter_009", EditorText.Get(c.Preview.TargetPool == StagecoachRecruitPool.Shard
                ? "MainWindow_EditWorkflow_025" : "MainWindow_EditWorkflow_026")) +
            EditorText.Format("SaveEditLogFormatter_010", c.Preview.ExistingCandidates, c.Preview.ResultingCandidates)));

    private static string Context(string sessionId, SaveProfile profile) =>
        EditorText.Format("SaveEditLogFormatter_011", sessionId, profile.ProfileId, profile.ProfileDirectory);

    private static string FormatStorage(QuantityItemStorageKind kind) => kind switch
    {
        QuantityItemStorageKind.Wallet => EditorText.Get("SaveEditLogFormatter_012"),
        QuantityItemStorageKind.EstateItems => EditorText.Get("SaveEditLogFormatter_013"),
        QuantityItemStorageKind.RaidInventory => EditorText.Get("MainWindow_Presentation_021"),
        _ => kind.ToString()
    };
}
