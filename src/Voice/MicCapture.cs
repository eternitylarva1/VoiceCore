using System;
using System.Collections.Generic;
using Godot;

namespace VoiceCore.Voice;

/// <summary>麦克风采集：AudioStreamMicrophone → 独立总线 → AudioEffectCapture。</summary>
internal sealed class MicCapture : IDisposable
{
    private const string BusName = "VoiceCoreCapture";
    private const string SinkBusName = "VoiceCoreCaptureSink";

    /// <summary>
    /// 别的语音 mod 已经在采的总线名。Godot 的麦克风输入是**全局消费型**的：
    /// 两个 AudioStreamMicrophone 播放器同时跑，会互相抢帧（后一个基本拿到静音），
    /// 结果就是两个 mod 一起变成聋子。所以默认先看看有没有现成的采集总线可以蹭。
    /// </summary>
    private const string SharedBusCandidate = "VoiceWishCapture";

    private readonly Node _owner;
    private AudioStreamPlayer? _player;
    private bool _tapped;

    /// <summary>当前活着的那一份。</summary>
    private static MicCapture? _current;

    /// <summary>做过几次校正。上限 3 次：再改下去多半是测量本身在抖。</summary>
    private int _calibrations;

    public MicCapture(Node owner)
    {
        _owner = owner;
        // 采集流的采样率优先问引擎要 get_input_mix_rate()：它才是「输入这块」报的率。
        // 拿不到（0 或离谱）就退回输出混音率。
        var inputRate = InputMixRate;
        Resampler = new LinearPcm16Resampler(inputRate, 16000);
        _current = this;
        if (inputRate != OutputMixRate)
            Log.Info($"引擎报的输入采样率：{inputRate}（输出混音率 {OutputMixRate}），重采样比按输入率算");
    }

    /// <summary>引擎报的输入采样率（get_input_mix_rate）；拿不到就退回输出混音率。</summary>
    public static int InputMixRate
    {
        get
        {
            var r = (int)MathF.Round(AudioServer.GetInputMixRate());
            return r >= 4000 ? r : OutputMixRate;
        }
    }

    /// <summary>输出混音率（get_mix_rate）—— 很多机器上它同时也是采集率，但不保证。</summary>
    public static int OutputMixRate => Math.Max(1, (int)MathF.Round(AudioServer.GetMixRate()));

    public AudioEffectCapture? Capture { get; private set; }
    public LinearPcm16Resampler Resampler { get; private set; }
    public int BusIndex { get; private set; } = -1;

    /// <summary>Godot 的音频输入开关（必须为 true 才能拿到麦克风）。</summary>
    public static bool InputEnabled =>
        ProjectSettings.GetSetting("audio/driver/enable_input", false).AsBool();

    public bool TryStart(out string? error)
    {
        error = null;

        // ① 优先蹭现成的采集总线：别的语音 mod 已经在采的时候，自己再开一支麦克风会两边都听不清。
        var mode = (VoiceCoreConfig.CaptureBus ?? "").Trim();
        if (!mode.Equals("own", StringComparison.OrdinalIgnoreCase))
        {
            var tapName = mode.Length > 0 ? mode : SharedBusCandidate;
            var tapIndex = AudioServer.GetBusIndex(tapName);
            if (tapIndex >= 0)
            {
                if (TryTap(tapIndex, tapName, out var tapError)) return true;
                Log.Warn($"蹭用采集总线「{tapName}」失败（{tapError}），改自己开麦克风");
            }
            else if (mode.Length > 0)
            {
                Log.Warn($"配置里的采集总线「{tapName}」不存在，改自己开麦克风");
            }
        }

        // ② 自己开：独立总线 + 独立麦克风播放器。
        ApplySavedDevice();
        BusIndex = EnsureBus();
        Capture = GetOrCreateCapture(BusIndex);
        if (Capture == null)
        {
            error = "创建 AudioEffectCapture 失败";
            return false;
        }
        Capture.BufferLength = 1.0f;

        _player = new AudioStreamPlayer
        {
            Name = "VoiceCoreMic",
            Stream = new AudioStreamMicrophone(),
            Bus = BusName,
            VolumeDb = 0f
        };
        _owner.AddChild(_player);
        _player.Play();
        var devices = Devices();
        Log.Info($"麦克风已启动，输入设备：{CurrentDevice}，混音率：{AudioServer.GetMixRate()}" +
                 $"（可选 {devices.Length} 个）");
        return true;
    }

    /// <summary>
    /// 在别人的采集总线上挂一个**自己的** AudioEffectCapture。
    /// 必须新建：复用对方那一个的话，两边读的是同一个环形缓冲，等于把音频两半分掉。
    /// </summary>
    private bool TryTap(int busIndex, string name, out string? error)
    {
        error = null;

        AudioEffectCapture? capture;
        try
        {
            capture = new AudioEffectCapture();
            AudioServer.AddBusEffect(busIndex, capture);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        if (capture == null)
        {
            error = "加不上 AudioEffectCapture";
            return false;
        }

        capture.BufferLength = 1.0f;
        BusIndex = busIndex;
        Capture = capture;
        _tapped = true;
        Log.Info($"蹭用现成采集总线「{name}」：不再自己开麦克风（两个 AudioStreamMicrophone 会互相抢帧）");
        return true;
    }

    public void Start()
    {
        if (GodotObject.IsInstanceValid(_player)) _player!.Play();
    }

    /// <summary>把重采样器的源采样率改成指定值（实测校正时用）。旧缓冲一起清掉。</summary>
    public void SetSourceRate(int rate)
    {
        if (rate < 4000 || rate == Resampler.SourceRate) return;
        _calibrations = 0;
        ApplyRate(rate);
    }

    /// <summary>
    ///     用实测的「每秒收到多少帧」校正重采样比。
    ///     引擎报的率不一定等于采集流实际出帧的速度（见过标称 48000、实际按 4 倍速出帧的机器）：
    ///     比例一旦对不上，送进 Vosk 的就是变速音频，表现是「回放听得见、一个字也识别不出」。
    /// </summary>
    public string? Calibrate(double framesPerSecond)
    {
        if (framesPerSecond < 4000) return null;

        var measured = (int)Math.Round(framesPerSecond);
        var claimed = Resampler.SourceRate;
        if (Math.Abs(measured - claimed) <= Math.Max(400, claimed * 0.08)) return null;
        if (measured > claimed * 32 || measured * 32 < claimed) return null;

        var budget = measured > claimed * 3 ? 5 : 3;
        if (_calibrations >= budget) return null;
        _calibrations++;

        ApplyRate(measured);
        return $"采集率校正：标称 {claimed} → 实测 {measured}（重采样比 {measured / 16000.0:0.###}），旧缓冲已清空";
    }

    private int _decimation = 1;
    private int _quietWindows;
    private float[] _decimated = Array.Empty<float>();
    private bool _repeatLocked;

    /// <summary>当前抽帧倍数：1 表示没抽。见 <see cref="DetectFrameRepeat"/>。</summary>
    public int SourceDecimation => _decimation;

    public void ResetRateMode(int rate)
    {
        _repeatLocked = false;
        _quietWindows = 0;
        _decimation = 1;
        _calibrations = 0;
        ApplyRate(Math.Max(4000, rate));
    }

    /// <summary>别再让帧重复判定改比例（两套机制同时生效会把语音拉成 k×d 倍慢）。</summary>
    public void LockRateFromSearch()
    {
        _repeatLocked = true;
        _decimation = 1;
        _quietWindows = 0;
    }

    /// <summary>
    ///     判定「帧重复」：驱动把 48k 的内容按 192k 的节奏每帧发四遍，相邻样本就会成段完全相同。
    ///     这种情况光靠重采样比救不回来（比例是对的，只是内容重复），语音听起来正常、快了四倍。
    /// </summary>
    public string? DetectFrameRepeat(ReadOnlySpan<float> mono)
    {
        if (_repeatLocked) return null;

        var mode = RepeatFactor(mono, out var ratio);
        if (mode <= 1)
        {
            // 连续 5 个窗口都不像复读，就把抽帧撤掉：一次性误判不能永久锁死到重启。
            if (_decimation > 1 && ++_quietWindows >= 5)
            {
                _decimation = 1;
                _quietWindows = 0;
                return "帧重复消失，已取消抽帧";
            }
            return null;
        }

        _quietWindows = 0;
        if (_decimation == mode) return null;

        _decimation = mode;
        return $"检测到帧重复：相邻相同样本 {ratio * 100:0}%、典型重复长度 {mode} → 按 {mode}:1 抽帧";
    }

    /// <summary>数组重载：反射调用的测试入口（ReadOnlySpan 没法装箱传参）。</summary>
    public static int RepeatFactor(float[] mono, out double ratio) =>
        RepeatFactor(new ReadOnlySpan<float>(mono), out ratio);

    /// <summary>纯判定部分：返回应抽的倍数，1 表示不像帧重复。</summary>
    public static int RepeatFactor(ReadOnlySpan<float> mono, out double ratio)
    {
        ratio = 0;
        if (mono.Length < 4096) return 1;

        var peak = 0f;
        for (var i = 0; i < mono.Length; i++)
        {
            var abs = MathF.Abs(mono[i]);
            if (abs > peak) peak = abs;
        }
        if (peak < 0.01f) return 1;

        var equal = 0;
        var runs = 0;
        var buckets = new int[9];
        var run = 0;
        for (var i = 1; i < mono.Length; i++)
        {
            // 数字静音的 0.0、以及限幅顶到 ±1 的平台，天然就是「相邻完全相等」：
            // 拿它们投票必然把削波音频判成复读。这两类样本不参与统计。
            var value = mono[i];
            if (value == 0f || MathF.Abs(value) >= 0.98f)
            {
                if (run > 0)
                {
                    runs++;
                    buckets[Math.Min(run, 8)]++;
                }
                run = 0;
                continue;
            }

            if (value == mono[i - 1])
            {
                equal++;
                run++;
            }
            else
            {
                if (run > 0)
                {
                    runs++;
                    buckets[Math.Min(run, 8)]++;
                }
                run = 0;
            }
        }
        if (run > 0)
        {
            runs++;
            buckets[Math.Min(run, 8)]++;
        }

        ratio = (double)equal / (mono.Length - 1);
        if (ratio < 0.4 || runs < 16) return 1;

        // buckets[i] = 「连续 i 次相等」出现了几段。四个相同的样本只算 3 次相等，
        // 所以抽取倍数 = 众数 + 1。
        var mode = 1;
        for (var b = 2; b <= 8; b++) if (buckets[b] > buckets[mode]) mode = b;
        if (buckets[mode] < runs * 0.4) return 1;
        return Math.Clamp(mode + 1, 2, 8);
    }

    /// <summary>按当前抽帧倍数取子采样（每 d 帧取第一帧）。倍数 1 时原样返回。</summary>
    public ReadOnlySpan<float> Preprocess(ReadOnlySpan<float> mono)
    {
        var d = _decimation;
        if (d <= 1) return mono;

        var n = mono.Length / d;
        if (n <= 0) return ReadOnlySpan<float>.Empty;
        if (_decimated.Length < n) _decimated = new float[n];
        for (var i = 0; i < n; i++) _decimated[i] = mono[i * d];
        return new ReadOnlySpan<float>(_decimated, 0, n);
    }

    /// <summary>换掉重采样器并把旧缓冲清干净（比例变了，旧数据不能连着用）。</summary>
    private void ApplyRate(int rate)
    {
        var old = Resampler;
        Resampler = new LinearPcm16Resampler(rate, 16000);
        old.Clear();
        Capture?.ClearBuffer();
    }

    public void Stop()
    {
        // 蹭别人的总线时我们没有自己的播放器，别去动它。
        if (!_tapped && GodotObject.IsInstanceValid(_player)) _player!.Stop();
        Resampler.Clear();
        Capture?.ClearBuffer();
    }

    public void Dispose()
    {
        if (GodotObject.IsInstanceValid(_player)) _player!.QueueFree();
        _player = null;
        Capture = null;
        if (ReferenceEquals(_current, this)) _current = null;
    }

    // ── 设备 ────────────────────────────────────────────────

    /// <summary>
    /// 开机第一次枚举到的设备表。Godot 切过输入设备之后，驱动那边再枚举常常只剩一条，
    /// 所以这里把「见过的」记下来，后面都拿它当底。
    /// </summary>
    private static readonly List<string> KnownDevices = new();

    /// <summary>系统里能用的输入设备（Godot 的第一项通常是 "Default" = 跟随系统）。</summary>
    public static string[] Devices()
    {
        string[] fresh;
        try
        {
            fresh = AudioServer.GetInputDeviceList() ?? Array.Empty<string>();
        }
        catch (Exception ex)
        {
            Log.Warn($"读麦克风列表失败：{ex.Message}");
            fresh = Array.Empty<string>();
        }

        if (fresh.Length > 0) Remember(fresh);
        if (KnownDevices.Count == 0) return Array.Empty<string>();
        return KnownDevices.ToArray();
    }

    private static void Remember(string[] fresh)
    {
        var added = 0;
        foreach (var name in fresh)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (KnownDevices.Exists(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase))) continue;
            KnownDevices.Add(name);
            added++;
        }

        if (added > 0)
            Log.Info($"麦克风列表：这次枚举 {fresh.Length} 支（新增 {added}），累计 {KnownDevices.Count} 支");
    }

    /// <summary>引擎当前实际在用的输入设备名。</summary>
    public static string CurrentDevice
    {
        get
        {
            try
            {
                var name = AudioServer.GetInputDevice();
                return string.IsNullOrEmpty(name) ? "Default" : name;
            }
            catch
            {
                return "Default";
            }
        }
    }

    /// <summary>这个名字要不要当成「系统默认」。</summary>
    public static bool IsDefaultDevice(string? name) =>
        string.IsNullOrWhiteSpace(name) || name!.Trim().Equals("Default", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     切到某支麦克风（空 / "Default" = 跟随系统）。
    ///     ⚠ 只能在「还没开采集流」的时候调（也就是 TryStart 里、_player 建出来之前）。
    ///     采集流开着的时候切，FMOD 音频驱动会在拆旧端点/建新端点的过程中崩掉整个进程。
    /// </summary>
    public static bool SwitchTo(string? name, out string? error)
    {
        error = null;
        var target = IsDefaultDevice(name) ? "Default" : name!.Trim();
        if (!IsDefaultDevice(target))
        {
            var list = Devices();
            if (list.Length > 0 && !Array.Exists(list, d => string.Equals(d, target, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"系统里没有这支麦克风：{target}";
                return false;
            }
        }

        try
        {
            AudioServer.SetInputDevice(target);
            var actual = CurrentDevice;

            if (!IsDefaultDevice(target) && !string.Equals(actual, target, StringComparison.OrdinalIgnoreCase))
            {
                var alt = PickSimilar(target);
                if (alt != null)
                {
                    AudioServer.SetInputDevice(alt);
                    Log.Warn($"切到「{target}」没生效（驱动还停在 {actual}），改用最接近的一支：{alt}");
                    return true;
                }

                Log.Warn($"切到「{target}」没生效（驱动还停在 {actual}），也没有相近的设备可用");
                error = $"驱动没有接受 {target}（当前 {actual}）";
                return false;
            }

            Log.Info($"麦克风输入设备 → {actual}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>按配置里的设备名切一次；配置里那支不在了就退回系统默认。</summary>
    private static void ApplySavedDevice()
    {
        var want = VoiceCoreConfig.InputDevice;
        if (IsDefaultDevice(want)) return;
        if (string.Equals(want, CurrentDevice, StringComparison.Ordinal)) return;

        var list = Devices();
        if (list.Length > 0 && !Array.Exists(list, d => string.Equals(d, want, StringComparison.OrdinalIgnoreCase)))
        {
            Log.Warn($"配置里的麦克风不在了：{want}（改用系统默认 {CurrentDevice}）");
            return;
        }

        if (!SwitchTo(want, out var why)) Log.Warn($"切到 {want} 失败：{why}（继续用 {CurrentDevice}）");
        else Log.Info($"按配置用麦克风：{want}");
    }

    /// <summary>配置里那支设备切不过去时，从当前枚举里找一支最像的。</summary>
    private static string? PickSimilar(string want)
    {
        var list = Devices();
        if (list.Length == 0) return null;

        var key = Normalize(want);
        if (key.Length < 2) return null;

        foreach (var d in list)
        {
            if (IsDefaultDevice(d)) continue;
            var n = Normalize(d);
            if (n.Length < 2) continue;
            if (n.Contains(key, StringComparison.Ordinal) || (n.Length >= 4 && key.Contains(n, StringComparison.Ordinal)))
                return d;
        }

        string[] groups = { "阵列", "array", "耳机", "headset", "麦克风", "microphone", "立体声", "stereo" };
        foreach (var g in groups)
        {
            if (!key.Contains(g, StringComparison.Ordinal)) continue;
            foreach (var d in list)
            {
                if (IsDefaultDevice(d)) continue;
                if (Normalize(d).Contains(g, StringComparison.Ordinal)) return d;
            }
        }

        return null;
    }

    /// <summary>比较用的规整：小写、去掉括号里的驱动说明、去掉空白与标点。</summary>
    private static string Normalize(string raw)
    {
        var s = raw.ToLowerInvariant();
        var sb = new System.Text.StringBuilder(s.Length);
        var depth = 0;
        foreach (var c in s)
        {
            if (c == '(' || c == '（') { depth++; continue; }
            if ((c == ')' || c == '）') && depth > 0) { depth--; continue; }
            if (depth > 0) continue;
            if (char.IsWhiteSpace(c) || c == '-' || c == '_') continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static int EnsureBus()
    {
        var index = AudioServer.GetBusIndex(BusName);
        if (index < 0)
        {
            AudioServer.AddBus();
            index = AudioServer.BusCount - 1;
            AudioServer.SetBusName(index, BusName);
        }

        // 捕获总线静音并送到静音 sink，避免把麦克风播出去
        var sink = AudioServer.GetBusIndex(SinkBusName);
        if (sink < 0)
        {
            AudioServer.AddBus();
            sink = AudioServer.BusCount - 1;
            AudioServer.SetBusName(sink, SinkBusName);
        }
        // 静音 sink：麦克风默认不放出来听。AudioEffectCapture 在效果链上取数据，
        // 取的是音量衰减之前的那一段，所以静音不影响识别，只保证你听不到自己的声音。
        AudioServer.SetBusMute(sink, true);
        var monitor = VoiceCoreConfig.MonitorMic;
        AudioServer.SetBusVolumeDb(index, monitor ? 0f : -80f);
        AudioServer.SetBusMute(index, !monitor);
        if (!string.Equals(AudioServer.GetBusSend(index).ToString(), SinkBusName, StringComparison.Ordinal))
            AudioServer.SetBusSend(index, SinkBusName);

        Log.Info($"麦克风总线：capture={BusName} sink={SinkBusName} 回放={(monitor ? "开" : "关（默认，听不到自己）")}");

        return index;
    }

    /// <summary>配置里改了「回放麦克风」之后立刻生效，不用重进游戏。</summary>
    public static void ApplyMonitorSetting()
    {
        var index = AudioServer.GetBusIndex(BusName);
        if (index < 0) return;

        var monitor = VoiceCoreConfig.MonitorMic;
        AudioServer.SetBusVolumeDb(index, monitor ? 0f : -80f);
        AudioServer.SetBusMute(index, !monitor);
        Log.Info($"回放麦克风已{(monitor ? "打开" : "关闭")}");
    }

    private static AudioEffectCapture? GetOrCreateCapture(int busIndex)
    {
        var count = AudioServer.GetBusEffectCount(busIndex);
        for (var i = 0; i < count; i++)
        {
            if (AudioServer.GetBusEffect(busIndex, i) is AudioEffectCapture existing) return existing;
        }
        var capture = new AudioEffectCapture();
        AudioServer.AddBusEffect(busIndex, capture);
        return capture;
    }
}
