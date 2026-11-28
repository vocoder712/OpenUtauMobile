#!/usr/bin/env python3
"""把 RVC 训练产物（.pth / .index）转换成手机端可用的 voice.rvc.zip。

手机端没有 PyTorch，必须在这里导出 ONNX。导出走 torch.onnx 的静态追踪器，
把帧数固定成 --frames，插件侧再按同样的帧数分块推理（RVC 的窗口相对位置注意力
在 ONNX 里是定长的，动态形状导出会被烤死）。

用法：
    python rvc2onnx.py --pth voice.pth --index added_ivf.index --feature contentvec.onnx \
        --id manbo --name 曼波 --out dist/

依赖：torch、onnx、onnxruntime、faiss-cpu（只有 .index 需要）、numpy。
RVC-WebUI 的代码需要可导入（默认读环境变量 RVC_WEBUI_DIR，或与本脚本同级的 rvcwebui/）。
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import sys
import zipfile
from pathlib import Path

SUPPORTED_RATES = (32000, 40000, 48000)


def _rvc_dir() -> Path:
    candidate = os.environ.get("RVC_WEBUI_DIR")
    if candidate and Path(candidate).exists():
        return Path(candidate)
    here = Path(__file__).resolve().parent / "rvcwebui"
    if here.exists():
        return here
    raise SystemExit("找不到 RVC-WebUI 代码；设置 RVC_WEBUI_DIR 或把仓库放到 tools/rvc2onnx/rvcwebui/")


def read_checkpoint(pth_path: Path) -> tuple[dict, str, int, bool]:
    import torch

    try:
        checkpoint = torch.load(str(pth_path), map_location="cpu", weights_only=True)
    except Exception:
        checkpoint = torch.load(str(pth_path), map_location="cpu", weights_only=False)
    config = checkpoint.get("config")
    if config is None:
        raise SystemExit("checkpoint 缺少 config，无法确定模型结构")
    rate_text = str(checkpoint.get("sr", "40k")).lower()
    rate = {"32k": 32000, "40k": 40000, "48k": 48000}.get(rate_text, 0)
    if rate == 0:
        try:
            rate = int(rate_text)
        except ValueError:
            rate = int(config[-1])
    return checkpoint, rate, int(checkpoint.get("f0", 0)), str(checkpoint.get("version", "v1"))


def export_onnx(checkpoint: dict, f0: bool, frames: int, out_path: Path) -> int:
    """定长导出 generator，返回每帧样本数。"""
    import torch

    sys.path.insert(0, str(_rvc_dir()))
    from infer.module.models import (  # noqa: E402
        SynthesizerTrnMs768NSFsid,
        SynthesizerTrnMs768NSFsid_nono,
    )

    model = (SynthesizerTrnMs768NSFsid if f0 else SynthesizerTrnMs768NSFsid_nono)(
        *checkpoint["config"], is_half=False)
    result = model.load_state_dict(checkpoint["weight"], strict=False)
    leftover = [k for k in result.missing_keys + result.unexpected_keys if not k.startswith("enc_q.")]
    if leftover:
        raise SystemExit(f"权重与结构不匹配：{leftover[:3]}")
    model.eval()

    class Wrap(torch.nn.Module):
        def __init__(self, inner):
            super().__init__()
            self.m = inner

        def forward(self, phone, phone_lengths, pitch, pitchf, ds):
            return self.m.infer(phone, phone_lengths, pitch, pitchf, ds, None, None)[0]

    wrapper = Wrap(model).eval()
    arguments = (
        torch.randn(1, frames, 768),
        torch.tensor([frames], dtype=torch.int64),
        torch.randint(1, 255, (1, frames), dtype=torch.int64),
        torch.rand(1, frames) * 300 + 100,
        torch.tensor([0], dtype=torch.int64),
    )
    with torch.no_grad():
        samples = wrapper(*arguments).shape[2]

    torch.onnx.export(
        wrapper,
        arguments,
        str(out_path),
        input_names=["phone", "phone_lengths", "pitch", "pitchf", "ds"],
        output_names=["audio"],
        opset_version=17,
        dynamo=False,
        do_constant_folding=True,
    )
    return samples // frames


def verify_onnx(onnx_path: Path) -> None:
    import onnxruntime as ort

    session = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    names = {item.name for item in session.get_inputs()}
    missing = {"phone", "phone_lengths", "pitch", "pitchf"} - names
    if missing:
        raise SystemExit(f"导出模型缺少输入 {sorted(missing)}")


def convert_index(index_path: Path, out_path: Path) -> bool:
    """FAISS 索引 → float16 .npy；已是 .npy 的直接拷贝。"""
    import numpy as np

    if index_path.suffix.lower() == ".npy":
        shutil.copyfile(index_path, out_path)
        return True
    try:
        import faiss
    except ImportError:
        print("[warn] 未安装 faiss，跳过索引；音色贴近度会下降", file=sys.stderr)
        return False

    index = faiss.read_index(str(index_path))
    try:
        index.make_direct_map()
    except Exception:
        print("[warn] 索引不支持 direct map，跳过；音色贴近度会下降", file=sys.stderr)
        return False
    vectors = np.zeros((index.ntotal, index.d), dtype="float32")
    for i in range(index.ntotal):
        vectors[i] = index.reconstruct(i)
    np.save(out_path, vectors.astype("float16"))
    return True


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def main() -> None:
    parser = argparse.ArgumentParser(description="RVC 模型 → voice.rvc.zip")
    parser.add_argument("--pth", required=True)
    parser.add_argument("--index", default="")
    parser.add_argument("--feature", default="", help="ContentVec 的 ONNX，打包为 feature.onnx")
    parser.add_argument("--avatar", default="")
    parser.add_argument("--id", required=True)
    parser.add_argument("--name", required=True)
    parser.add_argument("--author", default="")
    parser.add_argument("--version", default="")
    parser.add_argument("--guide", default="",
                        help="可选：把该 UTAU 声库目录一并打包为引导声库（决定唱什么词）")
    parser.add_argument("--phonemizer", default="OpenUtau.Plugin.Builtin.JapaneseCVVCPhonemizer")
    parser.add_argument("--frames", type=int, default=256, help="定长帧数，插件按同样帧数分块")
    parser.add_argument("--overlap", type=int, default=32, help="分块重叠帧数")
    parser.add_argument("--feature-fps", type=int, default=50, help="ContentVec 输出帧率")
    parser.add_argument("--out", default="dist")
    args = parser.parse_args()

    pth = Path(args.pth)
    if not pth.exists():
        raise SystemExit(f"找不到模型：{pth}")

    checkpoint, rate, f0, version = read_checkpoint(pth)
    if rate not in SUPPORTED_RATES:
        raise SystemExit(f"采样率 {rate} 不在支持范围 {SUPPORTED_RATES}")
    if version != "v2" or not f0:
        raise SystemExit(f"只支持 v2 + f0 模型（当前 {version} / f0={f0}）")

    work = Path(args.out) / f"_build_{args.id}"
    work.mkdir(parents=True, exist_ok=True)
    onnx_path = work / "model.onnx"

    print(f"[1/4] 导出 ONNX（{args.frames} 帧定长）")
    samples_per_frame = export_onnx(checkpoint, f0, args.frames, onnx_path)
    verify_onnx(onnx_path)
    print(f"      每帧 {samples_per_frame} 样本，块长 {args.frames * samples_per_frame / rate:.2f}s")

    index_name = ""
    if args.index and Path(args.index).exists():
        if convert_index(Path(args.index), work / "index.npy"):
            index_name = "index.npy"
            print(f"[2/4] 索引 → {index_name}")

    feature_name = ""
    if args.feature:
        feature = Path(args.feature)
        if not feature.exists():
            raise SystemExit(f"找不到 ContentVec：{feature}")
        shutil.copyfile(feature, work / "feature.onnx")
        feature_name = "feature.onnx"
        print(f"[3/4] ContentVec → {feature_name}")

    avatar_name = ""
    if args.avatar and Path(args.avatar).exists():
        target = work / ("avatar" + Path(args.avatar).suffix)
        shutil.copyfile(args.avatar, target)
        avatar_name = target.name

    guide_field = ""
    if args.guide:
        guide = Path(args.guide)
        if not (guide / "oto.ini").exists() or not (guide / "character.txt").exists():
            raise SystemExit(f"引导声库缺少 oto.ini 或 character.txt：{guide}")
        shutil.copytree(guide, work / "guide", dirs_exist_ok=True)
        guide_field = "guide"
        print(f"[3/4] 引导声库 → guide/（{sum(1 for _ in (work / 'guide').rglob('*'))} 项）")

    manifest = {
        "id": args.id,
        "name": args.name,
        "author": args.author,
        "version": args.version,
        "web": "",
        "phonemizer": args.phonemizer,
        "model": "model.onnx",
        "feature": feature_name,
        "index": index_name,
        "avatar": avatar_name,
        "guide": guide_field,
        "sampleRate": rate,
        "rvcVersion": "v2",
        "f0": True,
        "framesPerChunk": args.frames,
        "overlapFrames": args.overlap,
        "samplesPerFrame": samples_per_frame,
        "featureFps": args.feature_fps,
    }
    (work / "voice.rvc.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
    (work / "SHA256SUMS.txt").write_text(
        "\n".join(f"{sha256(p)}  {p.relative_to(work).as_posix()}"
                  for p in sorted(work.rglob("*"))
                  if p.is_file() and p.name != "SHA256SUMS.txt"),
        encoding="utf-8")

    package = Path(args.out) / f"{args.id}.rvc.zip"
    with zipfile.ZipFile(package, "w", zipfile.ZIP_STORED) as archive:
        for item in sorted(work.rglob("*")):
            if item.is_file():
                archive.write(item, item.relative_to(work).as_posix())
    print(f"[4/4] 完成 → {package}（{package.stat().st_size / 1e6:.1f} MB）")
    shutil.rmtree(work)


if __name__ == "__main__":
    main()
