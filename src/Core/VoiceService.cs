using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Godot;
using VoiceCore.Ui;
using VoiceCore.Voice;

#pragma warning disable CA1416 // WASAPI 是 Windows 专有路径，其它平台不会走到

namespace VoiceCore;

/// <summary>
/// 运行期服务：持有麦克风与识别器，每帧驱动采集 → 重采样 → 识别 → 断句 → 派发。
/// 运行时加载的程序集没有 _Ready/_Process，所以生命周期全部手动驱动（SceneTree.ProcessFrame）。
/// </summary>
public partial class VoiceService : Node
{
    /// <summary>峰值衰减：只用来让「当前音量」读数自然回落，不影响逐句统计。</summary>
    private const float PeakDecay = 0.9f;

    /// <summary>每说满几句就把识别器整个重建一次（几毫秒的代价，换掉内部可能积的东西）。</summary>
    private const int RebuildEveryFinals = 15;

    private static VoiceService? _instance;

    private readonly short[] _pcmBuffer = new short[8192];
    private float[] _monoBuffer = Array.Empty<float>();

    private MicCapture? _mic;
    private WasapiCapture? _wasapi;
    private LinearPcm16Resampler? _wasapiResampler;
    private float[] _wasapiMono = Array.Empty<float>();
    private bool _usingWasapi;
    private volatile VoskAsr? _asr;
    private HashSet<string>? _vocab;
    private volatile bool _modelLoading;
    private string? _fatal;

    private float _peak;
    private float _noiseFloor = 0.004f;
    private double _lastLoudMs;
    private double _lastSpeechMs;
    private long _lastPartialSeq;

    /// <summary>最近一次成句的延迟（毫秒）：从「说完」到「拿到结果」。半截结果不更新它。</summary>
    private double _lastLagMs = -1;

    /// <summary>这次 RequestFinal 用的「说完」时刻；Final 被消费前 _lastLoudMs 已经被清空，不能靠它算延迟。</summary>
    private double _finalLagStartMs = -1;
    private double _lastDiagMs;
    private int _finalsSinceRebuild;
    private int _grammarVersion = -1;
    private int _wordCount;
    private bool _gated;
    private bool _noAudioWarned;

    // 逐句统计（峰值 / RMS / 时长），成句后清零。
    private float _uttPeak;
    private double _uttSq;
    private long _uttSamples;

    // 采集率实测校正
    private long _rateFrames;
    private double _rateStartedAt = -1;
    private int _rateCorrections;
    private bool _audioSeen;
    private bool _backlogWarned;

    // WASAPI 断流检测：首帧到达后若连续这么久没有新帧，就判定断流并回退/重建。
    private double _wasapiLastFrameMs = -1;
    private double _wasapiLastRebuildMs = -1;
    private double _captureStartedMs = -1;
    private int _wasapiRebuilds;
    private const double WasapiStallMs = 2500;
    private const double WasapiRebuildCooldownMs = 5000;

    private StatusHud? _hud;
    private double _hudAt;
    private double _keyToggleAt;

    /// <summary>总开关：关掉之后不采集、不识别、不派发。</summary>
    public bool Listening { get; set; } = true;

    /// <summary>麦克风测试窗开着时置 true：即使不在对局也继续采集、识别（调试用，不写配置）。</summary>
    public bool ProbeActive { get; set; }

    /// <summary>当前音量峰值（0..1）。</summary>
    public float Peak => _peak;

    public double LastLagMs => _lastLagMs;

    /// <summary>当前实际使用的采集后端（godot / wasapi）。</summary>
    public string Backend => _usingWasapi ? "wasapi" : "godot";

    /// <summary>麦克风与识别器都就绪。</summary>
    public bool IsReady => !_modelLoading && _asr?.Ready == true && _fatal == null;

    public string Status { get; private set; } = "启动中";

    public static void Attach()
    {
        if (_instance != null) return;

        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null)
        {
            Log.Error("无法获取 SceneTree");
            return;
        }

        var service = new VoiceService { Name = "VoiceCoreService" };
        tree.Root.AddChild(service);
        _instance = service;
        VoiceApi.Service = service;
        Log.Info($"服务已挂载到场景树 inside={service.IsInsideTree()}");

        service.Initialize();
        tree.ProcessFrame += service.Tick;
    }

    public void Initialize()
    {
        Log.Info("VoiceService.Initialize 开始");
        try
        {
            Listening = VoiceCoreConfig.ListenEnabled;
            if (VoiceCoreConfig.ShowStatus) EnsureHud();

            Pinyin.Preload();

            // 采集后端：WASAPI 是额外选项；打不开就回落引擎采集。
            if (VoiceCoreConfig.CaptureBackend == "wasapi")
            {
                if (TryStartWasapi(out var wasapiError))
                {
                    Log.Info($"采集后端：wasapi（{wasapiError}）");
                }
                else
                {
                    Log.Warn($"WASAPI 打不开：{wasapiError}；回落到 Godot 采集");
                }
            }

            if (!_usingWasapi)
            {
                if (!MicCapture.InputEnabled)
                {
                    if (OverrideCfg.TryEnableInput(out var message))
                    {
                        Status = "需要重启游戏";
                        Log.Warn($"引擎没开音频输入，已替玩家写 override.cfg：{message}（重启游戏后生效）");
                        Toast.Show("语音前置：已在 override.cfg 打开麦克风，重启游戏后生效", 6f, ToastColor.Cream);
                    }
                    else
                    {
                        Status = "麦克风被引擎关闭";
                        Log.Error($"麦克风输入没开，且写不进 override.cfg：{message}");
                    }
                    return;
                }

                _mic = new MicCapture(this);
                if (!_mic.TryStart(out var error))
                {
                    _fatal = error ?? "麦克风启动失败";
                    Status = "麦克风启动失败";
                    Log.Error(_fatal);
                    return;
                }
            }

            StartModelLoad();
            Status = "正在加载语音模型…";
        }
        catch (Exception ex)
        {
            _fatal = ex.ToString();
            Status = "初始化失败";
            Log.Error("初始化失败：" + ex);
        }
    }

    private bool TryStartWasapi(out string detail)
    {
        detail = "";
        try
        {
            var capture = new WasapiCapture();
            var result = capture.Start();
            if (!result.Ok)
            {
                detail = result.Describe();
                capture.Dispose();
                return false;
            }

            _wasapi = capture;
            _wasapiResampler = new LinearPcm16Resampler(Math.Max(4000, result.SampleRate), 16000);
            _usingWasapi = true;
            _wasapiLastFrameMs = -1;
            _captureStartedMs = (double)System.Environment.TickCount64;
            detail = result.Describe();
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// WASAPI 断流处理：先尝试重建一次 WASAPI（设备可能短暂失灵）；重建仍无帧或超过次数，
    /// 回落到 Godot 采集。冷却期内不重复重建，避免在设备彻底失效时反复折腾。
    /// </summary>
    private void RecoverWasapi(double nowMs, string why)
    {
        if (_wasapiLastRebuildMs > 0 && nowMs - _wasapiLastRebuildMs < WasapiRebuildCooldownMs) return;
        _wasapiLastRebuildMs = nowMs;

        if (_wasapiRebuilds < 1)
        {
            _wasapiRebuilds++;
            Log.Warn($"WASAPI 断流（{why}）：尝试重建采集…");
            try
            {
                var old = _wasapi;
                _wasapi = null;
                _wasapiResampler = null;
                old?.Dispose();
                if (TryStartWasapi(out var detail))
                {
                    _wasapiLastFrameMs = nowMs;
                    Flush("WASAPI 重建");
                    Log.Info($"WASAPI 重建成功：{detail}");
                    return;
                }
                Log.Warn($"WASAPI 重建失败：{detail}；改为回落 Godot");
            }
            catch (Exception ex)
            {
                Log.Warn($"WASAPI 重建异常：{ex.Message}；改为回落 Godot");
            }
        }

        FallbackToEngine(why);
    }

    private void FallbackToEngine(string why)    {
        Log.Warn($"WASAPI 采集中断：{why}；回落到 Godot 采集（需要重启游戏才能回到 WASAPI）");
        try { _wasapi?.Dispose(); } catch { }
        _wasapi = null;
        _wasapiResampler = null;
        _usingWasapi = false;
        try
        {
            if (!MicCapture.InputEnabled)
            {
                _fatal = "WASAPI 中断，且引擎音频输入未开；请重启游戏或重新选择采集后端";
                Status = "麦克风不可用";
                return;
            }
            _mic = new MicCapture(this);
            if (!_mic.TryStart(out var error))
            {
                _fatal = error ?? "回落引擎采集失败";
                Status = "麦克风不可用";
                Log.Error(_fatal);
                return;
            }
            Flush("WASAPI 回落");
            Log.Info($"已回落到 Godot 采集（设备 {MicCapture.CurrentDevice}）");
        }
        catch (Exception ex)
        {
            _fatal = "回落引擎采集异常：" + ex.Message;
            Status = "麦克风不可用";
            Log.Error(_fatal);
        }
    }

    // ── 模型加载 ────────────────────────────────────────────

    private void StartModelLoad()
    {
        _modelLoading = true;

        var thread = new Thread(() =>
        {
            try
            {
                var dir = ResolveModelDir();
                if (!Directory.Exists(dir))
                    throw new DirectoryNotFoundException("模型目录不存在：" + dir);

                var safe = ModelPathGuard.EnsureAscii(dir);
                _vocab = VoskAsr.LoadVocabulary(safe, out _);

                var asr = new VoskAsr();
                var grammar = GrammarRegistry.BuildGrammar(_vocab);
                asr.Load(safe, grammar);

                _asr = asr;
                _grammarVersion = GrammarRegistry.Version;
                _wordCount = GrammarRegistry.AllWords().Count;
                Status = "在听";
                Log.Info($"语音模型就绪（{(grammar == null ? "自由识别" : "语法模式")}，词 {_wordCount} 个）");
            }
            catch (Exception ex)
            {
                _fatal = "语音模型加载失败：" + ex.Message;
                Status = "模型加载失败";
                Log.Error(_fatal + "\n" + ex);
            }
            finally
            {
                _modelLoading = false;
            }
        })
        {
            IsBackground = true,
            Name = "VoiceCoreModelLoad"
        };
        thread.Start();
    }

    private static string ResolveModelDir()
    {
        var configured = VoiceCoreConfig.ModelDir;
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.IsPathRooted(configured) ? configured : Path.Combine(ModEntry.ModDirectory, configured);

        return Path.Combine(ModEntry.ModDirectory, "models", "vosk-model-small-cn-0.22");
    }

    // ── 每帧 ────────────────────────────────────────────────

    public void Tick()
    {
        HandleKeys();
        UpdateHud();

        if (_fatal != null) return;
        if (_modelLoading) return;

        var gate = (Listening && (VoiceCoreConfig.ListenOutsideRun || RunGate.Active)) || ProbeActive;
        if (!gate)
        {
            if (_gated)
            {
                Flush("离开对局");
                _gated = false;
            }
            return;
        }
        _gated = true;

        if (GrammarRegistry.Version != _grammarVersion) ApplyGrammar();

        if (_usingWasapi) TickCaptureWasapi();
        else TickCapture();
        TickRecognition();
    }

    private void ApplyGrammar()
    {
        var asr = _asr;
        if (asr == null || !asr.Ready) return;

        _grammarVersion = GrammarRegistry.Version;
        var words = GrammarRegistry.AllWords();
        _wordCount = words.Count;

        if (words.Count == 0)
        {
            asr.SetGrammar(null);
            Status = "在听（没有登记词，自由识别）";
            Log.Info("没有登记识别词，识别器切自由模式");
            return;
        }

        var grammar = GrammarRegistry.BuildGrammar(_vocab);
        if (grammar == null)
        {
            asr.SetGrammar(null);
            Log.Warn("词表拼不出语法（模型没有词表？），退回自由识别");
            return;
        }

        asr.SetGrammar(grammar);
        Log.Info($"识别语法已更新：{words.Count} 个词");
    }

    /// <summary>
    /// WASAPI 后端的每帧采集：取走已下混的单声道 → 音量/静音判定 → 重采样到 16k → 喂识别队列。
    /// WASAPI 报的率就是设备原生率，不做帧重复判定与采集率校正。
    /// </summary>
    private void TickCaptureWasapi()
    {
        var capture = _wasapi;
        var resampler = _wasapiResampler;
        if (capture == null || resampler == null) return;

        if (capture.Failed)
        {
            FallbackToEngine(capture.LastError);
            return;
        }

        if (_wasapiMono.Length < 8192) _wasapiMono = new float[8192];
        var count = capture.Read(_wasapiMono);
        var nowMs = (double)System.Environment.TickCount64;
        if (count <= 0)
        {
            // 正常空读：WASAPI 10ms 一包，主线程偶尔读空不算断流；
            // 只有「拿到过帧之后」持续无帧才处理；从未拿到帧则按 6 秒启动超时提示一次。
            if (_wasapiLastFrameMs > 0)
            {
                if (nowMs - _wasapiLastFrameMs >= WasapiStallMs)
                    RecoverWasapi(nowMs, $"连续 {nowMs - _wasapiLastFrameMs:0}ms 没有读到音频帧（缓冲 {capture.Available}）");
            }
            else if (nowMs - _captureStartedMs >= 6000 && !_noAudioWarned)
            {
                _noAudioWarned = true;
                Log.Warn($"WASAPI 启动后 6 秒内没有读到任何音频帧（设备被独占 / 驱动没开 / 系统里选错了输入设备）");
            }
            return;
        }

        _wasapiLastFrameMs = nowMs;
        _noAudioWarned = false;

        if (!_audioSeen)
        {
            _audioSeen = true;
            Log.Info($"已收到麦克风音频帧（WASAPI 首帧 {count}）");
        }

        var peak = 0f;
        for (var i = 0; i < count; i++)
        {
            var abs = MathF.Abs(_wasapiMono[i]);
            if (abs > peak) peak = abs;
        }

        _peak = MathF.Max(peak, _peak * PeakDecay);
        if (peak > _uttPeak) _uttPeak = peak;

        if (peak < _noiseFloor * 1.7f) _noiseFloor = _noiseFloor * 0.995f + peak * 0.005f;
        var loudAt = MathF.Max(0.004f, _noiseFloor * 1.6f);
        if (peak > loudAt)
        {
            var heardAt = Time.GetTicksMsec();
            _lastLoudMs = heardAt;
            _lastSpeechMs = heardAt;
        }

        var span = new ReadOnlySpan<float>(_wasapiMono, 0, count);
        resampler.AddSamples(span);
        while (true)
        {
            var n = resampler.ReadSamples(_pcmBuffer);
            if (n <= 0) break;
            _asr?.Enqueue(_pcmBuffer, n);
            AccumulateUtterance(_pcmBuffer, n);
        }

        MaybeFinalizeOnSilence();
        DiagnoseAudio(capture.Available);
    }

    private void TickCapture()
    {
        var mic = _mic;
        if (mic?.Capture == null) return;

        var available = mic.Capture.GetFramesAvailable();
        if (available <= 0)
        {
            WarnIfNoAudio();
            return;
        }

        // 积压保护：缓冲里堆超过「采集率的一半秒」的旧数据，说明这一帧没跟上。
        // 旧数据留着只会让识别越来越滞后，从头部丢掉，只留最新的一小段。
        var mixRate = Math.Max(8000, mic.Resampler.SourceRate);
        if (available > mixRate / 2)
        {
            var drop = available - mixRate / 8;
            mic.Capture.GetBuffer(drop);
            _rateFrames += drop;
            if (!_backlogWarned)
            {
                _backlogWarned = true;
                Log.Warn($"音频积压 {available} 帧（>{mixRate / 2}），丢弃最旧的 {drop} 帧；后续同类情况不再逐条记");
            }
            available = mic.Capture.GetFramesAvailable();
            if (available <= 0) return;
        }

        if (!_audioSeen)
        {
            _audioSeen = true;
            Log.Info($"已收到麦克风音频帧（首帧 {available}）——静音回放不影响采集");
        }

        // 一帧里把缓冲读干净（最多 12 次 ≈ 1 秒），低帧率时光读 4096 帧会越欠越多。
        for (var pass = 0; pass < 12; pass++)
        {
            available = mic.Capture.GetFramesAvailable();
            if (available <= 0) break;

            var frames = Math.Min(available, 4096);
            var data = mic.Capture.GetBuffer(frames);
            if (data.Length == 0) break;

            if (_monoBuffer.Length < data.Length) _monoBuffer = new float[data.Length];
            var peak = 0f;
            for (var i = 0; i < data.Length; i++)
            {
                var mono = (data[i].X + data[i].Y) * 0.5f;
                _monoBuffer[i] = mono;
                var abs = MathF.Abs(mono);
                if (abs > peak) peak = abs;
            }

            _peak = MathF.Max(peak, _peak * PeakDecay);
            if (peak > _uttPeak) _uttPeak = peak;

            // 说话判定：底噪只跟着明显比它小的声音走，阈值压到 1.6 倍并保留绝对下限。
            if (peak < _noiseFloor * 1.7f) _noiseFloor = _noiseFloor * 0.995f + peak * 0.005f;
            var loudAt = MathF.Max(0.004f, _noiseFloor * 1.6f);
            if (peak > loudAt)
            {
                var heardAt = Time.GetTicksMsec();
                _lastLoudMs = heardAt;
                _lastSpeechMs = heardAt;
            }

            var span = new ReadOnlySpan<float>(_monoBuffer, 0, data.Length);
            var repeat = mic.DetectFrameRepeat(span);
            if (repeat != null)
            {
                Log.Warn(repeat);
                // 抽取生效后进入重采样器的帧率低了 d 倍：源率同步改掉，否则实测速率会突然变成 1/d。
                mic.SetSourceRate(Math.Max(4000, mic.Resampler.SourceRate / mic.SourceDecimation));
                _rateFrames = 0;
                _rateStartedAt = -1;
            }

            var feed = mic.SourceDecimation > 1 ? mic.Preprocess(span) : span;
            _rateFrames += feed.Length;
            mic.Resampler.AddSamples(feed);

            while (true)
            {
                var count = mic.Resampler.ReadSamples(_pcmBuffer);
                if (count <= 0) break;
                _asr?.Enqueue(_pcmBuffer, count);
                AccumulateUtterance(_pcmBuffer, count);
            }
        }

        MaybeCalibrateRate(mic);
        MaybeFinalizeOnSilence();
        DiagnoseAudio(mic.Capture.GetFramesAvailable());
    }

    /// <summary>每秒量一次实际采集率，比例对不上就地校正（否则送进 Vosk 的是变速音频）。</summary>
    private void MaybeCalibrateRate(MicCapture mic)
    {
        if (!VoiceCoreConfig.MicRateAuto) return;

        var now = Time.GetTicksMsec();
        if (_rateStartedAt < 0)
        {
            _rateStartedAt = now;
            _rateFrames = 0;
            return;
        }

        var elapsed = now - _rateStartedAt;
        if (elapsed < 2000) return;

        var fps = _rateFrames * 1000.0 / elapsed;
        _rateStartedAt = now;
        _rateFrames = 0;

        if (fps < 4000 || _rateCorrections >= 3) return;
        var claimed = mic.Resampler.SourceRate;
        if (Math.Abs(fps - claimed) <= Math.Max(600, claimed * 0.15)) return;

        _rateCorrections++;
        var message = mic.Calibrate(fps);
        if (message != null) Log.Warn(message);
    }

    /// <summary>
    /// 自己盯静音：安静够久就把这句结掉。Vosk 自己的 endpoint 规则要 1 秒（连续语音要 2 秒），
    /// 背景一直有动静时永远等不到 —— 那才是「说完好几秒才出字」的来源。
    /// </summary>
    private void MaybeFinalizeOnSilence()
    {
        var asr = _asr;
        if (asr == null || !asr.Ready) return;

        // 「还在出字」的心跳：不管谁去消费半截结果，这里都能看到序号变化。
        var seq = asr.PartialSeq;
        if (seq != _lastPartialSeq)
        {
            _lastPartialSeq = seq;
            _lastSpeechMs = Time.GetTicksMsec();
        }

        // 第二道闸：这一句挂太久就强行结掉，否则识别状态越拖越长、越玩越迟钝。
        if (asr.PendingSeconds >= VoiceCoreConfig.MaxUtteranceSeconds)
        {
            _finalLagStartMs = Math.Max(_lastLoudMs, _lastSpeechMs);
            asr.RequestFinal();
            _lastLoudMs = 0;
            _lastSpeechMs = 0;
            Log.Info($"这一句挂了 {asr.PendingSeconds:0.0}s，强制结句");
            return;
        }

        var lastActivity = Math.Max(_lastLoudMs, _lastSpeechMs);
        if (lastActivity <= 0) return;

        var now = Time.GetTicksMsec();
        var quietFor = (int)(now - lastActivity);
        if (quietFor < VoiceCoreConfig.SilenceFinalMs) return;
        if (!asr.HasUtterance) return;
        if (asr.PendingSeconds < 0.25) return;

        _finalLagStartMs = lastActivity;
        asr.RequestFinal();
        _lastLoudMs = 0;
        _lastSpeechMs = 0;
        Log.Info($"静音 {VoiceCoreConfig.SilenceFinalMs}ms，主动结句（安静 {quietFor}ms，本句 {asr.PendingSeconds:0.0}s）");
    }

    private void TickRecognition()
    {
        var asr = _asr;
        if (asr == null) return;

        while (asr.TryTakePartial(out var partial))
        {
            if (string.IsNullOrWhiteSpace(partial)) continue;
            _lastSpeechMs = Time.GetTicksMsec();
            VoiceApi.RaiseUtterance(MakeUtterance(partial, false, -1));
        }

        var finals = 0;
        while (asr.TryTake(out var text))
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            finals++;

            var lagStart = _finalLagStartMs > 0 ? _finalLagStartMs : _lastLoudMs;
            var lag = lagStart > 0 ? Time.GetTicksMsec() - lagStart : -1;
            Log.Info($"听到：{text}" + (lag >= 0 ? $"（说完到成句约 {lag:0}ms）" : ""));

            // 先派发再清管道：成句要带着这一句的音量统计出去。
            if (lag >= 0) _lastLagMs = lag;
            VoiceApi.RaiseUtterance(MakeUtterance(text, true, lag));
        }

        if (finals == 0) return;

        _finalLagStartMs = -1;
        Flush(null);

        _finalsSinceRebuild += finals;
        if (_finalsSinceRebuild >= RebuildEveryFinals)
        {
            _finalsSinceRebuild = 0;
            asr.RebuildRecognizer();
        }
    }

    private VoiceUtterance MakeUtterance(string raw, bool isFinal, double lagMs)
    {
        var seconds = _uttSamples / 16000.0;
        var rms = _uttSamples > 0 ? (float)Math.Sqrt(_uttSq / _uttSamples) : 0f;
        // SpeakEndMs：成句 = 语音结束时刻（由 LagMs 反推），半截 = 读取结果时的时间。
        long speakEnd = 0;
        if (isFinal && lagMs >= 0) speakEnd = System.Environment.TickCount64 - (long)Math.Round(lagMs);
        else if (!isFinal) speakEnd = System.Environment.TickCount64;
        return new VoiceUtterance(raw, TextNormalize.Clean(raw), isFinal, _uttPeak, rms, seconds, lagMs, speakEnd);
    }

    private void AccumulateUtterance(short[] pcm, int count)
    {
        _uttSamples += count;
        for (var i = 0; i < count; i++)
        {
            var x = pcm[i] / 32768f;
            _uttSq += x * x;
        }
    }

    /// <summary>丢掉管道里所有「不是现在说的」音频与残留结果。</summary>
    public void Flush(string? why)
    {
        _mic?.Capture?.ClearBuffer();
        _mic?.Resampler.Clear();
        _wasapi?.Clear();
        _wasapiResampler?.Clear();
        _asr?.ResetPending();

        _peak = 0f;
        _lastLoudMs = 0;
        _lastSpeechMs = 0;
        _lastPartialSeq = _asr?.PartialSeq ?? 0;
        _finalLagStartMs = -1;

        _uttPeak = 0f;
        _uttSq = 0;
        _uttSamples = 0;

        if (why != null) Log.Info($"{why}：音频与识别缓存已清空");
    }

    private void WarnIfNoAudio()
    {
        if (_noAudioWarned) return;
        _noAudioWarned = true;
        Log.Warn($"连续 6 秒没收到麦克风音频帧：设备被独占 / 驱动没开 / 系统里选错了输入设备（当前 {MicCapture.CurrentDevice}）");
    }

    private void DiagnoseAudio(int available)
    {
        var now = Time.GetTicksMsec();
        if (now - _lastDiagMs < 10000) return;
        _lastDiagMs = now;

        var loudAt = MathF.Max(0.004f, _noiseFloor * 1.6f);
        Log.Info($"麦克风诊断：缓冲 {available} 帧 队列 {_asr?.QueuedChunks ?? -1} 块 " +
                 $"峰值 {_peak:0.000} 底噪 {_noiseFloor:0.000} 阈值 {loudAt:0.000} 本句 {_asr?.PendingSeconds ?? 0:0.0}s");
    }

    // ── 界面 ────────────────────────────────────────────────

    private void HandleKeys()
    {
        var now = Time.GetTicksMsec() / 1000.0;
        if (now - _keyToggleAt < 0.4) return;

        // Ctrl+Alt+0：临时开关左下角状态字（不改配置文件）。
        var down = Input.IsPhysicalKeyPressed(Key.Key0)
                   && Input.IsPhysicalKeyPressed(Key.Ctrl)
                   && Input.IsPhysicalKeyPressed(Key.Alt);
        if (!down) return;

        _keyToggleAt = now;
        ToggleHud();
    }

    private void ToggleHud()
    {
        VoiceCoreConfig.ShowStatus = !VoiceCoreConfig.ShowStatus;
        if (VoiceCoreConfig.ShowStatus) EnsureHud();
        else if (_hud != null && GodotObject.IsInstanceValid(_hud)) _hud.Visible = false;
        Log.Info($"状态字：{(VoiceCoreConfig.ShowStatus ? "显示" : "隐藏")}");
    }

    private void EnsureHud()
    {
        if (_hud != null && GodotObject.IsInstanceValid(_hud))
        {
            _hud.Visible = true;
            return;
        }

        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null) return;

        _hud = new StatusHud();
        tree.Root.AddChild(_hud);
        _hud.Build();
    }

    private void UpdateHud()
    {
        if (_hud == null || !GodotObject.IsInstanceValid(_hud) || !_hud.Visible) return;

        var now = Time.GetTicksMsec();
        if (now - _hudAt < 250) return;
        _hudAt = now;

        var state = _fatal != null ? "出错"
            : _modelLoading ? "加载模型"
            : !Listening ? "已关闭"
            : _asr?.Ready == true ? "在听"
            : "未就绪";

        _hud.SetText($"语音前置 {VoiceApi.Version} · {state} · 峰值 {_peak:0.00} · 词 {_wordCount} · {Backend}");
    }
}
