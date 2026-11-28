# AmuCN RVC Voice（插件）

把 RVC 模型当成 OpenUtauMobile 的歌手来用。本插件以 OPUM 歌手插件契约 v3 接入，作为独立 DLL 交付，**不修改宿主源码**。

链路已经接通：安装 → 选择 → 渲染 → 导出。渲染分两段，先用基础渲染器（当前是宿主内置正弦）出源音频，再走 `ContentVec → 索引混合 → generator` 的 ONNX 转换。**尚未用真实 RVC 模型验证过推理输出**，首个真机测试请从短句开始。

## 结构

| 文件 | 作用 |
| --- | --- |
| `PluginEntry.cs` | 声明插件身份，登记歌手类型、发现提供方、安装器 |
| `RvcVoiceSinger.cs` | 读 `voice.rvc.json`，把目录包装成 `USinger` |
| `RvcVoiceProvider.cs` | 扫描歌手根目录，提供删除 |
| `RvcVoiceInstaller.cs` | 解析 `.rvc.zip`，校验 v2/f0/采样率，预检后发布 |
| `RvcVoiceRenderer.cs` | 渲染器；基础渲染器出源音频后交管线转换，失败降级为原音 |
| `RvcVoicePipeline.cs` | ONNX 推理：特征提取、f0 取自乐句、索引 top-k 混合、generator |
| `AudioSampling.cs` | 44.1k ↔ 16k ↔ 目标采样率转换，输出时长对齐 |
| `NpyReader.cs` | 最小 `.npy` 读取（float32 行主序） |
| `RvcVoiceIds.cs` | 插件 ID、桥接值 `0x10010001`、清单模型 |

## 构建

需要 .NET 10 SDK（`global.json` 要求 `10.0.400`）。

```powershell
dotnet build plugins/RvcVoice/RvcVoice.csproj -c Release
```

产物在 `plugins/RvcVoice/bin/Release/net10.0/`，安装时只需要 `AmuCN.RvcVoice.dll`。ONNX Runtime 与 Serilog 由宿主提供，**不要**把同目录的其它 DLL 一起塞进 `Plugins`。

本工程**没有加入 `OpenUtauMobile.sln`**，避免影响宿主构建。

## 安装

1. 把 `AmuCN.RvcVoice.dll` 放进设备的 `DataPath/Plugins`，或通过应用内「插件管理」安装。
2. 重启应用。
3. 「歌手」页点 `+`，选「RVC 声库包（voice.rvc.zip）」，选包安装。

## 声库包格式

```
voice.rvc.zip
├─ voice.rvc.json   # 必需，清单
├─ model.onnx       # 必需，RVC v2 带 f0 的 generator
├─ feature.onnx     # 必需，ContentVec/HuBERT（16k 波形 → 特征）
├─ index.npy        # 可选，预提取索引（不接受 FAISS .index）
└─ avatar.png       # 可选
```

清单示例：

```json
{
  "id": "example-voice",
  "name": "示例声库",
  "author": "",
  "phonemizer": "OpenUtau.Plugin.Builtin.JapaneseCVVCPhonemizer",
  "model": "model.onnx",
  "feature": "feature.onnx",
  "index": "index.npy",
  "sampleRate": 32000,
  "rvcVersion": "v2",
  "f0": true
}
```

`feature` 留空时按同目录 `feature.onnx` 查找。

用 `tools/rvc2onnx/rvc2onnx.py` 从 `.pth` 生成这个包（`--feature` 指定 ContentVec）。

## 推理实现要点

- **f0 不跑 RMVPE**：直接由乐句音高曲线（含 PITD 颤音）按帧换算，省一个模型和一次整段推理。
- **帧对齐不写死 hop**：帧数取 ContentVec 实际输出长度，最后按输出时长对齐到宿主期望样本数，适应 32k/40k/48k。
- **索引检索**用纯内积 top-8 余弦均值混合（`index_rate` 固定 0.75），不引 FAISS。
- **会话复用**：按模型路径 + 修改时间缓存，最多 3 套，超限淘汰。
- **单 session 串行**：手机端 ORT 并发是负收益，已按 HifiSampler 的结论加锁。

## 已知限制

- 只接受 v2 + f0 模型；v1、其它采样率在安装阶段即被拒绝。
- 索引只认 `.npy`，手机端不做 FAISS 转换。
- f0 全部视为有声帧；气声/停顿段可能被强行发声，后续可接 voiced mask。
- 需要显式确认声库授权；插件不代用户判断声音素材的商用条款。
- 推理层只做过编译与纯函数自检，**真实模型尚未验证**。
