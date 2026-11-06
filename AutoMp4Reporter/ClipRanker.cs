using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AutoMp4Reporter;

static class ClipRanker
{
    const int Size = 224;
    static readonly object Gate = new();
    static InferenceSession? textSession;
    static InferenceSession? visionSession;
    static ClipTokenizer? tokenizer;

    public static async Task<string?> ChooseAsync(
        IReadOnlyList<string> frames,
        string summary,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        var chosen = await ChooseManyAsync(frames, [summary], report, cancellationToken);
        return chosen.Count == 0 ? null : chosen[0];
    }

    public static async Task<IReadOnlyList<string>> ChooseManyAsync(
        IReadOnlyList<string> frames,
        IReadOnlyList<string> queries,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        if (frames.Count == 0 || queries.Count == 0)
        {
            return [];
        }

        var prepared = new List<PreparedFrame>();
        foreach (var frame in frames)
        {
            try
            {
                prepared.Add(Preprocess(frame));
            }
            catch (IOException)
            {
            }
            catch (NotSupportedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        if (prepared.Count == 0)
        {
            return Spread(frames, queries.Count);
        }

        var visible = prepared.Where(frame => !frame.Dark).ToList();
        if (visible.Count == 0)
        {
            visible = prepared;
        }

        if (visible.Count == 1 || queries.All(string.IsNullOrWhiteSpace))
        {
            return Spread(visible.Select(frame => frame.Path).ToList(), queries.Count);
        }

        try
        {
            report("Scoring frames with CLIP...");
            await LocalRuntime.EnsureClipAsync(report, cancellationToken);
            var chosen = await Task.Run(() => RankMany(visible, queries), cancellationToken);
            report("Selected " + chosen.Count + " frames.");
            return chosen;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            report("Could not score frames (" + ex.Message + "). Using spaced frames.");
            return Spread(visible.Select(frame => frame.Path).ToList(), queries.Count);
        }
    }

    static List<string> RankMany(List<PreparedFrame> frames, IReadOnlyList<string> queries)
    {
        lock (Gate)
        {
            tokenizer ??= new ClipTokenizer(LocalRuntime.ClipVocabPath, LocalRuntime.ClipMergesPath);
            textSession ??= Open(LocalRuntime.ClipTextPath);
            visionSession ??= Open(LocalRuntime.ClipVisionPath);
            var embeddings = frames.Select(frame => EmbedImage(visionSession, frame.Pixels)).ToList();
            var used = new bool[frames.Count];
            var chosen = new List<string>();
            foreach (var query in queries)
            {
                var prompt = string.IsNullOrWhiteSpace(query) ? "a clear video frame" : query;
                var text = EmbedText(textSession, tokenizer.Encode(prompt));
                var bestScore = float.NegativeInfinity;
                var bestIndex = -1;
                for (var index = 0; index < frames.Count; index++)
                {
                    if (used[index] && used.Any(value => !value))
                    {
                        continue;
                    }

                    var score = Cosine(text, embeddings[index]);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIndex = index;
                    }
                }

                if (bestIndex < 0)
                {
                    bestIndex = frames.Count / 2;
                }

                used[bestIndex] = true;
                chosen.Add(frames[bestIndex].Path);
            }

            return chosen;
        }
    }

    static List<string> Spread(IReadOnlyList<string> frames, int count)
    {
        var chosen = new List<string>();
        if (frames.Count == 0 || count <= 0)
        {
            return chosen;
        }

        if (count == 1 || frames.Count == 1)
        {
            chosen.Add(frames[frames.Count / 2]);
            return chosen;
        }

        for (var index = 0; index < count; index++)
        {
            chosen.Add(frames[(int)Math.Round(index * (frames.Count - 1) / (double)(count - 1))]);
        }

        return chosen;
    }

    static InferenceSession Open(string path)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1
        };
        return new InferenceSession(path, options);
    }

    static float[] EmbedText(InferenceSession session, long[] ids)
    {
        var end = 0;
        for (var index = 1; index < ids.Length; index++)
        {
            if (ids[index] > ids[end])
            {
                end = index;
            }
        }

        var inputs = new List<NamedOnnxValue>();
        foreach (var (name, metadata) in session.InputMetadata)
        {
            var data = new long[ids.Length];
            if (name.Contains("attention", StringComparison.OrdinalIgnoreCase))
            {
                for (var index = 0; index <= end && index < data.Length; index++)
                {
                    data[index] = 1;
                }
            }
            else if (name.Contains("position", StringComparison.OrdinalIgnoreCase))
            {
                for (var index = 0; index < data.Length; index++)
                {
                    data[index] = index;
                }
            }
            else
            {
                Array.Copy(ids, data, ids.Length);
            }

            inputs.Add(IntegerInput(name, metadata, data));
        }

        using var results = session.Run(inputs);
        return ReadEmbedding(results, end);
    }

    static float[] EmbedImage(InferenceSession session, float[] pixels)
    {
        var inputs = new List<NamedOnnxValue>();
        foreach (var (name, metadata) in session.InputMetadata)
        {
            var channelsLast = ChannelsLast(metadata);
            var values = channelsLast ? ToChannelsLast(pixels) : pixels;
            int[] shape = channelsLast ? [1, Size, Size, 3] : [1, 3, Size, Size];
            inputs.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(values, shape)));
        }

        using var results = session.Run(inputs);
        return ReadEmbedding(results, poolIndex: 0);
    }

    static NamedOnnxValue IntegerInput(string name, NodeMetadata metadata, long[] data)
    {
        if (metadata.ElementDataType == TensorElementType.Int32)
        {
            var ints = new int[data.Length];
            for (var index = 0; index < data.Length; index++)
            {
                ints[index] = (int)data[index];
            }

            return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<int>(ints, [1, ints.Length]));
        }

        if (metadata.ElementDataType == TensorElementType.Float)
        {
            var floats = new float[data.Length];
            for (var index = 0; index < data.Length; index++)
            {
                floats[index] = data[index];
            }

            return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(floats, [1, floats.Length]));
        }

        return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(data, [1, data.Length]));
    }

    static float[] ReadEmbedding(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results, int poolIndex)
    {
        DisposableNamedOnnxValue? chosen = null;
        foreach (var result in results)
        {
            if (result.Name.Contains("embed", StringComparison.OrdinalIgnoreCase))
            {
                chosen = result;
                break;
            }
        }

        chosen ??= results.First();
        var tensor = chosen.AsTensor<float>();
        if (tensor.Dimensions.Length == 2)
        {
            var hidden = tensor.Dimensions[^1];
            var embedding = new float[hidden];
            for (var index = 0; index < hidden; index++)
            {
                embedding[index] = tensor[0, index];
            }

            return embedding;
        }

        if (tensor.Dimensions.Length == 3)
        {
            var sequence = tensor.Dimensions[1];
            var hidden = tensor.Dimensions[2];
            var token = Math.Clamp(poolIndex, 0, sequence - 1);
            var embedding = new float[hidden];
            for (var index = 0; index < hidden; index++)
            {
                embedding[index] = tensor[0, token, index];
            }

            return embedding;
        }

        throw new InvalidOperationException("CLIP embedding shape was not recognized.");
    }

    static bool ChannelsLast(NodeMetadata metadata)
    {
        var dims = metadata.Dimensions;
        return dims.Length == 4 && dims[^1] == 3;
    }

    static float[] ToChannelsLast(float[] nchw)
    {
        var plane = Size * Size;
        var nhwc = new float[nchw.Length];
        for (var index = 0; index < plane; index++)
        {
            nhwc[index * 3] = nchw[index];
            nhwc[index * 3 + 1] = nchw[plane + index];
            nhwc[index * 3 + 2] = nchw[2 * plane + index];
        }

        return nhwc;
    }

    static float Cosine(float[] left, float[] right)
    {
        if (left.Length != right.Length)
        {
            throw new InvalidOperationException("CLIP text and image embeddings differ in length.");
        }

        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;
        for (var index = 0; index < left.Length; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }

        var scale = Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm);
        return scale == 0 ? 0 : (float)(dot / scale);
    }

    static PreparedFrame Preprocess(string path)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.UriSource = new Uri(path);
        bitmap.DecodePixelWidth = 448;
        bitmap.EndInit();
        bitmap.Freeze();

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var scale = Math.Max(Size / (double)bitmap.PixelWidth, Size / (double)bitmap.PixelHeight);
            var width = bitmap.PixelWidth * scale;
            var height = bitmap.PixelHeight * scale;
            context.DrawImage(bitmap, new Rect((Size - width) / 2, (Size - height) / 2, width, height));
        }

        var target = new RenderTargetBitmap(Size, Size, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var pixels = new byte[Size * Size * 4];
        target.CopyPixels(pixels, Size * 4, 0);
        var data = new float[3 * Size * Size];
        var plane = Size * Size;
        long brightness = 0;
        for (var index = 0; index < plane; index++)
        {
            var blue = pixels[index * 4];
            var green = pixels[index * 4 + 1];
            var red = pixels[index * 4 + 2];
            brightness += red + green + blue;
            data[index] = (red / 255f - 0.48145466f) / 0.26862954f;
            data[plane + index] = (green / 255f - 0.4578275f) / 0.26130258f;
            data[2 * plane + index] = (blue / 255f - 0.40821073f) / 0.27577711f;
        }

        var dark = brightness / (plane * 3d) < 18;
        return new PreparedFrame(path, data, dark);
    }
}

readonly record struct PreparedFrame(string Path, float[] Pixels, bool Dark);
