# 语音前置 VoiceCore —— 接口说明

给所有语音 mod 当前置用的。它自己不改玩法、不占屏幕，只做四件事：

1. 采麦克风（默认 WASAPI 共享模式，失败回落 Godot → 单声道 → 16 kHz PCM16，带抗混叠低通）；
2. 离线识别（Vosk 中文小模型，语法模式，词表由下游登记）；
3. 断句（自己盯静音，0.65 秒没动静就结句，不等 Vosk 的 1~2 秒）；
4. 派发（每句带音量统计；成句/半截两种）。

下游 mod 只要 `using VoiceCore;`，别的都不用管。

---

## 一、依赖声明

`<你的mod>.json`：

```json
"dependencies": [ { "id": "VoiceCore", "min_version": "0.1.0" } ]
```

工程里加编译期引用（`Private=false`，不要把 VoiceCore.dll 复制进你自己的产物）：

```xml
<Reference Include="VoiceCore">
  <HintPath>..\..\VoiceCore\src\bin\Release\VoiceCore.dll</HintPath>
  <Private>false</Private>
</Reference>
```

运行时顺序由游戏的依赖拓扑排序保证：VoiceCore 先加载，你的 mod 后加载，所以直接 `VoiceApi.*` 就行。

---

## 二、接口清单

### 1. 订阅成句事件

```csharp
VoiceApi.Utterance += u =>
{
    if (!u.IsFinal) return;            // 半截结果：用来做实时反馈（音量条、预览字）
    if (u.Text == "咔咔") { /* 动手 */ }
};
```

`VoiceUtterance` 字段：

| 字段 | 类型 | 含义 |
|---|---|---|
| `Raw` | string | 识别器原样文本（可能带空格） |
| `Text` | string | 去掉空白与标点后的文本，**匹配用这个** |
| `IsFinal` | bool | true = 这句说完了；false = 半截 |
| `Peak` | float | 这一句到目前为止的最大峰值（0..1），**音量类玩法看它** |
| `Rms` | float | 这一句的 RMS（0..1），比峰值平滑 |
| `Seconds` | double | 这一句已累计的音频时长 |
| `LagMs` | double | 最后一个超过门限的样本到解码完成的估算延迟（毫秒）；半截或取不到语音终点时为 -1。主线程派发等待另记日志 |
| `SpeakStartMs` | long | 首个超过门限的样本时间（`Environment.TickCount64`），0 表示未知 |
| `SpeakEndMs` | long | 成句为最后一个超过门限的样本时间，半截为对应音频包末尾；同一时钟，0 表示未知 |

回调在**主线程**（每帧 tick 里）执行，可以直接改游戏状态。跨回合隔离应比较采集时间，不要用回调发生时刻；时间按缓冲估算，不是设备的硬件时间戳。
单个订阅者抛异常会被隔离，不影响别的订阅者。

### 2. 登记识别词

```csharp
VoiceApi.RegisterWords("我的mod", new[] { "咔咔", "卡卡" });
```

- 这些词会进 Vosk 的识别语法。**词表越小越快越准**：几十个词时一句话解码是几毫秒，10 万词自由识别是几十毫秒而且容易听歪。
- 同一个 owner 重复调用是**合并**，不是覆盖；换词表先 `VoiceApi.UnregisterWords("我的mod")`。
- 词必须能在模型词表里切出来（中文小模型有 99982 个词条，常用词都在）。切不出来的词会在 `VoiceCore.log` 里列出来：`这些词模型词表里没有，语法模式下认不出来：…`
- 一个词都不登记时，识别器退回自由模式（能听出任意中文，但慢且不准）。

### 3. 拼音匹配（声调不管）

```csharp
Phrases.Matches("卡卡", "咔咔");      // true —— 同音就算
Phrases.Matches("咖咖", "咔咔");      // true
Phrases.Matches("卡吧", "咔咔");      // false
Phrases.Contains("我喊咔咔啦", "咔咔"); // true
Phrases.CountSyllable("咔咔咔", "ka"); // 3 —— 数「ka」出现了几次
Phrases.CountSyllable("kaka", "ka");   // 2 —— 拉丁写法也数
```

底层是 pinyin.tsv（26000 字，不带声调）。多字词只比「拼音完全相同」，**不走韵母兜底**——
否则「卡吧」「卡他」「哈哈」都会被当成咔咔；单字词才放宽到韵母（声母听错比韵母听错常见得多）。
**别自己按字形比**：小模型天天把「咔」写成「卡」。

### 4. 音量刻度

```csharp
var unit = VolumeScale.Normalize(u.Peak);              // 默认门槛 0.02、满格 0.45
var unit2 = VolumeScale.Normalize(u.Peak, 0.03f, 0.45f); // 自己定门槛
```

麦克风增益千差万别，直接拿峰值当百分比没意义。夹一下再映射成 0~1，
下游按这个比例给自己的效果定档（例如 `层数 = min + round(unit * (max - min))`）。

### 5. 屏幕大字

```csharp
VoiceApi.Toast("咔咔！仪式 +3", 1.6f, ToastColor.Gold);
```

独立 CanvasLayer（Layer 97），屏幕上方居中，自动淡入淡出，最多同时 4 条。
颜色：`Gold / Cream / SkyBlue / Red`。

### 6. 状态与开关

```csharp
VoiceApi.Ready;        // 麦克风与识别器都就绪（模型加载要两三秒，别在启动那一帧判断）
VoiceApi.Listening;    // 读写总开关
VoiceApi.Peak;         // 当前音量峰值（0..1），每帧刷新，可以拿来画音量条
VoiceApi.Status;       // 一行状态字，显示在你自己的界面上
VoiceApi.Flush("换场景"); // 丢掉管道里还没处理的旧音频
```

---

## 三、配置（%APPDATA%\SlayTheSpire2\VoiceCore\config.ini）

| 键 | 默认 | 说明 |
|---|---|---|
| `listenEnabled` | true | 总开关 |
| `listenOutsideRun` | false | 主菜单也采集（默认只在爬塔时采集） |
| `showStatus` | false | 左下角状态字；`Ctrl+Alt+0` 可临时开关 |
| `monitorMic` | false | 回放麦克风（排查设备用） |
| `inputDevice` | 空 | 指定输入设备名；空 = 跟随系统 |
| `captureBus` | 空 | 采集总线：空 = 自动（有别的语音 mod 的采集总线就蹭它的，否则自己开）；`own` = 强制自己开；其它值 = 强制蹭这条总线 |
| `modelDir` | 空 | 模型目录；空 = `models\vosk-model-small-cn-0.22` |
| `silenceFinalMs` | 650 | 安静多久算一句说完 |
| `maxUtteranceSeconds` | 8.0 | 一句话最长挂多久，超了强制结句 |

首次启动时如果发现游戏没开音频输入（`audio/driver/enable_input`），会自己往游戏目录的
`override.cfg` 补一行，并提示**重启游戏生效**。这一条是引擎级设置，模组没法当场生效。

---

## 四、日志与排查

- 自己的日志：`%APPDATA%\SlayTheSpire2\logs\VoiceCore.log`（前缀 `[VoiceCore]`）
- 游戏日志：`%APPDATA%\SlayTheSpire2\logs\godot.log`

常见现象与对应日志：

| 现象 | 先看什么 |
|---|---|
| 完全没反应 | 先查 `语音模型就绪`、`采集后端`、有无回落。仅 Godot 路径需要 `override.cfg` 中的 `enable_input=true` |
| 念了认成别的词 | `这些词模型词表里没有…`；以及 `听到：xxx` 那几行 |
| 说完要等半天才出字 | 对比 `主动结句`、`识别耗时` / `静音收句` 中的解码与排队耗时，以及 `听到` 的派发等待 |
| 越玩越慢 | 查 `主动结句：Limit`、`麦克风诊断` 中的积压和丢队列计数 |

---

## 五、已知限制

1. Windows WASAPI 使用系统默认录音端点；`inputDevice` 和麦克风回放目前只用于 Godot 路径。已有后端配置保留，切换后端需重启。
2. **识别是单线程串行的**：长句默认 8 秒主动结句。积压时跳过排队超过 500 ms 的 PCM，解码状态在缺块处重置；每次非空成句清旧缓冲，紧接着说的下一句可能丢开头。
3. **多人局**：语音本身是本地行为，前置不做任何同步；下游要不要在多人里生效自己判断（KakaRitual 默认关）。
4. **和 VoiceWish 同时装**：仅在走 Godot 路径时，默认尝试**复用 VoiceWish 的采集总线**（`VoiceWishCapture`），不再自己开麦克风 ——
   Godot 的麦克风输入是全局消费型的，两个 `AudioStreamMicrophone` 同时跑会互相抢帧，后一个基本拿到静音。
   日志里能看到 `蹭用现成采集总线「VoiceWishCapture」`。想强制各开各的：`captureBus=own`，
   同时确保另一边不启动自己的 Godot 麦克风播放器，否则两边可能抢帧。内存上会多一份 Vosk 模型（约 100MB）。
5. 中文小模型对**同音字**不敏感，但对**语速快、连读**敏感：喊词的时候稍微拖长一点、词与词之间留个空隙，识别率明显更高。
