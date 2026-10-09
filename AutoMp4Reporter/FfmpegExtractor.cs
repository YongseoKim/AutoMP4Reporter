using System.Diagnostics;
using System.Globalization;
using System.IO;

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
