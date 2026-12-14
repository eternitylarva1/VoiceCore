using System;

namespace VoiceCore;

/// <summary>
/// 短语匹配（给下游 mod 用）：声调不管、写成哪个字也不管，只按拼音认。
/// 「咔咔」「卡卡」「咖咖」在 <see cref="Matches"/> 眼里是同一个词 ——
/// Vosk 中文小模型本来也分不清这些，硬按字形比只会天天漏。
/// </summary>
public static class Phrases
{
    /// <summary>
    /// 整句就是这个词（去空白与标点后逐字比拼音）。
    /// 多字词只比「拼音完全相同」，不走韵母兜底 —— 否则「卡吧」「卡他」「哈哈」都会被当成咔咔。
    /// 单字词才放宽到韵母（声母听错比韵母听错常见得多）。
    /// </summary>
    public static bool Matches(string? heard, string? word, bool finalsFallback = true)
    {
        var h = TextNormalize.Clean(heard);
        var w = TextNormalize.Clean(word);
        if (h.Length == 0 || w.Length == 0) return false;
        if (string.Equals(h, w, StringComparison.Ordinal)) return true;
        if (h.Length != w.Length) return false;
        if (Pinyin.SameSyllables(h, w)) return true;
        return finalsFallback && w.Length == 1 && Pinyin.SameFinals(h, w);
    }

    /// <summary>句子里包含这个词（任意位置、任意声调）。</summary>
    public static bool Contains(string? heard, string? word, bool finalsFallback = true)
    {
        var h = TextNormalize.Clean(heard);
        var w = TextNormalize.Clean(word);
        if (h.Length == 0 || w.Length == 0) return false;
        if (h.Contains(w, StringComparison.Ordinal)) return true;
        if (h.Length < w.Length) return false;

        for (var i = 0; i + w.Length <= h.Length; i++)
        {
            var window = h.Substring(i, w.Length);
            if (Matches(window, w, finalsFallback)) return true;
        }

        return false;
    }

    /// <summary>
    /// 数一句话里某个音节出现了几次（按拼音，不管声调与字形）。
    /// 例：<c>CountSyllable("咔咔咔", "ka") == 3</c>；拉丁文 "ka ka" 也数。
    /// </summary>
    public static int CountSyllable(string? heard, string syllable)
    {
        var h = TextNormalize.Clean(heard);
        var target = (syllable ?? "").Trim().ToLowerInvariant();
        if (h.Length == 0 || target.Length == 0) return 0;

        var count = 0;

        // 汉字：逐字查拼音。
        foreach (var ch in h)
        {
            if (ch <= 127) continue;
            var py = Pinyin.SyllableOf(ch);
            if (py != null && string.Equals(py, target, StringComparison.Ordinal)) count++;
        }

        // 拉丁字母：小模型偶尔把「咔咔」写成 kaka / ka ka。
        var lower = h.ToLowerInvariant();
        for (var i = 0; i + target.Length <= lower.Length; i++)
        {
            if (string.CompareOrdinal(lower, i, target, 0, target.Length) != 0) continue;
            var ok = true;
            for (var k = 0; k < target.Length; k++)
            {
                if (lower[i + k] > 127) { ok = false; break; }
            }
            if (!ok) continue;
            count++;
            i += target.Length - 1;
        }

        return count;
    }
}
