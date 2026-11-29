// 安装器：直接把 .pth 装成 RVC 歌手（手机内转换，不需要电脑）。
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text.Json;
using OpenUtau.Classic;
using OpenUtauMobile.Plugin.Abstractions;

namespace RvcVoice;

/// <summary>选择 .pth 文件后，在设备上转换成 ONNX，并分两页收集歌手信息后发布。</summary>
internal sealed class PthInstaller : ISingerPackageInstaller
{
    /// <summary>安装器 ID。</summary>
    internal const string InstallerId = RvcVoiceIds.Plugin + ":installer-pth";

    public SingerInstallerDescriptor Descriptor => new(
        Id: InstallerId,
        DisplayName: "RVC（.pth文件）",
        SingerTypeIds: ImmutableArray.Create(RvcVoiceIds.SingerType),
        Extensions: ImmutableArray.Create(".pth"));

    public ValueTask<ISingerInstallSession> CreateSessionAsync(SingerInstallContext context,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<ISingerInstallSession>(new Session(context));

    /// <summary>两页安装：先确认模型与引导声库，再填写歌手信息。</summary>
    private sealed class Session(SingerInstallContext context) : ISingerInstallSession
    {
        private const string StepModel = "model";
        private const string StepIndex = "index";
        private const string StepInfo = "info";
        private const string None = "none";

        private long revision = 1;
        private string step = StepModel;
        private PthModelInfo? model;
        private string? featurePath;
        private string? sourcePath;
        private string? singerDirectoryName;
        private PreparedInstall? prepared;

        private string name = string.Empty;
        private string author = string.Empty;
        private string version = string.Empty;
        private string web = string.Empty;
        private string avatarPath = string.Empty;
        private string indexPath = string.Empty;
        private string guideId = None;
        private int speakerIndex;
        private bool accepted;
        private readonly List<(string Id, string Directory, string Label)> guides = new();

        public async ValueTask<InstallView> AnalyzeAsync(IProgress<InstallProgress> progress,
            CancellationToken cancellationToken)
        {
            progress.Report(new InstallProgress(InstallPhase.Analyzing, "读取 .pth"));
            sourcePath = await context.Source.GetLocalPathAsync(cancellationToken).ConfigureAwait(false);
            if (!sourcePath.EndsWith(".pth", StringComparison.OrdinalIgnoreCase))
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.type", "请选择 .pth 文件。");
            }

            model = await Task.Run(() => PthVoiceConverter.Inspect(sourcePath), cancellationToken)
                .ConfigureAwait(false);
            featurePath = PthVoiceConverter.FindFeatureModel(Path.GetDirectoryName(sourcePath) ?? string.Empty);
            name = Path.GetFileNameWithoutExtension(sourcePath);
            CollectGuides();
            guideId = guides.Count > 0 ? guides[0].Id : None;
            revision++;
            progress.Report(new InstallProgress(InstallPhase.Validating, PthVoiceConverter.Describe(model)));
            return BuildView();
        }

        public ValueTask<InstallView> NextAsync(InstallSubmission submission,
            IProgress<InstallProgress> progress, CancellationToken cancellationToken)
        {
            EnsureRevision(submission.ExpectedRevision);
            ReadInputs(submission);
            if (step == StepModel)
            {
                if (!accepted)
                {
                    throw new SingerInstallException("amucn.rvcvoice.pth.not-accepted",
                        "需要确认对该模型的使用授权", fieldId: "accept");
                }
                step = StepIndex;
            }
            else if (step == StepIndex)
            {
                if (!string.IsNullOrWhiteSpace(indexPath) && !File.Exists(indexPath))
                {
                    throw new SingerInstallException("amucn.rvcvoice.pth.index-missing",
                        "索引文件不存在，请重新选择或留空", fieldId: "index");
                }
                step = StepInfo;
            }
            else if (string.IsNullOrWhiteSpace(name))
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.name", "请填写歌手名称", fieldId: "name");
            }
            revision++;
            return ValueTask.FromResult(BuildView());
        }

        public ValueTask<InstallView> BackAsync(long expectedRevision, CancellationToken cancellationToken)
        {
            EnsureRevision(expectedRevision);
            step = step switch
            {
                StepInfo => StepIndex,
                StepIndex => StepModel,
                _ => StepModel,
            };
            revision++;
            return ValueTask.FromResult(BuildView());
        }

        public ValueTask<PreparedInstall> PrepareAsync(InstallTargetSelection target,
            InstallSubmission submission, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
        {
            if (model == null || sourcePath == null)
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.state", "安装会话已失效，请重新选择文件");
            }
            ReadInputs(submission);
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.name", "请填写歌手名称", fieldId: "name");
            }
            InstallTarget installTarget = context.InstallTargets.FirstOrDefault(item => item.Id == target.TargetId)
                ?? throw new SingerInstallException("amucn.rvcvoice.pth.target", "安装目标不可用");
            singerDirectoryName = Sanitize(name);
            string destination = Path.Combine(installTarget.Path, singerDirectoryName);
            if (Directory.Exists(destination) || File.Exists(destination))
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.duplicate",
                    "目标目录已存在同名声库：" + singerDirectoryName, fieldId: "name");
            }

            progress.Report(new InstallProgress(InstallPhase.Preparing, "准备转换"));
            prepared = new PreparedInstall(
                PlanId: Guid.NewGuid(),
                Revision: revision,
                InstallerId: InstallerId,
                TargetId: target.TargetId,
                Summary: $"{name}（{PthVoiceConverter.Describe(model)}）",
                DestinationPaths: ImmutableArray.Create(destination),
                Singers: ImmutableArray.Create(new SingerReference(RvcVoiceIds.Provider,
                    RvcVoiceIds.Plugin + "/" + singerDirectoryName)),
                Diagnostics: ImmutableArray<PluginDiagnostic>.Empty,
                RequiredBytes: context.Source.Length is { } length ? length * 2 : (long?)null);
            return ValueTask.FromResult(prepared);
        }

        public async ValueTask<InstallResult> InstallAsync(Guid planId, IProgress<InstallProgress> progress,
            CancellationToken cancellationToken)
        {
            if (prepared == null || prepared.PlanId != planId || model == null || sourcePath == null)
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.plan-stale", "安装计划已失效，请重新检查");
            }
            PreparedInstall plan = prepared;
            prepared = null;
            string relative = Path.Combine("publish", singerDirectoryName!);
            string publishDirectory = context.Workspace.CreateDirectory(relative);

            progress.Report(new InstallProgress(InstallPhase.Preparing, "解析 .pth 并填充骨架"));
            byte[] onnx = await Task.Run(
                    () => PthVoiceConverter.Convert(model!, out _, out _, speakerIndex), cancellationToken)
                .ConfigureAwait(false);

            progress.Report(new InstallProgress(InstallPhase.Publishing, "写入模型"));
            await File.WriteAllBytesAsync(Path.Combine(publishDirectory, "model.onnx"), onnx, cancellationToken)
                .ConfigureAwait(false);

            string featureName = string.Empty;
            if (!string.IsNullOrEmpty(featurePath) && File.Exists(featurePath))
            {
                featureName = "feature.onnx";
                File.Copy(featurePath, Path.Combine(publishDirectory, featureName), overwrite: true);
            }
            // 没有外部编码器时留空，渲染时用插件内置的共享模型（所有歌手共用一份，省空间）。

            string indexName = string.Empty;
            if (!string.IsNullOrWhiteSpace(indexPath) && File.Exists(indexPath))
            {
                progress.Report(new InstallProgress(InstallPhase.Preparing, "处理检索索引"));
                if (indexPath.EndsWith(".npy", StringComparison.OrdinalIgnoreCase))
                {
                    indexName = "index.npy";
                    File.Copy(indexPath, Path.Combine(publishDirectory, indexName), overwrite: true);
                }
                else
                {
                    FloatMatrix matrix = await Task.Run(() => FaissIndexReader.Load(indexPath), cancellationToken)
                        .ConfigureAwait(false);
                    indexName = "index.npy";
                    FaissIndexReader.WriteNpy16(Path.Combine(publishDirectory, indexName), matrix);
                }
            }

            string avatarName = string.Empty;
            if (!string.IsNullOrWhiteSpace(avatarPath) && File.Exists(avatarPath))
            {
                string extension = Path.GetExtension(avatarPath);
                avatarName = "avatar" + (extension.Length > 0 ? extension : ".png");
                File.Copy(avatarPath, Path.Combine(publishDirectory, avatarName), overwrite: true);
            }

            string guideField = string.Empty;
            string phonemizer = string.Empty;
            if (guideId != None)
            {
                var guide = guides.FirstOrDefault(item => item.Id == guideId);
                if (!string.IsNullOrEmpty(guide.Directory) && Directory.Exists(guide.Directory))
                {
                    // 直接引用已安装的引导歌手：不复制文件，也不会让它在歌手列表里多出一条。
                    guideField = Path.GetFullPath(guide.Directory);
                    phonemizer = ReadGuidePhonemizer(guide.Directory);
                }
            }

            var manifest = new RvcVoiceManifest
            {
                Id = singerDirectoryName!,
                Name = name,
                Speaker = speakerIndex,
                Author = author,
                Version = version,
                Web = web,
                Model = "model.onnx",
                Feature = featureName,
                Index = indexName,
                SampleRate = model.SampleRate,
                RvcVersion = model.Version,
                F0 = model.HasF0,
                FramesPerChunk = PthVoiceConverter.FramesPerChunk,
                OverlapFrames = PthVoiceConverter.OverlapFrames,
                SamplesPerFrame = model.SampleRate / 100,
                FeatureFps = PthVoiceConverter.FeatureFps,
                Guide = guideField,
                Avatar = avatarName,
                Phonemizer = phonemizer,
            };
            File.WriteAllText(Path.Combine(publishDirectory, RvcVoiceIds.ManifestFileName),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

            progress.Report(new InstallProgress(InstallPhase.Publishing, "发布到歌手目录"));
            PublishedLocation location = await context.Files.PublishAsync(new PublishRequest(
                    relative, plan.TargetId, singerDirectoryName!, InstallArtifactKind.Directory),
                progress, cancellationToken).ConfigureAwait(false);
            return new InstallResult(InstallResultStatus.Committed, ImmutableArray.Create(location),
                plan.Singers, ImmutableArray<PluginDiagnostic>.Empty);
        }

        public ValueTask DisposeAsync()
        {
            prepared = null;
            return ValueTask.CompletedTask;
        }

        private void ReadInputs(InstallSubmission submission)
        {
            if (submission.Values.TryGetValue("accept", out PluginValue? value) && value is PluginValue.Boolean flag)
            {
                accepted = flag.Value;
            }
            if (submission.Values.TryGetValue("name", out PluginValue? nameValue) &&
                nameValue is PluginValue.Text nameText && !string.IsNullOrWhiteSpace(nameText.Value))
            {
                name = nameText.Value.Trim();
            }
            if (submission.Values.TryGetValue("author", out PluginValue? authorValue) && authorValue is PluginValue.Text authorText)
            {
                author = authorText.Value.Trim();
            }
            if (submission.Values.TryGetValue("version", out PluginValue? versionValue) && versionValue is PluginValue.Text versionText)
            {
                version = versionText.Value.Trim();
            }
            if (submission.Values.TryGetValue("web", out PluginValue? webValue) && webValue is PluginValue.Text webText)
            {
                web = webText.Value.Trim();
            }
            if (submission.Values.TryGetValue("avatar", out PluginValue? avatarValue) &&
                avatarValue is PluginValue.Path avatar && !avatar.IsDirectory)
            {
                avatarPath = avatar.Value;
            }
            if (submission.Values.TryGetValue("speaker", out PluginValue? speakerValue) &&
                speakerValue is PluginValue.Selection speaker &&
                int.TryParse(speaker.Value, out int parsedSpeaker))
            {
                speakerIndex = parsedSpeaker;
            }
            if (submission.Values.TryGetValue("index", out PluginValue? indexValue) &&
                indexValue is PluginValue.Path indexFile && !indexFile.IsDirectory)
            {
                indexPath = indexFile.Value;
            }
            if (submission.Values.TryGetValue("guide", out PluginValue? guideValue) &&
                guideValue is PluginValue.Selection selection && !string.IsNullOrEmpty(selection.Value))
            {
                guideId = selection.Value;
            }
        }

        private void CollectGuides()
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
                    context.Log.Write(new PluginDiagnostic("amucn.rvcvoice.pth.guide-scan", exception.Message,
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

        private const string indexNoIndexHint = "支持 faiss 的 IVF-Flat .index（如 added_IVF760_Flat.index）或现成 .npy；装了会转成 float16 存进声库。";

        private InstallView BuildView()
        {
            var modelContent = new List<InstallContent>
            {
                new(InstallContentKind.Information, "模型", model == null ? "—" : PthVoiceConverter.Describe(model)),
                new(InstallContentKind.Information, "内容编码器",
                    featurePath != null ? Path.GetFileName(featurePath)
                        : PthVoiceConverter.HasBundledFeature ? "使用内置内容编码器" : "未找到"),
                new(InstallContentKind.License, "使用授权",
                    "模型由其训练者提供，请自行确认声音使用与商用条款；插件不代为授权。"),
            };
            var modelFields = new List<PluginFieldDescriptor>();
            if (guides.Count > 0)
            {
                var options = new List<PluginFieldOption>();
                foreach (var guide in guides)
                {
                    options.Add(new PluginFieldOption(guide.Id, guide.Label));
                }
                options.Add(new PluginFieldOption(None, "无（正弦源，不能唱词）"));
                modelFields.Add(new PluginFieldDescriptor(
                    Id: "guide",
                    Label: "引导声库（决定唱什么词）",
                    Kind: PluginFieldKind.Selection,
                    IsRequired: true,
                    DefaultValue: new PluginValue.Selection(guideId),
                    Options: ImmutableArray.CreateRange(options)));
            }
            if (model is { Speakers: > 1 })
            {
                var speakerOptions = new List<PluginFieldOption>();
                for (int i = 0; i < model.Speakers; i++)
                {
                    speakerOptions.Add(new PluginFieldOption(i.ToString(CultureInfo.InvariantCulture), $"说话人 {i}"));
                }
                modelFields.Add(new PluginFieldDescriptor(
                    Id: "speaker",
                    Label: "说话人",
                    Kind: PluginFieldKind.Selection,
                    IsRequired: true,
                    DefaultValue: new PluginValue.Selection(
                        Math.Clamp(speakerIndex, 0, model.Speakers - 1).ToString(CultureInfo.InvariantCulture)),
                    Description: $"这个模型有 {model.Speakers} 个说话人，默认 0 号",
                    Options: ImmutableArray.CreateRange(speakerOptions)));
            }

            modelFields.Add(new PluginFieldDescriptor(
                Id: "accept",
                Label: "我已确认该模型允许被使用",
                Kind: PluginFieldKind.Boolean,
                IsRequired: true,
                DefaultValue: new PluginValue.Boolean(accepted)));

            var infoFields = new List<PluginFieldDescriptor>
            {
                new("name", "歌手名称", PluginFieldKind.Text, new PluginValue.Text(name),
                    "歌手列表里显示的名字", IsRequired: true),
                new("author", "作者", PluginFieldKind.Text, new PluginValue.Text(author), "可留空"),
                new("version", "版本", PluginFieldKind.Text, new PluginValue.Text(version), "可留空"),
                new("web", "主页", PluginFieldKind.Text, new PluginValue.Text(web), "可留空"),
                new("avatar", "头像", PluginFieldKind.File, null, "可选，png/jpg/webp",
                    FileExtensions: ImmutableArray.Create(".png", ".jpg", ".jpeg", ".webp", ".bmp")),
            };

            var indexContent = new List<InstallContent>
            {
                new(InstallContentKind.Information, "检索索引（可选）",
                    "训练时配布的索引能让音色更贴近；支持 FAISS 的 .index 与 .npy，转换在手机内完成。"),
                new(InstallContentKind.Information, "格式",
                    indexNoIndexHint),
            };
            var indexFields = new List<PluginFieldDescriptor>
            {
                new("index", "索引文件", PluginFieldKind.File, null, "留空则不使用检索索引",
                    FileExtensions: ImmutableArray.Create(".index", ".npy")),
            };

            var steps = ImmutableArray.Create(
                new InstallStep(StepModel, "确认模型", ImmutableArray.CreateRange(modelContent),
                    ImmutableArray.CreateRange(modelFields)),
                new InstallStep(StepIndex, "检索索引", ImmutableArray.CreateRange(indexContent),
                    ImmutableArray.CreateRange(indexFields)),
                new InstallStep(StepInfo, "歌手信息", ImmutableArray<InstallContent>.Empty,
                    ImmutableArray.CreateRange(infoFields)));

            var diagnostics = new List<PluginDiagnostic>();
            if (model != null && !model.HasF0)
            {
                diagnostics.Add(new("amucn.rvcvoice.pth.no-f0", "只支持带 f0 的 v2 模型。"));
            }
            if (featurePath == null && !PthVoiceConverter.HasBundledFeature)
            {
                diagnostics.Add(new("amucn.rvcvoice.pth.no-feature",
                    "缺内容编码器（feature.onnx），请放到 .pth 同目录。"));
            }

            return new InstallView(
                Revision: revision,
                Steps: steps,
                CurrentStepId: step,
                CanGoBack: step != StepModel,
                CanGoNext: step != StepInfo,
                CanPrepare: step == StepInfo,
                Diagnostics: ImmutableArray.CreateRange(diagnostics));
        }

        private void EnsureRevision(long expected)
        {
            if (expected != revision)
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.stale", "步骤状态已变化，请重新检查");
            }
        }

        private static string ReadGuidePhonemizer(string directory)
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

        private static void CopyDirectory(string source, string destination, CancellationToken cancellationToken)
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

        private static string Sanitize(string raw)
        {
            // 允许中文等 Unicode 名称，只替换文件系统非法字符。
            char[] invalid = Path.GetInvalidFileNameChars();
            var builder = new System.Text.StringBuilder(raw.Length);
            foreach (char character in raw)
            {
                builder.Append(invalid.Contains(character) || char.IsControl(character) ? '-' : character);
            }
            string candidate = builder.ToString().Trim().Trim('-', '.');
            if (candidate.Length == 0)
            {
                candidate = "rvc-" + Math.Abs(raw.GetHashCode()).ToString("x8", CultureInfo.InvariantCulture);
            }
            return candidate.Length > 64 ? candidate[..64] : candidate;
        }
    }
}
