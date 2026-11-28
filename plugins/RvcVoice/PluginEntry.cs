// 插件入口：只登记能力，不做目录扫描或文件读取。

using System.Collections.Immutable;
using OpenUtauMobile.Plugin.Abstractions;
using OpenUtau.Core.Ustx;

[assembly: SingerPlugin(typeof(RvcVoice.PluginEntry))]

namespace RvcVoice
{
    /// <summary>RVC 歌手插件的入口。</summary>
    public sealed class PluginEntry : ISingerPlugin
    {
        /// <summary>插件的稳定身份。</summary>
        public SingerPluginDescriptor Descriptor => new(RvcVoiceIds.Plugin, "AmuCN RVC Voice");

        /// <summary>登记歌手类型、发现提供方与安装器。</summary>
        public void Register(ISingerPluginRegistrar registrar)
        {
            registrar.RegisterSingerType(new SingerTypeDescriptor(
                Id: RvcVoiceIds.SingerType,
                BridgeValue: (USingerType)RvcVoiceIds.BridgeValue,
                DisplayName: "RVC",
                RendererIds: ImmutableArray.Create(RvcVoiceIds.Renderer),
                DefaultRendererId: RvcVoiceIds.Renderer,
                // 类型标签用黄色 #fbcd31，暗色下稍提亮以保持可读性。
                Color: new SingerTypeColor(0x00fbcd31, 0x00ffd75e),
                LocalizedNames: ImmutableDictionary<string, string>.Empty
                    .Add("zh-CN", "RVC")
                    .Add("en-US", "RVC")));

            registrar.RegisterProvider(new RvcVoiceProvider());
            registrar.RegisterInstaller(new RvcVoiceInstaller());
            registrar.RegisterInstaller(new PthInstaller());
        }

        /// <summary>插件详情里的设置入口：管理引导声库。</summary>
        public ValueTask<PluginWebSettingsDescriptor?> GetWebSettingsAsync(PluginWebSettingsContext context,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<PluginWebSettingsDescriptor?>(
                new PluginWebSettingsDescriptor("引导声库与歌手信息"));

        /// <summary>打开本机网页设置，关闭页面时停止服务。</summary>
        public ValueTask<IPluginWebSettingsSession> OpenWebSettingsAsync(PluginWebSettingsContext context,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(RvcGuideSettingsSession.Start(context));
    }
}
