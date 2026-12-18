namespace DarkestDungeonSaveEditor.Core;

public sealed class DsonSaveCodec
{
    private static readonly byte[] Magic = [0x01, 0xB1, 0x00, 0x00];

    private DsonSaveCodec() { }

    public static DsonSaveCodec CreateNative() => new();

    // The editor limits upgrade purchases to its supported printable ASCII codes.
    internal static bool CanRoundTripPurchaseCode(string code) =>
        code.Length == 1 && code[0] is >= '!' and <= '~' and not ('"' or '\\');

    public static bool IsDson(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        return stream.Read(header) == header.Length && header.SequenceEqual(Magic);
    }

    public async Task DecodeAsync(string inputPath, string outputPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        inputPath = Path.GetFullPath(inputPath);
        outputPath = Path.GetFullPath(outputPath);

        if (!IsDson(inputPath))
        {
            _ = JsonSupport.ReadObject(inputPath);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.Copy(inputPath, outputPath, overwrite: false);
            return;
        }

        await Dson.NativeDsonCodec.DecodeAsync(inputPath, outputPath, cancellationToken).ConfigureAwait(false);
    }

    public async Task EncodeAsync(
        string decodedJsonPath,
        string outputPath,
        string? originalBinaryPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        decodedJsonPath = Path.GetFullPath(decodedJsonPath);
        outputPath = Path.GetFullPath(outputPath);

        if (!string.IsNullOrWhiteSpace(originalBinaryPath) && !IsDson(originalBinaryPath))
        {
            _ = JsonSupport.ReadObject(decodedJsonPath);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.Copy(decodedJsonPath, outputPath, overwrite: false);
            return;
        }

        await Dson.NativeDsonCodec.EncodeAsync(decodedJsonPath, outputPath, originalBinaryPath, cancellationToken)
            .ConfigureAwait(false);
    }
}
