using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Plugin.Abstractions;
using Serilog;

namespace OpenUtauMobile.Services.SingerPlugins;

/// <summary>查询歌手操作，并在目录维护锁内重新验证用户确认的操作。</summary>
internal static class SingerActionService
{
    internal static ImmutableArray<SingerActionDescriptor> GetActions(USinger singer)
    {
        if (SingerDeletionService.Find(singer) is not { } candidate ||
            GetProvider(candidate) is not { Instance: ISingerActionProvider provider } registration)
            return [];
        try
        {
            return provider.GetActions(candidate.Singer, Context(registration));
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Failed to query singer actions for {SingerId}", singer.Id);
            return [];
        }
    }

    internal static Task ExecuteAsync(USinger singer, SingerActionDescriptor action) =>
        SingerDiscoveryService.Instance.MaintainAsync(() => Task.Run(async () =>
        {
            if (SingerDeletionService.Find(singer) is not { } candidate ||
                GetProvider(candidate) is not { Instance: ISingerActionProvider provider } registration)
                throw new InvalidOperationException("歌手条目已改变，请刷新后重试。");

            SingerActionContext context = Context(registration);
            if (!provider.GetActions(candidate.Singer, context).Contains(action))
                throw new InvalidOperationException("歌手操作已改变，请重新确认。");

            await provider.ExecuteActionAsync(candidate.Singer, action, context, default);
            await ServiceHub.FlushFileSystemAsync();
        }));

    private static RegisteredSingerProvider? GetProvider(SingerCandidate candidate) =>
        SingerPluginService.Registry.Snapshot.Providers.TryGetValue(candidate.ProviderId, out var provider) ? provider : null;

    private static SingerActionContext Context(RegisteredSingerProvider provider) => new(
        SingerPluginRuntime.Roots(),
        [.. SingerDiscoveryService.Instance.Candidates.Where(item => item.ProviderId == provider.Id).Select(item => item.Singer)],
        CultureInfo.CurrentUICulture, new SingerPluginRuntime.PluginLog(provider.PluginId));
}
