namespace AutoMp4Reporter;

readonly record struct TranscriptScene(
    TimeSpan Start,
    TimeSpan End,
    IReadOnlyList<TranscriptLine> Lines)
{
    public double MidSeconds => (Start + End).TotalSeconds / 2d;

    public string FormattedTranscript => string.Join(
        "\n",
        Lines.Select(line => $"[{line.Start:hh\\:mm\\:ss}] {line.Text}"));
}

static class SceneParagraphPlanner
{
    const double MinCutGapSeconds = 1.5;
    const double MinSceneSeconds = 4.0;

    public static Task<IReadOnlyList<TranscriptScene>> PlanAsync(
        string ffmpegPath,
        string videoPath,
        IReadOnlyList<TranscriptLine> lines,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        return PlanCoreAsync(
            ffmpegPath,
            videoPath,
            lines,
            report,
            cancellationToken,
            editing: false);
    }

    public static Task<IReadOnlyList<TranscriptScene>> PlanForEditingAsync(
        string ffmpegPath,
        string videoPath,
        IReadOnlyList<TranscriptLine> lines,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        return PlanCoreAsync(
            ffmpegPath,
            videoPath,
            lines,
            report,
            cancellationToken,
            editing: true);
    }

    static async Task<IReadOnlyList<TranscriptScene>> PlanCoreAsync(
        string ffmpegPath,
        string videoPath,
        IReadOnlyList<TranscriptLine> lines,
        Action<string> report,
        CancellationToken cancellationToken,
        bool editing)
    {
        report(editing
            ? "Finding cut points for editing..."
            : "Finding scene changes for paragraphs...");
        var probe = await FfmpegExtractor.ProbeAsync(ffmpegPath, videoPath);
        cancellationToken.ThrowIfCancellationRequested();
        var duration = probe.DurationSeconds;
        if (duration <= 0 && lines.Count > 0)
        {
            duration = lines.Max(line => line.End.TotalSeconds) + 0.25;
        }

        if (duration <= 0)
        {
            return [new TranscriptScene(TimeSpan.Zero, TimeSpan.FromSeconds(1), lines)];
        }

        var cuts = (await FfmpegExtractor.DetectScenesAsync(ffmpegPath, videoPath)).ToList();
        cancellationToken.ThrowIfCancellationRequested();
        if (editing)
        {
            cuts.AddRange(SpeechGaps(lines, duration));
            cuts = cuts.Distinct().OrderBy(cut => cut).ToList();
        }

        var scenes = Group(cuts, duration, lines);
        scenes = FoldSilent(scenes);
        scenes = MergeShort(scenes, editing ? 2.5 : MinSceneSeconds);
        var max = editing
            ? FfmpegExtractor.MaxEditScenes(duration)
            : FfmpegExtractor.MaxParagraphs(duration);
        if (editing && scenes.Count < Math.Min(4, max))
        {
            cuts.AddRange(EvenCuts(duration, max));
            cuts = cuts.Distinct().OrderBy(cut => cut).ToList();
            scenes = Group(cuts, duration, lines);
            scenes = FoldSilent(scenes);
            scenes = MergeShort(scenes, 2.5);
        }

        scenes = CapCount(scenes, max);
        if (scenes.Count == 0)
        {
            scenes =
            [
                new TranscriptScene(
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(duration),
                    lines.ToList())
            ];
        }

        report(editing
            ? (scenes.Count == 1
                ? "Using 1 edit candidate from cut points."
                : $"Using {scenes.Count} edit candidates from cut points.")
            : (scenes.Count == 1
                ? "Using 1 paragraph from scene changes."
                : $"Using {scenes.Count} paragraphs from scene changes."));
        return scenes;
    }

    static IEnumerable<double> SpeechGaps(IReadOnlyList<TranscriptLine> lines, double duration)
    {
        const double gapSeconds = 1.4;
        var ordered = lines
            .Where(line => !string.IsNullOrWhiteSpace(line.Text))
            .OrderBy(line => line.Start)
            .ToList();
        for (var index = 1; index < ordered.Count; index++)
        {
            var gap = (ordered[index].Start - ordered[index - 1].End).TotalSeconds;
            if (gap < gapSeconds)
            {
                continue;
            }

            var cut = ordered[index - 1].End.TotalSeconds + gap * 0.5;
            if (cut > 0.8 && cut < duration - 0.4)
            {
                yield return cut;
            }
        }
    }

    static IEnumerable<double> EvenCuts(double duration, int maxScenes)
    {
        var count = Math.Max(2, Math.Min(maxScenes, (int)Math.Floor(duration / 8d)));
        for (var index = 1; index < count; index++)
        {
            var cut = duration * index / count;
            if (cut > 0.8 && cut < duration - 0.4)
            {
                yield return cut;
            }
        }
    }

    static List<TranscriptScene> Group(
        IReadOnlyList<double> cuts,
        double duration,
        IReadOnlyList<TranscriptLine> lines)
    {
        var marks = new List<double> { 0 };
        foreach (var cut in cuts)
        {
            if (double.IsNaN(cut) || cut < 0.8 || cut > duration - 0.4)
            {
                continue;
            }

            if (cut - marks[^1] < MinCutGapSeconds)
            {
                continue;
            }

            marks.Add(cut);
        }

        if (duration <= marks[^1])
        {
            duration = marks[^1] + 0.5;
        }

        marks.Add(duration);
        var scenes = new List<TranscriptScene>();
        for (var index = 0; index < marks.Count - 1; index++)
        {
            scenes.Add(new TranscriptScene(
                TimeSpan.FromSeconds(marks[index]),
                TimeSpan.FromSeconds(marks[index + 1]),
                []));
        }

        var buckets = scenes.Select(scene => new List<TranscriptLine>()).ToList();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text))
            {
                continue;
            }

            var start = line.Start < TimeSpan.Zero ? TimeSpan.Zero : line.Start;
            var end = line.End > start ? line.End : start + TimeSpan.FromSeconds(1);
            var placed = line with { Start = start, End = end };
            var mid = TimeSpan.FromTicks((placed.Start + placed.End).Ticks / 2);
            var bucket = buckets.Count - 1;
            for (var index = 0; index < scenes.Count; index++)
            {
                if (mid >= scenes[index].Start && mid < scenes[index].End)
                {
                    bucket = index;
                    break;
                }
            }

            buckets[bucket].Add(placed);
        }

        return scenes
            .Select((scene, index) => scene with { Lines = buckets[index] })
            .ToList();
    }

    static List<TranscriptScene> FoldSilent(IReadOnlyList<TranscriptScene> scenes)
    {
        if (scenes.Count == 0)
        {
            return [];
        }

        var folded = new List<TranscriptScene>();
        foreach (var scene in scenes)
        {
            if (scene.Lines.Count > 0 || folded.Count == 0)
            {
                folded.Add(scene);
                continue;
            }

            var previous = folded[^1];
            folded[^1] = new TranscriptScene(previous.Start, scene.End, previous.Lines);
        }

        while (folded.Count > 1 && folded[0].Lines.Count == 0)
        {
            var first = folded[0];
            var next = folded[1];
            folded.RemoveAt(0);
            folded[0] = new TranscriptScene(first.Start, next.End, next.Lines);
        }

        return folded;
    }

    static List<TranscriptScene> MergeShort(IReadOnlyList<TranscriptScene> scenes, double minSeconds)
    {
        if (scenes.Count <= 1)
        {
            return scenes.ToList();
        }

        var merged = new List<TranscriptScene> { scenes[0] };
        for (var index = 1; index < scenes.Count; index++)
        {
            var current = scenes[index];
            var previous = merged[^1];
            var previousSeconds = (previous.End - previous.Start).TotalSeconds;
            var currentSeconds = (current.End - current.Start).TotalSeconds;
            if (previousSeconds < minSeconds || currentSeconds < minSeconds)
            {
                merged[^1] = Join(previous, current);
            }
            else
            {
                merged.Add(current);
            }
        }

        return merged;
    }

    static List<TranscriptScene> CapCount(IReadOnlyList<TranscriptScene> scenes, int max)
    {
        max = Math.Clamp(max, 1, 48);
        var capped = scenes.ToList();
        while (capped.Count > max)
        {
            var shortest = 0;
            var shortestSeconds = double.MaxValue;
            for (var index = 0; index < capped.Count; index++)
            {
                var seconds = (capped[index].End - capped[index].Start).TotalSeconds;
                if (seconds < shortestSeconds)
                {
                    shortestSeconds = seconds;
                    shortest = index;
                }
            }

            if (shortest == 0)
            {
                capped[0] = Join(capped[0], capped[1]);
                capped.RemoveAt(1);
            }
            else if (shortest == capped.Count - 1)
            {
                capped[^2] = Join(capped[^2], capped[^1]);
                capped.RemoveAt(capped.Count - 1);
            }
            else
            {
                var left = (capped[shortest - 1].End - capped[shortest - 1].Start).TotalSeconds;
                var right = (capped[shortest + 1].End - capped[shortest + 1].Start).TotalSeconds;
                if (left <= right)
                {
                    capped[shortest - 1] = Join(capped[shortest - 1], capped[shortest]);
                    capped.RemoveAt(shortest);
                }
                else
                {
                    capped[shortest] = Join(capped[shortest], capped[shortest + 1]);
                    capped.RemoveAt(shortest + 1);
                }
            }
        }

        return capped;
    }

    static TranscriptScene Join(TranscriptScene left, TranscriptScene right)
    {
        var lines = left.Lines.Concat(right.Lines).ToList();
        return new TranscriptScene(left.Start, right.End, lines);
    }
}
