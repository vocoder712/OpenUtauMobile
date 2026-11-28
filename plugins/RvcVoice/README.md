# AmuCN RVC Voice（插件）

把 RVC 模型当成 OpenUtauMobile 的歌手来用。本插件以 OPUM 歌手插件契约 v3 接入，作为独立 DLL 交付，**不修改宿主源码**。

当前阶段是 M1 骨架：安装、发现、选择、渲染、导出全链路可走通，但转换器是占位实现（`PassthroughConverter`）。M2 才接 contentvec + index + generator 的 ONNX 推理，见 `plans/rvc-voicebank-plan.md`。

## 结构

| 文件 | 作用 |
| --- | --- |
| `PluginEntry.cs` | 声明插件身份，登记歌手类型、发现提供方、安装器 |
| `RvcVoiceSinger.cs` | 读 `voice.rvc.json`，把目录包装成 `USinger` |
| `RvcVoiceProvider.cs` | 扫描歌手根目录，提供删除 |
| `RvcVoiceInstaller.cs` | 解析 `.rvc.zip`，校验 v2/f0/采样率，预检后发布 |
| `RvcVoiceRenderer.cs` | 渲染器；M1 用宿主正弦渲染器出源音频，转换待接 |
| `RvcVoiceIds.cs` | 插件 ID、桥接值 `0x10010001`、清单模型 |

## 构建

需要 .NET 10 SDK（`global.json` 要求 `10.0.400`）。

```powershell
dotnet build plugins/RvcVoice/RvcVoice.csproj -c Release
```

产物在 `plugins/RvcVoice/bin/Release/net10.0/`，需要的只有 `AmuCN.RvcVoice.dll`（以及同目录的 `.pdb` 视需要）。

本工程**没有加入 `OpenUtauMobile.sln`**，避免影响宿主构建；需要一起构建时单独指定 csproj 即可。

## 安装

1. 把 DLL 放进设备的 `DataPath/Plugins`，或通过应用内「插件管理」安装。
2. 重启应用。
3. 「歌手」页点 `+`，选「RVC 声库包（voice.rvc.zip）」，选包安装。

## 声库包格式

```
voice.rvc.zip
├─ voice.rvc.json   # 必需，清单
├─ model.onnx       # 必需，RVC v2 带 f0 的 generator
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
  "index": "index.npy",
  "sampleRate": 32000,
  "rvcVersion": "v2",
  "f0": true
}
```

用 `tools/rvc2onnx/rvc2onnx.py` 从 `.pth` 直接生成这个包。

## 已知限制（M1）

- 转换器为占位实现，听的还是正弦音，音色尚未生效。
- 只接受 v2 + f0 模型；v1、40k/48k 混合包在安装阶段即被拒绝（后续 M4 放开）。
- 需要显式确认声库授权；插件不代用户判断声音素材的商用条款。
- 索引只认 `.npy`，手机端不做 FAISS 转换。
