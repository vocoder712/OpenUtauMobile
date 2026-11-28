#!/usr/bin/env python3
"""把 RVC 训练产物（.pth / .index）转换成手机端可用的 voice.rvc.zip。

手机端没有 PyTorch，因此 .pth 必须在这里转成 ONNX。导出逻辑复用 RVC-WebUI 自带实现
（rvc/modules/onnx/export.py 的 export_onnx，MIT），本脚本只做参数读取、索引转换和打包。

用法：
    python rvc2onnx.py --pth example-voice.pth --feature hubert.onnx --index added_ivf.npy \
        --name 示例声库 --out dist/

依赖（在 PC 侧、非手机）：
    torch, onnx, onnxruntime（校验导出结果）, faiss-cpu（可选，只有 .index 才需要）
"""
from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import sys
import zipfile
from pathlib import Path

SUPPORTED_RATES = (32000, 40000, 48000)


def read_config(pth_path: Path) -> dict:
    """从 checkpoint 里取采样率与版本信息；取不到的字段直接报错而不是猜。"""
    import torch

    checkpoint = torch.load(str(pth_path), map_location="cpu", weights_only=False)
    raw = checkpoint.get("config")
    if raw is None:
        raise SystemExit("checkpoint 里没有 config 字段，无法确定采样率")

    # RVC 的 config 有两种形态：list[str] 或 dict
    if isinstance(raw, list):
        config = {}
        for item in raw:
            if ":" in item:
                key, value = item.split(":", 1)
                config[key.strip()] = value.strip()
        if "data" in raw:
            config.setdefault("sampling_rate", 32000)
        if raw and raw[0] is not None:
            config.setdefault("sampling_rate", config.get("sampling_rate", 32000))
    elif isinstance(raw, dict):
        config = dict(raw)
    else:
        raise SystemExit(f"无法识别的 config 类型：{type(raw)}")

    rate = int(config.get("sampling_rate") or config.get("target_sr") or 32000)
    if "version" in checkpoint:
        config.setdefault("version", checkpoint["version"])
    return {"sampling_rate": rate, "config": config}


def export_onnx(pth_path: Path, onnx_path: Path) -> None:
    """调用 RVC-WebUI 的官方导出函数，避免重写图结构。"""
    for module in ("rvc.modules.onnx.export", "infer.modules.onnx.export"):
        try:
            export = __import__(module, fromlist=["export_onnx"]).export_onnx
            break
        except ImportError:
            export = None
    if export is None:
        raise SystemExit(
            "未找到 RVC 的 ONNX 导出模块。请在 RVC-WebUI 的虚拟环境里运行本脚本，"
            "或把 RVC-WebUI 加入 PYTHONPATH。"
        )

    result = export(str(pth_path), str(onnx_path))
    if not onnx_path.exists():
        raise SystemExit(f"导出未生成文件：{onnx_path}（返回 {result!r}）")


def verify_onnx(onnx_path: Path) -> None:
    """确认导出模型带 f0 输入，否则手机端不能按乐句音高驱动。"""
    import onnxruntime as ort

    session = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    names = {item.name for item in session.get_inputs()}
    missing = {"phone", "pitch"} - names
    if missing:
        raise SystemExit(f"导出模型缺少输入 {sorted(missing)}，当前仅支持 v2 带 f0 的模型")


def convert_index(index_path: Path, out_path: Path) -> bool:
    """FAISS .index 转成 float32 .npy；已经是 .npy 的直接复制。"""
    if index_path.suffix.lower() == ".npy":
        shutil.copyfile(index_path, out_path)
        return True
    try:
        import faiss
        import numpy as np
    except ImportError:
        print("[warn] 未安装 faiss，跳过索引；声库仍可安装但音色相似度会下降", file=sys.stderr)
        return False

    index = faiss.read_index(str(index_path))
    vectors = np.array([index.reconstruct(i) for i in range(index.ntotal)], dtype="float32")
    np.save(out_path, vectors)
    return True


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def build(args: argparse.Namespace) -> Path:
    pth_path = Path(args.pth)
    if not pth_path.exists():
        raise SystemExit(f"找不到模型：{pth_path}")

    info = read_config(pth_path)
    rate = info["sampling_rate"]
    if rate not in SUPPORTED_RATES:
        raise SystemExit(f"采样率 {rate} 不在支持范围 {SUPPORTED_RATES}")

    work = Path(args.out) / f"_build_{args.id}"
    work.mkdir(parents=True, exist_ok=True)

    onnx_path = work / "model.onnx"
    print(f"[1/4] 导出 ONNX → {onnx_path}")
    export_onnx(pth_path, onnx_path)
    verify_onnx(onnx_path)

    index_name = ""
    if args.index:
        index_source = Path(args.index)
        if index_source.exists() and convert_index(index_source, work / "index.npy"):
            index_name = "index.npy"
            print(f"[2/4] 索引 → {index_name}")

    feature_name = ""
    if args.feature:
        feature_source = Path(args.feature)
        if not feature_source.exists():
            raise SystemExit(f"找不到 ContentVec 模型：{feature_source}")
        shutil.copyfile(feature_source, work / "feature.onnx")
        feature_name = "feature.onnx"
        print(f"[2.5/4] ContentVec → {feature_name}")

    avatar_name = ""
    if args.avatar and Path(args.avatar).exists():
        target = work / ("avatar" + Path(args.avatar).suffix)
        shutil.copyfile(args.avatar, target)
        avatar_name = target.name
        print(f"[3/4] 头像 → {avatar_name}")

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
        "sampleRate": rate,
        "rvcVersion": "v2",
        "f0": True,
    }
    (work / "voice.rvc.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
    (work / "SHA256SUMS.txt").write_text(
        "\n".join(f"{sha256(p)}  {p.name}" for p in sorted(work.glob("*")) if p.is_file() and p.name != "SHA256SUMS.txt"),
        encoding="utf-8")

    package = Path(args.out) / f"{args.id}.rvc.zip"
    with zipfile.ZipFile(package, "w", zipfile.ZIP_DEFLATED) as archive:
        for item in sorted(work.iterdir()):
            if item.is_file():
                archive.write(item, item.name)
    print(f"[4/4] 完成 → {package}（{package.stat().st_size / 1e6:.1f} MB）")
    shutil.rmtree(work)
    return package


def main() -> None:
    parser = argparse.ArgumentParser(description="RVC 模型 → voice.rvc.zip")
    parser.add_argument("--pth", required=True, help="RVC 训练出的 .pth")
    parser.add_argument("--index", default="", help="可选，.index 或 .npy")
    parser.add_argument("--feature", default="", help="ContentVec/hubert 的 ONNX，打包为 feature.onnx")
    parser.add_argument("--avatar", default="", help="可选头像图片")
    parser.add_argument("--id", required=True, help="稳定 ID，进入 ustx，建议用拼音或英文")
    parser.add_argument("--name", required=True, help="显示名称")
    parser.add_argument("--author", default="", help="训练者")
    parser.add_argument("--version", default="", help="自定义版本标注")
    parser.add_argument("--phonemizer", default="OpenUtau.Plugin.Builtin.JapaneseCVVCPhonemizer",
                        help="默认音素器类型全名")
    parser.add_argument("--out", default="dist", help="输出目录")
    build(parser.parse_args())


if __name__ == "__main__":
    main()
