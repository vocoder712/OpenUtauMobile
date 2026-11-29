// RVC 声库插件的稳定标识与清单模型。
// 这些数值会被写入 ustx（歌手 Id）与插件装配，改动前请阅读 plans 文档的版本矩阵一节。

using System.Text.Json.Serialization;

namespace RvcVoice
{
    /// <summary>插件侧固定身份的集中定义。</summary>
    internal static class RvcVoiceIds
    {
        /// <summary>插件 ID，以小写字母开头且不使用宿主保留前缀。</summary>
        public const string Plugin = "amucn.rvcvoice";

        /// <summary>歌手类型 ID。</summary>
        public const string SingerType = Plugin + ":voice";

        /// <summary>渲染器 ID，需与其他插件区分并保持稳定。</summary>
        public const string Renderer = Plugin + ":render";

        /// <summary>发现提供方 ID。</summary>
        public const string Provider = Plugin + ":provider";

        /// <summary>安装器 ID。</summary>
        public const string Installer = Plugin + ":installer";

        /// <summary>
        /// 桥接值取契约允许的独立区间；对外只作为 USingerType 使用，不参与位运算。
        /// </summary>
        public const int BridgeValue = 0x10010001;

        /// <summary>声库目录内的清单文件名。</summary>
        public const string ManifestFileName = "voice.rvc.json";

        /// <summary>安装包扩展名，仅用于宿主文件选择器过滤。</summary>
        public const string PackageExtension = ".rvc.zip";
    }

    /// <summary>
    /// 声库清单；由 tools/rvc2onnx 生成，插件侧只读。
    /// 字段名与生成工具保持一致，不使用 JSON 特性重命名以免两边漂移。
    /// </summary>
    internal sealed class RvcVoiceManifest
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("author")] public string Author { get; set; } = string.Empty;
        [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
        [JsonPropertyName("web")] public string Web { get; set; } = string.Empty;

        /// <summary>默认音素器的类型全名，例如 OpenUtau.Plugin.Builtin.JapaneseCVVCPhonemizer。</summary>
        [JsonPropertyName("phonemizer")] public string Phonemizer { get; set; } = string.Empty;

        /// <summary>generator ONNX 文件名。</summary>
        [JsonPropertyName("model")] public string Model { get; set; } = "model.onnx";

        /// <summary>ContentVec 特征提取模型；留空时按 feature.onnx 同目录查找。</summary>
        [JsonPropertyName("feature")] public string Feature { get; set; } = string.Empty;

        /// <summary>可选检索索引，必须是预提取的 .npy。</summary>
        [JsonPropertyName("index")] public string Index { get; set; } = string.Empty;

        /// <summary>可选头像文件名。</summary>
        [JsonPropertyName("avatar")] public string Avatar { get; set; } = string.Empty;

        /// <summary>
        /// 引导声库子目录；留空表示声库根目录本身就是 UTAU 声库。
        /// 有引导声库时先用它合成源音频，RVC 只负责换音色，歌词才有意义。
        /// </summary>
        [JsonPropertyName("guide")] public string Guide { get; set; } = string.Empty;

        /// <summary>
        /// 引导声库列表（绝对路径或相对声库目录）；第一个存在的生效，其余作为备选。
        /// 旧清单只有单个 guide，读取时自动兼容。
        /// </summary>
        [JsonPropertyName("guides")] public List<string> Guides { get; set; } = new();

        /// <summary>模型采样率，32k / 40k / 48k。</summary>
        [JsonPropertyName("sampleRate")] public int SampleRate { get; set; }

        /// <summary>选定的说话人编号（0 起）；单说话人模型为 0。</summary>
        [JsonPropertyName("speaker")] public int Speaker { get; set; }

        /// <summary>RVC 版本标记，当前只支持 v2。</summary>
        [JsonPropertyName("rvcVersion")] public string RvcVersion { get; set; } = "v2";

        /// <summary>是否含 f0 输入；手机端只支持带 f0 的模型。</summary>
        [JsonPropertyName("f0")] public bool F0 { get; set; } = true;

        /// <summary>
        /// 每块固定帧数。RVC 的窗口相对位置注意力导出后是定长的，必须按这个帧数分块推理；
        /// 0 表示模型本身接受任意帧数。
        /// </summary>
        [JsonPropertyName("framesPerChunk")] public int FramesPerChunk { get; set; }

        /// <summary>分块之间的重叠帧数，用于交叉淡化衔接。</summary>
        [JsonPropertyName("overlapFrames")] public int OverlapFrames { get; set; } = 32;

        /// <summary>每帧对应的样本数；0 表示按 sampleRate/100 推算。</summary>
        [JsonPropertyName("samplesPerFrame")] public int SamplesPerFrame { get; set; }

        /// <summary>ContentVec 特征帧率，RVC 默认 50fps；generator 需要 100fps，中间按比例重复。</summary>
        [JsonPropertyName("featureFps")] public int FeatureFps { get; set; } = 50;
    }
}
