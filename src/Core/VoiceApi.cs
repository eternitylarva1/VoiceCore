using System;
using System.Collections.Generic;
using VoiceCore.Voice;

namespace VoiceCore;

/// <summary>一句被听到的话。</summary>
public readonly struct VoiceUtterance
{
    internal VoiceUtterance(string raw, string text, bool isFinal, float peak, float rms, double seconds, double lagMs, long speakEndMs = 0)
    {
        Raw = raw;
        Text = text;
        IsFinal = isFinal;
        Peak = peak;
        Rms = rms;
        Seconds = seconds;
        LagMs = lagMs;
        SpeakEndMs = speakEndMs;
    }

    /// <summary>识别器原样吐出来的文本（可能带空格）。</summary>
    public string Raw { get; }

    /// <summary>去掉空白与标点后的文本，匹配用这个。</summary>
    public string Text { get; }

    /// <summary>true = 这句已经说完（可以放心动手）；false = 说到一半的半截结果。</summary>
    public bool IsFinal { get; }

    /// <summary>这一句到目前为止的最大峰值（0..1）。音量类玩法就看它。</summary>
    public float Peak { get; }

    /// <summary>这一句的 RMS（0..1），比峰值平滑，适合做「持续多大声」。</summary>
    public float Rms { get; }

    /// <summary>这一句累计的音频时长（秒）。</summary>
    public double Seconds { get; }

    /// <summary>说完到成句的延迟（毫秒）；半截结果为 -1。</summary>
    public double LagMs { get; }

    /// <summary>
    /// 采集端估算的时刻（Environment.TickCount64）；成句 = 最后一个超过门限的样本，半截 = 对应音频包的末尾。
    /// 0 表示未知。跨回合/跨战斗的迟到判断用它，而不是用识别出的时刻。
    /// </summary>
    public long SpeakEndMs { get; }

    /// <summary>首个超过噪声门限的采集帧时间（Environment.TickCount64），0 表示未知。</summary>
    public long SpeakStartMs { get; init; }

    public override string ToString() =>
        $"{(IsFinal ? "成句" : "半截")}「{Text}」峰值 {Peak:0.000} RMS {Rms:0.000} 时长 {Seconds:0.00}s";
}

/// <summary>大字提示的颜色。</summary>
public enum ToastColor
{
    Gold,
    Cream,
    SkyBlue,
    Red
}

/// <summary>
/// 语音前置对外的全部接口。别的 mod 只要 <c>using VoiceCore;</c> 就能用，
/// 不需要知道里面是 Vosk 还是别的识别器。
/// </summary>
public static class VoiceApi
{
    public const string Version = "0.1.0";

    internal static VoiceService? Service { get; set; }

    /// <summary>麦克风与识别器是否都就绪（模型加载要两三秒，别在启动那一帧就判断）。</summary>
    public static bool Ready => Service?.IsReady ?? false;

    /// <summary>总开关。关掉之后不再采集，也不会有任何事件。</summary>
    public static bool Listening
    {
        get => Service?.Listening ?? VoiceCoreConfig.ListenEnabled;
        set
        {
            if (Service != null) Service.Listening = value;
            else VoiceCoreConfig.ListenEnabled = value;
        }
    }

    /// <summary>当前音量峰值（0..1），每帧刷新，可以用来画音量条。</summary>
    public static float Peak => Service?.Peak ?? 0f;

    /// <summary>最近一次成句的延迟（毫秒）：从「说完」到「拿到结果」；还没成句过就是 -1。用来量延迟。</summary>
    public static double LastLagMs => Service?.LastLagMs ?? -1;

    /// <summary>一行状态字，给别的 mod 的界面上显示用。</summary>
    public static string Status => Service?.Status ?? "语音前置未启动";

    /// <summary>
    /// 每听到一句话就触发一次：先来几条半截结果（IsFinal=false），最后来一条成句（IsFinal=true）。
    /// 回调在主线程（每帧的 tick 里）执行，可以直接动游戏状态。
    /// 单个订阅者抛异常不会影响别的订阅者。
    /// </summary>
    public static event Action<VoiceUtterance>? Utterance
    {
        add => _utterance += value;
        remove => _utterance -= value;
    }

    private static Action<VoiceUtterance>? _utterance;

    internal static void RaiseUtterance(in VoiceUtterance utterance)
    {
        var handlers = _utterance;
        if (handlers == null) return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<VoiceUtterance>)handler)(utterance);
            }
            catch (Exception ex)
            {
                Log.Error($"订阅者处理语音时抛异常（已隔离）：{ex}");
            }
        }
    }

    /// <summary>
    /// 登记「我关心哪些词」：这些词会被塞进识别语法，念出来才认得准。
    /// 同一个 owner 重复调用是合并（不是覆盖）；换词表就再调一次或先 <see cref="UnregisterWords"/>。
    /// </summary>
    public static void RegisterWords(string owner, IEnumerable<string> words) =>
        GrammarRegistry.Register(owner, words);

    /// <summary>撤掉某个 owner 登记过的全部词。</summary>
    public static void UnregisterWords(string owner) => GrammarRegistry.Unregister(owner);

    /// <summary>当前所有已登记的识别词。</summary>
    public static IReadOnlyCollection<string> RegisteredWords => GrammarRegistry.AllWords();

    /// <summary>强制重建一次识别语法（一般不用手动调，登记词表时会自动触发）。</summary>
    public static void RefreshGrammar() => GrammarRegistry.Touch();

    /// <summary>屏幕上方一行大字。任何语音 mod 都可以借它给玩家反馈。</summary>
    public static void Toast(string text, float seconds = 2f, ToastColor color = ToastColor.Gold) =>
        Ui.Toast.Show(text, seconds, color);

    /// <summary>
    /// 回放麦克风（听自己说话）：用来量「说出口到有反应」到底有多久，也用来调麦克风增益。
    /// 即时生效，不需要重启游戏。默认关；开着配扬声器容易啸叫，建议戴耳机。
    /// </summary>
    public static bool MonitorMic
    {
        get => VoiceCoreConfig.MonitorMic;
        set
        {
            if (VoiceCoreConfig.MonitorMic == value) return;
            VoiceCoreConfig.MonitorMic = value;
            MicCapture.ApplyMonitorSetting();
            VoiceCoreConfig.Save();
        }
    }

    /// <summary>实测采集率自动校正（默认开）。关掉=旧算法，直接照引擎混音率算。</summary>
    public static bool MicRateAuto
    {
        get => VoiceCoreConfig.MicRateAuto;
        set
        {
            if (VoiceCoreConfig.MicRateAuto == value) return;
            VoiceCoreConfig.MicRateAuto = value;
            VoiceCoreConfig.Save();
        }
    }

    /// <summary>采集后端配置："godot"（AudioStreamMicrophone）或 "wasapi"（Windows 共享模式）。修改后需要重启游戏生效。</summary>
    public static string CaptureBackend
    {
        get => VoiceCoreConfig.CaptureBackend;
        set
        {
            var v = (value ?? "").Trim().ToLowerInvariant();
            if (v != "wasapi" && v != "godot") v = "godot";
            if (VoiceCoreConfig.CaptureBackend == v) return;
            VoiceCoreConfig.CaptureBackend = v;
            VoiceCoreConfig.Save();
        }
    }

    /// <summary>当前实际使用的采集后端（只读，用于界面显示）。</summary>
    public static string CaptureBackendName => Service?.Backend ?? VoiceCoreConfig.CaptureBackend;

    /// <summary>
    /// 调试用：麦克风测试窗开着时为 true，即使不在对局里也让前置继续采集、继续识别。
    /// 不写进配置，窗关了就自动恢复。
    /// </summary>
    public static bool ProbeActive
    {
        get => Service?.ProbeActive ?? false;
        set
        {
            if (Service != null) Service.ProbeActive = value;
        }
    }

    /// <summary>
    /// 安静多久算一句说完（毫秒，150~3000）。这是「说完→出结果」里最大的一块：
    /// 默认 650ms；调到 350~450 明显更快，但数字少了会更容易被切成两截。
    /// 即时生效（识别线程每帧读它），不需要重启游戏。
    /// </summary>
    public static int SilenceFinalMs
    {
        get => VoiceCoreConfig.SilenceFinalMs;
        set
        {
            var v = Math.Clamp(value, 150, 3000);
            if (VoiceCoreConfig.SilenceFinalMs == v) return;
            VoiceCoreConfig.SilenceFinalMs = v;
            VoiceCoreConfig.Save();
        }
    }

    /// <summary>一句话最长挂多久（秒，2~30），超了强制结句。即时生效。</summary>
    public static double MaxUtteranceSeconds
    {
        get => VoiceCoreConfig.MaxUtteranceSeconds;
        set
        {
            var v = Math.Clamp(value, 2.0, 30.0);
            if (Math.Abs(VoiceCoreConfig.MaxUtteranceSeconds - v) < 0.001) return;
            VoiceCoreConfig.MaxUtteranceSeconds = v;
            VoiceCoreConfig.Save();
        }
    }

    /// <summary>丢掉管道里还没处理的旧音频（换场景、刚开一局时用）。</summary>
    public static void Flush(string? why = null) => Service?.Flush(why);

    /// <summary>调试/自动化用：直接构造一条识别结果并派发给订阅者（不经过麦克风与 Vosk）。</summary>
    public static void SimulateUtterance(string text, bool isFinal, float peak = 0.5f, double lagMs = -1)
    {
        var clean = TextNormalize.Clean(text ?? "");
        long speakEnd = Environment.TickCount64;
        if (isFinal && lagMs >= 0) speakEnd = Environment.TickCount64 - (long)Math.Round(lagMs);
        else if (!isFinal) speakEnd = Environment.TickCount64;
        var utt = new VoiceUtterance(text ?? "", clean, isFinal, Math.Clamp(peak, 0f, 1f), Math.Clamp(peak, 0f, 1f), 0.5, lagMs, speakEnd) { SpeakStartMs = speakEnd };
        RaiseUtterance(utt);
    }
}
