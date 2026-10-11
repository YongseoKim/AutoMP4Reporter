using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace AutoMp4Reporter;

readonly record struct ExtractedMedia(bool Success, string AudioPath, string FramesDirectory, int KeyframeCount, string Error);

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
        var result = await RunAsync(ffmpegPath, "-hide_banner", "-i", videoPath);
        var match = DurationPattern().Match(result.Error);
        if (!match.Success)
        {
            return null;
        }

        var hours = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var seconds = double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        return hours * 3600d + minutes * 60d + seconds;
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
        string mediaDirectory)
    {
        var framesDirectory = Path.Combine(mediaDirectory, "frames");
        Directory.CreateDirectory(framesDirectory);
        var samples = new List<(string Path, double Seconds)>();
        foreach (var (seconds, index) in PreviewTimes(audioPath).Select((seconds, index) => (seconds, index)))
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
        string mediaDirectory)
    {
        var path = Path.Combine(mediaDirectory, "frames", "cover.jpg");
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

        var times = PreviewTimes(audioPath).ToList();
        if (index < 0 || index >= times.Count)
        {
            seconds = 0;
            return false;
        }

        seconds = times[index];
        return true;
    }

    static IEnumerable<double> PreviewTimes(string audioPath)
    {
        const int count = 8;
        var duration = WavSeconds(audioPath);
        if (duration <= 1)
        {
            yield return 0;
            yield break;
        }

        var last = Math.Max(0, duration - 0.05);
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

    private static async Task<(int ExitCode, string Error)> RunAsync(string ffmpegPath, params string[] args)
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
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        _ = await stdoutTask;
        return (process.ExitCode, await stderrTask);
    }

    private static string Trim(string error)
    {
        var text = error.Trim();
        return text.Length <= 800 ? text : text[^800..];
    }
}
