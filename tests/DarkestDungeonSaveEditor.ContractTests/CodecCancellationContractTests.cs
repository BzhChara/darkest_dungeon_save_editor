internal static partial class ContractSuite
{
    public static async Task RunCodecCancellationOnlyAsync(string repositoryRoot)
    {
        var root = Path.Combine(repositoryRoot, "artifacts", "codec_contracts", Guid.NewGuid().ToString("N"));
        await RunCodecCancellationContractsAsync(root);
        Console.WriteLine($"Artifacts: {root}");
    }

    private static async Task RunCodecCancellationContractsAsync(string runRoot)
    {
        var root = Path.Combine(runRoot, "codec-cancellation");
        Directory.CreateDirectory(root);
        var binary = Path.Combine(root, "input.dson");
        var json = Path.Combine(root, "input.json");
        File.WriteAllBytes(binary, [0x01, 0xB1, 0x00, 0x00]);
        File.WriteAllText(json, "{\"base_root\":{}}");
        var codec = DsonSaveCodec.CreateNative();

        async Task RequireCancellation(Task operation)
        {
            try { await operation.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("The codec operation did not report cancellation.");
        }

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            foreach (var operation in new[] { "decode-dson", "decode-json", "encode-dson", "encode-json" })
            {
                var output = Path.Combine(root, operation, "output.json");
                await RequireCancellation(operation switch
                {
                    "decode-dson" => codec.DecodeAsync(binary, output, cancelled.Token),
                    "decode-json" => codec.DecodeAsync(json, output, cancelled.Token),
                    "encode-dson" => codec.EncodeAsync(json, output, null, cancelled.Token),
                    _ => codec.EncodeAsync(json, output, json, cancelled.Token)
                });
                Assert(!Directory.Exists(Path.GetDirectoryName(output)),
                    "Pre-cancelled binary and JSON operations must not create output directories.");
            }
        }
        Console.WriteLine("PASS: pre-cancelled DSON/JSON encode and decode perform no output work.");
    }
}
