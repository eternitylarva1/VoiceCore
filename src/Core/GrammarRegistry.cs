using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace VoiceCore;

/// <summary>
/// 识别词表的注册表：下游 mod 把「自己希望被听出来的词」登记进来，前置负责拼成 Vosk 的语法 JSON。
/// 用语法模式（而不是自由识别）是速度与准确率的关键：词表从 10 万缩到几十个，
/// 一句话的解码从「几十毫秒」掉到「几毫秒」，而且不会把「咔咔」听成别的词。
/// </summary>
internal static class GrammarRegistry
{
    private static readonly Dictionary<string, HashSet<string>> ByOwner = new(StringComparer.Ordinal);
    private static readonly object Lock = new();
    private static int _version;

    /// <summary>每次词表变化就 +1；服务那边拿它决定要不要重建识别器。</summary>
    public static int Version => Volatile.Read(ref _version);

    /// <summary>手动要求重建一次语法（词没变、但想强制刷一遍时用）。</summary>
    public static void Touch() => Interlocked.Increment(ref _version);

    public static void Register(string owner, IEnumerable<string> words)
    {
        if (string.IsNullOrWhiteSpace(owner)) return;
        lock (Lock)
        {
            if (!ByOwner.TryGetValue(owner, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                ByOwner[owner] = set;
            }

            var added = 0;
            foreach (var raw in words)
            {
                var word = TextNormalize.Clean(raw);
                if (word.Length == 0) continue;
                if (set.Add(word)) added++;
            }

            if (added > 0) Interlocked.Increment(ref _version);
            Log.Info($"词表注册：{owner} 新增 {added} 个（该 owner 共 {set.Count} 个）");
        }
    }

    public static void Unregister(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) return;
        lock (Lock)
        {
            if (ByOwner.Remove(owner)) Interlocked.Increment(ref _version);
        }
    }

    public static IReadOnlyCollection<string> AllWords()
    {
        lock (Lock)
        {
            var all = new HashSet<string>(StringComparer.Ordinal);
            foreach (var set in ByOwner.Values)
            {
                foreach (var word in set) all.Add(word);
            }
            return all.ToList();
        }
    }

    /// <summary>
    /// 拼 Vosk 语法：每个词切成「模型词表里真实存在的词」，整词与切分后的片段都放进去。
    /// 返回 null 表示没有可用的词（调用方应退回自由识别）。
    /// </summary>
    public static string? BuildGrammar(HashSet<string>? vocab)
    {
        var words = AllWords();
        if (words.Count == 0) return null;

        // 模型没带词表：退化成「整词直接进语法」，能不能认看模型自己。
        if (vocab == null || vocab.Count == 0)
        {
            var plain = new List<string> { "[unk]" };
            plain.AddRange(words);
            return Serialize(plain);
        }

        var result = new HashSet<string>(StringComparer.Ordinal) { "[unk]" };
        var skipped = new List<string>();

        foreach (var word in words)
        {
            var tokens = Tokenize(word, vocab.Contains);
            if (tokens == null)
            {
                skipped.Add(word);
                continue;
            }

            result.Add(string.Join(" ", tokens));
            foreach (var token in tokens) result.Add(token);
        }

        if (skipped.Count > 0)
            Log.Warn($"这些词模型词表里没有，语法模式下认不出来：{string.Join("、", skipped)}");

        return result.Count <= 1 ? null : Serialize(result);
    }

    private static List<string>? Tokenize(string word, Func<string, bool> known)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < word.Length)
        {
            var matched = false;
            for (var len = Math.Min(6, word.Length - i); len >= 1; len--)
            {
                var candidate = word.Substring(i, len);
                if (!known(candidate)) continue;
                tokens.Add(candidate);
                i += len;
                matched = true;
                break;
            }

            if (!matched) return null;
        }

        return tokens;
    }

    private static string Serialize(IEnumerable<string> words) =>
        JsonSerializer.Serialize(words.OrderBy(w => w, StringComparer.Ordinal).ToList(), JsonOptions);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
