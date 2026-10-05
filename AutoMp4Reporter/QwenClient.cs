using System.Diagnostics;
using System.IO;

namespace AutoMp4Reporter;

static class QwenClient
{
    const int Context = 4096;

    public static async Task<string> CompleteTextAsync(
        string userPrompt,
        int maxTokens,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        await LocalRuntime.EnsureQwenAsync(report, cancellationToken);
        var cli = await LocalRuntime.EnsureLlamaCliAsync(report, cancellationToken);
        var prompt = Chat(userPrompt);
        return await RunAsync(cli, prompt, maxTokens, cancellationToken);
    }

    static string Chat(string user)
    {
        return "<|im_start|>user\n"
            + user.Trim()
            + " /no_think<|im_end|>\n"
            + "<|im_start|>assistant\n<think>\n\n</think>\n\n";
    }

    static async Task<string> RunAsync(
        string cli,
        string prompt,
        int maxTokens,
        CancellationToken cancellationToken)
    {
        var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        var startInfo = new ProcessStartInfo
        {
            FileName = cli,
            WorkingDirectory = Path.GetDirectoryName(cli)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add(LocalRuntime.QwenModelPath);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(Context.ToString());
        startInfo.ArgumentList.Add("-ngl");
        startInfo.ArgumentList.Add("0");
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(threads.ToString());
        startInfo.ArgumentList.Add("--temp");
        startInfo.ArgumentList.Add("0.7");
        startInfo.ArgumentList.Add("--top-k");
        startInfo.ArgumentList.Add("20");
        startInfo.ArgumentList.Add("--top-p");
        startInfo.ArgumentList.Add("0.8");
        startInfo.ArgumentList.Add("--presence-penalty");
        startInfo.ArgumentList.Add("1.5");
        startInfo.ArgumentList.Add("-n");
        startInfo.ArgumentList.Add(maxTokens.ToString());
        startInfo.ArgumentList.Add("-p");
        startInfo.ArgumentList.Add(prompt);

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        var stdout = (await stdoutTask).Trim();
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            TryKill(process);
            var error = Trim(stderr);
            throw new InvalidOperationException(error.Length == 0 ? "Qwen3-1.7B failed." : error);
        }

        var answer = Clean(stdout, prompt);
        if (string.IsNullOrWhiteSpace(answer))
        {
            answer = Clean(stderr, prompt);
        }

        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new InvalidOperationException("Qwen3-1.7B returned an empty answer.");
        }

        return answer;
    }

    static void TryKill(Process process)
    {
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
    }

    static string Clean(string text, string prompt)
    {
        var cleaned = text.Trim();
        var marker = prompt.Trim();
        var at = cleaned.IndexOf(marker, StringComparison.Ordinal);
        if (at >= 0)
        {
            cleaned = cleaned[(at + marker.Length)..].Trim();
        }

        var endThink = cleaned.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (endThink >= 0)
        {
            cleaned = cleaned[(endThink + "</think>".Length)..].Trim();
        }

        cleaned = cleaned
            .Replace("<|im_end|>", "", StringComparison.Ordinal)
            .Replace("<|im_start|>", "", StringComparison.Ordinal)
            .Trim();
        var lines = cleaned.Split('\n').Where(line => !IsLog(line));
        return string.Join("\n", lines).Trim();
    }

    static bool IsLog(string line)
    {
        var trimmed = line.Trim();
        return trimmed.StartsWith("ggml_", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("llama_", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("main:", StringComparison.OrdinalIgnoreCase);
    }

    static string Trim(string error)
    {
        var text = error.Trim();
        return text.Length <= 800 ? text : text[^800..];
    }
}
