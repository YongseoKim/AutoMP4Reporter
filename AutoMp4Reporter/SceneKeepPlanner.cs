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

    public static async Task<SceneKeepPlan> PlanAsync(
        IReadOnlyList<TranscriptScene> scenes,
        double durationSeconds,
        Action<string> report,
        CancellationToken cancellationToken,
        string? planJsonPath = null)
    {
        if (durationSeconds <= 0 && scenes.Count > 0)
        {
            durationSeconds = scenes.Max(scene => scene.End.TotalSeconds);
        }

        if (durationSeconds <= 0)
        {
            durationSeconds = 1;
        }

        var scored = await ScoreAsync(scenes, report, cancellationToken);
        var keepFlags = SelectKeeps(scored, durationSeconds);
        var labeled = new List<ScoredScene>(scored.Count);
        for (var index = 0; index < scored.Count; index++)
        {
            labeled.Add(scored[index] with { Keep = keepFlags[index] });
        }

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

    static async Task<List<ScoredScene>> ScoreAsync(
        IReadOnlyList<TranscriptScene> scenes,
        Action<string> report,
        CancellationToken cancellationToken)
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
                ScorePrompt(baseline),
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

    static string ScorePrompt(IReadOnlyList<ScoredScene> scenes)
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

        return $"""
            Score each video scene for an edited cut that keeps about 50% of the original.
            Prefer preserving important explanations, actions, places, people, results, and numbers.
            Lower scores for silence, repetition, filler, travel-only, or black/empty moments.
            Bias toward keeping useful content when unsure.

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
}
