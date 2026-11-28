// 安装器：解析 voice.rvc.zip（本质是 zip），校验清单与版本，再交给宿主发布。

using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using OpenUtau.Classic;
using OpenUtauMobile.Plugin.Abstractions;

namespace RvcVoice
{
    /// <summary>RVC 声库包安装器。</summary>
    internal sealed class RvcVoiceInstaller : ISingerPackageInstaller
    {
        public SingerInstallerDescriptor Descriptor => new(
            Id: RvcVoiceIds.Installer,
            DisplayName: "RVC 声库包（voice.rvc.zip）",
            SingerTypeIds: ImmutableArray.Create(RvcVoiceIds.SingerType),
            Extensions: ImmutableArray.Create(".zip", ".rvc.zip"));

        public ValueTask<ISingerInstallSession> CreateSessionAsync(SingerInstallContext context,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<ISingerInstallSession>(new Session(context));
    }

    /// <summary>单步安装会话：读取清单 → 确认授权 → 预检 → 解包发布。</summary>
    internal sealed class Session(SingerInstallContext context) : ISingerInstallSession
    {
        const string StepConfirm = "confirm";

        long revision = 1;
        RvcVoiceManifest? manifest;
        string? singerDirectoryName;
        PreparedInstall? prepared;
        bool hasVoicebank;
        string guideId = Guides.None;
        readonly List<(string Id, string Directory, string Label)> guides = new();

        /// <summary>引导声库选项的固定标识；none 表示退回正弦源。</summary>
        static class Guides
        {
            public const string None = "none";
        }

        /// <summary>读取并校验包内清单，不写正式目录。</summary>
        public async ValueTask<InstallView> AnalyzeAsync(IProgress<InstallProgress> progress,
            CancellationToken cancellationToken)
        {
            progress.Report(new InstallProgress(InstallPhase.Analyzing, "读取声库清单"));
            string localPath = await context.Source.GetLocalPathAsync(cancellationToken).ConfigureAwait(false);

            using var archive = ZipFile.OpenRead(localPath);
            var entry = archive.GetEntry(RvcVoiceIds.ManifestFileName)
                ?? throw new SingerInstallException("rvc.install.manifest-missing",
                    "包内缺少 " + RvcVoiceIds.ManifestFileName);

            using var stream = entry.Open();
            RvcVoiceManifest? parsed;
            try
            {
                parsed = await JsonSerializer.DeserializeAsync<RvcVoiceManifest>(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (JsonException exception)
            {
                throw new SingerInstallException("rvc.install.manifest-invalid",
                    "清单不是合法 JSON：" + exception.Message, exception);
            }

            if (parsed == null || string.IsNullOrWhiteSpace(parsed.Name))
            {
                throw new SingerInstallException("rvc.install.manifest-invalid", "清单缺少 name");
            }

            if (!string.Equals(parsed.RvcVersion, "v2", StringComparison.OrdinalIgnoreCase) || !parsed.F0)
            {
                throw new SingerInstallException("rvc.install.unsupported-model",
                    $"当前仅支持 RVC v2 带 f0 模型（此包为 {parsed.RvcVersion} / f0={parsed.F0}）");
            }

            if (parsed.SampleRate is not (32000 or 40000 or 48000))
            {
                throw new SingerInstallException("rvc.install.unsupported-rate",
                    $"不支持的采样率 {parsed.SampleRate}");
            }

            if (archive.GetEntry(parsed.Model) == null)
            {
                throw new SingerInstallException("rvc.install.model-missing",
                    "包内缺少模型文件 " + parsed.Model);
            }

            manifest = parsed;
            singerDirectoryName = SanitizeDirectoryName(parsed.Id, parsed.Name);
            hasVoicebank = archive.Entries.Any(item =>
                item.FullName.Replace('\\', '/').EndsWith(VoicebankLoader.kOtoIni, StringComparison.OrdinalIgnoreCase));
            if (!hasVoicebank)
            {
                CollectGuides();
                guideId = guides.Count > 0 ? guides[0].Id : Guides.None;
            }
            revision++;
            progress.Report(new InstallProgress(InstallPhase.Validating, "清单校验通过"));

            return BuildView(complete: false);
        }

        /// <summary>确认授权与字段后前进一步；本安装器只有一步，因此再前进即完成。</summary>
        public ValueTask<InstallView> NextAsync(InstallSubmission submission,
            IProgress<InstallProgress> progress, CancellationToken cancellationToken)
        {
            EnsureRevision(submission.ExpectedRevision);
            if (submission.StepId != StepConfirm)
            {
                throw new SingerInstallException("rvc.install.unknown-step", "未知步骤 " + submission.StepId);
            }

            if (!submission.Values.TryGetValue("accept", out var value)
                || value is not PluginValue.Boolean { Value: true })
            {
                throw new SingerInstallException("rvc.install.not-accepted",
                    "需要确认对该声库的使用授权", fieldId: "accept");
            }

            if (!hasVoicebank)
            {
                if (!submission.Values.TryGetValue("guide", out var guideValue)
                    || guideValue is not PluginValue.Selection selection
                    || string.IsNullOrEmpty(selection.Value))
                {
                    throw new SingerInstallException("rvc.install.guide-missing",
                        "请选择引导声库，否则只能发出元音", fieldId: "guide");
                }
                if (selection.Value != Guides.None && guides.All(item => item.Id != selection.Value))
                {
                    throw new SingerInstallException("rvc.install.guide-invalid",
                        "所选引导声库已不可用，请重新选择", fieldId: "guide");
                }
                guideId = selection.Value;
            }

            revision++;
            return ValueTask.FromResult(BuildView(complete: true));
        }

        public ValueTask<InstallView> BackAsync(long expectedRevision, CancellationToken cancellationToken)
        {
            // 单步安装没有可回退的步骤，但必须拒绝过期版本。
            EnsureRevision(expectedRevision);
            return ValueTask.FromResult(BuildView(complete: false));
        }

        /// <summary>列出可作引导声库的已安装 UTAU 歌手，排除 RVC 声库自身。</summary>
        void CollectGuides()
        {
            int index = 0;
            foreach (SingerRoot root in context.SingerRoots)
            {
                if (!Directory.Exists(root.Path))
                {
                    continue;
                }
                IEnumerable<Voicebank> banks;
                try
                {
                    banks = new VoicebankLoader(root.Path).SearchAll();
                }
                catch (Exception exception)
                {
                    context.Log.Write(new PluginDiagnostic("rvc.install.guide-scan", exception.Message,
                        PluginDiagnosticSeverity.Warning, Location: root.Path), exception);
                    continue;
                }
                foreach (Voicebank bank in banks)
                {
                    string location = Path.GetDirectoryName(bank.File) ?? string.Empty;
                    if (!File.Exists(Path.Combine(location, VoicebankLoader.kOtoIni)) ||
                        File.Exists(Path.Combine(location, RvcVoiceIds.ManifestFileName)))
                    {
                        continue;
                    }
                    string label = string.IsNullOrWhiteSpace(bank.Name) ? Path.GetFileName(location) : bank.Name;
                    guides.Add(($"g{index++}", location, label));
                }
            }
        }

        /// <summary>预检目标路径与重复身份，生成一次性计划。</summary>
        public async ValueTask<PreparedInstall> PrepareAsync(InstallTargetSelection target,
            InstallSubmission submission, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
        {
            // 预检只复核身份与目标；步骤版本由宿主保证先后顺序。
            if (manifest == null || singerDirectoryName == null)
            {
                throw new SingerInstallException("rvc.install.state-lost", "安装会话状态已失效，请重新选择文件");
            }

            var installTarget = context.InstallTargets.FirstOrDefault(item => item.Id == target.TargetId)
                ?? throw new SingerInstallException("rvc.install.target-invalid", "安装目标不可用");

            string destination = Path.Combine(installTarget.Path, singerDirectoryName);
            if (Directory.Exists(destination))
            {
                throw new SingerInstallException("rvc.install.duplicate",
                    "目标目录已存在同名声库：" + singerDirectoryName);
            }

            var reference = new SingerReference(RvcVoiceIds.Provider, RvcVoiceIds.Plugin + "/" + manifest.Id);
            var existing = await context.InstalledSingers.FindAsync(reference, cancellationToken).ConfigureAwait(false);
            if (!existing.IsEmpty)
            {
                throw new SingerInstallException("rvc.install.duplicate",
                    "已安装相同身份的声库：" + manifest.Name);
            }

            progress.Report(new InstallProgress(InstallPhase.Preparing, "准备发布位置"));
            prepared = new PreparedInstall(
                PlanId: Guid.NewGuid(),
                Revision: revision,
                InstallerId: RvcVoiceIds.Installer,
                TargetId: target.TargetId,
                Summary: $"{manifest.Name}（{manifest.SampleRate / 1000}k，{manifest.RvcVersion}）",
                DestinationPaths: ImmutableArray.Create(destination),
                Singers: ImmutableArray.Create(reference),
                Diagnostics: ImmutableArray<PluginDiagnostic>.Empty,
                RequiredBytes: context.Source.Length);
            return prepared;
        }

        /// <summary>解包到会话工作区后整目录发布，不覆盖既有内容。</summary>
        public async ValueTask<InstallResult> InstallAsync(Guid planId, IProgress<InstallProgress> progress,
            CancellationToken cancellationToken)
        {
            if (prepared == null || prepared.PlanId != planId)
            {
                throw new SingerInstallException("rvc.install.plan-stale", "安装计划已失效，请重新预检");
            }

            string relativeDirectory = Path.Combine("publish", singerDirectoryName!);
            string publishDirectory = context.Workspace.CreateDirectory(relativeDirectory);
            string localPath = await context.Source.GetLocalPathAsync(cancellationToken).ConfigureAwait(false);

            progress.Report(new InstallProgress(InstallPhase.Extracting, "解包声库"));
            using (var archive = ZipFile.OpenRead(localPath))
            {
                int done = 0;
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue;
                    }

                    // 由宿主校验压缩项只能写入本会话子目录，避免路径穿越。
                    string destinationPath = context.Files.ResolveEntryPath(publishDirectory, entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                    entry.ExtractToFile(destinationPath, overwrite: true);
                    done++;
                    progress.Report(new InstallProgress(InstallPhase.Extracting, entry.Name, done, archive.Entries.Count));
                }
            }

            // 包内没有声库时，把选中的 UTAU 歌手复制到 guide 子目录，并改写清单指向它。
            if (!hasVoicebank && guideId != Guides.None && manifest != null)
            {
                string? source = guides.FirstOrDefault(item => item.Id == guideId).Directory;
                if (!string.IsNullOrEmpty(source) && Directory.Exists(source))
                {
                    progress.Report(new InstallProgress(InstallPhase.Preparing, "复制引导声库"));
                    CopyDirectory(source, Path.Combine(publishDirectory, "guide"), cancellationToken);
                    manifest.Guide = "guide";
                    // 音素器必须与引导声库的 oto 别名匹配，因此以引导声库的默认值为准。
                    string phonemizer = ReadGuidePhonemizer(source);
                    if (!string.IsNullOrWhiteSpace(phonemizer))
                    {
                        manifest.Phonemizer = phonemizer;
                    }
                    File.WriteAllText(Path.Combine(publishDirectory, RvcVoiceIds.ManifestFileName),
                        JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
                }
            }

            progress.Report(new InstallProgress(InstallPhase.Publishing, "发布到歌手目录"));
            var location = await context.Files.PublishAsync(new PublishRequest(
                    relativeDirectory,
                    prepared.TargetId,
                    singerDirectoryName!,
                    InstallArtifactKind.Directory),
                progress, cancellationToken).ConfigureAwait(false);

            return new InstallResult(
                InstallResultStatus.Committed,
                ImmutableArray.Create(location),
                prepared.Singers,
                ImmutableArray<PluginDiagnostic>.Empty);
        }

        public ValueTask DisposeAsync()
        {
            prepared = null;
            return ValueTask.CompletedTask;
        }

        InstallView BuildView(bool complete)
        {
            var content = new List<InstallContent>
            {
                new(InstallContentKind.Information, "模型",
                    $"{manifest?.RvcVersion} / {manifest?.SampleRate / 1000}k / index={(!string.IsNullOrWhiteSpace(manifest?.Index) ? "有" : "无")}"),
                new(InstallContentKind.License, "使用授权",
                    "声库由其训练者提供，请自行确认声音使用与商用条款；插件不代为授权。"),
                new(InstallContentKind.FilePreview, "文件",
                    manifest?.Model ?? "model.onnx"),
            };
            var fields = new List<PluginFieldDescriptor>
            {
                new(
                    Id: "accept",
                    Label: "我已确认该声库允许被使用",
                    Kind: PluginFieldKind.Boolean,
                    IsRequired: true,
                    DefaultValue: new PluginValue.Boolean(false)),
            };

            if (!hasVoicebank)
            {
                content.Add(new InstallContent(InstallContentKind.Information, "引导声库",
                    guides.Count > 0
                        ? "包内没有 UTAU 声库：选中一个已安装歌手，由它负责唱出歌词，RVC 只换音色。"
                        : "包内没有 UTAU 声库，本机也没有可用的 UTAU 歌手；只能用正弦源，唱不出歌词。"));
                var options = new List<PluginFieldOption>();
                foreach (var guide in guides)
                {
                    options.Add(new PluginFieldOption(guide.Id, guide.Label));
                }
                options.Add(new PluginFieldOption(Guides.None, "无（正弦源，不能唱词）"));
                fields.Add(new PluginFieldDescriptor(
                    Id: "guide",
                    Label: "引导声库",
                    Kind: PluginFieldKind.Selection,
                    IsRequired: true,
                    DefaultValue: new PluginValue.Selection(guideId),
                    Options: ImmutableArray.CreateRange(options)));
            }

            var step = new InstallStep(
                Id: StepConfirm,
                Title: manifest?.Name ?? "RVC 声库",
                Content: ImmutableArray.CreateRange(content),
                Fields: ImmutableArray.CreateRange(fields),
                IsComplete: complete);

            return new InstallView(
                Revision: revision,
                Steps: ImmutableArray.Create(step),
                CurrentStepId: StepConfirm,
                CanGoBack: false,
                CanGoNext: !complete,
                CanPrepare: complete);
        }

        /// <summary>读取引导声库的默认音素器；失败时返回空，保留清单原值。</summary>
        static string ReadGuidePhonemizer(string directory)
        {
            try
            {
                var bank = new Voicebank
                {
                    File = Path.Combine(directory, VoicebankLoader.kCharTxt),
                    BasePath = directory,
                };
                VoicebankLoader.LoadInfo(bank, bank.File, directory);
                return bank.DefaultPhonemizer ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>递归复制引导声库文件，用于把已安装歌手并入声库包。</summary>
        static void CopyDirectory(string source, string destination, CancellationToken cancellationToken)
        {
            foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
            }
            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string target = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }

        void EnsureRevision(long expected)
        {
            if (expected != revision)
            {
                throw new SingerInstallException("rvc.install.stale-revision", "步骤状态已变化，请刷新后重试");
            }
        }

        /// <summary>目录名只保留安全字符；非法时回退到名称的哈希，避免路径注入。</summary>
        static string SanitizeDirectoryName(string id, string name)
        {
            string raw = string.IsNullOrWhiteSpace(id) ? name : id;
            var builder = new System.Text.StringBuilder(raw.Length);
            foreach (char character in raw)
            {
                builder.Append(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? char.ToLowerInvariant(character) : '-');
            }

            string candidate = builder.ToString().Trim('-');
            if (candidate.Length == 0)
            {
                candidate = "rvc-" + Math.Abs(raw.GetHashCode()).ToString("x8");
            }
            return candidate.Length > 64 ? candidate[..64] : candidate;
        }
    }
}
