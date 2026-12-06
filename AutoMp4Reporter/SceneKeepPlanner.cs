using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoMp4Reporter;

readonly record struct ScoredScene(
    int Index,
    TranscriptScene Scene,
    int Score,
    string Reason,
    bool Keep);

readonly record struct KeepRange(TimeSpan Start, TimeSpan End)
{
    public double Seconds => Math.Max(0, (End - Start).TotalSeconds);
}

readonly record struct SceneKeepPlan(
    double DurationSeconds,
    double TargetRatio,
    double Tolerance,
    double ActualRatio,
    IReadOnlyList<ScoredScene> Scenes,
    IReadOnlyList<KeepRange> Keeps)
{
    public double KeepSeconds => Keeps.Sum(range => range.Seconds);
}

static class SceneKeepPlanner
{
    public const double TargetRatio = 0.50;
    public const double Tolerance = 0.10;
    const double PadSeconds = 0.75;
    const int ScoreTokens = 420;
    const int AmbiguousMin = 36;
    const int AmbiguousMax = 69;
    const int MaxVlReviews = 8;
    const int VlScoreTokens = 96;

    public static async Task<SceneKeepPlan> PlanAsync(
        IReadOnlyList<TranscriptScene> scenes,
        double durationSeconds,
        Action<string> report,
        CancellationToken cancellationToken,
        string? planJsonPath = null,
        string? ffmpegPath = null,
        string? videoPath = null,
        string? mediaDirectory = null,
        string? overallContext = null)
    {
        if (durationSeconds <= 0 && scenes.Count > 0)
        {
            durationSeconds = scenes.Max(scene => scene.End.TotalSeconds);
        }

        if (durationSeconds <= 0)
        {
            durationSeconds = 1;
        }

        var scored = await ScoreAsync(scenes, report, cancellationToken, overallContext);
        var keepFlags = SelectKeeps(scored, durationSeconds);
        var draft = Label(scored, keepFlags);
        scored = await RescoreAmbiguousWithVlAsync(
            draft,
            durationSeconds,
            report,
            cancellationToken,
            ffmpegPath,
            videoPath,
            mediaDirectory,
            overallContext);
        keepFlags = SelectKeeps(scored, durationSeconds);
        var labeled = Label(scored, keepFlags);

        var keeps = BuildRanges(labeled, durationSeconds);
        var keepSeconds = keeps.Sum(range => range.Seconds);
        var actualRatio = keepSeconds / durationSeconds;
        var plan = new SceneKeepPlan(
            durationSeconds,
            TargetRatio,
            Tolerance,
            actualRatio,
            labeled,
            keeps);

        report(Summary(plan));
        if (!string.IsNullOrWhiteSpace(planJsonPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(planJsonPath)!);
            await File.WriteAllTextAsync(planJsonPath, ToJson(plan), cancellationToken);
            report("Saved keep plan: " + planJsonPath);
        }

        return plan;
    }

    static List<ScoredScene> Label(IReadOnlyList<ScoredScene> scored, bool[] keepFlags)
    {
        var labeled = new List<ScoredScene>(scored.Count);
        for (var index = 0; index < scored.Count; index++)
        {
            labeled.Add(scored[index] with { Keep = keepFlags[index] });
        }

        return labeled;
    }

    static async Task<List<ScoredScene>> ScoreAsync(
        IReadOnlyList<TranscriptScene> scenes,
        Action<string> report,
        CancellationToken cancellationToken,
        string? overallContext)
    {
        var baseline = scenes
            .Select((scene, index) => new ScoredScene(index, scene, HeuristicScore(scene), HeuristicReason(scene), false))
            .ToList();
        if (baseline.Count == 0)
        {
            return baseline;
        }

        if (baseline.All(scene => scene.Scene.Lines.Count == 0))
        {
            report("No speech in scenes. Using heuristic keep scores.");
            return baseline;
        }

        try
        {
            report("Scoring scenes for keep plan...");
            await using var qwen = await QwenSession.StartAsync(report, cancellationToken);
            var answer = await qwen.CompleteAsync(
                ScorePrompt(baseline, overallContext),
                ScoreTokens,
                cancellationToken,
                "Return only SCENE score lines. No preface.");
            return MergeScores(baseline, answer);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            report("Could not score with Qwen (" + ex.Message + "). Using heuristic scores.");
            return baseline;
        }
    }

    static async Task<List<ScoredScene>> RescoreAmbiguousWithVlAsync(
        IReadOnlyList<ScoredScene> draft,
        double durationSeconds,
        Action<string> report,
        CancellationToken cancellationToken,
        string? ffmpegPath,
        string? videoPath,
        string? mediaDirectory,
        string? overallContext)
    {
        if (draft.Count == 0
            || string.IsNullOrWhiteSpace(ffmpegPath)
            || string.IsNullOrWhiteSpace(videoPath)
            || string.IsNullOrWhiteSpace(mediaDirectory)
            || !File.Exists(videoPath))
        {
            return draft.ToList();
        }

        var ambiguous = PickAmbiguous(draft, durationSeconds);
        if (ambiguous.Count == 0)
        {
            report("No ambiguous scenes for VL review.");
            return draft.ToList();
        }

        try
        {
            report(ambiguous.Count == 1
                ? "Reviewing 1 ambiguous scene with Qwen2.5-VL..."
                : $"Reviewing {ambiguous.Count} ambiguous scenes with Qwen2.5-VL...");
            var context = string.IsNullOrWhiteSpace(overallContext)
                ? BuildVideoContext(draft)
                : overallContext.Trim();
            var framesDirectory = Path.Combine(mediaDirectory, "vl_frames");
            Directory.CreateDirectory(framesDirectory);
            await using var vl = await QwenVlSession.StartAsync(report, cancellationToken);
            var updated = draft.ToList();
            for (var order = 0; order < ambiguous.Count; order++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = ambiguous[order];
                var scene = updated[index];
                report($"VL review {order + 1}/{ambiguous.Count}: scene {index + 1}...");
                var frames = await CaptureSceneFramesAsync(
                    ffmpegPath,
                    videoPath,
                    framesDirectory,
                    scene,
                    index);
                if (frames.Count == 0)
                {
                    report("No frame captured for scene " + (index + 1) + ". Keeping text score.");
                    continue;
                }

                var answer = await vl.CompleteWithImagesAsync(
                    VlPrompt(context, scene),
                    frames,
                    VlScoreTokens,
                    cancellationToken,
                    "Return only SCORE: <0-100> | <short reason>");
                if (!TryParseVlScore(answer, out var score, out var reason))
                {
                    report("Could not parse VL score for scene " + (index + 1) + ".");
                    continue;
                }

                var blended = (int)Math.Round(0.40 * scene.Score + 0.60 * score);
                updated[index] = scene with
                {
                    Score = Math.Clamp(blended, 0, 100),
                    Reason = "VL: " + (reason.Length > 0 ? reason : scene.Reason)
                };
            }

            return updated;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            report("VL review skipped (" + ex.Message + "). Using text scores.");
            return draft.ToList();
        }
    }

    static List<int> PickAmbiguous(IReadOnlyList<ScoredScene> draft, double durationSeconds)
    {
        var selected = new HashSet<int>();
        var scoreBand = new List<int>();
        for (var index = 0; index < draft.Count; index++)
        {
            var score = draft[index].Score;
            if (score >= AmbiguousMin && score <= AmbiguousMax)
            {
                scoreBand.Add(index);
            }
        }

        foreach (var index in scoreBand
            .OrderBy(index => Math.Abs(draft[index].Score - 50))
            .ThenByDescending(index => SceneSeconds(draft[index])))
        {
            selected.Add(index);
            if (selected.Count >= MaxVlReviews)
            {
                return selected.OrderBy(value => value).ToList();
            }
        }

        for (var index = 0; index < draft.Count - 1; index++)
        {
            if (draft[index].Keep == draft[index + 1].Keep)
            {
                continue;
            }

            selected.Add(index);
            selected.Add(index + 1);
            if (selected.Count >= MaxVlReviews)
            {
                return selected.OrderBy(value => value).ToList();
            }
        }

        var lengths = draft.Select(SceneSeconds).ToArray();
        var keptSeconds = draft.Where(scene => scene.Keep).Sum(SceneSeconds);
        var maxSeconds = durationSeconds * (TargetRatio + Tolerance);
        var minSeconds = durationSeconds * (TargetRatio - Tolerance);

        foreach (var index in Enumerable.Range(0, draft.Count)
            .Where(index => !draft[index].Keep)
            .OrderByDescending(index => draft[index].Score)
            .ThenByDescending(index => lengths[index]))
        {
            if (keptSeconds + lengths[index] > maxSeconds + 1.0)
            {
                continue;
            }

            selected.Add(index);
            if (selected.Count >= MaxVlReviews)
            {
                return selected.OrderBy(value => value).ToList();
            }
        }

        foreach (var index in Enumerable.Range(0, draft.Count)
            .Where(index => draft[index].Keep)
            .OrderBy(index => draft[index].Score)
            .ThenByDescending(index => lengths[index]))
        {
            if (keptSeconds - lengths[index] < minSeconds - 1.0)
            {
                continue;
            }

            selected.Add(index);
            if (selected.Count >= MaxVlReviews)
            {
                break;
            }
        }

        return selected.OrderBy(value => value).ToList();
    }

    static double SceneSeconds(ScoredScene scene)
        => Math.Max(0.01, (scene.Scene.End - scene.Scene.Start).TotalSeconds);

    static string BuildVideoContext(IReadOnlyList<ScoredScene> draft)
    {
        var parts = draft
            .OrderByDescending(scene => scene.Score)
            .ThenBy(scene => scene.Index)
            .Take(4)
            .Select(scene =>
            {
                var text = string.Join(" ", scene.Scene.Lines.Select(line => line.Text)).Trim();
                if (text.Length == 0)
                {
                    text = "(no speech)";
                }

                if (text.Length > 120)
                {
                    text = text[..120] + "…";
                }

                return text;
            })
            .Where(text => text.Length > 0)
            .ToList();
        if (parts.Count == 0)
        {
            return "A recorded video being shortened to about half length.";
        }

        return string.Join(" / ", parts);
    }

    static async Task<IReadOnlyList<string>> CaptureSceneFramesAsync(
        string ffmpegPath,
        string videoPath,
        string framesDirectory,
        ScoredScene scene,
        int sceneIndex)
    {
        var start = scene.Scene.Start.TotalSeconds;
        var end = scene.Scene.End.TotalSeconds;
        if (end <= start)
        {
            end = start + 0.5;
        }

        var marks = new List<double> { (start + end) / 2d };
        var span = end - start;
        if (span >= 4)
        {
            marks =
            [
                start + span * 0.30,
                start + span * 0.70
            ];
        }

        var paths = new List<string>();
        for (var index = 0; index < marks.Count; index++)
        {
            var path = await FfmpegExtractor.CaptureCoverAsync(
                ffmpegPath,
                videoPath,
                marks[index],
                Path.GetDirectoryName(framesDirectory)!,
                sceneIndex * 10 + index + 100);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                // CaptureCoverAsync writes under media/frames; move/copy into vl_frames for clarity.
                var target = Path.Combine(framesDirectory, $"vl_{sceneIndex:00}_{index:00}.jpg");
                try
                {
                    File.Copy(path, target, overwrite: true);
                    paths.Add(target);
                }
                catch (IOException)
                {
                    paths.Add(path);
                }
            }
        }

        return paths;
    }

    static string VlPrompt(string context, ScoredScene scene)
    {
        var window = $"{scene.Scene.Start:hh\\:mm\\:ss}-{scene.Scene.End:hh\\:mm\\:ss}";
        var transcript = scene.Scene.Lines.Count == 0
            ? "(no speech)"
            : string.Join(" ", scene.Scene.Lines.Select(line => line.Text));
        if (transcript.Length > 280)
        {
            transcript = transcript[..280] + "…";
        }

        return $"""
            Overall sequence context: {context}
            Candidate scene {scene.Index + 1} [{window}]
            Current text score: {scene.Score}
            Transcript: {transcript}

            Decide if this scene should be KEPT in an edited cut that keeps about 50% of the original.
            Drop scenes that drift from the overall sequence context, plus awkward, travel-only, black/empty, or redundant visuals.
            Keep clear actions, places, people, explanations, and results that fit the overall context.

            Return exactly:
            SCORE: <0-100> | <short reason>
            """;
    }

    static bool TryParseVlScore(string answer, out int score, out string reason)
    {
        score = 0;
        reason = "";
        var match = VlScorePattern().Match(answer);
        if (!match.Success)
        {
            match = Regex.Match(answer, @"(\d{1,3})\s*\|\s*(.+)", RegexOptions.CultureInvariant);
            if (!match.Success)
            {
                return false;
            }

            if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out score))
            {
                return false;
            }

            reason = match.Groups[2].Value.Trim();
            score = Math.Clamp(score, 0, 100);
            return true;
        }

        if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out score))
        {
            return false;
        }

        reason = match.Groups[2].Success ? match.Groups[2].Value.Trim() : "";
        score = Math.Clamp(score, 0, 100);
        return true;
    }

    static List<ScoredScene> MergeScores(IReadOnlyList<ScoredScene> baseline, string answer)
    {
        var scores = new Dictionary<int, (int Score, string Reason)>();
        foreach (Match match in SceneScorePattern().Matches(answer))
        {
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            {
                continue;
            }

            if (!int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var score))
            {
                continue;
            }

            var index = number - 1;
            if (index < 0 || index >= baseline.Count)
            {
                continue;
            }

            var reason = match.Groups[3].Success ? match.Groups[3].Value.Trim() : baseline[index].Reason;
            scores[index] = (Math.Clamp(score, 0, 100), reason.Length == 0 ? baseline[index].Reason : reason);
        }

        var merged = new List<ScoredScene>(baseline.Count);
        for (var index = 0; index < baseline.Count; index++)
        {
            var item = baseline[index];
            if (item.Scene.Lines.Count == 0)
            {
                merged.Add(item with { Score = Math.Min(item.Score, 12), Reason = "No speech." });
                continue;
            }

            if (!scores.TryGetValue(index, out var scored))
            {
                merged.Add(item);
                continue;
            }

            var blended = (int)Math.Round(0.35 * item.Score + 0.65 * scored.Score);
            merged.Add(item with { Score = Math.Clamp(blended, 0, 100), Reason = scored.Reason });
        }

        return merged;
    }

    static bool[] SelectKeeps(IReadOnlyList<ScoredScene> scored, double durationSeconds)
    {
        var keep = new bool[scored.Count];
        if (scored.Count == 0)
        {
            return keep;
        }

        if (scored.Count == 1)
        {
            keep[0] = true;
            return keep;
        }

        var minSeconds = durationSeconds * (TargetRatio - Tolerance);
        var maxSeconds = durationSeconds * (TargetRatio + Tolerance);
        var targetSeconds = durationSeconds * TargetRatio;
        var lengths = scored
            .Select(scene => Math.Max(0.01, (scene.Scene.End - scene.Scene.Start).TotalSeconds))
            .ToArray();
        var total = lengths.Sum();
        if (total <= maxSeconds)
        {
            // Short source: keep everything rather than inventing cuts.
            Array.Fill(keep, true);
            return keep;
        }

        var order = Enumerable.Range(0, scored.Count)
            .OrderByDescending(index => scored[index].Score)
            .ThenByDescending(index => lengths[index])
            .ThenBy(index => index)
            .ToList();

        double current = 0;
        foreach (var index in order)
        {
            if (current >= minSeconds)
            {
                break;
            }

            keep[index] = true;
            current += lengths[index];
        }

        foreach (var index in order)
        {
            if (keep[index])
            {
                continue;
            }

            if (current >= targetSeconds)
            {
                break;
            }

            if (current + lengths[index] > maxSeconds)
            {
                continue;
            }

            keep[index] = true;
            current += lengths[index];
        }

        // Keep-more bias: if still under the lower band, force-add next best scenes.
        foreach (var index in order)
        {
            if (keep[index] || current >= minSeconds)
            {
                continue;
            }

            keep[index] = true;
            current += lengths[index];
        }

        while (current > maxSeconds)
        {
            var drop = -1;
            var dropScore = int.MaxValue;
            for (var index = 0; index < keep.Length; index++)
            {
                if (!keep[index])
                {
                    continue;
                }

                if (current - lengths[index] < minSeconds)
                {
                    continue;
                }

                if (scored[index].Score < dropScore
                    || (scored[index].Score == dropScore && (drop < 0 || lengths[index] > lengths[drop])))
                {
                    dropScore = scored[index].Score;
                    drop = index;
                }
            }

            if (drop < 0)
            {
                break;
            }

            keep[drop] = false;
            current -= lengths[drop];
        }

        if (!keep.Any(value => value))
        {
            keep[order[0]] = true;
        }

        return keep;
    }

    static List<KeepRange> BuildRanges(IReadOnlyList<ScoredScene> scored, double durationSeconds)
    {
        var ranges = new List<KeepRange>();
        KeepRange? open = null;
        for (var index = 0; index < scored.Count; index++)
        {
            if (!scored[index].Keep)
            {
                if (open is not null)
                {
                    ranges.Add(Pad(open.Value, durationSeconds));
                    open = null;
                }

                continue;
            }

            var start = scored[index].Scene.Start;
            var end = scored[index].Scene.End;
            if (open is null)
            {
                open = new KeepRange(start, end);
            }
            else
            {
                open = new KeepRange(open.Value.Start, end);
            }
        }

        if (open is not null)
        {
            ranges.Add(Pad(open.Value, durationSeconds));
        }

        return MergeOverlapping(ranges);
    }

    static KeepRange Pad(KeepRange range, double durationSeconds)
    {
        var start = Math.Max(0, range.Start.TotalSeconds - PadSeconds);
        var end = Math.Min(durationSeconds, range.End.TotalSeconds + PadSeconds);
        if (end <= start)
        {
            end = Math.Min(durationSeconds, start + 0.5);
        }

        return new KeepRange(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end));
    }

    static List<KeepRange> MergeOverlapping(IReadOnlyList<KeepRange> ranges)
    {
        if (ranges.Count == 0)
        {
            return [];
        }

        var ordered = ranges.OrderBy(range => range.Start).ToList();
        var merged = new List<KeepRange> { ordered[0] };
        for (var index = 1; index < ordered.Count; index++)
        {
            var current = ordered[index];
            var previous = merged[^1];
            if (current.Start <= previous.End + TimeSpan.FromMilliseconds(200))
            {
                merged[^1] = new KeepRange(
                    previous.Start,
                    current.End > previous.End ? current.End : previous.End);
            }
            else
            {
                merged.Add(current);
            }
        }

        return merged;
    }

    static int HeuristicScore(TranscriptScene scene)
    {
        var seconds = Math.Max(0.5, (scene.End - scene.Start).TotalSeconds);
        if (scene.Lines.Count == 0)
        {
            return 8;
        }

        var text = string.Join(" ", scene.Lines.Select(line => line.Text));
        var chars = text.Count(ch => !char.IsWhiteSpace(ch));
        if (chars == 0)
        {
            return 10;
        }

        var density = chars / seconds;
        var score = 28 + Math.Min(55, density * 4.5);
        if (seconds < 3)
        {
            score -= 12;
        }

        if (LooksFiller(text))
        {
            score -= 18;
        }

        return Math.Clamp((int)Math.Round(score), 1, 95);
    }

    static string HeuristicReason(TranscriptScene scene)
    {
        if (scene.Lines.Count == 0)
        {
            return "No speech.";
        }

        var text = string.Join(" ", scene.Lines.Select(line => line.Text));
        if (LooksFiller(text))
        {
            return "Likely filler or low-content speech.";
        }

        return "Speech density heuristic.";
    }

    static bool LooksFiller(string text)
    {
        var lower = text.ToLowerInvariant();
        string[] markers =
        [
            "um", "uh", "you know", "i mean", "anyway",
            "음", "어", "그니까", "약간", "그냥"
        ];
        var hits = markers.Count(marker => lower.Contains(marker, StringComparison.Ordinal));
        var chars = text.Count(ch => !char.IsWhiteSpace(ch));
        return hits >= 2 && chars < 80;
    }

    static string ScorePrompt(IReadOnlyList<ScoredScene> scenes, string? overallContext)
    {
        var body = new StringBuilder();
        for (var index = 0; index < scenes.Count; index++)
        {
            var scene = scenes[index].Scene;
            var window = $"{scene.Start:hh\\:mm\\:ss}-{scene.End:hh\\:mm\\:ss}";
            var transcript = scene.Lines.Count == 0
                ? "(no speech)"
                : string.Join(" ", scene.Lines.Select(line => line.Text));
            if (transcript.Length > 420)
            {
                transcript = transcript[..420] + "…";
            }

            body.Append(index + 1);
            body.Append(". [");
            body.Append(window);
            body.Append("] ");
            body.AppendLine(transcript);
        }

        var contextBlock = string.IsNullOrWhiteSpace(overallContext)
            ? "Overall sequence context: (single video)"
            : "Overall sequence context:\n" + overallContext.Trim();

        return $"""
            Score each video scene for an edited cut that keeps about 50% of the original.
            Prefer preserving important explanations, actions, places, people, results, and numbers that fit the overall sequence.
            Lower scores for silence, repetition, filler, travel-only, black/empty moments, or scenes that drift off the overall context.
            Bias toward keeping useful content when unsure.

            {contextBlock}

            Return one line per scene in this exact format and nothing else:
            SCENE <n>: <0-100> | <short reason>

            Scenes:
            {body}
            """;
    }

    static string Summary(SceneKeepPlan plan)
    {
        var keepCount = plan.Scenes.Count(scene => scene.Keep);
        return string.Format(
            CultureInfo.InvariantCulture,
            "Keep plan: {0}/{1} scenes, {2:0.0}s / {3:0.0}s ({4:0.0}%, target {5:0}% ±{6:0}%).",
            keepCount,
            plan.Scenes.Count,
            plan.KeepSeconds,
            plan.DurationSeconds,
            plan.ActualRatio * 100,
            TargetRatio * 100,
            Tolerance * 100);
    }

    static string ToJson(SceneKeepPlan plan)
    {
        var payload = new
        {
            targetRatio = plan.TargetRatio,
            tolerance = plan.Tolerance,
            durationSeconds = Math.Round(plan.DurationSeconds, 3),
            keepSeconds = Math.Round(plan.KeepSeconds, 3),
            actualRatio = Math.Round(plan.ActualRatio, 4),
            withinTolerance = plan.ActualRatio >= TargetRatio - Tolerance
                && plan.ActualRatio <= TargetRatio + Tolerance,
            scenes = plan.Scenes.Select(scene => new
            {
                index = scene.Index,
                start = Clock(scene.Scene.Start),
                end = Clock(scene.Scene.End),
                score = scene.Score,
                keep = scene.Keep,
                reason = scene.Reason,
                transcript = string.Join(" ", scene.Scene.Lines.Select(line => line.Text))
            }),
            keeps = plan.Keeps.Select(range => new
            {
                start = Clock(range.Start),
                end = Clock(range.End),
                seconds = Math.Round(range.Seconds, 3)
            })
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    public static string Clock(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:00}:{1:00}:{2:00}",
            (int)time.TotalHours,
            time.Minutes,
            time.Seconds);
    }

    static Regex SceneScorePattern() => new(
        @"SCENE\s*(\d+)\s*:\s*(\d{1,3})(?:\s*\|\s*(.+))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static Regex VlScorePattern() => new(
        @"SCORE\s*:\s*(\d{1,3})(?:\s*\|\s*(.+))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
