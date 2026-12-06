using System.Text;
using System.Text.RegularExpressions;

namespace AutoMp4Reporter;

readonly record struct ReportSection(string Title, string Body);

readonly record struct WrittenReport(IReadOnlyList<ReportSection> Sections)
{
    public string Summary => string.Join(
        "\n\n",
        Sections.Select(section => section.Body.Trim()).Where(text => text.Length > 0));
}

static class ReportWriter
{
    const int TokenBudget = 1800;
    const int ParagraphTokens = 360;

    public static async Task<WrittenReport> WriteAsync(
        IReadOnlyList<TranscriptScene> scenes,
        string reportLanguage,
        Action<string> report,
        CancellationToken cancellationToken,
        string? overallContext = null)
    {
        var language = LanguageName(reportLanguage);
        var languageRule = LanguageRule(language);
        var count = Math.Max(1, scenes.Count);
        await using var qwen = await QwenSession.StartAsync(report, cancellationToken);
        var sections = new List<ReportSection>();
        for (var index = 0; index < count; index++)
        {
            report($"Writing section {index + 1} of {count}...");
            var scene = index < scenes.Count
                ? scenes[index]
                : new TranscriptScene(TimeSpan.Zero, TimeSpan.FromSeconds(1), []);
            var source = await SceneSourceAsync(qwen, scene, language, languageRule, report, cancellationToken);
            var answer = await qwen.CompleteAsync(
                SectionPrompt(source, language, index, count, sections, scene, overallContext),
                ParagraphTokens,
                cancellationToken,
                languageRule);
            var section = ParseSection(answer);
            if (section.Body.Length == 0 && section.Title.Length == 0 && source.Length > 0)
            {
                section = new ReportSection(DefaultTitle(source), source);
            }

            sections.Add(section);
        }

        return new WrittenReport(sections);
    }

    static async Task<string> SceneSourceAsync(
        QwenSession qwen,
        TranscriptScene scene,
        string language,
        string languageRule,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        var formatted = scene.FormattedTranscript.Trim();
        if (formatted.Length == 0)
        {
            return "";
        }

        var chunks = Chunks(formatted);
        if (chunks.Count <= 1)
        {
            return formatted;
        }

        var notes = new List<string>();
        for (var index = 0; index < chunks.Count; index++)
        {
            report($"Summarizing scene notes {index + 1} of {chunks.Count}...");
            notes.Add(await qwen.CompleteAsync(
                CondensePrompt(chunks[index], language),
                ParagraphTokens,
                cancellationToken,
                languageRule));
        }

        return string.Join("\n\n", notes);
    }

    static string LanguageName(string reportLanguage) => reportLanguage switch
    {
        "中文" => "Chinese",
        "한국어" => "Korean",
        _ => "English"
    };

    static string LanguageRule(string language) => language switch
    {
        "Chinese" => "你必须只用简体中文回答。字幕是英文也要写成简体中文。不要输出英文句子。",
        "Korean" => "반드시 한국어로만 답하세요. 원문이 영어여도 한국어로 쓰세요. 영어 문장을 출력하지 마세요.",
        _ => "Reply in English only."
    };

    static string SectionPrompt(
        string transcript,
        string language,
        int index,
        int count,
        IReadOnlyList<ReportSection> written,
        TranscriptScene scene,
        string? overallContext)
    {
        var focus = count == 1
            ? "Cover this whole video scene in one section."
            : index switch
            {
                0 => "Open with what happens in this opening scene.",
                _ when index == count - 1 => "Close with how this final scene ends. Do not repeat earlier sections.",
                _ => "Cover only this scene. Keep names and numbers. Do not repeat earlier sections."
            };
        var prior = written.Count == 0
            ? "(none)"
            : string.Join(
                "\n\n",
                written.Select(section => $"TITLE: {section.Title}\nBODY: {section.Body}"));
        var window = $"{scene.Start:hh\\:mm\\:ss} - {scene.End:hh\\:mm\\:ss}";
        var contextBlock = string.IsNullOrWhiteSpace(overallContext)
            ? ""
            : $"""

            Overall multi-video context in upload order:
            {overallContext.Trim()}
            Keep continuity with that sequence. Do not invent events from other videos.
            """;
        return $"""
            Write section {index + 1} of {count} of a video report in {language}.
            This section corresponds to one automatic paragraph from a visual scene change window: {window}.
            The transcript language does not matter. The section itself must be in {language}.
            {focus}{contextBlock}
            Return exactly this format and nothing else:
            TITLE: <short headline, max 18 words, no bullet, no period at the end>
            BODY: <one paragraph of prose>

            Earlier sections:
            {prior}

            Scene transcript:
            {(transcript.Length > 0 ? transcript : "(no speech in this scene)")}
            """;
    }

    static string CondensePrompt(string excerpt, string language)
    {
        return $"""
            Summarize this transcript excerpt in {language} as faithful notes.
            The excerpt language does not matter. The notes themselves must be in {language}.
            Keep the order of topics, names, and numbers.
            Write at most 120 words of plain prose.

            Excerpt:
            {excerpt}
            """;
    }

    static ReportSection ParseSection(string answer)
    {
        var title = "";
        var bodyParts = new List<string>();
        foreach (var raw in answer.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (TryLabel(line, "TITLE:", out var titled))
            {
                title = titled;
                continue;
            }

            if (TryLabel(line, "BODY:", out var body))
            {
                if (body.Length > 0)
                {
                    bodyParts.Add(body);
                }

                continue;
            }

            if (TrySummary(line, out var hint))
            {
                line = hint;
            }

            if (line.Length > 0)
            {
                bodyParts.Add(line);
            }
        }

        var bodyText = string.Join(" ", bodyParts).Trim();
        if (title.Length == 0 && bodyText.Length > 0)
        {
            title = DefaultTitle(bodyText);
        }

        return new ReportSection(title, bodyText);
    }

    static bool TryLabel(string line, string label, out string value)
    {
        if (line.StartsWith(label, StringComparison.OrdinalIgnoreCase))
        {
            value = line[label.Length..].Trim().TrimStart('•', '-', '–').Trim();
            return true;
        }

        value = "";
        return false;
    }

    static string DefaultTitle(string body)
    {
        var sentence = Regex.Split(body, @"(?<=[.!?。！？])\s+")
            .Select(part => part.Trim())
            .FirstOrDefault(part => part.Length > 0) ?? body;
        if (sentence.Length <= 36)
        {
            return sentence.TrimEnd('.', '。', '!', '?', '！', '？');
        }

        return sentence[..36].TrimEnd() + "…";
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
