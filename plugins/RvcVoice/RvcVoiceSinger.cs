// 声库实例：把磁盘目录包装成宿主可用的 USinger。

using System.IO;
using System.Text;
using System.Text.Json;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace RvcVoice
{
    /// <summary>一个 RVC 声库目录对应的歌手。</summary>
    internal sealed class RvcVoiceSinger : USinger, IDisposable
    {
        readonly RvcVoiceManifest manifest;
        readonly string directory;
        readonly List<string> errors = new();
        readonly Lazy<ClassicSinger?> guide;

        RvcVoiceSinger(string directory, RvcVoiceManifest manifest)
        {
            this.directory = directory;
            this.manifest = manifest;
            guide = new Lazy<ClassicSinger?>(() => LoadGuide(directory, manifest), isThreadSafe: true);
            found = true;
            loaded = true;
        }

        /// <summary>引导声库：包内自带的 UTAU 声库，决定「唱什么词」。没有时退化为正弦源。</summary>
        internal ClassicSinger? Guide => guide.Value;

        /// <summary>是否存在可用引导声库。</summary>
        internal bool HasGuide => Guide != null;

        /// <summary>
        /// 加载包内引导声库；清单的 guide 指向子目录，留空表示声库根目录本身。
        /// 失败不算致命错误：渲染器会退回正弦源。
        /// </summary>
        static ClassicSinger? LoadGuide(string directory, RvcVoiceManifest manifest)
        {
            string root = Path.GetFullPath(directory);
            // 优先用宿主设置里按语言配置的全局引导声库，其次才是清单里的。
            string configured = PreferenceGuide(manifest) ?? PickGuide(root, manifest) ?? string.Empty;
            string candidate = string.IsNullOrWhiteSpace(configured)
                ? root
                : Path.GetFullPath(Path.IsPathRooted(configured) ? configured : Path.Combine(root, configured));
            // 相对路径必须在声库目录内；绝对路径表示引用另一个已安装歌手。
            bool insideRoot = candidate == root ||
                candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            if (!insideRoot && !Path.IsPathRooted(configured))
            {
                return null;
            }
            string characterTxt = Path.Combine(candidate, VoicebankLoader.kCharTxt);
            string otoIni = Path.Combine(candidate, VoicebankLoader.kOtoIni);
            if (!File.Exists(characterTxt) || !File.Exists(otoIni))
            {
                return null;
            }
            try
            {
                var bank = new Voicebank { File = characterTxt, BasePath = candidate };
                VoicebankLoader.LoadVoicebank(bank);
                var singer = new ClassicSinger(bank);
                singer.EnsureLoaded();
                return singer;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>宿主设置里按语言指定的全局引导声库；不适用时返回 null。</summary>
        static string? PreferenceGuide(RvcVoiceManifest manifest)
        {
            string text = (manifest.Phonemizer ?? string.Empty).ToUpperInvariant();
            string path = text.Contains("CHINESE") || text.StartsWith("ZH") ? Preferences.Default.RvcGuideChinese
                : text.Contains("JAPANESE") || text.StartsWith("JA") ? Preferences.Default.RvcGuideJapanese
                : text.Contains("ENGLISH") || text.StartsWith("EN") ? Preferences.Default.RvcGuideEnglish
                : string.Empty;
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }
            return File.Exists(Path.Combine(path, VoicebankLoader.kCharTxt)) &&
                File.Exists(Path.Combine(path, VoicebankLoader.kOtoIni))
                ? path
                : null;
        }

        /// <summary>按清单顺序挑第一个含 character.txt 与 oto.ini 的引导声库。</summary>
        static string? PickGuide(string root, RvcVoiceManifest manifest)
        {
            foreach (string item in manifest.Guides ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(item))
                {
                    continue;
                }
                string path = Path.IsPathRooted(item) ? item : Path.Combine(root, item);
                if (File.Exists(Path.Combine(path, VoicebankLoader.kCharTxt)) &&
                    File.Exists(Path.Combine(path, VoicebankLoader.kOtoIni)))
                {
                    return path;
                }
            }
            return string.IsNullOrWhiteSpace(manifest.Guide) ? null : manifest.Guide;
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

        /// <summary>
        /// 清单可指定音素器；有引导声库时沿用它的默认音素器，保证别名对得上。
        /// 都没有时退回日语 CVVC，中文声库应在清单里显式改写。
        /// </summary>
        public override string DefaultPhonemizer
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(manifest.Phonemizer))
                {
                    return manifest.Phonemizer;
                }
                string guidePhonemizer = Guide?.DefaultPhonemizer ?? string.Empty;
                return string.IsNullOrWhiteSpace(guidePhonemizer)
                    ? "OpenUtau.Plugin.Builtin.JapaneseCVVCPhonemizer"
                    : guidePhonemizer;
            }
        }

        /// <summary>音素表与子库跟随引导声库，供音素器和调声界面使用。</summary>
        public override IList<UOto> Otos => Guide?.Otos ?? base.Otos;

        /// <summary>
        /// 子库跟随引导声库；没有引导声库时返回空表。
        /// 注意 USinger.Subbanks 默认是 null，宿主 UTrack.Validate 会直接 Select，必须给空集合。
        /// </summary>
        public override IList<USubbank> Subbanks => Guide?.Subbanks ?? Array.Empty<USubbank>();

        /// <summary>多语言名称为空表，避免宿主排序时取到 null。</summary>
        public override Dictionary<string, string> LocalizedNames => new();

        /// <summary>声音说明为空串。</summary>
        public override string Voice => string.Empty;

        /// <summary>其他信息为空串。</summary>
        public override string OtherInfo => string.Empty;

        /// <summary>试听音频为空串。</summary>
        public override string Sample => string.Empty;

        /// <summary>立绘为空串。</summary>
        public override string Portrait => string.Empty;

        /// <summary>头像优先用清单指定文件，其次沿用引导声库。</summary>
        public override string Avatar
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(manifest.Avatar))
                {
                    string path = Path.Combine(directory, manifest.Avatar);
                    return File.Exists(path) ? path : string.Empty;
                }
                return Guide?.Avatar ?? string.Empty;
            }
        }

        /// <summary>
        /// 带音高映射的查表必须转给引导声库：中文 CVVC 这类声库靠 prefix.map
        /// 按音高范围加后缀（如 laiF），走默认实现会退化成纯别名而查不到。
        /// </summary>
        public override bool TryGetMappedOto(string phoneme, int tone, out UOto oto) =>
            Guide is { } guide ? guide.TryGetMappedOto(phoneme, tone, out oto) : base.TryGetMappedOto(phoneme, tone, out oto);

        /// <inheritdoc/>
        public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto) =>
            Guide is { } guide ? guide.TryGetMappedOto(phoneme, tone, color, out oto) : base.TryGetMappedOto(phoneme, tone, color, out oto);

        /// <summary>歌词自动补全用引导声库的别名表。</summary>
        public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) =>
            Guide?.GetSuggestions(text, isAlias) ?? base.GetSuggestions(text, isAlias);

        /// <summary>提前加载引导声库，避免首帧渲染时才解析 oto。</summary>
        public override void EnsureLoaded() => _ = Guide;

        /// <summary>释放引导声库持有的文件监视器；宿主卸载歌手时会调用。</summary>
        public void Dispose()
        {
            if (guide.IsValueCreated)
            {
                guide.Value?.Dispose();
            }
        }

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
        /// 有引导声库时使用它的 oto；没有时返回占位条目，让音素器仍能完成切分。
        /// </summary>
        public override bool TryGetOto(string phoneme, out UOto oto)
        {
            if (Guide is { } singer)
            {
                return singer.TryGetOto(phoneme, out oto);
            }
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
