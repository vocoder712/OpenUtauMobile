// 发现提供方：扫描宿主配置的歌手根目录，找出含清单的子目录。

using System.Collections.Immutable;
using System.IO;
using OpenUtauMobile.Plugin.Abstractions;

namespace RvcVoice
{
    /// <summary>在根目录中按目录结构发现 RVC 声库，并提供删除能力。</summary>
    internal sealed class RvcVoiceProvider : ISingerProvider
    {
        public string Id => RvcVoiceIds.Provider;

        public ImmutableArray<string> SingerTypeIds => ImmutableArray.Create(RvcVoiceIds.SingerType);

        /// <summary>只扫描根目录的直接子目录，不递归，避免把临时工作区当成声库。</summary>
        public ValueTask<SingerDiscoveryResult> DiscoverAsync(SingerDiscoveryContext context,
            IProgress<SingerDiscoveryProgress> progress, CancellationToken cancellationToken)
        {
            var entries = ImmutableArray.CreateBuilder<SingerDiscoveryEntry>();
            int scanned = 0;

            foreach (var root in context.Roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directory.Exists(root.Path))
                {
                    continue;
                }

                string[] candidates;
                try
                {
                    candidates = Directory.GetDirectories(root.Path);
                }
                catch (Exception exception)
                {
                    context.Log.Write(new PluginDiagnostic(
                        "rvc.discover.enumerate-failed",
                        $"无法读取目录 {root.Path}：{exception.Message}",
                        PluginDiagnosticSeverity.Warning));
                    continue;
                }

                foreach (string directory in candidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!File.Exists(Path.Combine(directory, RvcVoiceIds.ManifestFileName)))
                    {
                        continue;
                    }

                    scanned++;
                    var singer = RvcVoiceSinger.TryLoad(directory, out string? error);
                    if (singer == null)
                    {
                        entries.Add(new SingerDiscoveryEntry(
                            directory,
                            Path.GetFileName(directory),
                            SingerAvailability.Invalid));
                        context.Log.Write(new PluginDiagnostic(
                            "rvc.discover.invalid",
                            $"{directory}：{error}",
                            PluginDiagnosticSeverity.Warning,
                            Location: directory));
                        continue;
                    }

                    var availability = singer.Errors.Count > 0
                        ? SingerAvailability.Unsupported
                        : SingerAvailability.Ready;
                    entries.Add(new SingerDiscoveryEntry(directory, singer.Name, availability, singer));
                }

                progress.Report(new SingerDiscoveryProgress($"已扫描 {scanned} 个候选目录"));
            }

            // 发现完成后在后台预热共享内容编码器，省掉第一句的模型加载时间。
            if (entries.Count > 0)
            {
                _ = Task.Run(() => RvcVoicePipeline.PrewarmFeature(RvcBundledAssets.FeaturePath()), cancellationToken);
            }
            return ValueTask.FromResult(new SingerDiscoveryResult(entries.ToImmutable()));
        }

        public bool CanDelete(SingerDiscoveryEntry entry) => true;

        /// <summary>只删除发现范围内的目录，范围来自宿主当前授权，不沿用扫描时的旧授权。</summary>
        public ValueTask DeleteAsync(SingerDiscoveryEntry entry, SingerDeletionContext context,
            CancellationToken cancellationToken)
        {
            bool inRange = false;
            foreach (var root in context.Roots)
            {
                if (!root.CanWrite)
                {
                    continue;
                }
                string fullRoot = Path.GetFullPath(root.Path);
                string fullEntry = Path.GetFullPath(entry.Location);
                if (fullEntry.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    inRange = true;
                    break;
                }
            }

            if (!inRange)
            {
                throw new InvalidOperationException("该目录不在可写的歌手根目录内，已拒绝删除。");
            }

            Directory.Delete(entry.Location, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
