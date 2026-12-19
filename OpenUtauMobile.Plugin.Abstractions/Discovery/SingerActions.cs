using System.Collections.Immutable;
using System.Globalization;

namespace OpenUtauMobile.Plugin.Abstractions
{
    /// <summary>显示在歌手详情中的操作。危险操作使用宿主的危险样式。</summary>
    public sealed record SingerActionDescriptor(string Id, string DisplayName, string Description,
        bool IsDangerous = false, string? Confirmation = null);

    /// <summary>操作查询和执行共用的目录权限、同提供方发现快照及日志。</summary>
    public sealed record SingerActionContext(ImmutableArray<SingerRoot> Roots,
        ImmutableArray<SingerDiscoveryEntry> Entries, CultureInfo Culture, IPluginLog Log);

    /// <summary>可为每个歌手声明操作的提供方。</summary>
    public interface ISingerActionProvider : ISingerProvider
    {
        /// <summary>根据发现快照列出当前可用的操作。此方法在 UI 线程上调用。</summary>
        ImmutableArray<SingerActionDescriptor> GetActions(SingerDiscoveryEntry entry, SingerActionContext context);

        /// <summary>后台执行已确认的操作，提供方负责重新检查资源和权限。</summary>
        ValueTask ExecuteActionAsync(SingerDiscoveryEntry entry, SingerActionDescriptor action,
            SingerActionContext context, CancellationToken cancellationToken);
    }
}
