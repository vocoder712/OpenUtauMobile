using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Render;
using OpenUtau.Core.Vogen;
using OpenUtauMobile.Plugin.Abstractions;
using Serilog;

namespace OpenUtauMobile.Services.SingerPlugins
{
    /// <summary>保留提供方归属的发现候选，用于卸载及安装定位。</summary>
    public sealed record SingerCandidate(string ProviderId, USinger Singer);

    /// <summary>串行发现、合并和发布歌手；工程引用更新后才释放被替换实例。</summary>
    public sealed class SingerDiscoveryService : ICmdSubscriber
    {
        public static SingerDiscoveryService Instance { get; } = new();
        private readonly SemaphoreSlim gate = new(1, 1);
        private ImmutableArray<SingerCandidate> candidates = [];
        private bool subscribed;
        private long legacyGeneration;
        private int pendingRefreshes;
        private readonly ConditionalWeakTable<USinger, object> providerInstances = new();
        /// <summary>保留目录按 ID 合并前的歌手，供操作、卸载及安装定位使用。</summary>
        internal ImmutableArray<SingerCandidate> Candidates => candidates;
        /// <summary>仅在最终目录和工程引用都已更新后触发。</summary>
        public event Action? Changed;
        /// <summary>是否有正在执行或等待目录锁的扫描。</summary>
        internal bool IsRefreshing => Volatile.Read(ref pendingRefreshes) > 0;
        /// <summary>扫描忙碌状态变化时在 UI 线程通知。</summary>
        internal event Action? RefreshStateChanged;

        /// <summary>在 Core 初始化后接入旧通知；新调用方直接等待 RefreshAsync。</summary>
        public void Initialize()
        {
            if (subscribed) return;
            subscribed = true;
            DocManager.Inst.AddSubscriber(this);
        }

        /// <summary>目录维护与扫描互斥，无论维护成功与否都重新发布目录。</summary>
        internal async Task MaintainAsync(Func<Task> operation)
        {
            await gate.WaitAsync();
            try { await operation(); }
            finally
            {
                gate.Release();
                await RefreshAsync();
            }
        }

        /// <summary>提交期间阻止扫描看见尚未发布完整的目标卷暂存内容。</summary>
        internal async Task<T> WithCatalogLockAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try { return await operation(); }
            finally { gate.Release(); }
        }

        /// <summary>安装提交后在后台重扫，扫描独立于安装会话。</summary>
        internal void RequestRefresh() => _ = RefreshAndLogAsync(scanBuiltins: true);

        /// <summary>刷新歌手目录，从请求排队到结束都记录扫描状态。</summary>
        public async Task RefreshAsync(CancellationToken cancellationToken = default, bool scanBuiltins = true)
        {
            if (Interlocked.Increment(ref pendingRefreshes) == 1)
                Dispatcher.UIThread.Post(() => RefreshStateChanged?.Invoke());
            try
            {
                await Task.Run(() => RefreshCoreAsync(cancellationToken, scanBuiltins), cancellationToken);
            }
            finally
            {
                if (Interlocked.Decrement(ref pendingRefreshes) == 0)
                    Dispatcher.UIThread.Post(() => RefreshStateChanged?.Invoke());
            }
        }

        /// <summary>扫描不修改公共目录，所有变更在 UI 线程一次性发布。</summary>
        private async Task RefreshCoreAsync(CancellationToken cancellationToken, bool scanBuiltins)
        {
            await gate.WaitAsync(cancellationToken);
            List<USinger> owned = [];
            List<USinger> offered = [];
            try
            {
                long generation = Interlocked.Read(ref legacyGeneration);
                HashSet<USinger> previous = await Dispatcher.UIThread.InvokeAsync(() =>
                    SingerManager.Inst.Singers.Values.ToHashSet<USinger>(ReferenceEqualityComparer.Instance));
                SingerPluginSnapshot registry = SingerPluginService.Registry.Snapshot;
                ImmutableArray<SingerRoot> roots = SingerPluginRuntime.Roots();
                List<USinger> found = scanBuiltins
                    ? await Task.Run(() => ClassicSingerLoader.FindAllSingers().Concat(VogenSingerLoader.FindAllSingers()).ToList(), cancellationToken)
                    : await Dispatcher.UIThread.InvokeAsync(() => SingerManager.Inst.Singers.Values
                        .Where(singer => !providerInstances.TryGetValue(singer, out _)).ToList());
                if (scanBuiltins) owned.AddRange(found);
                List<SingerCandidate> entries = [];
                foreach (RegisteredSingerProvider provider in registry.Providers.Values.OrderBy(item => item.Id, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SingerPluginRuntime.PluginLog log = new(provider.PluginId);
                    try
                    {
                        CultureInfo culture = CultureInfo.CurrentUICulture;
                        ImmutableArray<USinger> singers = await Task.Run(async () =>
                        {
                            SingerDiscoveryContext context = new(roots, culture, SingerPluginRuntime.Storage(provider.PluginId), log);
                            return await provider.Instance.DiscoverAsync(context, new Progress<SingerDiscoveryProgress>(), cancellationToken);
                        }, cancellationToken);
                        foreach (USinger singer in singers.IsDefault ? [] : singers)
                        {
                            try
                            {
                                bool seen = providerInstances.TryGetValue(singer, out _) || previous.Contains(singer);
                                if (!seen)
                                {
                                    owned.Add(singer);
                                    offered.Add(singer);
                                }
                                if (seen || !registry.TypesByBridge.TryGetValue(singer.SingerType, out RegisteredSingerType? type) ||
                                    !provider.SingerTypeIds.Contains(type.Descriptor.Id) || !type.Descriptor.IsAvailable ||
                                    string.IsNullOrWhiteSpace(singer.Id) || !singer.Found || !RendererReady(singer))
                                {
                                    log.Write(new("discovery.invalid-singer", "歌手实例或渲染器不可用。", Location: singer.Location));
                                    continue;
                                }
                                found.Add(singer);
                                entries.Add(new(provider.Id, singer));
                            }
                            catch (Exception exception)
                            {
                                log.Write(new("discovery.invalid-singer", exception.Message, Location: provider.Id), exception);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception exception)
                    {
                        PluginDiagnostic diagnostic = new("discovery.failed", exception.Message, Location: provider.Id);
                        log.Write(diagnostic, exception);
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != Interlocked.Read(ref legacyGeneration)) return;
                    Publish(found, entries, scanBuiltins);
                });
            }
            finally
            {
                // 取消或失败时也释放新实例，但不能触碰仍在公共目录里的旧实例。
                HashSet<USinger> retained = await Dispatcher.UIThread.InvokeAsync(() =>
                    SingerManager.Inst.Singers.Values.ToHashSet<USinger>(ReferenceEqualityComparer.Instance));
                foreach (USinger singer in offered)
                    providerInstances.GetValue(singer, _ => new object());
                foreach (USinger singer in owned.Distinct<USinger>(ReferenceEqualityComparer.Instance))
                {
                    if (!retained.Contains(singer)) DisposeSinger(singer);
                }
                gate.Release();
            }
        }

        private static bool RendererReady(USinger singer)
        {
            try
            {
                string[] renderers = SingerPluginService.Registry.GetSupportedRenderers(singer.SingerType);
                return renderers.Length > 0 && renderers.All(id => Renderers.GetOrCreate(id)?.SingerType == singer.SingerType);
            }
            catch { return false; }
        }

        /// <summary>合并按 ID 保留首个，重复项沿用现有警告通知。</summary>
        private void Publish(List<USinger> found, List<SingerCandidate> entries, bool refreshLegacy)
        {
            USinger[] old = SingerManager.Inst.Singers.Values.ToArray();
            Dictionary<string, USinger> next = found.GroupBy(item => item.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            SingerManager.Inst.Singers.Clear();
            foreach (KeyValuePair<string, USinger> item in next) SingerManager.Inst.Singers.Add(item.Key, item.Value);
            SingerManager.Inst.SingerGroups.Clear();
            foreach (IGrouping<USingerType, USinger> group in next.Values.GroupBy(item => item.SingerType))
                SingerManager.Inst.SingerGroups.Add(group.Key, group.OrderBy(item => item.LocalizedName, StringComparer.CurrentCulture).ToList());
            if (refreshLegacy)
            {
                ExternalSingerPluginService.RefreshSingers();
                next = SingerManager.Inst.Singers.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
            }
            // 插件程序集错误由启动错误通知展示，不能伪装成不可用歌手占据管理列表。
            foreach (UTrack track in DocManager.Inst.Project.tracks)
            {
                string? id = track.Singer?.Id ?? track.singer;
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (next.TryGetValue(id, out USinger? replacement)) track.Singer = replacement;
                else
                {
                    if (track.Singer?.Found == true) track.Singer = new UnavailableSinger(id, track.Singer.Name, track.Singer.SingerType);
                }
            }
            candidates = [.. entries];
            HashSet<USinger> retained = next.Values.ToHashSet<USinger>(ReferenceEqualityComparer.Instance);
            try { DocManager.Inst.ExecuteCmd(new SingersRefreshedNotification()); }
            finally { foreach (USinger singer in old) if (!retained.Contains(singer)) DisposeSinger(singer); }
            foreach (IGrouping<string, USinger> group in found.GroupBy(item => item.Id).Where(group => group.Count() > 1))
                DocManager.Inst.ExecuteCmd(new WarningNotification($"singers.duplicate:{group.Key}",
                    "warnings.singers.duplicate", "warnings.singers.duplicate.detail", group.Key,
                    group.First().Location, string.Join("\n", group.Skip(1).Select(item => item.Location))));
            foreach (Delegate handler in Changed?.GetInvocationList() ?? [])
                try { ((Action)handler)(); }
                catch (Exception exception) { Log.Warning(exception, "Failed to update singer discovery consumer"); }
        }

        private static void DisposeSinger(USinger singer)
        {
            try { (singer as IDisposable)?.Dispose(); }
            catch (Exception exception) { Log.Warning(exception, "Failed to dispose singer instance {SingerType}", singer.GetType().FullName); }
        }

        public void OnNext(UCommand cmd, bool isUndo)
        {
            if (cmd is SingersChangedNotification)
            {
                Interlocked.Increment(ref legacyGeneration);
                _ = RefreshAndLogAsync(scanBuiltins: false);
            }
        }

        /// <summary>记录后台目录刷新失败。</summary>
        private async Task RefreshAndLogAsync(bool scanBuiltins)
        {
            try { await RefreshAsync(scanBuiltins: scanBuiltins); }
            catch (Exception exception) { Log.Error(exception, "Failed to refresh singer catalog"); }
        }
    }
}
