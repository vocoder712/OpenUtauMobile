// 手机内 .pth → ONNX：解析权重、挑对应采样率的骨架、填充成可推理的模型。
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using OpenUtau.Core;
using OpenUtauMobile.Plugin.Abstractions;
using RvcVoice.Pth;

namespace RvcVoice;

/// <summary>从一个 .pth 里读出的必要信息。</summary>
internal sealed record PthModelInfo(
    int SampleRate,
    bool HasF0,
    string Version,
    int Speakers,
    Dictionary<string, TorchTensor> Tensors,
    int TensorCount);

/// <summary>把 RVC 的 .pth 直接在设备上转成 ONNX。</summary>
internal static class PthVoiceConverter
{
    /// <summary>模板固定帧数；插件按同样帧数分块推理。</summary>
    internal const int FramesPerChunk = 256;

    /// <summary>分块重叠帧数。</summary>
    internal const int OverlapFrames = 32;

    /// <summary>内容特征帧率。</summary>
    internal const int FeatureFps = 50;

    private static readonly int[] supportedRates = [32000, 40000, 48000];

    /// <summary>读取 .pth 的采样率、版本、说话人数与全部张量。</summary>
    internal static PthModelInfo Inspect(string pthPath)
    {
        var (tensors, meta) = TorchCheckpoint.Load(pthPath);
        if (tensors.Count == 0)
        {
            throw new SingerInstallException("amucn.rvcvoice.pth.empty", "这个 .pth 里没有权重。");
        }

        int sampleRate = ReadSampleRate(meta);
        if (!supportedRates.Contains(sampleRate))
        {
            throw new SingerInstallException("amucn.rvcvoice.pth.rate",
                $"只支持 32k / 40k / 48k 的模型（读到 {sampleRate}）。");
        }
        bool hasF0 = ReadFlag(meta, "f0");
        string version = ReadString(meta, "version") is { Length: > 0 } v ? v : "v2";
        int speakers = tensors.TryGetValue("emb_g.weight", out TorchTensor? table) && table.Shape.Length > 0
            ? (int)table.Shape[0]
            : 1;
        return new PthModelInfo(sampleRate, hasF0, version, Math.Max(speakers, 1), tensors, tensors.Count);
    }

    /// <summary>把权重填进对应采样率的骨架，返回完整 ONNX。</summary>
    internal static byte[] Convert(PthModelInfo info, out int filled, out List<string> missing, int speakerIndex = 0)
    {
        byte[] template = LoadTemplate(info.SampleRate);
        OnnxFill.Result result = OnnxFill.Fill(template, info.Tensors, speakerIndex);
        filled = result.Filled;
        missing = result.Missing;
        if (missing.Count > 0)
        {
            throw new SingerInstallException("amucn.rvcvoice.pth.map",
                $"有 {missing.Count} 个权重对不上模板（{string.Join(", ", missing.Take(3))}），这个模型的架构可能不是标准 v2。");
        }
        SelfCheck(result.Model, info);
        return result.Model;
    }

    /// <summary>安装前用 ONNX Runtime 跑一次推理，架构不匹配时当场报错，而不是渲染时静默退回原音。</summary>
    private static void SelfCheck(byte[] model, PthModelInfo info)
    {
        try
        {
            using Microsoft.ML.OnnxRuntime.InferenceSession session = OpenUtau.Core.Onnx.getInferenceSession(model);
            int frames = FramesPerChunk;
            float[] phone = new float[frames * 768];
            long[] pitch = new long[frames];
            float[] pitchf = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                pitch[i] = 128;
                pitchf[i] = 220f;
            }
            List<Microsoft.ML.OnnxRuntime.NamedOnnxValue> inputs = new();
            foreach (string name in session.InputNames)
            {
                switch (name.ToLowerInvariant())
                {
                    case "phone":
                    case "content":
                    case "features":
                        inputs.Add(Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor(name,
                            new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(phone, new[] { 1, frames, 768 })));
                        break;
                    case "pitch":
                        inputs.Add(Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor(name,
                            new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<long>(pitch, new[] { 1, frames })));
                        break;
                    case "pitchf":
                        inputs.Add(Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor(name,
                            new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(pitchf, new[] { 1, frames })));
                        break;
                    case "phone_lengths":
                    case "lengths":
                        inputs.Add(Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor(name,
                            new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<long>(new long[] { frames }, new[] { 1 })));
                        break;
                    case "ds":
                    case "sid":
                        inputs.Add(Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor(name,
                            new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<long>(new long[] { 0 }, new[] { 1 })));
                        break;
                    default:
                        throw new InvalidOperationException("未适配的输入：" + name);
                }
            }
            using var results = session.Run(inputs);
            float[]? output = results.FirstOrDefault()?.AsTensor<float>().ToArray();
            if (output == null || output.Length < frames)
            {
                throw new InvalidOperationException("输出为空");
            }
        }
        catch (Exception exception)
        {
            throw new SingerInstallException("amucn.rvcvoice.pth.selfcheck",
                "模型自检失败，可能不是标准的 v2 带 f0 模型：" + exception.Message, exception);
        }
    }

    /// <summary>查找可用的 ContentVec/HuBERT；先看 .pth 同目录，再看已安装声库和共享目录。</summary>
    internal static string? FindFeatureModel(string pthDirectory)
    {
        string? local = FindIn(pthDirectory);
        if (local != null)
        {
            return local;
        }
        foreach (string root in PathManager.Inst.SingersPaths)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                string? found = FindIn(directory);
                if (found != null)
                {
                    return found;
                }
            }
        }
        string shared = Path.Combine(PathManager.Inst.DataPath, "Models", "rvc");
        return Directory.Exists(shared) ? FindIn(shared) : null;
    }

    private static string? FindIn(string directory)
    {
        foreach (string name in (string[])["feature.onnx", "contentvec.onnx", "hubert.onnx"])
        {
            string path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                return path;
            }
        }
        return null;
    }

    /// <summary>内置内容编码器的资源前缀；模型被切成多片存放。</summary>
    private const string FeatureResourcePrefix = "RvcVoice.Feature.feature.part";

    /// <summary>插件内是否自带内容编码器。</summary>
    internal static bool HasBundledFeature => BundledParts().Length > 0;

    /// <summary>按名称排序列出内置编码器的分片资源。</summary>
    private static string[] BundledParts() =>
        [.. typeof(PthVoiceConverter).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(FeatureResourcePrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    /// <summary>把内置内容编码器按序拼接写到目标路径；没有内置模型时返回 false。</summary>
    internal static bool ExtractBundledFeature(string targetPath)
    {
        string[] parts = BundledParts();
        if (parts.Length == 0)
        {
            return false;
        }
        using FileStream output = File.Create(targetPath);
        foreach (string part in parts)
        {
            using Stream? stream = typeof(PthVoiceConverter).Assembly.GetManifestResourceStream(part);
            stream?.CopyTo(output);
        }
        return true;
    }

    private static byte[] LoadTemplate(int sampleRate)
    {
        string name = $"RvcVoice.Templates.tpl-v2-{sampleRate / 1000}k-f0.onnx";
        Assembly assembly = typeof(PthVoiceConverter).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(name);
        if (stream == null)
        {
            throw new SingerInstallException("amucn.rvcvoice.pth.template", $"安装包缺少模板 {name}。");
        }
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static int ReadSampleRate(Dictionary<string, object?> meta)
    {
        if (meta.TryGetValue("sr", out object? sr))
        {
            string text = sr?.ToString()?.Trim().ToLowerInvariant() ?? string.Empty;
            if (text.EndsWith('k') && double.TryParse(text[..^1], out double kilo))
            {
                return (int)Math.Round(kilo * 1000);
            }
            if (int.TryParse(text, out int plain))
            {
                return plain;
            }
        }
        // 老检查点把采样率放在 config 的最后一项。
        if (meta.TryGetValue("config", out object? config) && config is List<object?> list && list.Count > 0)
        {
            return System.Convert.ToInt32(list[^1]);
        }
        return 0;
    }

    private static bool ReadFlag(Dictionary<string, object?> meta, string key) =>
        meta.TryGetValue(key, out object? value) && System.Convert.ToInt64(value ?? 0L) != 0;

    private static string ReadString(Dictionary<string, object?> meta, string key) =>
        meta.TryGetValue(key, out object? value) ? value?.ToString() ?? string.Empty : string.Empty;

    /// <summary>把读取到的模型信息写成安装摘要文本。</summary>
    internal static string Describe(PthModelInfo info)
    {
        string speakers = info.Speakers > 1 ? $" · {info.Speakers} 说话人（仅用 0 号）" : string.Empty;
        return $"{info.Version} · {info.SampleRate / 1000} kHz · f0={(info.HasF0 ? "有" : "无")}{speakers} · {info.TensorCount} 项权重";
    }
}
