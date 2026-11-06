namespace AutoMp4Reporter;

static class TextRewriter
{
    const int TokenBudget = 240;

    public static async Task<string> RewriteAsync(
        string paragraph,
        string selected,
        string instruction,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        await using var qwen = await QwenSession.StartAsync(report, cancellationToken);
        var answer = await qwen.CompleteAsync(
            Prompt(paragraph, selected, instruction),
            TokenBudget,
            cancellationToken,
            """
            You rewrite only the selected text.
            Output only the replacement for the selected text.
            Do not output the rest of the paragraph.
            Do not add quotation marks, labels, markdown, or explanation.
            Keep the original language unless the instruction asks to change it.
            """);
        return Clean(answer, selected);
    }

    static string Prompt(string paragraph, string selected, string instruction)
    {
        return $"""
            Rewrite only the selected text. The instruction applies only to that span.
            Do not rewrite, repeat, or include any unselected words.
            Output the replacement text only.

            Paragraph for context:
            {paragraph}

            Selected text:
            {selected}

            Instruction:
            {instruction}
            """;
    }

    static string Clean(string answer, string selected)
    {
        var text = answer.Replace("\r\n", "\n").Trim();
        if (text.StartsWith("```"))
        {
            var lines = text.Split('\n');
            text = string.Join('\n', lines.Skip(1).TakeWhile(line => !line.StartsWith("```"))).Trim();
        }

        foreach (var (left, right) in new[] { ("\"", "\""), ("“", "”"), ("‘", "’"), ("'", "'") })
        {
            if (text.Length >= left.Length + right.Length
                && text.StartsWith(left, StringComparison.Ordinal)
                && text.EndsWith(right, StringComparison.Ordinal))
            {
                text = text[left.Length..^right.Length].Trim();
                break;
            }
        }

        var first = text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);
        return string.IsNullOrWhiteSpace(first) ? selected : first;
    }
}
