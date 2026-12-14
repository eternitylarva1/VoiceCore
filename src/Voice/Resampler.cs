using System;
using System.Collections.Generic;

namespace VoiceCore.Voice;

/// <summary>
/// 线性插值 PCM 重采样器：任意采样率 → 16kHz（Vosk 只吃 16k）。
/// 输入侧挂了抗混叠低通（4 级双二阶，截止 7kHz）：只有裸线性插值的话，
/// 48k 降到 16k 时 8kHz 以上的能量会整片折回到 0–8kHz，语音就成了模糊的噪声，
/// 识别器只吐得出「哦」「啊」这种元音碎片。采样率差到 4 倍（192k→16k）时更严重。
/// </summary>
internal sealed class LinearPcm16Resampler
{
    /// <summary>抗混叠低通截止频率。留出余量给 16 kHz 输出（Nyquist 8 kHz）。</summary>
    private const float CutoffHz = 7000f;

    private readonly bool _passthrough;
    private readonly List<float> _samples = new();
    private readonly double _step;
    private readonly bool _filtered;
    private readonly BiquadChain _lowPass;
    private double _sourcePosition;

    public LinearPcm16Resampler(int sourceRate, int targetRate)
    {
        SourceRate = sourceRate;
        TargetRate = targetRate;
        _passthrough = sourceRate == targetRate;
        _step = (double)sourceRate / targetRate;
        _filtered = sourceRate > (int)(CutoffHz * 1.2f);
        _lowPass = _filtered ? BiquadChain.LowPass(3, CutoffHz, sourceRate) : BiquadChain.Empty;
    }

    /// <summary>构造时认定的源采样率（用来跟实测值比对，见 MicCapture.Calibrate）。</summary>
    public int SourceRate { get; }

    public int TargetRate { get; }

    public int SourceCount => _samples.Count;

    /// <summary>是否开着抗混叠低通（源率高于截止频率才需要）。</summary>
    public bool Filtering => _filtered;

    public void AddSamples(ReadOnlySpan<float> samples)
    {
        if (!_filtered)
        {
            for (var i = 0; i < samples.Length; i++) _samples.Add(samples[i]);
            return;
        }

        for (var i = 0; i < samples.Length; i++) _samples.Add(_lowPass.Process(samples[i]));
    }

    public int ReadSamples(Span<short> destination)
    {
        if (destination.IsEmpty || _samples.Count == 0) return 0;

        if (_passthrough)
        {
            var direct = Math.Min(destination.Length, _samples.Count);
            for (var i = 0; i < direct; i++) destination[i] = ToPcm16(_samples[i]);
            _samples.RemoveRange(0, direct);
            return direct;
        }

        var output = 0;
        while (output < destination.Length)
        {
            var left = (int)_sourcePosition;
            var right = left + 1;
            if (right >= _samples.Count) break;

            var a = _samples[left];
            var b = _samples[right];
            var fraction = (float)(_sourcePosition - left);
            destination[output++] = ToPcm16(a + (b - a) * fraction);
            _sourcePosition += _step;
        }

        var consumed = Math.Min((int)_sourcePosition, _samples.Count);
        if (consumed > 0)
        {
            _samples.RemoveRange(0, consumed);
            _sourcePosition -= consumed;
        }
        return output;
    }

    public void Clear()
    {
        _samples.Clear();
        _sourcePosition = 0;
        _lowPass.Reset();
    }

    private static short ToPcm16(float sample)
    {
        var clamped = Math.Clamp(sample, -1f, 1f);
        return (short)Math.Clamp((int)MathF.Round(clamped * short.MaxValue), short.MinValue, short.MaxValue);
    }
}

/// <summary>一串 RBJ 双二阶低通（级数越多滚降越陡）。</summary>
internal sealed class BiquadChain
{
    private readonly float[] _b0, _b1, _b2, _a1, _a2;
    private readonly float[] _x1, _x2, _y1, _y2;

    private BiquadChain(int stages)
    {
        _b0 = new float[stages];
        _b1 = new float[stages];
        _b2 = new float[stages];
        _a1 = new float[stages];
        _a2 = new float[stages];
        _x1 = new float[stages];
        _x2 = new float[stages];
        _y1 = new float[stages];
        _y2 = new float[stages];
    }

    public static BiquadChain Empty { get; } = new(0);

    public static BiquadChain LowPass(int stages, float cutoffHz, int sampleRate)
    {
        var chain = new BiquadChain(stages);
        const float q = 0.7071f;
        var w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
        var cos = (float)Math.Cos(w0);
        var alpha = (float)Math.Sin(w0) / (2f * q);
        var a0 = 1f + alpha;
        for (var i = 0; i < stages; i++)
        {
            chain._b0[i] = (1f - cos) / 2f / a0;
            chain._b1[i] = (1f - cos) / a0;
            chain._b2[i] = (1f - cos) / 2f / a0;
            chain._a1[i] = -2f * cos / a0;
            chain._a2[i] = (1f - alpha) / a0;
        }
        return chain;
    }

    public float Process(float x)
    {
        for (var i = 0; i < _b0.Length; i++)
        {
            var y = _b0[i] * x + _b1[i] * _x1[i] + _b2[i] * _x2[i] - _a1[i] * _y1[i] - _a2[i] * _y2[i];
            _x2[i] = _x1[i];
            _x1[i] = x;
            _y2[i] = _y1[i];
            _y1[i] = y;
            x = y;
        }
        return x;
    }

    public void Reset()
    {
        Array.Clear(_x1);
        Array.Clear(_x2);
        Array.Clear(_y1);
        Array.Clear(_y2);
    }
}
