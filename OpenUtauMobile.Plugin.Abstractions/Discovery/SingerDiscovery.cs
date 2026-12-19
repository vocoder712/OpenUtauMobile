using System.Collections.Immutable;
using System.Globalization;
using OpenUtau.Core.Ustx;

namespace OpenUtauMobile.Plugin.Abstractions
{
    /// <summary>宿主配置的歌手根目录；读写能力由宿主提供。</summary>
    public sealed record SingerRoot(string Id, string Path, bool CanWrite);

    /// <summary>发现阶段的进度；总量未知时 Total 为空。</summary>
    public sealed record SingerDiscoveryProgress(string Message, long Completed = 0, long? Total = null);

    /// <summary>发现上下文；具体扫描深度和目录结构由提供方决定。</summary>
    public sealed record SingerDiscoveryContext(
        ImmutableArray<SingerRoot> Roots,
        CultureInfo Culture,
        PluginStorageContext Storage,
        IPluginLog Log)
    {
        /// <summary>当前插件的用户通知入口。</summary>
        public IPluginNotifications Notifications => (IPluginNotifications)Log;
    }

    /// <summary>执行时重新读取根目录权限，不能沿用扫描时已过期的删除授权。</summary>
    public sealed record SingerDeletionContext(ImmutableArray<SingerRoot> Roots, IPluginLog Log)
    {
        /// <summary>当前插件的用户通知入口。</summary>
        public IPluginNotifications Notifications => (IPluginNotifications)Log;
    }

    /// <summary>提供歌手发现和可选删除能力，不直接修改宿主歌手字典。</summary>
    public interface ISingerProvider
    {
        /// <summary>提供方稳定 ID，使用插件自己的命名空间。</summary>
        string Id { get; }
        /// <summary>该提供方可能返回的类型 ID。</summary>
        ImmutableArray<string> SingerTypeIds { get; }
        /// <summary>返回要发布到歌手目录的实例；提供方负责处理资源异常并报告诊断。</summary>
        ValueTask<ImmutableArray<USinger>> DiscoverAsync(SingerDiscoveryContext context,
            IProgress<SingerDiscoveryProgress> progress, CancellationToken cancellationToken);
        /// <summary>声明是否可删除当前歌手；默认不允许删除。</summary>
        bool CanDelete(USinger singer) => false;
        /// <summary>执行已由宿主确认的删除，提供方重新校验范围并决定具体文件处理。</summary>
        ValueTask DeleteAsync(USinger singer, SingerDeletionContext context, CancellationToken cancellationToken) =>
            ValueTask.FromException(new NotSupportedException("此提供方不支持删除歌手。"));
    }
}
