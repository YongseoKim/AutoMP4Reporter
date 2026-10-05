using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoMp4Reporter;

sealed class ClipTokenizer
{
    const int Context = 77;
    static readonly Regex Pattern = new(
        @"<\|startoftext\|>|<\|endoftext\|>|'s|'t|'re|'ve|'m|'ll|'d|[\p{L}]+|[\p{N}]|[^\s\p{L}\p{N}]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    readonly Dictionary<byte, char> byteEncoder = BytesToUnicode();
    readonly Dictionary<string, int> vocab;
    readonly Dictionary<(string A, string B), int> ranks = [];
    readonly Dictionary<string, string> cache = new(StringComparer.Ordinal);
    readonly int startOfText;
    readonly int endOfText;

    public ClipTokenizer(string vocabPath, string mergesPath)
    {
        var json = File.ReadAllText(vocabPath);
        vocab = JsonSerializer.Deserialize<Dictionary<string, int>>(json)
            ?? throw new InvalidOperationException("CLIP vocabulary was empty.");
        if (!vocab.TryGetValue("<|startoftext|>", out startOfText)
            || !vocab.TryGetValue("<|endoftext|>", out endOfText))
        {
            throw new InvalidOperationException("CLIP vocabulary is missing its special tokens.");
        }

        var rank = 0;
        foreach (var raw in File.ReadLines(mergesPath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var split = line.Split(' ', 2);
            if (split.Length < 2 || split[1].Length == 0)
            {
                continue;
            }

            ranks[(split[0], split[1])] = rank++;
        }

        cache["<|startoftext|>"] = "<|startoftext|>";
        cache["<|endoftext|>"] = "<|endoftext|>";
    }

    public long[] Encode(string text)
    {
        var cleaned = WebUtility.HtmlDecode(WebUtility.HtmlDecode(text)).Trim();
        cleaned = Whitespace.Replace(cleaned, " ").ToLowerInvariant();
        var ids = new List<int> { startOfText };
        foreach (Match match in Pattern.Matches(cleaned))
        {
            if (match.Value.Length == 0)
            {
                continue;
            }

            var bytes = Encoding.UTF8.GetBytes(match.Value);
            var chars = new char[bytes.Length];
            for (var index = 0; index < bytes.Length; index++)
            {
                chars[index] = byteEncoder[bytes[index]];
            }

            foreach (var piece in Bpe(new string(chars)).Split(' '))
            {
                if (piece.Length > 0 && vocab.TryGetValue(piece, out var id))
                {
                    ids.Add(id);
                }
            }
        }

        ids.Add(endOfText);
        if (ids.Count > Context)
        {
            ids.RemoveRange(Context - 1, ids.Count - (Context - 1));
            ids.Add(endOfText);
        }

        var buffer = new long[Context];
        for (var index = 0; index < ids.Count; index++)
        {
            buffer[index] = ids[index];
        }

        return buffer;
    }

    string Bpe(string token)
    {
        if (cache.TryGetValue(token, out var cached))
        {
            return cached;
        }

        var word = new List<string>(token.Length);
        for (var index = 0; index < token.Length - 1; index++)
        {
            word.Add(token[index].ToString());
        }

        word.Add(token[^1] + "</w>");
        var pairs = Pairs(word);
        if (pairs.Count == 0)
        {
            var single = token + "</w>";
            cache[token] = single;
            return single;
        }

        while (true)
        {
            (string A, string B)? best = null;
            var bestRank = int.MaxValue;
            foreach (var pair in pairs)
            {
                if (ranks.TryGetValue(pair, out var rank) && rank < bestRank)
                {
                    bestRank = rank;
                    best = pair;
                }
            }

            if (best is null)
            {
                break;
            }

            var first = best.Value.A;
            var second = best.Value.B;
            var next = new List<string>(word.Count);
            var index = 0;
            while (index < word.Count)
            {
                var found = IndexOf(word, first, index);
                if (found < 0)
                {
                    next.AddRange(word.GetRange(index, word.Count - index));
                    break;
                }

                next.AddRange(word.GetRange(index, found - index));
                index = found;
                if (index < word.Count - 1 && word[index] == first && word[index + 1] == second)
                {
                    next.Add(first + second);
                    index += 2;
                }
                else
                {
                    next.Add(word[index]);
                    index++;
                }
            }

            word = next;
            if (word.Count == 1)
            {
                break;
            }

            pairs = Pairs(word);
        }

        var joined = string.Join(' ', word);
        cache[token] = joined;
        return joined;
    }

    static HashSet<(string A, string B)> Pairs(List<string> word)
    {
        var pairs = new HashSet<(string, string)>();
        for (var index = 0; index < word.Count - 1; index++)
        {
            pairs.Add((word[index], word[index + 1]));
        }

        return pairs;
    }

    static int IndexOf(List<string> word, string token, int start)
    {
        for (var index = start; index < word.Count; index++)
        {
            if (word[index] == token)
            {
                return index;
            }
        }

        return -1;
    }

    static Dictionary<byte, char> BytesToUnicode()
    {
        var present = new bool[256];
        var bytes = new List<int>();
        void AddRange(int from, int to)
        {
            for (var value = from; value <= to; value++)
            {
                bytes.Add(value);
                present[value] = true;
            }
        }

        AddRange('!', '~');
        AddRange('¡', '¬');
        AddRange('®', 'ÿ');
        var codes = new List<int>(bytes);
        var next = 0;
        for (var value = 0; value < 256; value++)
        {
            if (present[value])
            {
                continue;
            }

            bytes.Add(value);
            codes.Add(256 + next);
            next++;
        }

        var map = new Dictionary<byte, char>(256);
        for (var index = 0; index < bytes.Count; index++)
        {
            map[(byte)bytes[index]] = (char)codes[index];
        }

        return map;
    }
}
