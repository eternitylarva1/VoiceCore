using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace VoiceCore.Voice;

/// <summary>
///     Vosk 离线识别：后台线程消费 16k 单声道 PCM，产出最终文本。
///     走 <see cref="VoskNative"/> 直连 libvosk，字符串按 UTF-8 传。
/// </summary>
internal sealed class VoskAsr : IDisposable
{
    private const int SampleRate = RecognitionPolicy.PcmRate;

    internal readonly record struct Timing(long StartMs, long EndMs, long LoudMs, float Peak, float Rms, double Seconds);
    internal readonly record struct Output(string Text, bool IsFinal, Timing Timing, long ProducedAtMs, long Order);
    private Timing _acceptedTiming;
    private long _packetOrder, _lastPacketOrder, _spanSerial;
    private long _metricSamples;
    private double _metricSquare;
    private long _outputOrder;
    private long _droppedChunks;
    public long DroppedChunks => Interlocked.Read(ref _droppedChunks);

    private readonly BlockingCollection<(int Epoch, byte[] Data, Timing Timing, long EnqueuedAt, long Order, long Span)> _queue = new(RecognitionPolicy.QueueCapacity);
    private int _epoch;
    private readonly ConcurrentQueue<Output> _finals = new();
    private readonly ConcurrentQueue<Output> _partials = new();
    private readonly object _lock = new();
    private string _lastPartial = "";

    private IntPtr _model = IntPtr.Zero;
    private IntPtr _recognizer = IntPtr.Zero;
    private Thread? _thread;
    private volatile bool _running;
    private int _finalQueued;
    private long _acceptedSinceFinal;
    private long _decodeMs;
    private long _partialSeq;
    private string? _grammar;

    public bool Ready { get; private set; }

    /// <summary>还没被识别线程取走的数据块数（诊断用）。</summary>
    public int QueuedChunks => _queue.Count;

    /// <summary>识别器手里是否还压着一句没吐结果的话。</summary>
    public bool HasUtterance => Interlocked.Read(ref _acceptedSinceFinal) > 0;

    /// <summary>当前这句已经喂进去多少秒音频（还没结句的部分）。</summary>
    public double PendingSeconds => Interlocked.Read(ref _acceptedSinceFinal) / 2.0 / SampleRate;

    /// <summary>每次「半截结果」变化就 +1，上层拿它当「还在听见字」的心跳。</summary>
    public long PartialSeq => Interlocked.Read(ref _partialSeq);

    /// <summary>让识别线程把手里这句当场结掉，不等 Vosk 自己判句末。</summary>
    public bool RequestFinal()
    {
        // Ordered behind audio already queued; no extra input packet is needed to wake the decoder.
        if (!_running || Interlocked.Exchange(ref _finalQueued, 1) != 0) return false;
        if (_queue.TryAdd((Volatile.Read(ref _epoch), Array.Empty<byte>(), default, Environment.TickCount64, Interlocked.Read(ref _packetOrder), Interlocked.Read(ref _spanSerial)))) return true;
        Interlocked.Exchange(ref _finalQueued, 0);
        return false;
    }

    public void Load(string modelPath, string? grammarJson)
    {
        VoskNative.Quiet();
        _model = VoskNative.OpenModel(modelPath);
        if (_model == IntPtr.Zero)
            throw new InvalidOperationException("libvosk 无法打开模型：" + modelPath);

        _recognizer = VoskNative.NewRecognizer(_model, SampleRate, grammarJson);
        _grammar = grammarJson;
        if (_recognizer == IntPtr.Zero)
            throw new InvalidOperationException("libvosk 无法创建识别器");

        _running = true;
        Ready = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "VoiceCoreVosk" };
        _thread.Start();
        Log.Info("Vosk 模型已加载");
    }

    public void SetGrammar(string? grammarJson)
    {
        lock (_lock)
        {
            if (_model == IntPtr.Zero) return;
            _grammar = grammarJson;
            var old = _recognizer;
            _recognizer = VoskNative.NewRecognizer(_model, SampleRate, grammarJson);
            if (old != IntPtr.Zero) VoskNative.FreeRecognizer(old);
            ClearQueues();
            Interlocked.Exchange(ref _acceptedSinceFinal, 0);
        }
        Log.Info(string.IsNullOrEmpty(grammarJson) ? "识别器切到自由模式" : "识别词表已更新");
    }

    /// <summary>把识别器整个换掉（同一份语法重建），中间状态彻底清零。</summary>
    public void RebuildRecognizer()
    {
        var started = Environment.TickCount64;
        lock (_lock)
        {
            if (_model == IntPtr.Zero) return;
            var old = _recognizer;
            _recognizer = VoskNative.NewRecognizer(_model, SampleRate, _grammar);
            if (old != IntPtr.Zero) VoskNative.FreeRecognizer(old);
            ClearQueues();
            Interlocked.Exchange(ref _acceptedSinceFinal, 0);
            _finals.Clear();
            _partials.Clear();
            _lastPartial = "";
        }
        Log.Info($"识别器已重建（状态清零，耗时 {Environment.TickCount64 - started}ms）");
    }

    public void Enqueue(short[] buffer, int count, Timing timing = default)
    {
        if (!_running || count <= 0) return;
        var bytes = new byte[count * 2];
        Buffer.BlockCopy(buffer, 0, bytes, 0, bytes.Length);
        var packet = (Volatile.Read(ref _epoch), bytes, timing, Environment.TickCount64, Interlocked.Increment(ref _packetOrder), 0L);
        if (!_queue.TryAdd(packet))
        {
            if (_queue.TryTake(out var dropped))
            {
                if (dropped.Data.Length == 0) Interlocked.Exchange(ref _finalQueued, 0);
                else Interlocked.Increment(ref _droppedChunks);
            }
            _queue.TryAdd(packet);
        }
    }

    public bool TryTake(out string text) => TryTakeText(_finals, out text);
    public bool TryTakePartial(out string text) => TryTakeText(_partials, out text);

    private static bool TryTakeText(ConcurrentQueue<Output> queue, out string text)
    {
        var ok = queue.TryDequeue(out var item);
        text = item.Text ?? "";
        return ok;
    }

    // Preserve publication order even when a partial from the next utterance is already available.
    public bool TryTakeOrdered(out Output output)
    {
        var hasPartial = _partials.TryPeek(out var partial);
        var hasFinal = _finals.TryPeek(out var final);
        if (hasPartial && (!hasFinal || partial.Order < final.Order))
            return _partials.TryDequeue(out output);
        if (hasFinal && !hasPartial && _partials.TryPeek(out partial) && partial.Order < final.Order)
            return _partials.TryDequeue(out output);
        if (hasFinal) return _finals.TryDequeue(out output);
        output = default;
        return false;
    }

    /// <summary>丢掉还没处理完的音频与残留结果（切场景/刚开一局时用）。</summary>
    public void ResetPending()
    {
        lock (_lock)
        {
            ClearQueues();
            if (_recognizer != IntPtr.Zero) VoskNative.Reset(_recognizer);
        }
    }

    private void ClearQueues()
    {
        Interlocked.Increment(ref _epoch);
        while (_queue.TryTake(out _)) { }
        while (_finals.TryDequeue(out _)) { }
        while (_partials.TryDequeue(out _)) { }
        _lastPartial = "";
        ClearDecodedSpan();
        _lastPacketOrder = 0;
        Interlocked.Exchange(ref _finalQueued, 0);
        Interlocked.Exchange(ref _acceptedSinceFinal, 0);
    }

    /// <summary>
    ///     读模型词表。Vosk 中文小模型目录里没有 words.txt，词表藏在 graph/Gr.fst 的符号表里，
    ///     所以词表要单独给：优先 mod 目录下的 words.txt。
    /// </summary>
    public static HashSet<string> LoadVocabulary(string modelPath, out bool fromModel)
    {
        fromModel = false;
        var words = new HashSet<string>(StringComparer.Ordinal);

        foreach (var relative in new[] { "words.txt", "graph/words.txt", "../words.txt" })
        {
            var path = Path.GetFullPath(Path.Combine(modelPath, relative));
            if (!File.Exists(path)) continue;
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (line.Length == 0) continue;
                    var space = line.IndexOf(' ');
                    var word = space < 0 ? line.Trim() : line[(space + 1)..].Trim();
                    if (word.Length == 0) continue;
                    words.Add(word);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取词表失败：" + ex.Message);
            }
            if (words.Count > 0)
            {
                fromModel = true;
                break;
            }
        }

        Log.Info($"模型词表：{words.Count} 个词（来源：{(fromModel ? "words.txt" : "无")}）");
        return words;
    }

    /// <summary>用 libvosk 直接查词，确认词表里的词模型真的认识（调试用）。</summary>
    public int ProbeWord(string word) => VoskNative.FindWord(_model, word);

    private void Loop()
    {
        try
        {
            foreach (var (epoch, data, timing, enqueuedAt, order, span) in _queue.GetConsumingEnumerable())
            {
                if (!_running) break;
                lock (_lock)
                {
                    if (epoch != _epoch || _recognizer == IntPtr.Zero) continue;
                    if (data.Length == 0)
                    {
                        Interlocked.Exchange(ref _finalQueued, 0);
                        // Skip a marker if Vosk has already ended the sentence or a gap
                        // removed some of the audio the marker was waiting for.
                        if (span != _spanSerial || order != _lastPacketOrder ||
                            Interlocked.Exchange(ref _acceptedSinceFinal, 0) == 0) continue;
                        var start = Environment.TickCount64;
                        var forced = Extract(VoskNative.FinalResult(_recognizer), "text");
                        if (!string.IsNullOrWhiteSpace(forced))
                            Log.Info($"静音收句：{forced}（解码 {_decodeMs + Environment.TickCount64 - start}ms，结句标记排队 {start - enqueuedAt}ms）");
                        _lastPartial = "";
                        _decodeMs = 0;
                        Publish(forced, true, _acceptedTiming);
                        ClearDecodedSpan();
                        continue;
                    }
                    if (Environment.TickCount64 - enqueuedAt > RecognitionPolicy.MaxQueuedAudioAgeMs)
                    {
                        Interlocked.Increment(ref _droppedChunks);
                        continue;
                    }
                    if (_lastPacketOrder != 0 && order != _lastPacketOrder + 1)
                    {
                        // Do not splice incompatible PCM or carry a partial across an overflow gap.
                        VoskNative.Reset(_recognizer);
                        _partials.Clear();
                        _lastPartial = "";
                        ClearDecodedSpan();
                        Interlocked.Exchange(ref _acceptedSinceFinal, 0);
                    }
                    _lastPacketOrder = order;
                    DecodeFrame(data, timing, enqueuedAt);
                }
            }
        }
        catch (Exception ex)
        {
            _running = false;
            Ready = false;
            Log.Error("识别线程异常：" + ex);
        }
    }

    private void DecodeFrame(byte[] data, Timing timing, long enqueuedAt)
    {
        string json;
        bool isFinal;
        var started = Environment.TickCount64;

        isFinal = VoskNative.Accept(_recognizer, data, data.Length);
        json = isFinal
                ? VoskNative.Result(_recognizer)
                : VoskNative.PartialResult(_recognizer);
        _decodeMs += Environment.TickCount64 - started;

        _metricSamples += data.Length / 2;
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            var x = (short)(data[i] | data[i + 1] << 8) / 32768f;
            _metricSquare += x * x;
        }
        _acceptedTiming = new Timing(_acceptedTiming.StartMs > 0 ? _acceptedTiming.StartMs : timing.StartMs,
            timing.EndMs, Math.Max(timing.LoudMs, _acceptedTiming.LoudMs),
            MathF.Max(timing.Peak, _acceptedTiming.Peak), (float)Math.Sqrt(_metricSquare / _metricSamples),
            _metricSamples / (double)SampleRate);
        if (!isFinal)
        {
            Interlocked.Add(ref _acceptedSinceFinal, data.Length);
            var partial = Extract(json, "partial");
            if (string.IsNullOrWhiteSpace(partial) || partial == _lastPartial) return;
            _lastPartial = partial;
            Publish(partial, false, _acceptedTiming);
            Interlocked.Increment(ref _partialSeq);
            return;
        }

        Interlocked.Exchange(ref _acceptedSinceFinal, 0);
        _lastPartial = "";
        var text = Extract(json, "text");
        if (!string.IsNullOrWhiteSpace(text))
        {
            Log.Info($"识别耗时：{_decodeMs}ms（{text}；最后一包排队 {started - enqueuedAt}ms）");
        }
        Publish(text, true, _acceptedTiming);
        ClearDecodedSpan();
    }

    private void ClearDecodedSpan()
    {
        Interlocked.Increment(ref _spanSerial);
        _acceptedTiming = default;
        _decodeMs = 0;
        _metricSamples = 0;
        _metricSquare = 0;
    }

    private void Publish(string text, bool final, Timing timing)
    {
        var output = new Output(text, final, timing, Environment.TickCount64, ++_outputOrder);
        (final ? _finals : _partials).Enqueue(output);
    }

    private static string Extract(string json, string key)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(key, out var el) ? el.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>
    ///     一次性解码一段 16k PCM16：临时建一个识别器（同一份语法），把结果取完就释放。
    ///     不动正在跑的识别线程与它的状态，所以可以在倍速搜索里连着跑五个候选。
    ///     结果里带逐词 conf 时顺带算一个置信度均值给上层打分。
    /// </summary>
    public DecodeResult DecodeOnce(short[] pcm, int count)
    {
        if (_model == IntPtr.Zero || pcm == null || count <= 0) return DecodeResult.Empty;
        if (count > pcm.Length) count = pcm.Length;

        var bytes = new byte[count * 2];
        Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);

        IntPtr rec;
        lock (_lock)
        {
            if (!_running || _model == IntPtr.Zero) return DecodeResult.Empty;
            rec = VoskNative.NewRecognizer(_model, SampleRate, _grammar);
        }
        if (rec == IntPtr.Zero) return DecodeResult.Empty;
        try
        {
            VoskNative.EnableWords(rec, true);
            VoskNative.Accept(rec, bytes, bytes.Length);
            return ParseDecoded(VoskNative.FinalResult(rec));
        }
        catch (Exception ex)
        {
            Log.Warn("临时解码失败：" + ex.Message);
            return DecodeResult.Empty;
        }
        finally
        {
            VoskNative.FreeRecognizer(rec);
        }
    }

    /// <summary>解析 <c>{"text":"…","result":[{"conf":0.9,"word":"…"},…]}</c>，置信度取逐词均值。</summary>
    private static DecodeResult ParseDecoded(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var text = root.TryGetProperty("text", out var textEl) ? textEl.GetString() ?? "" : "";
            var sum = 0.0;
            var n = 0;
            if (root.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (!item.TryGetProperty("conf", out var confEl)) continue;
                    sum += confEl.GetDouble();
                    n++;
                }
            }
            return new DecodeResult(text, n > 0 ? sum / n : 0);
        }
        catch (JsonException)
        {
            return DecodeResult.Empty;
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _queue.CompleteAdding(); } catch { }
        try { _thread?.Join(1500); } catch { }
        _thread = null;

        lock (_lock)
        {
            if (_recognizer != IntPtr.Zero) VoskNative.FreeRecognizer(_recognizer);
            _recognizer = IntPtr.Zero;
        }
        if (_model != IntPtr.Zero) VoskNative.CloseModel(_model);
        _model = IntPtr.Zero;
    }
}
