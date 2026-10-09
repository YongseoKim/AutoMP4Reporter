using System.Text;

namespace AutoMp4Reporter;

readonly record struct WrittenReport(string Summary, string Body);

static class ReportWriter
{
    const int TokenBudget = 1800;
    const int ParagraphTokens = 320;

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
        await using var qwen = await QwenSession.StartAsync(report, cancellationToken);
        if (chunks.Count > 1)
        {
            var notes = new List<string>();
            for (var index = 0; index < chunks.Count; index++)
            {
                report($"Summarizing transcript part {index + 1} of {chunks.Count}...");
                notes.Add(await qwen.CompleteAsync(
                    CondensePrompt(chunks[index], language),
                    ParagraphTokens,
                    cancellationToken));
            }

            source = string.Join("\n\n", notes);
        }

        var count = Math.Clamp(Math.Max(chunks.Count, 3), 3, 6);
        var paragraphs = new List<string>();
        for (var index = 0; index < count; index++)
        {
            report($"Writing paragraph {index + 1} of {count}...");
            var answer = await qwen.CompleteAsync(
                ParagraphPrompt(source, language, index, count, paragraphs),
                ParagraphTokens,
                cancellationToken);
            var paragraph = ParagraphText(answer);
            if (!string.IsNullOrWhiteSpace(paragraph))
            {
                paragraphs.Add(paragraph);
            }
        }

        var reportText = string.Join("\n\n", paragraphs).Trim();
        return new WrittenReport(reportText, reportText);
    }

    static string LanguageName(string reportLanguage) => reportLanguage switch
    {
        "中文" => "Chinese",
        "한국어" => "Korean",
        _ => "English"
    };

    static string ParagraphPrompt(
        string transcript,
        string language,
        int index,
        int count,
        IReadOnlyList<string> written)
    {
        var focus = index switch
        {
            0 => "Open with what the video is about.",
            _ when index == count - 1 => "Close with how the video ends. Do not repeat earlier paragraphs.",
            _ => "Continue with the next events. Keep names and numbers. Do not repeat earlier paragraphs."
        };
        var prior = written.Count == 0 ? "(none)" : string.Join("\n\n", written);
        return $"""
            Write paragraph {index + 1} of {count} of a video report in {language}.
            {focus}
            Write one paragraph of prose only. Stay within {ParagraphTokens} tokens.

            Earlier paragraphs:
            {prior}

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

    static string ParagraphText(string answer)
    {
        var parts = new List<string>();
        foreach (var raw in answer.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (TrySummary(line, out var hint))
            {
                line = hint;
            }

            if (line.Length > 0)
            {
                parts.Add(line);
            }
        }

        return string.Join(" ", parts).Trim();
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
}
