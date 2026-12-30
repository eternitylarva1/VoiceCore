using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace VoiceCore;

/// <summary>
/// 前置自己的配置（%APPDATA%\SlayTheSpire2\VoiceCore\config.ini）。
/// 刻意不走 BaseLib 的配置面板：这是给别的 mod 当地基的东西，少一个硬依赖就少一处会塌的地方。
/// 所有键都是「删了也能跑」的，缺项按默认值补。
/// </summary>
internal static class VoiceCoreConfig
{
    private static readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);

    public static string Directory
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SlayTheSpire2", "VoiceCore");
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string FilePath => Path.Combine(Directory, "config.ini");

    // ── 可配置项 ────────────────────────────────────────────

    /// <summary>总开关：关掉之后既不采集也不识别（下游收不到任何事件）。</summary>
    public static bool ListenEnabled { get; set; } = true;

    /// <summary>不在对局里（主菜单/选人）也采集。默认关，省电也省事。</summary>
    public static bool ListenOutsideRun { get; set; }

    /// <summary>左下角那行状态字（Ctrl+Alt+0 可以临时开关）。默认关，屏幕保持干净。</summary>
    public static bool ShowStatus { get; set; }

    /// <summary>回放麦克风（听自己说话）。排查设备时用，默认关。</summary>
    public static bool MonitorMic { get; set; }

    /// <summary>实测采集率自动校正（默认开；关掉=旧算法，直接照引擎混音率算）。</summary>
    public static bool MicRateAuto { get; set; } = true;

    /// <summary>采集后端：godot（AudioStreamMicrophone）或 wasapi（默认，Windows 共享模式直接采设备）。</summary>
    public static string CaptureBackend { get; set; } = "wasapi";

    /// <summary>指定输入设备名；空 = 跟随系统。</summary>
    public static string InputDevice { get; set; } = "";

    /// <summary>
    /// 采集总线：空 = 自动（有别的语音 mod 的采集总线就蹭它的，否则自己开）；
    /// "own" = 强制自己开麦克风；其它值 = 强制蹭这条总线。
    /// </summary>
    public static string CaptureBus { get; set; } = "";

    /// <summary>模型目录；空 = mod 目录下的 models\vosk-model-small-cn-0.22。</summary>
    public static string ModelDir { get; set; } = "";

    /// <summary>安静多久算一句说完（毫秒）。</summary>
    public static int SilenceFinalMs { get; set; } = 650;

    /// <summary>一句话最长挂多久（秒），超了强制结句。</summary>
    public static double MaxUtteranceSeconds { get; set; } = 8.0;

    // ── 读写 ────────────────────────────────────────────────

    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                ApplyDefaults();
                Save();
                Log.Info($"首次运行，已生成配置：{FilePath}");
                return;
            }

            foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                Values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }

            ListenEnabled = Bool("listenEnabled", true);
            ListenOutsideRun = Bool("listenOutsideRun", false);
            ShowStatus = Bool("showStatus", false);
            MonitorMic = Bool("monitorMic", false);
            MicRateAuto = Bool("micRateAuto", true);
            CaptureBackend = Text("captureBackend", "wasapi").Trim().ToLowerInvariant();
            if (CaptureBackend != "wasapi" && CaptureBackend != "godot") CaptureBackend = "wasapi";
            InputDevice = Text("inputDevice", "");
            CaptureBus = Text("captureBus", "");
            ModelDir = Text("modelDir", "");
            SilenceFinalMs = Int("silenceFinalMs", 650, 200, 3000);
            MaxUtteranceSeconds = Num("maxUtteranceSeconds", 8.0, 2.0, 30.0);

            Log.Info($"配置：监听={(ListenEnabled ? "开" : "关")} 对局外={(ListenOutsideRun ? "采集" : "不采集")} " +
                     $"后端={CaptureBackend} 设备={(InputDevice.Length == 0 ? "系统默认" : InputDevice)} 总线={(CaptureBus.Length == 0 ? "自动" : CaptureBus)} 断句={SilenceFinalMs}ms");
        }
        catch (Exception ex)
        {
            Log.Warn($"读配置失败，按默认值跑：{ex.Message}");
            ApplyDefaults();
        }
    }

    public static void Save()
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("# 语音前置 VoiceCore 配置。改完重启游戏生效（ShowStatus 可以按 Ctrl+Alt+0 临时开关）。");
            sb.AppendLine("listenEnabled=" + (ListenEnabled ? "true" : "false"));
            sb.AppendLine("listenOutsideRun=" + (ListenOutsideRun ? "true" : "false"));
            sb.AppendLine("showStatus=" + (ShowStatus ? "true" : "false"));
            sb.AppendLine("monitorMic=" + (MonitorMic ? "true" : "false"));
            sb.AppendLine("micRateAuto=" + (MicRateAuto ? "true" : "false"));
            sb.AppendLine("captureBackend=" + CaptureBackend);
            sb.AppendLine("inputDevice=" + InputDevice);
            sb.AppendLine("captureBus=" + CaptureBus);
            sb.AppendLine("modelDir=" + ModelDir);
            sb.AppendLine("silenceFinalMs=" + SilenceFinalMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("maxUtteranceSeconds=" + MaxUtteranceSeconds.ToString("0.0", CultureInfo.InvariantCulture));
            File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Warn($"写配置失败：{ex.Message}");
        }
    }

    private static void ApplyDefaults()
    {
        ListenEnabled = true;
        ListenOutsideRun = false;
        ShowStatus = false;
        MonitorMic = false;
        MicRateAuto = true;
        CaptureBackend = "wasapi";
        InputDevice = "";
        CaptureBus = "";
        ModelDir = "";
        SilenceFinalMs = 650;
        MaxUtteranceSeconds = 8.0;
    }

    private static string Text(string key, string fallback) =>
        Values.TryGetValue(key, out var v) && v.Length > 0 ? v : fallback;

    private static bool Bool(string key, bool fallback) =>
        Values.TryGetValue(key, out var v) && bool.TryParse(v, out var b) ? b : fallback;

    private static int Int(string key, int fallback, int min, int max) =>
        Values.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, min, max)
            : fallback;

    private static double Num(string key, double fallback, double min, double max) =>
        Values.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, min, max)
            : fallback;
}
