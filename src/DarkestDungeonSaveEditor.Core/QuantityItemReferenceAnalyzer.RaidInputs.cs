using System.Text;

namespace DarkestDungeonSaveEditor.Core;

internal static partial class QuantityItemReferenceAnalyzer
{
    // Effect and district checks run after the reference scan. Keep only their inputs.
    private sealed partial class RaidInputs
    {
        private readonly List<(NativeEffectReferences.Reference Link, bool Verified)> Actors = [];
        private readonly List<string> ActorIssues = [];
        internal readonly HashSet<uint> HeroIds = [];
        internal readonly HashSet<uint> Tags = [];
        internal readonly List<string> TagIssues = [];
        internal readonly List<CurioEffect> Curios = [];
        internal string? CurioError;

        internal sealed record CurioEffect(string? Item, string Weight, (string Id, string Weight)[] Choices);

        internal void Read(ScannedContentFile file)
        {
            if (file.IsCurioTypeFile)
            {
                if (CurioError is not null) return;
                try { ReadCurios(file); }
                catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or EncoderFallbackException)
                { CurioError = EditorText.ReadError(error); }
                return;
            }

            var path = file.MountedPath;
            var hero = path.StartsWith("heroes/", StringComparison.OrdinalIgnoreCase);
            if (!hero && !path.StartsWith("monsters/", StringComparison.OrdinalIgnoreCase)) return;
            var info = path.EndsWith(".info.darkest", StringComparison.OrdinalIgnoreCase);
            if (!info && !path.EndsWith(".override.darkest", StringComparison.OrdinalIgnoreCase)) return;
            if (hero && info) HeroIds.Add(NativeResourceIdentity.HashCString(NativeContentFileResolver.ReadDiscoveredActorId(path)));
            var readEffects = true;
            foreach (var (kind, body) in NativeDarkestReader.ReadRecordsFromText(file.Text))
            {
                // Hero tags append across info/override declarations (0x4CF09A).
                if (hero && kind == "tag")
                {
                    try { Tags.Add(NativeResourceIdentity.HashCString(NativeJsonReader.BoundedCString(
                        NativeDarkestReader.ReadString(body, ".id") ?? "", 63))); }
                    catch (Exception error) when (error is EncoderFallbackException or DecoderFallbackException)
                    { TagIssues.Add(EditorText.ReadError(error)); Tags.Add(0); }
                }
                if (!readEffects) continue;
                try
                {
                    foreach (var link in NativeEffectReferences.Actor(kind, body, hero)) Actors.Add((link, true));
                    foreach (var link in NativeEffectReferences.UnverifiedActor(kind, body, hero)) Actors.Add((link, false));
                }
                catch (Exception error) when (error is IOException or EncoderFallbackException or DecoderFallbackException)
                {
                    ActorIssues.Add(EditorText.Format("ItemUsage_ActorEffects", path, EditorText.ReadError(error)));
                    readEffects = false;
                }
            }
        }

        private void ReadCurios(ScannedContentFile file)
        {
            var rows = NativeCurioCsvReader.ReadFromText(file.Text, file.File.Path, 24, mapping: false);
            foreach (var block in NativeCurioCsvReader.TypeBlocks(rows))
            {
                if (block.Count == 0 || block[0].Count < 3 || block[0].Fields[2].Length == 0)
                    throw new InvalidDataException(EditorText.Get("QuantityItemReferenceAnalyzer_RootParsing_003"));
                var itemSection = false;
                foreach (var row in block)
                {
                    var fields = row.Fields;
                    if (!itemSection && fields[4] == "ITEM") { itemSection = true; continue; }
                    if (itemSection ? fields[4].Length == 0 || fields[5] != "Effect" : fields[4] != "Effect") continue;
                    // Validate weights only once the item has passed admission.
                    var choices = new List<(string, string)>(3);
                    for (var column = 7; column <= 13; column += 3)
                        if (column + 1 < row.Count && fields[column].Length > 0)
                            choices.Add((fields[column], fields[column + 1]));
                    Curios.Add(new(itemSection ? fields[4] : null, fields[5], choices.ToArray()));
                }
            }
        }
    }
}
