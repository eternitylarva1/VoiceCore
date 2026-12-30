# VoiceCore（语音前置）

给所有语音 mod 当地基的《杀戮尖塔 2》前置模组：麦克风采集 → 16k 重采样 → 离线识别（Vosk 中文小模型）
→ 自己断句 → 派发「听到的一句话 + 这一句的音量」。

它自己不改玩法、不占屏幕。下游 mod 登记词、订阅事件、读音量、借它弹屏幕大字。

- 接口说明：`docs/README-接口.md`
- 配置：`%APPDATA%\SlayTheSpire2\VoiceCore\config.ini`
- 日志：`%APPDATA%\SlayTheSpire2\logs\VoiceCore.log`

## 编译与安装

```powershell
.\build.ps1              # 编译 + 装进 <游戏>\mods\VoiceCore\
.\build.ps1 -NoInstall   # 只编译 + 暂存到 mods_staged\VoiceCore
```

- 依赖 `data_sts2_windows_x86_64\sts2.dll` / `GodotSharp.dll`（默认从 Steam 目录取，可用 `-GameDir` 或环境变量 `STS2_GAME_DIR` 覆盖）。
- 原生库与模型来自 `third_party\vosk\`（libvosk 及依赖 + vosk-model-small-cn-0.22 + words.txt）。
  这个目录**不入库**（约 92 MB 二进制）：新机器上从已装好的 VoiceWish（或工坊里的同名模型包）拷一份进来即可，
  目录结构照下面这样放。
- 装好的目录结构：

```
mods\VoiceCore\
  VoiceCore.dll  VoiceCore.json  pinyin.tsv
  libvosk.dll  libgcc_s_seh-1.dll  libstdc++-6.dll  libwinpthread-1.dll
  models\vosk-model-small-cn-0.22\…  models\words.txt
  README-接口.md
```

## 实现要点（改代码前先看）

- 运行时加载的程序集没有 `_Ready/_Process`：`VoiceService` 是手动挂节点 + `SceneTree.ProcessFrame` 驱动。
- 识别走 `VoskNative`（P/Invoke libvosk，字符串按 UTF-8 传）；官方 Vosk.dll 的 ANSI 编组会把中文弄成 GBK。
- 默认 WASAPI 共享模式采集系统默认录音设备；启动或运行中失败时回落到 Godot。已有配置中的 `captureBackend=godot` 仍然生效。
- 两条采集路径都下混单声道，经抗混叠低通与线性重采样，向 Vosk 送 16 kHz PCM16。只有 Godot 路径做帧重复检测、采集率实测与倍速搜索。
- 保留 Vosk 自带断句，并在其之前用静音（默认 650 ms）及最长单句（默认 8 秒）兜底。配置覆盖继续生效。
- 语法由所有下游登记的词共用；无登记词时为自由识别。
- 每次非空成句后清旧音频，每 15 句重建识别器；队列最多 256 块，排队超过 500 ms 的 PCM 跳过，遇到缺块重置解码状态。
- **Godot 路径先找现成的采集总线**：两个 `AudioStreamMicrophone` 可能互相抢帧。发现 `VoiceWishCapture` 时挂自己的 `AudioEffectCapture`，不共读对方缓冲。`captureBus` 可指定总线或强制 `own`。
