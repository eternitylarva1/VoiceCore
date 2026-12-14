using System.Text;

namespace VoiceCore;

/// <summary>识别结果归一：去掉空白与标点，剩下的才是「说了什么」。</summary>
public static class TextNormalize
{
    /// <summary>去掉空白、标点、括号，只留字与字母数字。</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            if (char.IsPunctuation(ch) || char.IsSymbol(ch)) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
