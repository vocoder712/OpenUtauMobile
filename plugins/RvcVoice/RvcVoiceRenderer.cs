// RVC 渲染器。
// M1 阶段只验证链路：源音频由宿主内置正弦渲染器占位，转换器原样返回。
// M2 起把 _converter 换成 contentvec + index + generator 的 ONNX 实现（见 plans 文档第五节）。

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace RvcVoice
{
    /// <summary>
    /// 声音转换阶段。输入是基础合成器产出的单声道波形，输出为同采样率、同时长的结果。
    /// </summary>
    internal interface IRvcConverter
    {
        /// <summary>把源音频转换成目标音色。</summary>
        float[] Convert(float[] source, int sampleRate, RvcVoiceSinger singer, RenderPhrase phrase,
            Progress progress, CancellationTokenSource cancellation);
    }

    /// <summary>M1 占位实现：不做转换，用于先打通安装、选择、渲染与导出。</summary>
    internal sealed class PassthroughConverter : IRvcConverter
    {
        public float[] Convert(float[] source, int sampleRate, RvcVoiceSinger singer, RenderPhrase phrase,
            Progress progress, CancellationTokenSource cancellation) => source;
    }

    /// <summary>RVC 声库的乐句渲染器。</summary>
    [Renderer(RvcVoiceIds.Renderer, (USingerType)RvcVoiceIds.BridgeValue)]
    public sealed class RvcVoiceRenderer : IRenderer
    {
        readonly IRvcConverter converter = new PassthroughConverter();

        public USingerType SingerType => (USingerType)RvcVoiceIds.BridgeValue;

        public bool SupportsRenderPitch => false;

        /// <summary>表情支持跟随基础合成器，避免 UI 出现该渲染器无法处理的表达式。</summary>
        public bool SupportsExpression(UExpressionDescriptor descriptor) =>
            SineRenderer.Instance.SupportsExpression(descriptor);

        public RenderResult Layout(RenderPhrase phrase) => SineRenderer.Instance.Layout(phrase);

        /// <summary>
        /// 先用基础渲染器出源音频（M1 为内置正弦），再交给转换阶段。
        /// 取消令牌在转换前后都要检查，避免长乐句继续跑完。
        /// </summary>
        public async Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo,
            CancellationTokenSource cancellation, bool isPreRender = false,
            RenderPhraseEvents? renderEvents = null)
        {
            var result = await SineRenderer.Instance
                .Render(phrase, progress, trackNo, cancellation, isPreRender, renderEvents)
                .ConfigureAwait(false);

            if (phrase.singer is not RvcVoiceSinger singer || result.samples == null)
            {
                return result;
            }

            cancellation.Token.ThrowIfCancellationRequested();
            progress.Complete(0, $"Track {trackNo + 1}: RVC 转换");
            result.samples = converter.Convert(result.samples, 44100, singer, phrase, progress, cancellation);
            return result;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null!;

        public List<RenderRealCurveResult> LoadRenderedRealCurves(RenderPhrase phrase) => new();

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
            SineRenderer.Instance.GetSuggestedExpressions(singer, renderSettings);

        /// <summary>
        /// RVC 的边缘帧需要上下文，句首补 100ms、句尾补 50ms；
        /// 与转换 hop（10ms）对齐，避免重采样后出现空帧。
        /// </summary>
        public (double HeadMs, double TailMs) PhrasePadding(USinger singer, IEnumerable<UPhoneme> phonemes) => (100, 50);
    }
}
