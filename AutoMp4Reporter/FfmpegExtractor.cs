using System.Diagnostics;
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

        var frames = await RunAsync(
            ffmpegPath,
            "-y", "-i", videoPath,
            "-an", "-vf", "fps=1/10,scale=1280:-1", "-frames:v", "30",
            Path.Combine(framesDirectory, "frame_%04d.jpg"));
        var keyframeCount = Directory.GetFiles(framesDirectory, "frame_*.jpg").Length;
        if (frames.ExitCode != 0)
        {
            return new ExtractedMedia(false, audioPath, framesDirectory, keyframeCount, Trim(frames.Error));
        }

        return new ExtractedMedia(true, audioPath, framesDirectory, keyframeCount, "");
    }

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
