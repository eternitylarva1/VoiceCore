using System;

namespace VoiceCore;

/// <summary>
/// 音量刻度：把采集到的峰值（0..1 的线性幅度）压成 0..1 的「喊得多大声」。
/// 麦克风增益千差万别，直接拿峰值当百分比没意义 —— 用「门槛」和「满格」两档夹一下，
/// 下游就能按 0~100% 去映射自己的效果（比如喊得越响加得越多）。
/// </summary>
public static class VolumeScale
{
    /// <summary>低于这个峰值当作没喊（底噪）。</summary>
    public const float DefaultFloor = 0.02f;

    /// <summary>到这个峰值就算「全力喊」。</summary>
    public const float DefaultFull = 0.45f;

    public static float Normalize(float peak, float floor = DefaultFloor, float full = DefaultFull)
    {
        if (full <= floor) full = floor + 0.01f;
        var unit = (peak - floor) / (full - floor);
        return Math.Clamp(unit, 0f, 1f);
    }
}
