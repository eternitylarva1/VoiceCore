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
    private const int RebuildEveryFinals = RecognitionPolicy.RebuildEveryFinals;

    private static VoiceService? _instance;

    private readonly short[] _pcmBuffer = new short[RecognitionPolicy.PcmBatchSamples];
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
    private float _noiseFloor = RecognitionPolicy.InitialNoise;
    private long _lastLoudMs;
    private long _lastSpeechMs;
    private long _lastPartialSeq;
    private long _engineLastFrameMs;

    private void FeedAudio(ReadOnlySpan<float> raw, ReadOnlySpan<float> feed,
        LinearPcm16Resampler resampler, int rawRate, int buffered)
    {
        var peak = 0f;
        foreach (var x in raw) peak = MathF.Max(peak, MathF.Abs(x));
        _peak = MathF.Max(peak, _peak * PeakDecay);
        var threshold = RecognitionPolicy.UpdateThreshold(peak, ref _noiseFloor);
        var now = System.Environment.TickCount64;
        rawRate = Math.Max(1, rawRate);
        var packetEnd = now - buffered * 1000L / rawRate;
        var length = raw.Length;
        long SampleAt(int i) => packetEnd - (length - i - 1) * 1000L / rawRate;
        long packetOnset = 0, packetLoud = 0;
        if (peak > threshold)
        {
            for (int i = 0; i < length; ++i)
                if (MathF.Abs(raw[i]) > threshold) { packetOnset = SampleAt(i); break; }
            for (int i = length - 1; i >= 0; --i)
                if (MathF.Abs(raw[i]) > threshold) { packetLoud = SampleAt(i); break; }
            _lastLoudMs = Math.Max(_lastLoudMs, packetLoud);
        }
        resampler.AddSamples(feed);
        while (true)
        {
            var n = resampler.ReadSamples(_pcmBuffer);
            if (n <= 0) break;
            _asr?.Enqueue(_pcmBuffer, n, new VoskAsr.Timing(packetOnset, packetEnd, packetLoud, peak, 0, 0));
        }
    }

    /// <summary>最近一次成句的延迟（毫秒）：从「说完」到「拿到结果」。半截结果不更新它。</summary>
    private double _lastLagMs = -1;

    private double _lastDiagMs;
    private int _finalsSinceRebuild;
    private int _grammarVersion = -1;
    private int _wordCount;
    private bool _gated;
    private bool _noAudioWarned;

    // 采集率实测校正
    private long _rateFrames;
    private double _rateStartedAt = -1;
    private long _rateDropped;
    private bool _rateLogged;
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

            // 采集后端：与 VoiceWish 一致，默认使用 WASAPI；打不开就回落引擎采集。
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
                var version = GrammarRegistry.Version;
                var grammar = GrammarRegistry.BuildGrammar(_vocab);
                asr.Load(safe, grammar);

                _grammarVersion = version;
                _asr = asr;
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
        if (!_gated)
        {
            Flush("恢复监听");
            _captureStartedMs = _engineLastFrameMs = System.Environment.TickCount64;
            _wasapiLastFrameMs = 0;
            _noAudioWarned = false;
        }
        _gated = true;

        if (GrammarRegistry.Version != _grammarVersion) ApplyGrammar();

        TickRecognition(); // Consume completed results before pulling more input.
        if (_usingWasapi) TickCaptureWasapi();
        else TickCapture();
        TickRecognition();
        MaybeFinalizeOnSilence(); // Also when no audio frame is available.
    }

    private void ApplyGrammar()
    {
        var asr = _asr;
        if (asr == null || !asr.Ready) return;

        _grammarVersion = GrammarRegistry.Version;
        ClearCaptureAndStats(resetSearch: true);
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

        if (_wasapiMono.Length == 0) _wasapiMono = new float[RecognitionPolicy.PcmBatchSamples];
        var dropped = capture.TrimBacklog();
        if (dropped > 0) ResetAfterBacklog(dropped, "WASAPI", resampler);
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
                RecoverWasapi(nowMs, "启动后 6 秒没有音频帧");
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

        var samples = _wasapiMono.AsSpan(0, count);
        FeedAudio(samples, samples, resampler, capture.SampleRate, capture.Available);
        DiagnoseAudio(capture.Available);
    }

    private readonly List<float> _searchBuffer = new();
    private double _searchStartedAt = -1;
    private int _searchState; // 0 未开始 / 1 收集中 / 2 解码中 / 3 结束
    private int _searchCap = 16000;
    private int _searchMeasuredFps;
    private RateSearchRun? _searchRun;
    private sealed class RateSearchRun
    {
        public volatile bool Done;
        public int Factor = 1;
        public string Summary = "";
    }
    private bool? _autoRateApplied;
    private bool _ratePinnedBySearch;

    private void CollectForRateSearch(int count)
    {
        if (count <= 0 || _searchBuffer.Count >= _searchCap) return;
        if (_searchCap <= 0) _searchCap = 16000;
        for (var i = 0; i < count && _searchBuffer.Count < _searchCap; i++) _searchBuffer.Add(_monoBuffer[i]);
    }

    /// <summary>
    ///     启动后攒约 2 秒语音，对 1/2/4/8/13 倍慢放各跑一遍临时解码，取「成词数 + 置信度」最高者，
    ///     把重采样源率定成「实测帧率 ÷ 倍速」。解码放后台线程，别在采集帧里卡住音频。
    ///     一个词都解不出来就什么都不改，沿用实测采集率校正那套。
    /// </summary>
    private void TickRateSearch(MicCapture mic)
    {
        if (!VoiceCoreConfig.MicRateAuto || _searchState == 3 || DisplayServer.GetName() == "headless" || AudioServer.GetDriverName() == "Dummy") return;

        if (_searchState == 0)
        {
            if (_asr?.Ready != true) return;
            var now = Time.GetTicksMsec() / 1000.0;
            if (_searchStartedAt < 0) _searchStartedAt = now;
            // 等一句人说话再开始攒：全是静音的话五个候选都是 0 词，白跑一趟。
            // 最多等 60 秒（一直没声音就随它去，反正后面还有实测采集率校正兜底）。
            if (_peak < 0.02f && now - _searchStartedAt < 60) return;

            _searchState = 1;
            _searchBuffer.Clear();
            _searchStartedAt = now;
            _searchCap = 2 * 768000 + MicCapture.InputMixRate;
            Log.Info("倍速搜索：开始攒 2 秒语音");
            return;
        }

        if (_searchState == 1)
        {
            var elapsed = Time.GetTicksMsec() / 1000.0 - _searchStartedAt;
            if (elapsed < 2.0) return;
            if (_searchBuffer.Count < 8000)
            {
                if (elapsed < 10.0) return; // 还是一片静音，再等等
                _searchState = 3;
                Log.Warn("倍速搜索：10 秒还没攒到音频（麦克风没声音？），跳过，沿用实测采集率校正");
                return;
            }

            if (_searchBuffer.Count >= _searchCap)
            {
                _searchState = 3;
                _searchBuffer.Clear();
                Log.Warn("倍速搜索样本已截断，跳过有偏的速率估计，沿用实测采集率校正");
                return;
            }
            _searchMeasuredFps = (int)Math.Round(_searchBuffer.Count / elapsed);
            var samples = _searchBuffer.ToArray();
            _searchBuffer.Clear();
            _searchState = 2;
            StartRateSearchDecode(samples, _searchMeasuredFps);
            return;
        }

        if (_searchState != 2 || _searchRun is not { Done: true } run) return;

        _searchState = 3;
        var factor = run.Factor;
        if (factor > 1)
        {
            var rate = RateSearch.SourceRateFor(_searchMeasuredFps, factor);
            _ratePinnedBySearch = true;
            // 比例已经由搜索定死：关掉帧重复抽帧与自动校正，免得两套机制各改一次。
            mic.LockRateFromSearch();
            mic.SetSourceRate(rate);
            Flush("原版采集率校正");
            Log.Info($"{run.Summary}（重采样源率 {rate} Hz，本次会话不再自动校正）");
        }
        else
        {
            Log.Info(run.Summary);
        }
    }

    private void StartRateSearchDecode(float[] samples, int measuredFps)
    {
        var run = new RateSearchRun();
        _searchRun = run;
        var thread = new Thread(() =>
        {
            try
            {
                var words = new int[RateSearch.Factors.Length];
                var confidence = new double[RateSearch.Factors.Length];

                for (var i = 0; i < RateSearch.Factors.Length; i++)
                {
                    if (measuredFps / RateSearch.Factors[i] < 4000) break;
                    var rate = RateSearch.SourceRateFor(measuredFps, RateSearch.Factors[i]);
                    // 每档按「这段音频慢放后有多长」精确开缓冲，别为最慢那档一次性开个大数组。
                    var capacity = (int)Math.Min(int.MaxValue / 2, (long)samples.Length * 16000 / rate + 1024);
                    var buffer = new short[Math.Max(1024, capacity)];
                    var count = RateSearch.FillPcm(samples, samples.Length, rate, buffer);
                    var decoded = _asr?.DecodeOnce(buffer, count) ?? DecodeResult.Empty;
                    words[i] = RateSearch.CountWords(decoded.Text.Replace("[unk]", ""));
                    confidence[i] = decoded.Confidence;
                }

                var chosen = RateSearch.Choose(words, confidence);
                run.Summary = RateSearch.Format(words, chosen);
                run.Factor = chosen;
            }
            catch (Exception ex)
            {
                run.Summary = "倍速搜索：解码失败（" + ex.Message + "），沿用现有逻辑";
                run.Factor = 1;
            }
            finally
            {
                run.Done = true;
            }
        })
        {
            IsBackground = true,
            Name = "VoiceCoreRateSearch"
        };
        thread.Start();
    }

    private void TickCapture()
    {
        var mic = _mic;
        if (mic?.Capture == null) return;

        if (_autoRateApplied != VoiceCoreConfig.MicRateAuto)
        {
            _autoRateApplied = VoiceCoreConfig.MicRateAuto;
            _ratePinnedBySearch = false;
            _searchRun = null; // A previous background search cannot reapply a discarded rate.
            AbortRateCollection();
            _searchState = 0;
            _searchStartedAt = -1;
            mic.ResetRateMode(VoiceCoreConfig.MicRateAuto ? MicCapture.InputMixRate : MicCapture.OutputMixRate);
            Flush("Godot 采集率模式已切换");
        }
        var available = mic.Capture.GetFramesAvailable();
        if (available <= 0)
        {
            if (System.Environment.TickCount64 - _engineLastFrameMs >= 6000) WarnIfNoAudio();
            return;
        }
        _engineLastFrameMs = System.Environment.TickCount64;
        _noAudioWarned = false;

        var mixRate = Math.Max(8000, mic.Resampler.SourceRate * mic.SourceDecimation);
        if (_ratePinnedBySearch) mixRate = Math.Max(mixRate, _searchMeasuredFps);
        var drop = RecognitionPolicy.BacklogDrop(available, mixRate);
        if (drop > 0)
        {
            var dropped = mic.Capture.GetBuffer(drop).Length;
            _rateDropped += dropped / mic.SourceDecimation;
            ResetAfterBacklog(dropped, "Godot", mic.Resampler);
            available = mic.Capture.GetFramesAvailable();
            if (available <= 0) return;
        }

        if (!_audioSeen)
        {
            _audioSeen = true;
            Log.Info($"已收到麦克风音频帧（首帧 {available}）——静音回放不影响采集");
        }

        // 一帧里把缓冲读干净（最多 12 次 ≈ 1 秒），低帧率时光读 4096 帧会越欠越多。
        for (var pass = 0; pass < RecognitionPolicy.EngineMaxPasses; pass++)
        {
            available = mic.Capture.GetFramesAvailable();
            if (available <= 0) break;

            var frames = Math.Min(available, RecognitionPolicy.EngineBatchFrames);
            var data = mic.Capture.GetBuffer(frames);
            if (data.Length == 0) break;

            if (_monoBuffer.Length < data.Length) _monoBuffer = new float[data.Length];
            for (var i = 0; i < data.Length; i++)
                _monoBuffer[i] = (data[i].X + data[i].Y) * 0.5f;
            var span = new ReadOnlySpan<float>(_monoBuffer, 0, data.Length);
            var previousDecimation = mic.SourceDecimation;
            var repeat = VoiceCoreConfig.MicRateAuto ? mic.DetectFrameRepeat(span) : null;
            if (repeat != null)
            {
                Log.Warn(repeat);
                // 抽取生效后进入重采样器的帧率低了 d 倍：源率同步改掉，否则实测速率会突然变成 1/d。
                mic.SetSourceRate(Math.Max(4000, mic.Resampler.SourceRate * previousDecimation / mic.SourceDecimation));
                _asr?.ResetPending();
                ResetUtteranceStats();
                _rateFrames = _rateDropped = 0;
                _rateStartedAt = -1;
            }

            var feed = mic.SourceDecimation > 1 ? mic.Preprocess(span) : span;
            if (_searchState == 1) CollectForRateSearch(data.Length);
            _rateFrames += feed.Length;
            FeedAudio(span, feed, mic.Resampler, mixRate, mic.Capture.GetFramesAvailable());
        }
        TickRateSearch(mic);
        if (!_ratePinnedBySearch) MaybeCalibrateRate(mic);
        DiagnoseAudio(mic.Capture.GetFramesAvailable());
    }

    private void ResetAfterBacklog(int dropped, string backend, LinearPcm16Resampler resampler)
    {
        if (dropped <= 0) return;
        resampler.Clear();
        _asr?.ResetPending();
        ResetUtteranceStats();
        AbortRateCollection();
        if (_backlogWarned) return;
        _backlogWarned = true;
        Log.Warn($"{backend} 音频积压：丢弃最旧 {dropped} 帧，重置断点前的识别状态");
    }

    private void MaybeCalibrateRate(MicCapture mic)
    {
        if (!VoiceCoreConfig.MicRateAuto || DisplayServer.GetName() == "headless" || AudioServer.GetDriverName() == "Dummy") return;
        var now = System.Environment.TickCount64;
        if (_rateStartedAt < 0)
        {
            _rateStartedAt = now;
            _rateFrames = _rateDropped = 0;
            return;
        }
        var elapsed = (now - _rateStartedAt) / 1000.0;
        if (elapsed < 2.0) return;
        var kept = _rateFrames;
        var dropped = _rateDropped;
        _rateFrames = _rateDropped = 0;
        _rateStartedAt = now;
        var rate = RecognitionPolicy.MeasuredRate(kept, dropped, elapsed);
        if (rate is not { } measured)
        {
            if (!_rateLogged && dropped > kept)
            {
                _rateLogged = true;
                Log.Warn($"Godot 采集率测量不可信：保留 {kept} 帧，丢弃 {dropped} 帧，本窗口不校正");
            }
            return;
        }
        var message = mic.Calibrate(measured);
        if (message != null)
        {
            Flush("Godot 实测采集率变化");
            Log.Warn(message);
        }
        if (_rateLogged && message == null) return;
        _rateLogged = true;
        Log.Info($"采集率：输入标称 {MicCapture.InputMixRate} Hz，实测 {measured:0} 帧/秒，" +
                 $"抽帧 {mic.SourceDecimation}:1，重采样源率 {mic.Resampler.SourceRate} Hz");
    }

    /// <summary>
    /// 自己盯静音：安静够久就把这句结掉。Vosk 自己的 endpoint 规则要 1 秒（连续语音要 2 秒），
    /// 背景一直有动静时永远等不到 —— 那才是「说完好几秒才出字」的来源。
    /// </summary>
    private void MaybeFinalizeOnSilence()
    {
        var asr = _asr;
        if (asr == null || !asr.Ready) return;
        var now = System.Environment.TickCount64;
        var seq = asr.PartialSeq;
        if (seq != _lastPartialSeq)
        {
            _lastPartialSeq = seq;
            _lastSpeechMs = now;
        }
        var activity = Math.Max(_lastLoudMs, _lastSpeechMs);
        var pending = asr.PendingSeconds;
        var reason = RecognitionPolicy.DecideEnd(now, activity, pending,
            VoiceCoreConfig.SilenceFinalMs, VoiceCoreConfig.MaxUtteranceSeconds);
        if (reason == RecognitionPolicy.EndReason.None || !asr.RequestFinal()) return;
        Log.Info($"主动结句：{reason}，本句 {pending:0.00}s，活动后 {(activity > 0 ? now - activity : -1)}ms，队列 {asr.QueuedChunks} 块");
    }

    private void TickRecognition()
    {
        var asr = _asr;
        if (asr == null) return;
        while (asr.TryTakeOrdered(out var result))
        {
            var final = result.IsFinal;
            var text = result.Text;
            var timing = result.Timing;
            if (!string.IsNullOrWhiteSpace(text))
            {
                var end = final ? timing.LoudMs : timing.EndMs;
                var lag = final && end > 0 ? (double)Math.Max(0, result.ProducedAtMs - end) : -1;
                if (final)
                {
                    if (lag >= 0) _lastLagMs = lag;
                    Log.Info($"听到：{text}（说完到解码 {lag:0}ms，派发等待 {System.Environment.TickCount64 - result.ProducedAtMs}ms）");
                }
                VoiceApi.RaiseUtterance(new VoiceUtterance(text, TextNormalize.Clean(text), final,
                    timing.Peak, timing.Rms, timing.Seconds, lag, end) { SpeakStartMs = timing.StartMs });
            }
            if (!final) continue;
            if (string.IsNullOrWhiteSpace(text))
            {
                // Vosk can end a span of silence while audio for the next phrase is already queued.
                // Do not flush that queued audio just for an empty endpoint.
                continue;
            }
            ClearCaptureAndStats(resetSearch: false);
            if (++_finalsSinceRebuild >= RebuildEveryFinals)
            {
                _finalsSinceRebuild = 0;
                asr.RebuildRecognizer();
            }
            else asr.ResetPending();
            break;
        }
    }

    /// <summary>丢掉管道里所有「不是现在说的」音频与残留结果。</summary>
    public void Flush(string? why)
    {
        ClearCaptureAndStats(resetSearch: true);
        _asr?.ResetPending();
        _rateFrames = _rateDropped = 0;
        _rateStartedAt = -1;
        if (why != null) Log.Info($"{why}：音频与识别缓存已清空");
    }

    private void AbortRateCollection()
    {
        if (_searchState != 1) return;
        _searchState = 0;
        _searchStartedAt = -1;
        _searchBuffer.Clear();
    }

    private void ClearCaptureAndStats(bool resetSearch)
    {
        if (resetSearch) AbortRateCollection();
        _mic?.Capture?.ClearBuffer();
        _mic?.Resampler.Clear();
        _wasapi?.Clear();
        _wasapiResampler?.Clear();
        ResetUtteranceStats();
    }

    private void ResetUtteranceStats()
    {
        _peak = 0f;
        _lastLoudMs = 0;
        _lastSpeechMs = 0;
        _lastPartialSeq = _asr?.PartialSeq ?? 0;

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
                 $"丢队列 {_asr?.DroppedChunks ?? 0} 块 峰值 {_peak:0.000} 底噪 {_noiseFloor:0.000} 阈值 {loudAt:0.000} 本句 {_asr?.PendingSeconds ?? 0:0.0}s");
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
