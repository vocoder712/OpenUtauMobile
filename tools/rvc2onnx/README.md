# rvc2onnx

把 RVC 训练产物在 **PC 上**转成手机能用的 `voice.rvc.zip`。手机端不装 PyTorch，所以这一步必须前置。

```bash
python rvc2onnx.py \
  --pth weights/example-voice.pth \
  --feature hubert.onnx \
  --index logs/example-voice/added_ivf256.npy \
  --id example-voice --name 示例声库 --author 自训 \
  --out dist/
```

产出 `dist/example-voice.rvc.zip`，内含 `model.onnx`、`feature.onnx`、`index.npy`、`voice.rvc.json`、`SHA256SUMS.txt`。

`--feature` 是 ContentVec/HuBERT 的 ONNX（16k 波形输入）。插件按帧需要用它的输出，缺了会降级为原音。

## 要求

- 在 RVC-WebUI 的虚拟环境里运行（脚本复用它的 `export_onnx`，MIT）
- `torch`、`onnxruntime`；只有传 `.index` 时才需要 `faiss-cpu`
- 只支持 **v2 + f0** 模型；v1 或 f0=false 会在导出校验时直接失败
- 导出是**定长**的（默认 256 帧）：帧数烤进图里，插件按同一帧数分块，换模型要重导

## 它做了什么

1. 读 checkpoint 的 `config`，取采样率；不在 32k/40k/48k 就退出
2. 调 RVC 官方 `export_onnx` 导出，再用 onnxruntime 校验存在 `phone`/`pitch` 输入
3. 复制 ContentVec 为 `feature.onnx`（361MB，整包会到 500MB 量级）
4. `.index` → FAISS `reconstruct` → float32 `.npy`；已经是 `.npy` 的直接复制
5. 生成 `voice.rvc.json`（含 `framesPerChunk` / `overlapFrames` / `samplesPerFrame` / `featureFps`）（`id`/`name`/`phonemizer`/`sampleRate`/`rvcVersion`/`f0`）并打包

## 为什么不做成网页转换

`.pth` 常 100MB 以上，浏览器内转换在手机上不现实；也不做成"手机上先下载再转"，那等于把已被舍弃的路径捡回来。
