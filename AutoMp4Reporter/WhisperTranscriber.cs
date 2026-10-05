using System.IO;
using Whisper.net;
using Whisper.net.Ggml;

namespace AutoMp4Reporter;

static class WhisperTranscriber
{
    public static async Task<IReadOnlyList<TranscriptLine>> TranscribeAsync(
        string wavPath,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LocalRuntime.WhisperModelPath)!);
        if (!File.Exists(LocalRuntime.WhisperModelPath))
        {
            report("Downloading Whisper large-v3...");
            using var model = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(
                GgmlType.LargeV3,
                QuantizationType.NoQuantization,
                cancellationToken);
            await using var file = File.Create(LocalRuntime.WhisperModelPath);
            await model.CopyToAsync(file, cancellationToken);
        }

        report("Transcribing with Whisper large-v3...");
        var lines = new List<TranscriptLine>();
        using var factory = WhisperFactory.FromPath(LocalRuntime.WhisperModelPath);
        using var processor = factory.CreateBuilder()
            .WithLanguageDetection()
            .Build();
        await using var audio = File.OpenRead(wavPath);
        await foreach (var segment in processor.ProcessAsync(audio, cancellationToken))
        {
            var text = segment.Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            lines.Add(new TranscriptLine(segment.Start, segment.End, text, segment.Language));
        }

        return lines;
    }
}
