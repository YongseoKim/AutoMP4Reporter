using System.IO;
using System.Windows.Media.Imaging;

namespace AutoMp4Reporter;

static class FrameSelector
{
    public static IReadOnlyList<string> Usable(string framesDirectory)
    {
        var frames = new List<(string Path, TimeSpan Time)>();
        foreach (var path in Directory.GetFiles(framesDirectory, "frame_*.jpg"))
        {
            if (TryFrameTime(path, out var time))
            {
                frames.Add((path, time));
            }
        }

        frames.Sort((left, right) => left.Time.CompareTo(right.Time));
        var visible = frames.Where(frame => !IsNearlyBlack(frame.Path)).ToList();
        if (visible.Count == 0)
        {
            visible = frames;
        }

        var afterIntro = visible.Where(frame => frame.Time >= TimeSpan.FromSeconds(2)).ToList();
        if (afterIntro.Count > 0)
        {
            visible = afterIntro;
        }

        return visible.Select(frame => frame.Path).ToList();
    }

    static bool TryFrameTime(string path, out TimeSpan time)
    {
        var digits = Path.GetFileNameWithoutExtension(path).Replace("frame_", "");
        if (!int.TryParse(digits, out var index) || index < 1)
        {
            time = TimeSpan.Zero;
            return false;
        }

        time = TimeSpan.FromSeconds((index - 1) * 10);
        return true;
    }

    static bool IsNearlyBlack(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.DecodePixelWidth = 48;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            var width = bitmap.PixelWidth;
            var height = bitmap.PixelHeight;
            var stride = width * 4;
            var pixels = new byte[stride * height];
            bitmap.CopyPixels(pixels, stride, 0);
            long sum = 0;
            var count = 0;
            for (var index = 0; index + 2 < pixels.Length; index += 16)
            {
                sum += pixels[index] + pixels[index + 1] + pixels[index + 2];
                count++;
            }

            return count > 0 && sum / (count * 3.0) < 18;
        }
        catch (IOException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}
