using System;

namespace VoiceCore.Voice;

// Source-linkable policies shared by live recognition and offline benchmarks.
internal static class RecognitionPolicy
{
    public const int PcmRate = 16000;
    public const int QuietMs = 650;
    public const double MaxSeconds = 8.0;
    public const int RebuildEveryFinals = 15;
    public const int QueueCapacity = 256;
    // Capacity bounds memory; age bounds stale playback independently of chunk size.
    public const int MaxQueuedAudioAgeMs = 500;
    public const int EngineBatchFrames = 4096;
    public const int EngineMaxPasses = 12;
    public const int PcmBatchSamples = 8192;
    public const float InitialNoise = 0.004f;

    public enum EndReason { None, Quiet, Limit }

    public static EndReason DecideEnd(long now, long lastActivity, double pendingSeconds,
        int quietMs = QuietMs, double maxSeconds = MaxSeconds)
    {
        if (pendingSeconds >= maxSeconds) return EndReason.Limit;
        return lastActivity > 0 && now - lastActivity >= quietMs && pendingSeconds >= 0.25
            ? EndReason.Quiet : EndReason.None;
    }

    public static float UpdateThreshold(float peak, ref float noise)
    {
        if (peak < noise * 1.7f) noise = noise * 0.995f + peak * 0.005f;
        return MathF.Max(InitialNoise, noise * 1.6f);
    }

    public static int BacklogDrop(int available, int rawRate)
    {
        var rate = Math.Max(8000, rawRate);
        return available > rate / 2 ? available - rate / 8 : 0;
    }

    public static double? MeasuredRate(long kept, long dropped, double elapsedSeconds)
    {
        if (elapsedSeconds < 2.0 || kept <= 0 || dropped > kept) return null;
        var rate = (kept + dropped) / elapsedSeconds;
        return rate is >= 6000 and <= 768000 ? rate : null;
    }
}
