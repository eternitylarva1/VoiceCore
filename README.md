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
- 断句不靠 Vosk 的 endpoint（它要 1~2 秒）：自己盯静音 650ms + 单句最长 8 秒两道闸。
- 语法模式比自由识别快一个数量级，所以词表必须由下游登记，别让它退化成 10 万词自由识别。
- 每句成句后清管道、每 15 句重建识别器，避免「越玩越慢」。
- 采集率实测校正：引擎报的率不一定等于实际出帧速度，偏了就把重采样比改过来，否则送进识别器的是变速音频。
- **采集总线会先找现成的**：Godot 的麦克风输入是全局消费型的，两个 `AudioStreamMicrophone` 同时跑会互相抢帧
  （后一个基本拿到静音）。所以默认先蹭 `VoiceWishCapture`（存在就挂一个自己的 `AudioEffectCapture`，绝不复用对方那个），
  没有才自己开；`config.ini` 的 `captureBus` 可以强制 `own` 或指定别的总线。
