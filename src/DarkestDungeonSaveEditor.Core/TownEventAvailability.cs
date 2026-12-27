namespace DarkestDungeonSaveEditor.Core;

public static class TownEventAvailability
{
    public static string UnavailableReason(TownEventDefinition definition)
    {
        if (definition.HasProviderConflict) return EditorText.Get("TownEvent_Unresolved");
        if (definition.NativeId == 0) return EditorText.Get("TownEvent_InvalidId");
        if (definition.InvalidEffectField is { } field)
            return EditorText.Format("TownEvent_InvalidEffectField", definition.Id, field, definition.SourcePath);
        foreach (var effect in definition.Effects)
        {
            var type = TownEventInitializer.KnownEffectType(effect);
            if (type is null) return EditorText.Format("TownEvent_UnsupportedEffect", effect.Type);
            if (type is not ("event_cost" or "bonus_currency")) continue;
            if (definition.Currencies is null) return EditorText.Get("TownEvent_UnverifiedCurrencies");
            // A cost must produce a real pending cost row (0x5982AB). It cannot be skipped.
            if (type == "event_cost" && !definition.Currencies.ContainsKey(TownEventInitializer.Hash(effect.StringData)))
                return EditorText.Format("TownEvent_MissingCurrency", effect.StringData);
        }
        return string.Empty;
    }

    public static string RewardWarning(TownEventDefinition definition) =>
        definition.Currencies is not { } currencies ? string.Empty : string.Join(Environment.NewLine,
            definition.Effects.Where(effect => TownEventInitializer.KnownEffectType(effect) == "bonus_currency" &&
                !currencies.ContainsKey(TownEventInitializer.Hash(effect.StringData))).Select(SkippedCurrency));

    internal static string SkippedCurrency(TownEventEffect effect) =>
        EditorText.Format("TownEvent_SkippedCurrency", effect.StringData);
}
