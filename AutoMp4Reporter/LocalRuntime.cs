using System.IO;
using System.IO.Compression;
using System.Net.Http;

namespace AutoMp4Reporter;

static class LocalRuntime
{
    const string Release = "b11193";
    const string VulkanZipUrl = $"https://github.com/ggml-org/llama.cpp/releases/download/{Release}/llama-{Release}-bin-win-vulkan-x64.zip";
    const string QwenUrl = "https://huggingface.co/Qwen/Qwen2.5-3B-Instruct-GGUF/resolve/main/qwen2.5-3b-instruct-q4_k_m.gguf";
    const string QwenVlUrl = "https://huggingface.co/ggml-org/Qwen2.5-VL-3B-Instruct-GGUF/resolve/main/Qwen2.5-VL-3B-Instruct-Q4_K_M.gguf";
    const string QwenVlMmprojUrl = "https://huggingface.co/ggml-org/Qwen2.5-VL-3B-Instruct-GGUF/resolve/main/mmproj-Qwen2.5-VL-3B-Instruct-Q8_0.gguf";
    const string ClipTextUrl = "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/text_model_quantized.onnx";
    const string ClipVisionUrl = "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/vision_model_quantized.onnx";
    const string ClipVocabUrl = "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/vocab.json";
    const string ClipMergesUrl = "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/merges.txt";

    static readonly HttpClient Http = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AutoMp4Reporter");

    public static string WhisperModelPath => Path.Combine(Root, "ggml-large-v3.bin");

    public static string QwenModelPath => Path.Combine(Root, "qwen2.5-3b-instruct-q4_k_m.gguf");

    public static string QwenVlModelPath => Path.Combine(Root, "Qwen2.5-VL-3B-Instruct-Q4_K_M.gguf");

    public static string QwenVlMmprojPath => Path.Combine(Root, "mmproj-Qwen2.5-VL-3B-Instruct-Q8_0.gguf");

    public static string ClipDirectory => Path.Combine(Root, "clip");

    public static string ClipTextPath => Path.Combine(ClipDirectory, "text_model_quantized.onnx");

    public static string ClipVisionPath => Path.Combine(ClipDirectory, "vision_model_quantized.onnx");

    public static string ClipVocabPath => Path.Combine(ClipDirectory, "vocab.json");

    public static string ClipMergesPath => Path.Combine(ClipDirectory, "merges.txt");

    public static async Task<string> EnsureLlamaCliAsync(Action<string> report, CancellationToken cancellationToken)
    {
        var existing = FindTextCli(Path.Combine(Root, "llama-vulkan"))
            ?? FindTextCli(Path.Combine(Root, "llama"));
        if (existing is not null)
        {
            return existing;
        }

        var llamaDirectory = Path.Combine(Root, "llama-vulkan");
        Directory.CreateDirectory(llamaDirectory);
        report("Downloading llama.cpp...");
        var zipPath = Path.Combine(Root, "llama-vulkan.zip");
        await DownloadAsync(VulkanZipUrl, zipPath, report, cancellationToken);
        ZipFile.ExtractToDirectory(zipPath, llamaDirectory, overwriteFiles: true);
        return FindTextCli(llamaDirectory)
            ?? throw new FileNotFoundException("llama-cli.exe was not in the llama.cpp package.");
    }

    public static async Task EnsureQwenAsync(Action<string> report, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        if (File.Exists(QwenModelPath))
        {
            return;
        }

        report("Downloading Qwen2.5-3B-Instruct...");
        await DownloadAsync(QwenUrl, QwenModelPath, report, cancellationToken);
    }

    public static async Task EnsureQwenVlAsync(Action<string> report, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        if (!File.Exists(QwenVlModelPath))
        {
            report("Downloading Qwen2.5-VL-3B-Instruct...");
            await DownloadAsync(QwenVlUrl, QwenVlModelPath, report, cancellationToken);
        }

        if (!File.Exists(QwenVlMmprojPath))
        {
            report("Downloading Qwen2.5-VL projector...");
            await DownloadAsync(QwenVlMmprojUrl, QwenVlMmprojPath, report, cancellationToken);
        }
    }

    public static async Task EnsureClipAsync(Action<string> report, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(ClipDirectory);
        await EnsureFileAsync(ClipVocabUrl, ClipVocabPath, "CLIP vocabulary", report, cancellationToken);
        await EnsureFileAsync(ClipMergesUrl, ClipMergesPath, "CLIP merges", report, cancellationToken);
        await EnsureFileAsync(ClipTextUrl, ClipTextPath, "CLIP text model", report, cancellationToken);
        await EnsureFileAsync(ClipVisionUrl, ClipVisionPath, "CLIP vision model", report, cancellationToken);
    }

    static async Task EnsureFileAsync(
        string url,
        string destination,
        string label,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        if (File.Exists(destination))
        {
            return;
        }

        report("Downloading " + label + "...");
        await DownloadAsync(url, destination, report, cancellationToken);
    }

    static string? FindTextCli(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        var cli = Directory.EnumerateFiles(directory, "llama-cli.exe", SearchOption.AllDirectories).FirstOrDefault();
        if (cli is not null)
        {
            return cli;
        }

        var mtmd = Directory.EnumerateFiles(directory, "llama-mtmd-cli.exe", SearchOption.AllDirectories).FirstOrDefault();
        if (mtmd is null)
        {
            return null;
        }

        var textCli = Path.Combine(Path.GetDirectoryName(mtmd)!, "llama-cli.exe");
        return File.Exists(textCli) ? textCli : mtmd;
    }

    static async Task DownloadAsync(string url, string destination, Action<string> report, CancellationToken cancellationToken)
    {
        var partial = destination + ".partial";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("AutoMp4Reporter");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[1024 * 256];
        long received = 0;
        var nextReport = 0L;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            received += read;
            if (total is > 0 && received >= nextReport)
            {
                report($"Downloading {Path.GetFileName(destination)}  {received * 100 / total.Value}%");
                nextReport = received + Math.Max(total.Value / 50, 1);
            }
        }

        output.Close();
        File.Move(partial, destination, overwrite: true);
    }
}
