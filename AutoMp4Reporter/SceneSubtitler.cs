using System.Globalization;
using System.IO;
using System.Text;

namespace AutoMp4Reporter;

readonly record struct SceneCue(int Number, TimeSpan Start, TimeSpan End, string Text);

readonly record struct SubtitleBurn(bool Success, string Error, IReadOnlyList<SceneCue> Scenes);

static class SceneSubtitler
{
    readonly record struct DialogueCue(TimeSpan Start, TimeSpan End, string Text);

    public static async Task<SubtitleBurn> BurnAsync(
        string ffmpegPath,
        string videoPath,
        IReadOnlyList<TranscriptLine> lines,
        string outputVideoPath,
        string assPath,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        var probe = await FfmpegExtractor.ProbeAsync(ffmpegPath, videoPath);
        cancellationToken.ThrowIfCancellationRequested();
        var duration = probe.DurationSeconds;
        if (duration <= 0 && lines.Count > 0)
        {
            duration = lines.Max(line => line.End.TotalSeconds) + 0.25;
        }

        if (duration <= 0)
        {
            return new SubtitleBurn(false, "The video duration could not be read.", []);
        }

        report("Finding scene changes...");
        var cuts = await FfmpegExtractor.DetectScenesAsync(ffmpegPath, videoPath);
        cancellationToken.ThrowIfCancellationRequested();
        var grouped = Group(cuts, duration, lines);
        var spoken = grouped.Where(scene => scene.Lines.Count > 0).ToList();
        if (spoken.Count == 0)
        {
            return new SubtitleBurn(false, "None of the scenes contained speech.", []);
        }

        var captions = spoken
            .Select((scene, index) => new SceneCue(
                index + 1,
                scene.Start,
                scene.End,
                string.Join(" ", scene.Lines.Select(line => line.Text))))
            .ToList();
        return await BurnCaptionsAsync(
            ffmpegPath,
            videoPath,
            captions,
            outputVideoPath,
            assPath,
            report,
            cancellationToken,
            duration,
            probe.Width,
            probe.Height);
    }

    public static async Task<SubtitleBurn> BurnCaptionsAsync(
        string ffmpegPath,
        string videoPath,
        IReadOnlyList<SceneCue> captions,
        string outputVideoPath,
        string assPath,
        Action<string> report,
        CancellationToken cancellationToken,
        double? knownDuration = null,
        int knownWidth = 0,
        int knownHeight = 0)
    {
        if (captions.Count == 0 || captions.All(cue => string.IsNullOrWhiteSpace(cue.Text)))
        {
            return new SubtitleBurn(false, "No captions were provided for burning.", []);
        }

        VideoProbe probe = default;
        if (knownWidth <= 0 || knownHeight <= 0 || knownDuration is null or <= 0)
        {
            probe = await FfmpegExtractor.ProbeAsync(ffmpegPath, videoPath);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var duration = knownDuration is > 0
            ? knownDuration.Value
            : probe.DurationSeconds;
        if (duration <= 0)
        {
            duration = captions.Max(cue => cue.End.TotalSeconds) + 0.25;
        }

        if (duration <= 0)
        {
            return new SubtitleBurn(false, "The video duration could not be read.", []);
        }

        var width = knownWidth > 0 ? knownWidth : Math.Max(probe.Width, 1280);
        var height = knownHeight > 0 ? knownHeight : Math.Max(probe.Height, 720);
        report(captions.Count == 1
            ? "Placing 1 written caption on a core scene."
            : $"Placing {captions.Count} written captions on core scenes.");
        var fontSize = Math.Clamp((int)Math.Round(height * 0.046), 28, 68);
        var script = WriteCaptionScript(width, height, fontSize, captions);
        Directory.CreateDirectory(Path.GetDirectoryName(assPath)!);
        await File.WriteAllTextAsync(assPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);

        var tempDirectory = Path.Combine(Path.GetTempPath(), "AutoMp4Reporter", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var fontsDirectory = Path.Combine(tempDirectory, "fonts");
            Directory.CreateDirectory(fontsDirectory);
            CopyFont(fontsDirectory);
            var tempAss = Path.Combine(tempDirectory, "captions.ass");
            await File.WriteAllTextAsync(tempAss, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);
            report("Burning written captions into the video...");
            var burned = await FfmpegExtractor.BurnSubtitlesAsync(
                ffmpegPath,
                videoPath,
                tempAss,
                fontsDirectory,
                outputVideoPath,
                duration,
                report);
            if (!burned.Success)
            {
                return new SubtitleBurn(false, burned.Error, []);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return new SubtitleBurn(true, "", captions);
    }

    static List<(TimeSpan Start, TimeSpan End, List<TranscriptLine> Lines)> Group(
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

            if (cut - marks[^1] < 1.5)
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
        var scenes = new List<(TimeSpan Start, TimeSpan End, List<TranscriptLine> Lines)>();
        for (var index = 0; index < marks.Count - 1; index++)
        {
            scenes.Add((
                TimeSpan.FromSeconds(marks[index]),
                TimeSpan.FromSeconds(marks[index + 1]),
                []));
        }

        foreach (var line in lines)
        {
            var text = Clean(line.Text);
            if (text.Length == 0)
            {
                continue;
            }

            var start = line.Start < TimeSpan.Zero ? TimeSpan.Zero : line.Start;
            var end = line.End > start ? line.End : start + TimeSpan.FromSeconds(1);
            var placed = line with { Text = text, Start = start, End = end };
            var mid = TimeSpan.FromTicks((placed.Start + placed.End).Ticks / 2);
            var bucket = scenes.Count - 1;
            for (var index = 0; index < scenes.Count; index++)
            {
                if (mid >= scenes[index].Start && mid < scenes[index].End)
                {
                    bucket = index;
                    break;
                }
            }

            scenes[bucket].Lines.Add(placed);
        }

        return scenes;
    }

    static string WriteCaptionScript(
        int width,
        int height,
        int fontSize,
        IReadOnlyList<SceneCue> captions)
    {
        var marginV = Math.Max(24, (int)Math.Round(height * 0.055));
        var marginH = Math.Max(36, (int)Math.Round(width * 0.05));
        var wideSample = string.Join(" ", captions.Select(cue => cue.Text));
        var lineLimit = LineLimit(width, fontSize, WideText(wideSample));
        var events = new StringBuilder();
        foreach (var caption in captions)
        {
            var text = Clean(caption.Text);
            if (text.Length == 0 || caption.End <= caption.Start)
            {
                continue;
            }

            var fakeLine = new TranscriptLine(caption.Start, caption.End, text, "");
            foreach (var cue in Dialogue(caption.Start, caption.End, [fakeLine], lineLimit))
            {
                events.Append("Dialogue: 0,");
                events.Append(AssClock(cue.Start));
                events.Append(',');
                events.Append(AssClock(cue.End));
                events.Append(",Default,,0,0,0,,");
                events.Append(cue.Text);
                events.Append('\n');
            }
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            """
            [Script Info]
            ScriptType: v4.00+
            WrapStyle: 2
            ScaledBorderAndShadow: yes
            PlayResX: {0}
            PlayResY: {1}

            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
            Style: Default,Malgun Gothic,{2},&H00FFFFFF,&H000000FF,&H00101010,&H96000000,0,0,0,0,100,100,0,0,1,3,0,2,{3},{3},{4},1

            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            {5}
            """,
            width,
            height,
            fontSize,
            marginH,
            marginV,
            events.ToString().TrimEnd());
    }

    static List<DialogueCue> Dialogue(
        TimeSpan sceneStart,
        TimeSpan sceneEnd,
        IReadOnlyList<TranscriptLine> lines,
        int lineLimit)
    {
        var cues = new List<DialogueCue>();
        foreach (var line in lines)
        {
            var start = line.Start < sceneStart ? sceneStart : line.Start;
            var end = line.End > sceneEnd ? sceneEnd : line.End;
            if (end <= start)
            {
                end = start + TimeSpan.FromMilliseconds(800);
                if (end > sceneEnd)
                {
                    end = sceneEnd;
                    start = end - TimeSpan.FromMilliseconds(800);
                    if (start < sceneStart)
                    {
                        start = sceneStart;
                    }
                }
            }

            if (end <= start)
            {
                continue;
            }

            var pages = Pages(line.Text, lineLimit);
            var span = end - start;
            var each = TimeSpan.FromTicks(Math.Max(1, span.Ticks / pages.Count));
            var cursor = start;
            for (var index = 0; index < pages.Count; index++)
            {
                var pageEnd = index == pages.Count - 1 ? end : cursor + each;
                if (pageEnd <= cursor)
                {
                    pageEnd = cursor + TimeSpan.FromMilliseconds(200);
                }

                cues.Add(new DialogueCue(cursor, pageEnd, pages[index].Replace("\n", "\\N")));
                cursor = pageEnd;
            }
        }

        cues.Sort((left, right) => left.Start.CompareTo(right.Start));
        for (var index = 0; index < cues.Count - 1; index++)
        {
            if (cues[index].End <= cues[index + 1].Start)
            {
                continue;
            }

            var overlap = cues[index].End - cues[index + 1].Start;
            var midpoint = cues[index + 1].Start + TimeSpan.FromTicks(overlap.Ticks / 2);
            if (midpoint <= cues[index].Start)
            {
                midpoint = cues[index].Start + TimeSpan.FromMilliseconds(200);
            }

            cues[index] = cues[index] with { End = midpoint };
            if (cues[index + 1].Start < midpoint)
            {
                cues[index + 1] = cues[index + 1] with { Start = midpoint };
            }
        }

        return cues.Where(cue => cue.End > cue.Start).ToList();
    }

    static List<string> Pages(string text, int lineLimit)
    {
        var lines = BreakLines(text, lineLimit);
        var pages = new List<string>();
        for (var index = 0; index < lines.Count; index += 2)
        {
            pages.Add(index + 1 < lines.Count ? lines[index] + "\n" + lines[index + 1] : lines[index]);
        }

        return pages.Count > 0 ? pages : [text];
    }

    static List<string> BreakLines(string text, int limit)
    {
        var lines = new List<string>();
        var rest = text.Trim();
        if (limit < 8)
        {
            limit = 8;
        }

        while (rest.Length > limit)
        {
            var span = rest[..limit];
            var breakAt = span.LastIndexOf(' ');
            if (breakAt < limit / 3)
            {
                breakAt = limit;
            }

            var piece = rest[..breakAt].Trim();
            if (piece.Length > 0)
            {
                lines.Add(piece);
            }

            rest = rest[breakAt..].TrimStart();
        }

        if (rest.Length > 0)
        {
            lines.Add(rest);
        }

        return lines.Count > 0 ? lines : [text];
    }

    static int LineLimit(int width, int fontSize, bool wide)
    {
        var inner = Math.Max(fontSize * 6, width - fontSize * 3);
        var charWidth = wide ? fontSize : fontSize * 0.52;
        return Math.Clamp((int)(inner / charWidth), 10, 70);
    }

    static bool WideText(string text)
    {
        var wide = 0;
        var letters = 0;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }

            letters++;
            if (ch > 127)
            {
                wide++;
            }
        }

        return letters == 0 || wide * 2 >= letters;
    }

    static string Clean(string text)
    {
        var buffer = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (ch is '{' or '}' or '\\')
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!pendingSpace && buffer.Length > 0)
                {
                    buffer.Append(' ');
                    pendingSpace = true;
                }

                continue;
            }

            pendingSpace = false;
            buffer.Append(ch);
        }

        return buffer.ToString().Trim();
    }

    static string AssClock(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        var centi = time.Milliseconds / 10;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}:{1:00}:{2:00}.{3:00}",
            (int)time.TotalHours,
            time.Minutes,
            time.Seconds,
            centi);
    }

    static void CopyFont(string fontsDirectory)
    {
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        foreach (var name in new[] { "malgun.ttf", "malgunbd.ttf" })
        {
            var source = Path.Combine(fonts, name);
            if (!File.Exists(source))
            {
                continue;
            }

            File.Copy(source, Path.Combine(fontsDirectory, name), overwrite: true);
        }
    }
}
