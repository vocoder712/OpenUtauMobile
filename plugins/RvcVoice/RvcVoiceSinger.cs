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
        readonly Lazy<IReadOnlyList<ClassicSinger>> guides;

        RvcVoiceSinger(string directory, RvcVoiceManifest manifest)
        {
            this.directory = directory;
            this.manifest = manifest;
            guides = new Lazy<IReadOnlyList<ClassicSinger>>(() => LoadGuides(directory, manifest), isThreadSafe: true);
            found = true;
            loaded = true;
        }

        /// <summary>按优先级排列的引导声库；第一个是主引导。</summary>
        internal IReadOnlyList<ClassicSinger> Guides => guides.Value;

        /// <summary>主引导声库。</summary>
        internal ClassicSinger? Guide => Guides.Count > 0 ? Guides[0] : null;

        /// <summary>是否存在可用引导声库。</summary>
        internal bool HasGuide => Guides.Count > 0;

        /// <summary>把渲染期错误记到歌手详情里，避免只在日志里静默降级。</summary>
        internal void ReportError(string message)
        {
            if (errors.Count > 5 || errors.Contains(message))
            {
                return;
            }
            errors.Add(message);
        }

        /// <summary>清除之前的渲染错误。</summary>
        internal void ClearErrors() => errors.Clear();

        /// <summary>
        /// 收集所有可用引导声库：宿主设置里按三种语言选定的、清单里声明的、以及包内自带的。
        /// 顺序决定优先级，渲染与查表时会依次尝试，避免单一语言设置选错导致音素全红。
        /// </summary>
        static IReadOnlyList<ClassicSinger> LoadGuides(string directory, RvcVoiceManifest manifest)
        {
            string root = Path.GetFullPath(directory);
            List<string> candidates = new();
            string language = LanguageOfManifest(manifest);

            // 先用与清单音素器同语言的设置，再补另外两种语言。
            foreach (string item in new[]
            {
                PreferenceFor(language),
                Preferences.Default.RvcGuideChinese,
                Preferences.Default.RvcGuideJapanese,
                Preferences.Default.RvcGuideEnglish,
            })
            {
                AddCandidate(candidates, item);
            }

            foreach (string item in manifest.Guides ?? new List<string>())
            {
                AddCandidate(candidates, string.IsNullOrWhiteSpace(item)
                    ? null
                    : Path.IsPathRooted(item) ? item : Path.Combine(root, item));
            }
            if (!string.IsNullOrWhiteSpace(manifest.Guide))
            {
                AddCandidate(candidates, Path.IsPathRooted(manifest.Guide)
                    ? manifest.Guide : Path.Combine(root, manifest.Guide));
            }
            AddCandidate(candidates, root);

            List<ClassicSinger> result = new();
            foreach (string candidate in candidates)
            {
                ClassicSinger? singer = TryLoad(candidate);
                if (singer != null)
                {
                    result.Add(singer);
                }
            }
            return result;
        }

        static void AddCandidate(List<string> candidates, string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            string full = Path.GetFullPath(path);
            if (!candidates.Contains(full, StringComparer.Ordinal))
            {
                candidates.Add(full);
            }
        }

        static string? PreferenceFor(string language) => language switch
        {
            "zh" => Preferences.Default.RvcGuideChinese,
            "ja" => Preferences.Default.RvcGuideJapanese,
            "en" => Preferences.Default.RvcGuideEnglish,
            _ => null,
        };

        /// <summary>按清单音素器名判断语言；判断不出时返回空。</summary>
        static string LanguageOfManifest(RvcVoiceManifest manifest)
        {
            string name = (manifest.Phonemizer ?? string.Empty).ToUpperInvariant();
            if (name.Contains("ZH") || name.Contains("CHINESE")) return "zh";
            if (name.Contains("JA") || name.Contains("JAPANESE")) return "ja";
            if (name.Contains("EN") || name.Contains("ENGLISH")) return "en";
            return string.Empty;
        }

        static ClassicSinger? TryLoad(string candidate)
        {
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

        /// <summary>音素表取所有引导声库的并集，供音素器与自动补全使用。</summary>
        public override IList<UOto> Otos
        {
            get
            {
                if (Guides.Count == 0)
                {
                    return base.Otos;
                }
                if (Guides.Count == 1)
                {
                    return Guides[0].Otos;
                }
                Dictionary<string, UOto> merged = new(StringComparer.Ordinal);
                foreach (ClassicSinger singer in Guides)
                {
                    foreach (UOto oto in singer.Otos)
                    {
                        merged.TryAdd(oto.Alias, oto);
                    }
                }
                return merged.Values.ToList();
            }
        }

        /// <summary>
        /// 子库跟随引导声库；没有引导声库时返回空表。
        /// 注意 USinger.Subbanks 默认是 null，宿主 UTrack.Validate 会直接 Select，必须给空集合。
        /// </summary>
        public override IList<USubbank> Subbanks =>
            Guides.FirstOrDefault(singer => singer.Subbanks is { Count: > 0 })?.Subbanks ?? Array.Empty<USubbank>();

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
        public override bool TryGetMappedOto(string phoneme, int tone, out UOto oto)
        {
            foreach (ClassicSinger guide in Guides)
            {
                if (guide.TryGetMappedOto(phoneme, tone, out oto))
                {
                    return true;
                }
            }
            return base.TryGetMappedOto(phoneme, tone, out oto);
        }

        /// <inheritdoc/>
        public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto)
        {
            foreach (ClassicSinger guide in Guides)
            {
                if (guide.TryGetMappedOto(phoneme, tone, color, out oto))
                {
                    return true;
                }
            }
            return base.TryGetMappedOto(phoneme, tone, color, out oto);
        }

        /// <summary>歌词自动补全用引导声库的别名表。</summary>
        public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) =>
            Guide?.GetSuggestions(text, isAlias) ?? base.GetSuggestions(text, isAlias);

        /// <summary>提前加载引导声库，避免首帧渲染时才解析 oto。</summary>
        public override void EnsureLoaded() => _ = Guides;

        /// <summary>释放引导声库持有的文件监视器；宿主卸载歌手时会调用。</summary>
        public void Dispose()
        {
            if (!guides.IsValueCreated)
            {
                return;
            }
            foreach (ClassicSinger singer in guides.Value)
            {
                singer.Dispose();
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
                if (File.Exists(path))
                {
                    return path;
                }
                // 老声库或纯模型包没有自带编码器：回落到插件内置的共享模型。
                return RvcBundledAssets.FeaturePath();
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
            foreach (ClassicSinger singer in Guides)
            {
                if (singer.TryGetOto(phoneme, out oto))
                {
                    return true;
                }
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
