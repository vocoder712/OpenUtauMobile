// 声库实例：把磁盘目录包装成宿主可用的 USinger。

using System.IO;
using System.Text;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace RvcVoice
{
    /// <summary>一个 RVC 声库目录对应的歌手。</summary>
    internal sealed class RvcVoiceSinger : USinger
    {
        readonly RvcVoiceManifest manifest;
        readonly string directory;
        readonly List<string> errors = new();

        RvcVoiceSinger(string directory, RvcVoiceManifest manifest)
        {
            this.directory = directory;
            this.manifest = manifest;
            found = true;
            loaded = true;
        }

        /// <summary>歌手 Id 记录在 ustx 中，必须稳定；优先用清单 id，缺失时退回目录名。</summary>
        public override string Id => string.IsNullOrWhiteSpace(manifest.Id)
            ? RvcVoiceIds.Plugin + "/" + Path.GetFileName(directory)
            : RvcVoiceIds.Plugin + "/" + manifest.Id;

        public override string Name => manifest.Name;
        public override USingerType SingerType => (USingerType)RvcVoiceIds.BridgeValue;
        public override string BasePath => directory;
        public override string Location => directory;
        public override string Author => manifest.Author;
        public override string Version => manifest.Version;
        public override string Web => manifest.Web;
        public override IList<string> Errors => errors;

        /// <summary>清单可指定音素器；缺省用日语 CVVC，中文声库应显式改写。</summary>
        public override string DefaultPhonemizer => string.IsNullOrWhiteSpace(manifest.Phonemizer)
            ? "OpenUtau.Plugin.Builtin.JapaneseCVVCPhonemizer"
            : manifest.Phonemizer;

        public override Encoding TextFileEncoding => Encoding.UTF8;

        /// <summary>generator ONNX 的绝对路径。</summary>
        public string ModelPath => Path.Combine(directory, manifest.Model);

        /// <summary>可选索引的绝对路径，未提供时为 null。</summary>
        public string? IndexPath => string.IsNullOrWhiteSpace(manifest.Index)
            ? null
            : Path.Combine(directory, manifest.Index);

        /// <summary>
        /// ContentVec 的绝对路径：清单可显式指定，否则使用同目录 feature.onnx。
        /// 找不到时渲染器会降级为原音并记录诊断。
        /// </summary>
        public string? FeaturePath
        {
            get
            {
                string path = string.IsNullOrWhiteSpace(manifest.Feature)
                    ? Path.Combine(directory, "feature.onnx")
                    : Path.Combine(directory, manifest.Feature);
                return File.Exists(path) ? path : null;
            }
        }

        public int SampleRate => manifest.SampleRate;

        /// <summary>generator 每次必须喂的固定帧数；0 表示模型支持任意帧数。</summary>
        public int FramesPerChunk => manifest.FramesPerChunk;

        /// <summary>分块重叠帧数，无法大于块长的一半。</summary>
        public int OverlapFrames => Math.Clamp(manifest.OverlapFrames, 0, Math.Max(manifest.FramesPerChunk / 2, 0));

        /// <summary>特征帧率，默认 50fps。</summary>
        public int FeatureFps => manifest.FeatureFps > 0 ? manifest.FeatureFps : 50;

        /// <summary>每帧样本数；清单未写时按 10ms 一帧推算。</summary>
        public int SamplesPerFrame => manifest.SamplesPerFrame > 0
            ? manifest.SamplesPerFrame
            : Math.Max(manifest.SampleRate / 100, 1);

        /// <summary>
        /// RVC 声库没有 oto 表；返回占位条目让音素器可以完成切分。
        /// 参数展示与调声仍由音素器决定，这里不伪造时长。
        /// </summary>
        public override bool TryGetOto(string phoneme, out UOto oto)
        {
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        /// <summary>读取清单；失败时返回带诊断的 null，交由提供方决定可用性。</summary>
        internal static RvcVoiceSinger? TryLoad(string directory, out string? error)
        {
            error = null;
            string manifestPath = Path.Combine(directory, RvcVoiceIds.ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                error = "缺少清单 " + RvcVoiceIds.ManifestFileName;
                return null;
            }

            RvcVoiceManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<RvcVoiceManifest>(File.ReadAllText(manifestPath));
            }
            catch (Exception exception)
            {
                error = "清单解析失败：" + exception.Message;
                return null;
            }

            if (manifest == null || string.IsNullOrWhiteSpace(manifest.Name))
            {
                error = "清单缺少 name";
                return null;
            }

            string modelPath = Path.Combine(directory, manifest.Model);
            if (!File.Exists(modelPath))
            {
                error = "缺少模型文件 " + manifest.Model;
                return null;
            }

            var singer = new RvcVoiceSinger(directory, manifest);
            if (!manifest.F0 || !string.Equals(manifest.RvcVersion, "v2", StringComparison.OrdinalIgnoreCase))
            {
                // 不可合成但仍可作为发现项展示，避免用户看不到已装内容。
                singer.errors.Add("当前仅支持 v2 + f0 模型");
            }
            return singer;
        }
    }
}
