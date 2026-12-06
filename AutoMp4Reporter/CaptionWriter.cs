using System.Text.RegularExpressions;

namespace AutoMp4Reporter;

static class CaptionWriter
{
    const int CaptionTokens = 160;

    public static async Task<IReadOnlyList<SceneCue>> WriteAsync(
        IReadOnlyList<ScoredScene> keepScenes,
        string reportLanguage,
        Action<string> report,
        CancellationToken cancellationToken,
        string? overallContext = null)
    {
        if (keepScenes.Count == 0)
        {
            return [];
        }

        var language = LanguageName(reportLanguage);
        var languageRule = LanguageRule(language);
        await using var qwen = await QwenSession.StartAsync(report, cancellationToken);
        var captions = new List<SceneCue>(keepScenes.Count);
        for (var index = 0; index < keepScenes.Count; index++)
        {
            var scene = keepScenes[index];
            report($"Writing caption {index + 1} of {keepScenes.Count}...");
            var answer = await qwen.CompleteAsync(
                CaptionPrompt(scene, language, index, keepScenes.Count, captions, overallContext),
                CaptionTokens,
                cancellationToken,
                languageRule + "\nOutput only the caption prose. No labels, quotes, or markdown.");
            var text = CleanCaption(answer);
            if (text.Length == 0)
            {
                text = FallbackCaption(scene, language);
            }

            captions.Add(new SceneCue(
                index + 1,
                scene.Scene.Start,
                scene.Scene.End,
                text));
        }

        return captions;
    }

    static string CaptionPrompt(
        ScoredScene scene,
        string language,
        int index,
        int count,
        IReadOnlyList<SceneCue> prior,
        string? overallContext)
    {
        var transcript = scene.Scene.Lines.Count == 0
            ? "(no speech in this scene)"
            : scene.Scene.FormattedTranscript;
        var window = $"{scene.Scene.Start:hh\\:mm\\:ss} - {scene.Scene.End:hh\\:mm\\:ss}";
        var earlier = prior.Count == 0
            ? "(none)"
            : string.Join("\n", prior.Select(cue => $"{cue.Number}. {cue.Text}"));
        var contextBlock = string.IsNullOrWhiteSpace(overallContext)
            ? ""
            : $"""

            Overall multi-video context in upload order:
            {overallContext.Trim()}
            Keep continuity with that sequence. Do not invent events from other videos.
            """;
        var focus = count == 1
            ? "Explain the key point of this core scene for an on-screen caption."
            : index switch
            {
                0 => "Open with the key point of this first core scene.",
                _ when index == count - 1 => "Close with the key point of this final core scene. Do not repeat earlier captions.",
                _ => "Cover only this core scene. Keep names and numbers. Do not repeat earlier captions."
            };

        return $"""
            Write caption {index + 1} of {count} for a video edit in {language}.
            This caption will be burned onto a KEEP / core scene window: {window}.
            Write like a short report sentence about what matters in the scene, not a verbatim transcript.
            {focus}
            Use 1 or 2 short sentences. Aim for at most 140 characters.
            Prefer concrete actions, places, people, results, and numbers.
            The transcript language does not matter. The caption itself must be in {language}.{contextBlock}

            Earlier captions:
            {earlier}

            Scene transcript:
            {transcript}
            """;
    }

    static string FallbackCaption(ScoredScene scene, string language)
    {
        var raw = string.Join(" ", scene.Scene.Lines.Select(line => line.Text)).Trim();
        if (raw.Length == 0)
        {
            return language switch
            {
                "Chinese" => "关键场景。",
                "Korean" => "핵심 장면입니다.",
                _ => "Key scene."
            };
        }

        return raw.Length <= 140 ? raw : raw[..140].TrimEnd() + "…";
    }

    static string CleanCaption(string answer)
    {
        var text = answer.Replace("\r\n", "\n").Trim();
        if (text.StartsWith("```"))
        {
            var lines = text.Split('\n');
            text = string.Join(' ', lines.Skip(1).TakeWhile(line => !line.StartsWith("```"))).Trim();
        }

        foreach (var label in new[] { "CAPTION:", "BODY:", "TITLE:", "자막:", "摘要:", "摘要：" })
        {
            if (text.StartsWith(label, StringComparison.OrdinalIgnoreCase))
            {
                text = text[label.Length..].Trim();
            }
        }

        text = Regex.Replace(text, @"\s+", " ").Trim().Trim('"', '“', '”', '\'', '‘', '’');
        if (text.Length > 180)
        {
            text = text[..180].TrimEnd() + "…";
        }

        return text;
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
}
