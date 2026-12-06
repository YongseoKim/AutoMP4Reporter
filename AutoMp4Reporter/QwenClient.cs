using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AutoMp4Reporter;

sealed class QwenSession : IAsyncDisposable
{
    const int Context = 4096;
    readonly Process process;
    readonly HttpClient http;
    readonly StringBuilder log = new();
    int disposed;

    QwenSession(Process process, HttpClient http)
    {
        this.process = process;
        this.http = http;
    }

    public static async Task<QwenSession> StartAsync(Action<string> report, CancellationToken cancellationToken)
    {
        await LocalRuntime.EnsureQwenAsync(report, cancellationToken);
        var cli = await LocalRuntime.EnsureLlamaCliAsync(report, cancellationToken);
        var server = Path.Combine(Path.GetDirectoryName(cli)!, "llama-server.exe");
        if (!File.Exists(server))
        {
            throw new FileNotFoundException("llama-server.exe was not found next to llama-cli.exe.");
        }

        var port = FreePort();
        var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        var startInfo = new ProcessStartInfo
        {
            FileName = server,
            WorkingDirectory = Path.GetDirectoryName(server)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add(LocalRuntime.QwenModelPath);
        startInfo.ArgumentList.Add("-ngl");
        startInfo.ArgumentList.Add("all");
        startInfo.ArgumentList.Add("--fit");
        startInfo.ArgumentList.Add("off");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(Context.ToString());
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(threads.ToString());
        startInfo.ArgumentList.Add("--host");
        startInfo.ArgumentList.Add("127.0.0.1");
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(port.ToString());
        startInfo.ArgumentList.Add("--no-warmup");
        startInfo.ArgumentList.Add("--reasoning");
        startInfo.ArgumentList.Add("off");

        report("Loading Qwen on the Arc GPU...");
        var process = new Process { StartInfo = startInfo };
        var session = new QwenSession(process, new HttpClient { Timeout = TimeSpan.FromMinutes(10) });
        process.OutputDataReceived += (_, eventArgs) => session.AppendLog(eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => session.AppendLog(eventArgs.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await session.WaitUntilReadyAsync(port, cancellationToken);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }

        return session;
    }

    public async Task<string> CompleteAsync(
        string userPrompt,
        int maxTokens,
        CancellationToken cancellationToken,
        string? systemPrompt = null)
    {
        if (process.HasExited)
        {
            throw new InvalidOperationException(Failure("Qwen stopped while the report was being written."));
        }

        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(new { role = "system", content = systemPrompt });
        }

        messages.Add(new { role = "user", content = userPrompt.Trim() });
        var payload = JsonSerializer.Serialize(new
        {
            messages,
            max_tokens = maxTokens,
            temperature = 0.7,
            top_k = 20,
            top_p = 0.8,
            min_p = 0.0,
            repeat_penalty = 1.05
        });
        using var body = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("v1/chat/completions", body, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(Failure(json));
        }

        var answer = ReadContent(json);
        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new InvalidOperationException("Qwen2.5-3B-Instruct returned an empty answer.");
        }

        return answer.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }

        try
        {
            await process.WaitForExitAsync();
        }
        catch (InvalidOperationException)
        {
        }

        process.Dispose();
        http.Dispose();
    }

    async Task WaitUntilReadyAsync(int port, CancellationToken cancellationToken)
    {
        http.BaseAddress = new Uri("http://127.0.0.1:" + port + "/");
        for (var attempt = 0; attempt < 180; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                throw new InvalidOperationException(Failure("Qwen failed to start on the GPU."));
            }

            try
            {
                using var response = await http.GetAsync("health", cancellationToken);
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode && text.Contains("ok", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(500, cancellationToken);
        }

        throw new InvalidOperationException(Failure("Qwen did not become ready on the GPU."));
    }

    void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lock (log)
        {
            log.AppendLine(line);
            if (log.Length > 6000)
            {
                log.Remove(0, log.Length - 4000);
            }
        }
    }

    string Failure(string message)
    {
        string detail;
        lock (log)
        {
            detail = log.ToString().Trim();
        }

        if (detail.Length == 0)
        {
            return message;
        }

        var tail = detail.Length <= 800 ? detail : detail[^800..];
        return message + Environment.NewLine + tail;
    }

    static string ReadContent(string json)
    {
        using var document = JsonDocument.Parse(json);
        var message = document.RootElement.GetProperty("choices")[0].GetProperty("message");
        if (message.TryGetProperty("content", out var content))
        {
            var text = content.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return "";
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

sealed class QwenVlSession : IAsyncDisposable
{
    const int Context = 8192;
    readonly Process process;
    readonly HttpClient http;
    readonly StringBuilder log = new();
    int disposed;

    QwenVlSession(Process process, HttpClient http)
    {
        this.process = process;
        this.http = http;
    }

    public static async Task<QwenVlSession> StartAsync(Action<string> report, CancellationToken cancellationToken)
    {
        await LocalRuntime.EnsureQwenVlAsync(report, cancellationToken);
        var cli = await LocalRuntime.EnsureLlamaCliAsync(report, cancellationToken);
        var server = Path.Combine(Path.GetDirectoryName(cli)!, "llama-server.exe");
        if (!File.Exists(server))
        {
            throw new FileNotFoundException("llama-server.exe was not found next to llama-cli.exe.");
        }

        var port = FreePort();
        var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        var startInfo = new ProcessStartInfo
        {
            FileName = server,
            WorkingDirectory = Path.GetDirectoryName(server)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add(LocalRuntime.QwenVlModelPath);
        startInfo.ArgumentList.Add("--mmproj");
        startInfo.ArgumentList.Add(LocalRuntime.QwenVlMmprojPath);
        startInfo.ArgumentList.Add("-ngl");
        startInfo.ArgumentList.Add("all");
        startInfo.ArgumentList.Add("--fit");
        startInfo.ArgumentList.Add("off");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(Context.ToString());
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(threads.ToString());
        startInfo.ArgumentList.Add("--host");
        startInfo.ArgumentList.Add("127.0.0.1");
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(port.ToString());
        startInfo.ArgumentList.Add("--no-warmup");
        startInfo.ArgumentList.Add("--reasoning");
        startInfo.ArgumentList.Add("off");

        report("Loading Qwen2.5-VL on the Arc GPU...");
        var process = new Process { StartInfo = startInfo };
        var session = new QwenVlSession(process, new HttpClient { Timeout = TimeSpan.FromMinutes(15) });
        process.OutputDataReceived += (_, eventArgs) => session.AppendLog(eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => session.AppendLog(eventArgs.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await session.WaitUntilReadyAsync(port, cancellationToken);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }

        return session;
    }

    public async Task<string> CompleteWithImagesAsync(
        string userPrompt,
        IReadOnlyList<string> imagePaths,
        int maxTokens,
        CancellationToken cancellationToken,
        string? systemPrompt = null)
    {
        if (process.HasExited)
        {
            throw new InvalidOperationException(Failure("Qwen2.5-VL stopped while scenes were being reviewed."));
        }

        var content = new List<object>();
        foreach (var path in imagePaths.Where(File.Exists).Take(2))
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            var mime = path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            content.Add(new
            {
                type = "image_url",
                image_url = new { url = "data:" + mime + ";base64," + Convert.ToBase64String(bytes) }
            });
        }

        content.Add(new { type = "text", text = userPrompt.Trim() });

        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(new { role = "system", content = systemPrompt });
        }

        messages.Add(new { role = "user", content });
        var payload = JsonSerializer.Serialize(new
        {
            messages,
            max_tokens = maxTokens,
            temperature = 0.2,
            top_k = 20,
            top_p = 0.8,
            min_p = 0.0,
            repeat_penalty = 1.05
        });
        using var body = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("v1/chat/completions", body, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(Failure(json));
        }

        var answer = ReadContent(json);
        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new InvalidOperationException("Qwen2.5-VL returned an empty answer.");
        }

        return answer.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }

        try
        {
            await process.WaitForExitAsync();
        }
        catch (InvalidOperationException)
        {
        }

        process.Dispose();
        http.Dispose();
    }

    async Task WaitUntilReadyAsync(int port, CancellationToken cancellationToken)
    {
        http.BaseAddress = new Uri("http://127.0.0.1:" + port + "/");
        for (var attempt = 0; attempt < 240; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                throw new InvalidOperationException(Failure("Qwen2.5-VL failed to start on the GPU."));
            }

            try
            {
                using var response = await http.GetAsync("health", cancellationToken);
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode && text.Contains("ok", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(500, cancellationToken);
        }

        throw new InvalidOperationException(Failure("Qwen2.5-VL did not become ready on the GPU."));
    }

    void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lock (log)
        {
            log.AppendLine(line);
            if (log.Length > 6000)
            {
                log.Remove(0, log.Length - 4000);
            }
        }
    }

    string Failure(string message)
    {
        string detail;
        lock (log)
        {
            detail = log.ToString().Trim();
        }

        if (detail.Length == 0)
        {
            return message;
        }

        var tail = detail.Length <= 800 ? detail : detail[^800..];
        return message + Environment.NewLine + tail;
    }

    static string ReadContent(string json)
    {
        using var document = JsonDocument.Parse(json);
        var message = document.RootElement.GetProperty("choices")[0].GetProperty("message");
        if (message.TryGetProperty("content", out var content))
        {
            var text = content.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return "";
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
