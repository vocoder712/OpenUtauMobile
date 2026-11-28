// 安装器：直接把 .pth 装成 RVC 歌手（手机内转换，不需要电脑）。
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text.Json;
using OpenUtau.Classic;
using OpenUtauMobile.Plugin.Abstractions;

namespace RvcVoice;

/// <summary>选择 .pth 文件后，在设备上转换成 ONNX 并发布为歌手。</summary>
internal sealed class PthInstaller : ISingerPackageInstaller
{
    /// <summary>安装器 ID。</summary>
    internal const string InstallerId = RvcVoiceIds.Plugin + ":installer-pth";

    public SingerInstallerDescriptor Descriptor => new(
        Id: InstallerId,
        DisplayName: "RVC 模型（.pth，手机内转换）",
        SingerTypeIds: ImmutableArray.Create(RvcVoiceIds.SingerType),
        Extensions: ImmutableArray.Create(".pth"));

    public ValueTask<ISingerInstallSession> CreateSessionAsync(SingerInstallContext context,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<ISingerInstallSession>(new Session(context));

    /// <summary>两步：确认模型信息与引导声库 → 转换并发布。</summary>
    private sealed class Session(SingerInstallContext context) : ISingerInstallSession
    {
        private const string StepConfirm = "confirm";
        private const string None = "none";

        private long revision = 1;
        private PthModelInfo? model;
        private string? featurePath;
        private string? sourcePath;
        private string? singerDirectoryName;
        private string name = string.Empty;
        private string guideId = None;
        private bool accepted;
        private bool preparedFlag;
        private PreparedInstall? prepared;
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
            name = Sanitize(Path.GetFileNameWithoutExtension(sourcePath));
            CollectGuides();
            guideId = guides.Count > 0 ? guides[0].Id : None;
            revision++;
            progress.Report(new InstallProgress(InstallPhase.Validating, PthVoiceConverter.Describe(model)));
            return BuildView(complete: false);
        }

        public ValueTask<InstallView> NextAsync(InstallSubmission submission,
            IProgress<InstallProgress> progress, CancellationToken cancellationToken)
        {
            EnsureRevision(submission.ExpectedRevision);
            if (submission.StepId != StepConfirm)
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.step", "未知步骤 " + submission.StepId);
            }
            ReadInputs(submission);
            if (!accepted)
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.not-accepted",
                    "需要确认对该模型的使用授权", fieldId: "accept");
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.name", "请填写歌手名称", fieldId: "name");
            }
            revision++;
            return ValueTask.FromResult(BuildView(complete: true));
        }

        public ValueTask<InstallView> BackAsync(long expectedRevision, CancellationToken cancellationToken)
        {
            EnsureRevision(expectedRevision);
            revision++;
            return ValueTask.FromResult(BuildView(complete: false));
        }

        public async ValueTask<PreparedInstall> PrepareAsync(InstallTargetSelection target,
            InstallSubmission submission, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
        {
            if (model == null || sourcePath == null)
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.state", "安装会话已失效，请重新选择文件");
            }
            ReadInputs(submission);
            InstallTarget installTarget = context.InstallTargets.FirstOrDefault(item => item.Id == target.TargetId)
                ?? throw new SingerInstallException("amucn.rvcvoice.pth.target", "安装目标不可用");
            singerDirectoryName = Sanitize(name);
            string destination = Path.Combine(installTarget.Path, singerDirectoryName);
            if (Directory.Exists(destination))
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.duplicate",
                    "目标目录已存在同名声库：" + singerDirectoryName, fieldId: "name");
            }
            var reference = new SingerReference(RvcVoiceIds.Provider, RvcVoiceIds.Plugin + "/" + singerDirectoryName);
            ImmutableArray<InstalledSingerLocation> existing =
                await context.InstalledSingers.FindAsync(reference, cancellationToken).ConfigureAwait(false);
            if (!existing.IsEmpty)
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.duplicate", "已安装相同身份的声库：" + name);
            }

            progress.Report(new InstallProgress(InstallPhase.Preparing, "准备转换"));
            preparedFlag = true;
            prepared = new PreparedInstall(
                PlanId: Guid.NewGuid(),
                Revision: revision,
                InstallerId: InstallerId,
                TargetId: target.TargetId,
                Summary: $"{name}（{PthVoiceConverter.Describe(model!)}）",
                DestinationPaths: ImmutableArray.Create(destination),
                Singers: ImmutableArray.Create(new SingerReference(RvcVoiceIds.Provider,
                    RvcVoiceIds.Plugin + "/" + singerDirectoryName)),
                Diagnostics: ImmutableArray<PluginDiagnostic>.Empty,
                RequiredBytes: context.Source.Length is { } length ? length * 2 : (long?)null);
            return prepared;
        }

        public async ValueTask<InstallResult> InstallAsync(Guid planId, IProgress<InstallProgress> progress,
            CancellationToken cancellationToken)
        {
            if (!preparedFlag || prepared == null || prepared.PlanId != planId || model == null || sourcePath == null)
            {
                throw new SingerInstallException("amucn.rvcvoice.pth.plan-stale", "安装计划已失效，请重新检查");
            }
            PreparedInstall plan = prepared;
            prepared = null;

            string relative = Path.Combine("publish", singerDirectoryName!);
            string publishDirectory = context.Workspace.CreateDirectory(relative);

            progress.Report(new InstallProgress(InstallPhase.Preparing, "解析 .pth 并填充骨架"));
            byte[] onnx = await Task.Run(() => PthVoiceConverter.Convert(model!, out _, out _), cancellationToken)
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

            string guideField = string.Empty;
            string phonemizer = string.Empty;
            if (guideId != None)
            {
                var guide = guides.FirstOrDefault(item => item.Id == guideId);
                if (!string.IsNullOrEmpty(guide.Directory) && Directory.Exists(guide.Directory))
                {
                    progress.Report(new InstallProgress(InstallPhase.Publishing, "复制引导声库"));
                    CopyDirectory(guide.Directory, Path.Combine(publishDirectory, "guide"), cancellationToken);
                    guideField = "guide";
                    phonemizer = ReadGuidePhonemizer(guide.Directory);
                }
            }

            var manifest = new RvcVoiceManifest
            {
                Id = singerDirectoryName!,
                Name = name,
                Model = "model.onnx",
                Feature = featureName,
                Index = string.Empty,
                SampleRate = model.SampleRate,
                RvcVersion = model.Version,
                F0 = model.HasF0,
                FramesPerChunk = PthVoiceConverter.FramesPerChunk,
                OverlapFrames = PthVoiceConverter.OverlapFrames,
                SamplesPerFrame = model.SampleRate / 100,
                FeatureFps = PthVoiceConverter.FeatureFps,
                Guide = guideField,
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
            if (submission.Values.TryGetValue("accept", out PluginValue? value) &&
                value is PluginValue.Boolean flag)
            {
                accepted = flag.Value;
            }
            if (submission.Values.TryGetValue("name", out PluginValue? nameValue) &&
                nameValue is PluginValue.Text text && !string.IsNullOrWhiteSpace(text.Value))
            {
                name = text.Value.Trim();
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

        private InstallView BuildView(bool complete)
        {
            var content = new List<InstallContent>
            {
                new(InstallContentKind.Information, "模型",
                    model == null ? "—" : PthVoiceConverter.Describe(model)),
                new(InstallContentKind.Information, "内容编码器",
                    featurePath == null
                        ? "没找到 feature.onnx：请放到 .pth 同目录，或先装一个带 feature.onnx 的 RVC 声库"
                        : Path.GetFileName(featurePath)),
                new(InstallContentKind.License, "使用授权",
                    "模型由其训练者提供，请自行确认声音使用与商用条款；插件不代为授权。"),
            };
            var fields = new List<PluginFieldDescriptor>
            {
                new(Id: "name", Label: "歌手名称", Kind: PluginFieldKind.Text,
                    IsRequired: true, DefaultValue: new PluginValue.Text(name)),
            };
            if (guides.Count > 0)
            {
                var options = new List<PluginFieldOption>();
                foreach (var guide in guides)
                {
                    options.Add(new PluginFieldOption(guide.Id, guide.Label));
                }
                options.Add(new PluginFieldOption(None, "无（正弦源，不能唱词）"));
                fields.Add(new PluginFieldDescriptor(
                    Id: "guide",
                    Label: "引导声库（决定唱什么词）",
                    Kind: PluginFieldKind.Selection,
                    IsRequired: true,
                    DefaultValue: new PluginValue.Selection(guideId),
                    Options: ImmutableArray.CreateRange(options)));
            }
            fields.Add(new PluginFieldDescriptor(
                Id: "accept",
                Label: "我已确认该模型允许被使用",
                Kind: PluginFieldKind.Boolean,
                IsRequired: true,
                DefaultValue: new PluginValue.Boolean(accepted)));

            var diagnostics = new List<PluginDiagnostic>();
            if (model != null && !model.HasF0)
            {
                diagnostics.Add(new("amucn.rvcvoice.pth.no-f0", "只支持带 f0 的 v2 模型。"));
            }
            if (model != null && model.Speakers > 1)
            {
                diagnostics.Add(new("amucn.rvcvoice.pth.multi-speaker",
                    $"该模型有 {model.Speakers} 个说话人，当前只用 0 号。",
                    PluginDiagnosticSeverity.Information));
            }
            if (featurePath == null)
            {
                diagnostics.Add(new("amucn.rvcvoice.pth.no-feature",
                    "缺内容编码器（feature.onnx）：放到 .pth 同目录，或先装一个自带 feature.onnx 的 RVC 声库。"));
            }

            var step = new InstallStep(StepConfirm, name.Length > 0 ? name : "RVC 模型",
                ImmutableArray.CreateRange(content), ImmutableArray.CreateRange(fields), IsComplete: complete);
            return new InstallView(
                Revision: revision,
                Steps: ImmutableArray.Create(step),
                CurrentStepId: StepConfirm,
                CanGoBack: false,
                CanGoNext: !complete,
                CanPrepare: complete,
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
            var builder = new System.Text.StringBuilder(raw.Length);
            foreach (char character in raw)
            {
                builder.Append(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '-');
            }
            string candidate = builder.ToString().Trim('-');
            if (candidate.Length == 0)
            {
                candidate = "rvc-" + Math.Abs(raw.GetHashCode()).ToString("x8", CultureInfo.InvariantCulture);
            }
            return candidate.Length > 64 ? candidate[..64] : candidate;
        }
    }
}
