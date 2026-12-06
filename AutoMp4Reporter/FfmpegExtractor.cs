using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoMp4Reporter;

readonly record struct ExtractedMedia(bool Success, string AudioPath, string FramesDirectory, int KeyframeCount, string Error);

readonly record struct VideoProbe(double DurationSeconds, int Width, int Height, bool HasAudio);

static class FfmpegExtractor
{
    public static string? FindExecutable()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(bundled))
        {
            return bundled;
        }

        foreach (var target in new[]
        {
            EnvironmentVariableTarget.Process,
            EnvironmentVariableTarget.User,
            EnvironmentVariableTarget.Machine
        })
        {
            var found = FindOnPath(Environment.GetEnvironmentVariable("PATH", target));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string? FindOnPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try
            {
                candidate = Path.Combine(folder.Trim(), "ffmpeg.exe");
            }
            catch (ArgumentException)
            {
                continue;
            }

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static async Task<double?> ProbeDurationAsync(string ffmpegPath, string videoPath)
    {
        var probe = await ProbeAsync(ffmpegPath, videoPath);
        return probe.DurationSeconds > 0 ? probe.DurationSeconds : null;
    }

    public static async Task<VideoProbe> ProbeAsync(string ffmpegPath, string videoPath)
    {
        var result = await RunAsync(ffmpegPath, "-hide_banner", "-i", videoPath);
        var duration = 0d;
        var match = DurationPattern().Match(result.Error);
        if (match.Success)
        {
            var hours = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var minutes = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var seconds = double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            duration = hours * 3600d + minutes * 60d + seconds;
        }

        var width = 1280;
        var height = 720;
        var hasAudio = false;
        foreach (var line in result.Error.Split('\n'))
        {
            if (line.Contains("Audio:", StringComparison.Ordinal))
            {
                hasAudio = true;
            }

            if (!line.Contains("Video:", StringComparison.Ordinal))
            {
                continue;
            }

            var size = SizePattern().Match(line);
            if (!size.Success)
            {
                continue;
            }

            width = int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture);
            height = int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture);
        }

        return new VideoProbe(duration, width, height, hasAudio);
    }

    public static async Task<(bool Success, string Error)> CutKeepRangesAsync(
        string ffmpegPath,
        string videoPath,
        IReadOnlyList<KeepRange> keeps,
        string outputPath,
        bool hasAudio,
        double expectedSeconds,
        Action<string> report)
    {
        if (keeps.Count == 0)
        {
            return (false, "There were no keep ranges to cut.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        var filter = BuildKeepFilter(keeps, hasAudio);
        var lastPercent = 0;
        var args = new List<string>
        {
            "-hide_banner", "-y",
            "-i", videoPath,
            "-filter_complex", filter,
            "-map", "[v]"
        };
        if (hasAudio)
        {
            args.Add("-map");
            args.Add("[a]");
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add("160k");
        }

        args.AddRange(
        [
            "-c:v", "libx264",
            "-preset", "veryfast",
            "-crf", "20",
            "-pix_fmt", "yuv420p",
            "-movflags", "+faststart",
            "-progress", "pipe:1",
            "-nostats",
            outputPath
        ]);

        report(keeps.Count == 1
            ? "Cutting 1 keep range..."
            : "Cutting and joining " + keeps.Count + " keep ranges...");
        var result = await RunProgressAsync(
            ffmpegPath,
            line =>
            {
                if (!TryProgressSeconds(line, out var seconds) || expectedSeconds <= 0)
                {
                    return;
                }

                var percent = (int)Math.Clamp(seconds / expectedSeconds * 100, 0, 99);
                if (percent < 5 || percent < lastPercent + 5)
                {
                    return;
                }

                lastPercent = percent;
                report($"Cutting keep clips... {percent}%");
            },
            args.ToArray());

        if (result.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
        {
            return (true, "");
        }

        try
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        var error = result.Error.Trim();
        if (error.Length == 0)
        {
            error = "ffmpeg could not cut the keep ranges.";
        }
        else if (error.Length > 800)
        {
            error = error[^800..];
        }

        return (false, error);
    }

    public static async Task<(bool Success, string Error)> ConcatVideosAsync(
        string ffmpegPath,
        IReadOnlyList<string> videoPaths,
        string outputPath,
        Action<string> report)
    {
        var inputs = videoPaths
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Select(Path.GetFullPath)
            .ToList();
        if (inputs.Count == 0)
        {
            return (false, "There were no videos to join.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        if (inputs.Count == 1)
        {
            File.Copy(inputs[0], outputPath, overwrite: true);
            return (true, "");
        }

        var probes = new List<VideoProbe>(inputs.Count);
        foreach (var path in inputs)
        {
            probes.Add(await ProbeAsync(ffmpegPath, path));
        }

        var filter = BuildConcatFilter(probes);
        var args = new List<string> { "-hide_banner", "-y" };
        foreach (var path in inputs)
        {
            args.Add("-i");
            args.Add(path);
        }

        args.AddRange(
        [
            "-filter_complex", filter,
            "-map", "[v]",
            "-map", "[a]",
            "-c:v", "libx264",
            "-preset", "veryfast",
            "-crf", "20",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac",
            "-b:a", "160k",
            "-movflags", "+faststart",
            outputPath
        ]);

        report(inputs.Count == 1
            ? "Saving edited video..."
            : "Joining " + inputs.Count + " edited videos in list order...");
        var result = await RunAsync(ffmpegPath, args.ToArray());
        if (result.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
        {
            return (true, "");
        }

        try
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        var error = result.Error.Trim();
        if (error.Length == 0)
        {
            error = "ffmpeg could not join the edited videos.";
        }
        else if (error.Length > 800)
        {
            error = error[^800..];
        }

        return (false, error);
    }

    static string BuildConcatFilter(IReadOnlyList<VideoProbe> probes)
    {
        var filter = new StringBuilder();
        var concat = new StringBuilder();
        for (var index = 0; index < probes.Count; index++)
        {
            var duration = Math.Max(0.1, probes[index].DurationSeconds);
            var durationText = Stamp(duration);
            filter.Append(CultureInfo.InvariantCulture,
                $"[{index}:v]scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30,format=yuv420p[v{index}];");
            if (probes[index].HasAudio)
            {
                filter.Append(CultureInfo.InvariantCulture,
                    $"[{index}:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo[a{index}];");
            }
            else
            {
                filter.Append(CultureInfo.InvariantCulture,
                    $"anullsrc=channel_layout=stereo:sample_rate=44100,atrim=0:{durationText},asetpts=PTS-STARTPTS[a{index}];");
            }

            concat.Append(CultureInfo.InvariantCulture, $"[v{index}][a{index}]");
        }

        concat.Append(CultureInfo.InvariantCulture, $"concat=n={probes.Count}:v=1:a=1[v][a]");
        filter.Append(concat);
        return filter.ToString();
    }

    static string BuildKeepFilter(IReadOnlyList<KeepRange> keeps, bool hasAudio)
    {
        var filter = new StringBuilder();
        var concat = new StringBuilder();
        for (var index = 0; index < keeps.Count; index++)
        {
            var start = Math.Max(0, keeps[index].Start.TotalSeconds);
            var end = Math.Max(start + 0.05, keeps[index].End.TotalSeconds);
            var startText = Stamp(start);
            var endText = Stamp(end);
            filter.Append(CultureInfo.InvariantCulture, $"[0:v]trim=start={startText}:end={endText},setpts=PTS-STARTPTS[v{index}];");
            concat.Append(CultureInfo.InvariantCulture, $"[v{index}]");
            if (hasAudio)
            {
                filter.Append(CultureInfo.InvariantCulture, $"[0:a]atrim=start={startText}:end={endText},asetpts=PTS-STARTPTS[a{index}];");
                concat.Append(CultureInfo.InvariantCulture, $"[a{index}]");
            }
        }

        if (hasAudio)
        {
            concat.Append(CultureInfo.InvariantCulture, $"concat=n={keeps.Count}:v=1:a=1[v][a]");
        }
        else
        {
            concat.Append(CultureInfo.InvariantCulture, $"concat=n={keeps.Count}:v=1:a=0[v]");
        }

        filter.Append(concat);
        return filter.ToString();
    }

    public static int MaxEditScenes(double seconds)
    {
        if (seconds <= 0)
        {
            return 4;
        }

        return Math.Clamp((int)Math.Round(seconds / 10d), 4, 48);
    }

    public static async Task<IReadOnlyList<double>> DetectScenesAsync(string ffmpegPath, string videoPath)
    {
        var result = await RunAsync(
            ffmpegPath,
            "-hide_banner",
            "-i", videoPath,
            "-an",
            "-vf", "scale=256:-2,select='gt(scene,0.40)',showinfo",
            "-f", "null", "-");
        var times = new List<double>();
        foreach (Match match in PtsTimePattern().Matches(result.Error))
        {
            if (double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            {
                times.Add(seconds);
            }
        }

        times.Sort();
        return times;
    }

    public static async Task<(bool Success, string Error)> BurnSubtitlesAsync(
        string ffmpegPath,
        string videoPath,
        string assPath,
        string fontsDirectory,
        string outputPath,
        double durationSeconds,
        Action<string> report)
    {
        var ass = EscapeFilterPath(assPath);
        var filter = Directory.Exists(fontsDirectory)
            ? $"subtitles='{ass}':fontsdir='{EscapeFilterPath(fontsDirectory)}'"
            : $"subtitles='{ass}'";
        var lastPercent = 0;
        var result = await RunProgressAsync(
            ffmpegPath,
            line =>
            {
                if (!TryProgressSeconds(line, out var seconds) || durationSeconds <= 0)
                {
                    return;
                }

                var percent = (int)Math.Clamp(seconds / durationSeconds * 100, 0, 99);
                if (percent < 5 || percent < lastPercent + 5)
                {
                    return;
                }

                lastPercent = percent;
                report($"Burning subtitles... {percent}%");
            },
            "-hide_banner", "-y",
            "-i", videoPath,
            "-map", "0:v:0",
            "-map", "0:a?",
            "-vf", filter,
            "-c:v", "libx264",
            "-preset", "veryfast",
            "-crf", "20",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac",
            "-b:a", "160k",
            "-movflags", "+faststart",
            "-progress", "pipe:1",
            "-nostats",
            outputPath);
        if (result.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
        {
            return (true, "");
        }

        try
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        var error = result.Error.Trim();
        if (error.Length == 0)
        {
            error = "ffmpeg could not burn the subtitles.";
        }
        else if (error.Length > 800)
        {
            error = error[^800..];
        }

        return (false, error);
    }

    static string EscapeFilterPath(string path)
    {
        return Path.GetFullPath(path).Replace('\\', '/').Replace(":", @"\:").Replace("'", @"'\''");
    }

    static bool TryProgressSeconds(string line, out double seconds)
    {
        const string prefix = "out_time=";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)
            || line.StartsWith("out_time_ms=", StringComparison.Ordinal)
            || line.StartsWith("out_time_us=", StringComparison.Ordinal))
        {
            seconds = 0;
            return false;
        }

        var value = line[prefix.Length..].Trim();
        if (!TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time))
        {
            seconds = 0;
            return false;
        }

        seconds = time.TotalSeconds;
        return true;
    }

    public static int MaxParagraphs(double seconds)
    {
        if (seconds <= 120)
        {
            return 1;
        }

        if (seconds <= 300)
        {
            return 3;
        }

        if (seconds < 600)
        {
            return 5;
        }

        return 10;
    }

    public static async Task<ExtractedMedia> ExtractAsync(string ffmpegPath, string videoPath, string mediaDirectory)
    {
        Directory.CreateDirectory(mediaDirectory);
        var framesDirectory = Path.Combine(mediaDirectory, "frames");
        Directory.CreateDirectory(framesDirectory);

        var audioPath = Path.Combine(mediaDirectory, "audio.wav");
        var audio = await RunAsync(
            ffmpegPath,
            "-y", "-i", videoPath,
            "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le",
            audioPath);
        if (audio.ExitCode != 0)
        {
            return new ExtractedMedia(false, audioPath, framesDirectory, 0, Trim(audio.Error));
        }

        return new ExtractedMedia(true, audioPath, framesDirectory, 0, "");
    }

    public static async Task<IReadOnlyList<(string Path, double Seconds)>> SamplePreviewsAsync(
        string ffmpegPath,
        string videoPath,
        string audioPath,
        string mediaDirectory,
        int count = 8)
    {
        var framesDirectory = Path.Combine(mediaDirectory, "frames");
        Directory.CreateDirectory(framesDirectory);
        foreach (var leftover in Directory.GetFiles(framesDirectory, "preview_*.jpg"))
        {
            try
            {
                File.Delete(leftover);
            }
            catch (IOException)
            {
            }
        }

        var samples = new List<(string Path, double Seconds)>();
        foreach (var (seconds, index) in PreviewTimes(audioPath, count).Select((seconds, index) => (seconds, index)))
        {
            var path = Path.Combine(framesDirectory, "preview_" + index.ToString("00") + ".jpg");
            var result = await RunAsync(
                ffmpegPath,
                "-y", "-ss", Stamp(seconds), "-i", videoPath,
                "-frames:v", "1", "-an", "-vf", "scale=224:-2", "-q:v", "5",
                path);
            if (result.ExitCode == 0 && File.Exists(path))
            {
                samples.Add((path, seconds));
            }
        }

        return samples;
    }

    public static async Task<string?> CaptureCoverAsync(
        string ffmpegPath,
        string videoPath,
        double seconds,
        string mediaDirectory,
        int index = 0)
    {
        var path = Path.Combine(mediaDirectory, "frames", "cover_" + index.ToString("00") + ".jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var result = await RunAsync(
            ffmpegPath,
            "-y", "-ss", Stamp(seconds), "-i", videoPath,
            "-frames:v", "1", "-an", "-vf", "scale=1280:-2", "-q:v", "2",
            path);
        return result.ExitCode == 0 && File.Exists(path) ? path : null;
    }

    public static bool TryPreviewSeconds(string audioPath, int index, out double seconds)
    {
        if (!File.Exists(audioPath))
        {
            seconds = 0;
            return false;
        }

        var framesDirectory = Path.Combine(Path.GetDirectoryName(audioPath)!, "frames");
        var count = 8;
        if (Directory.Exists(framesDirectory))
        {
            var files = Directory.GetFiles(framesDirectory, "preview_*.jpg").Length;
            if (files > 0)
            {
                count = files;
            }
        }

        var times = PreviewTimes(audioPath, count).ToList();
        if (index < 0 || index >= times.Count)
        {
            seconds = 0;
            return false;
        }

        seconds = times[index];
        return true;
    }

    static IEnumerable<double> PreviewTimes(string audioPath, int count)
    {
        count = Math.Max(1, count);
        var duration = WavSeconds(audioPath);
        if (duration <= 1)
        {
            yield return 0;
            yield break;
        }

        var last = Math.Max(0, duration - 0.05);
        if (count == 1)
        {
            yield return Math.Min(duration * 0.5, last);
            yield break;
        }

        for (var index = 0; index < count; index++)
        {
            var seconds = duration * (0.05 + 0.90 * index / (count - 1));
            yield return Math.Min(seconds, last);
        }
    }

    static double WavSeconds(string audioPath)
    {
        var length = new FileInfo(audioPath).Length;
        var samples = Math.Max(0, length - 44) / 2;
        return samples / 16000d;
    }

    static string Stamp(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);

    static Regex DurationPattern() => new(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.CultureInvariant);

    static Regex SizePattern() => new(@"(\d{3,5})x(\d{3,5})", RegexOptions.CultureInvariant);

    static Regex PtsTimePattern() => new(@"pts_time:([0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant);

    private static Task<(int ExitCode, string Error)> RunAsync(string ffmpegPath, params string[] args)
    {
        return RunCoreAsync(ffmpegPath, null, args);
    }

    private static async Task<(int ExitCode, string Error)> RunProgressAsync(
        string ffmpegPath,
        Action<string> onOutput,
        params string[] args)
    {
        return await RunCoreAsync(ffmpegPath, onOutput, args);
    }

    private static async Task<(int ExitCode, string Error)> RunCoreAsync(
        string ffmpegPath,
        Action<string>? onOutput,
        params string[] args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            WorkingDirectory = Path.GetDirectoryName(ffmpegPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        if (onOutput is null)
        {
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            _ = await stdoutTask;
            return (process.ExitCode, await stderrTask);
        }

        var error = new StringBuilder();
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                onOutput(eventArgs.Data);
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                error.AppendLine(eventArgs.Data);
            }
        };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync();
        return (process.ExitCode, error.ToString());
    }

    private static string Trim(string error)
    {
        var text = error.Trim();
        return text.Length <= 800 ? text : text[^800..];
    }
}
