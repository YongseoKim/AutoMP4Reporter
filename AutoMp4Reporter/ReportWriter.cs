using System.Text;

namespace AutoMp4Reporter;

readonly record struct WrittenReport(string Summary, string Body);

static class ReportWriter
{
    const int TokenBudget = 1800;

    public static async Task<WrittenReport> WriteAsync(
        IReadOnlyList<TranscriptLine> lines,
        string reportLanguage,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        var language = LanguageName(reportLanguage);
        var formatted = string.Join(
            "\n",
            lines.Select(line => $"[{line.Start:hh\\:mm\\:ss}] {line.Text}"));
        var chunks = Chunks(formatted);
        var source = formatted;
        if (chunks.Count > 1)
        {
            var notes = new List<string>();
            for (var index = 0; index < chunks.Count; index++)
            {
                report($"Summarizing transcript part {index + 1} of {chunks.Count}...");
                notes.Add(await QwenClient.CompleteTextAsync(
                    CondensePrompt(chunks[index], language),
                    320,
                    report,
                    cancellationToken));
            }

            source = string.Join("\n\n", notes);
        }

        report("Writing the report...");
        var answer = await QwenClient.CompleteTextAsync(Prompt(source, language), 768, report, cancellationToken);
        return Parse(answer);
    }

    static string LanguageName(string reportLanguage) => reportLanguage switch
    {
        "中文" => "Chinese",
        "한국어" => "Korean",
        _ => "English"
    };

    static string Prompt(string transcript, string language)
    {
        return $"""
            Write a video report in {language} from the transcript below.
            A reader will see one still image from the video, then this report under it.
            Put the image hint on the first line and nothing else on that line:
            SUMMARY: a short sentence describing the single scene that best represents the video
            After that, write 3 to 6 paragraphs of plain prose. Keep names and numbers.
            Do not use timestamps, markdown, or bullet lists.

            Transcript:
            {transcript}
            """;
    }

    static string CondensePrompt(string excerpt, string language)
    {
        return $"""
            Summarize this transcript excerpt in {language} as faithful notes.
            Keep the order of topics, names, and numbers.
            Write at most 120 words of plain prose.

            Excerpt:
            {excerpt}
            """;
    }

    static List<string> Chunks(string text)
    {
        var chunks = new List<string>();
        var current = new StringBuilder();
        var tokens = 0;
        foreach (var line in text.Split('\n'))
        {
            var piece = line;
            var cost = Estimate(piece) + 1;
            if (cost > TokenBudget)
            {
                if (current.Length > 0)
                {
                    chunks.Add(current.ToString().Trim());
                    current.Clear();
                    tokens = 0;
                }

                chunks.Add(piece.Length <= 4000 ? piece : piece[..4000]);
                continue;
            }

            if (current.Length > 0 && tokens + cost > TokenBudget)
            {
                chunks.Add(current.ToString().Trim());
                current.Clear();
                tokens = 0;
            }

            current.AppendLine(piece);
            tokens += cost;
        }

        if (current.Length > 0)
        {
            chunks.Add(current.ToString().Trim());
        }

        return chunks.Count > 0 ? chunks : [text];
    }

    static int Estimate(string text)
    {
        var ascii = 0;
        var other = 0;
        foreach (var ch in text)
        {
            if (ch <= 127)
            {
                ascii++;
            }
            else
            {
                other++;
            }
        }

        return other * 2 + (ascii + 3) / 4;
    }

    static WrittenReport Parse(string answer)
    {
        string? summary = null;
        var body = new List<string>();
        foreach (var raw in answer.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (summary is null && TrySummary(line, out var hint))
            {
                summary = hint;
                continue;
            }

            body.Add(raw.TrimEnd());
        }

        var text = string.Join("\n", body).Trim();
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = FirstSentence(text);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            text = summary;
        }

        return new WrittenReport(summary, text);
    }

    static bool TrySummary(string line, out string summary)
    {
        foreach (var label in new[] { "SUMMARY:", "요약:", "概要:", "摘要:" })
        {
            if (line.StartsWith(label, StringComparison.OrdinalIgnoreCase))
            {
                summary = line[label.Length..].Trim();
                return summary.Length > 0;
            }
        }

        summary = "";
        return false;
    }

    static string FirstSentence(string text)
    {
        var flat = text.Replace('\n', ' ').Trim();
        if (flat.Length <= 180)
        {
            return flat;
        }

        var end = flat.IndexOfAny(['.', '。', '!', '?']);
        if (end is > 20 and < 180)
        {
            return flat[..(end + 1)].Trim();
        }

        return flat[..180].Trim();
    }
}
