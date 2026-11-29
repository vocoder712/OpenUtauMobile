// 共享的内置资源：内容编码器体积大，全部歌手共用一份，按需从插件资源解包到数据目录。

using OpenUtau.Core;

namespace RvcVoice;

/// <summary>插件自带的内置模型解包与缓存。</summary>
internal static class RvcBundledAssets
{
    private static readonly object gate = new();
    private static string? cachedFeature;

    /// <summary>返回共享内容编码器路径；没有内置模型或解包失败时返回空。</summary>
    internal static string? FeaturePath()
    {
        lock (gate)
        {
            if (cachedFeature != null && File.Exists(cachedFeature))
            {
                return cachedFeature;
            }
            string directory = Path.Combine(PathManager.Inst.DataPath, "Models", "rvc");
            string target = Path.Combine(directory, "feature.onnx");
            if (File.Exists(target))
            {
                cachedFeature = target;
                return target;
            }
            if (!PthVoiceConverter.HasBundledFeature)
            {
                return null;
            }
            try
            {
                Directory.CreateDirectory(directory);
                // 先写临时文件再改名，避免解包中断留下半个模型。
                string temporary = target + ".tmp";
                PthVoiceConverter.ExtractBundledFeature(temporary);
                File.Move(temporary, target, overwrite: true);
                cachedFeature = target;
                return target;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
