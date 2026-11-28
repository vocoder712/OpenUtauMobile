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
                DisplayName: "RVC 声库",
                RendererIds: ImmutableArray.Create(RvcVoiceIds.Renderer),
                DefaultRendererId: RvcVoiceIds.Renderer,
                LocalizedNames: ImmutableDictionary<string, string>.Empty
                    .Add("zh-CN", "RVC 声库")
                    .Add("en-US", "RVC Voicebank")));

            registrar.RegisterProvider(new RvcVoiceProvider());
            registrar.RegisterInstaller(new RvcVoiceInstaller());
            registrar.RegisterInstaller(new PthInstaller());
        }
    }
}
