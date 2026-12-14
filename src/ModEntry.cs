using System;
using System.IO;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Modding;

namespace VoiceCore;

/// <summary>模组入口：初始化日志与配置，然后把运行期服务挂到场景树上。</summary>
[ModInitializer(nameof(Initialize))]
public static class ModEntry
{
    public const string Id = "VoiceCore";

    public static string ModDirectory { get; private set; } = AppContext.BaseDirectory;

    public static void Initialize()
    {
        Log.Init();
        Log.Info($"语音前置 {VoiceApi.Version} 初始化…");

        ModDirectory = ResolveModDirectory();
        Log.Info($"模组目录：{ModDirectory}");

        VoiceCoreConfig.Load();

        try
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Log.Error("未处理异常：" + e.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (_, e) =>
                Log.Error("未观察的任务异常：" + e.Exception);
        }
        catch
        {
            // 钩子挂不上不影响主流程
        }

        // 必须 deferred：Initialize 跑在模组加载阶段，场景树还没就绪。
        Godot.Callable.From(VoiceService.Attach).CallDeferred();
    }

    private static string ResolveModDirectory()
    {
        var assemblyDir = Path.GetDirectoryName(typeof(ModEntry).Assembly.Location);
        if (!string.IsNullOrEmpty(assemblyDir) && Directory.Exists(assemblyDir)) return assemblyDir;

        var processDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrEmpty(processDir))
        {
            var candidate = Path.Combine(processDir, "mods", Id);
            if (Directory.Exists(candidate)) return candidate;
        }

        return AppContext.BaseDirectory;
    }
}
