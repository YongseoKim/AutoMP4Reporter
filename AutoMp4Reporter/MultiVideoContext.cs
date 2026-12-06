using System.Text;

namespace AutoMp4Reporter;

readonly record struct SceneCoverSource(string VideoPath, TranscriptScene Scene);

readonly record struct VideoEditJob(
    string VideoPath,
    string WorkDirectory,
    SceneKeepPlan Plan,
    bool HasAudio,
    string SourcePath);

static class MultiVideoContext
{
    const int MaxVideoChars = 420;
    const int MaxTotalChars = 2200;

    public static string BuildOverallContext(
        IReadOnlyList<(string FileName, IReadOnlyList<TranscriptLine> Lines)> videos)
    {
        if (videos.Count == 0)
        {
            return "";
        }

        var body = new StringBuilder();
        body.AppendLine("Multi-video sequence in upload list order (top to bottom):");
        for (var index = 0; index < videos.Count; index++)
        {
            var (fileName, lines) = videos[index];
            var text = CompactTranscript(lines, MaxVideoChars);
            body.Append(index + 1);
            body.Append(". ");
            body.Append(fileName);
            body.Append(": ");
            body.AppendLine(text.Length > 0 ? text : "(no speech)");
        }

        var result = body.ToString().Trim();
        if (result.Length <= MaxTotalChars)
        {
            return result;
        }

        return result[..(MaxTotalChars - 1)] + "…";
    }

    static string CompactTranscript(IReadOnlyList<TranscriptLine> lines, int maxChars)
    {
        if (lines.Count == 0 || maxChars <= 0)
        {
            return "";
        }

        var text = string.Join(" ", lines.Select(line => line.Text.Trim()).Where(part => part.Length > 0));
        if (text.Length <= maxChars)
        {
            return text;
        }

        return text[..maxChars].TrimEnd() + "…";
    }
}
