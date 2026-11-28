// RVC 渲染器：基础合成器出源音频 → RVC 管线转换。
// 模型缺失或推理失败时降级为原音，保证工程仍能导出，诊断写日志。

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace RvcVoice
{
    /// <summary>RVC 声库的乐句渲染器。</summary>
    [Renderer(RvcVoiceIds.Renderer, (USingerType)RvcVoiceIds.BridgeValue)]
    public sealed class RvcVoiceRenderer : IRenderer
    {
        public USingerType SingerType => (USingerType)RvcVoiceIds.BridgeValue;

        public bool SupportsRenderPitch => false;

        /// <summary>表情支持跟随基础合成器，避免 UI 出现该渲染器无法处理的表达式。</summary>
        public bool SupportsExpression(UExpressionDescriptor descriptor) =>
            SineRenderer.Instance.SupportsExpression(descriptor);

        public RenderResult Layout(RenderPhrase phrase) => SineRenderer.Instance.Layout(phrase);

        /// <summary>
        /// 先用基础渲染器出源音频（当前为内置正弦），再交给 RVC 管线；
        /// 取消令牌在转换前后都检查，避免长乐句继续跑完。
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

            var pipeline = RvcVoicePipeline.TryGet(singer, out string? error);
            if (pipeline == null)
            {
                Log.Warning("RVC 声库 {Singer} 暂不可用：{Error}", singer.Name, error);
                return result;
            }

            try
            {
                progress.Complete(0, $"Track {trackNo + 1}: RVC 转换");
                result.samples = pipeline.Convert(result.samples, phrase, progress, cancellation);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // 单个乐句失败不阻断导出，保留源音频并记录原因。
                Log.Error(exception, "RVC 转换失败 {Singer}", singer.Name);
            }

            return result;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null!;

        public List<RenderRealCurveResult> LoadRenderedRealCurves(RenderPhrase phrase) => new();

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
            SineRenderer.Instance.GetSuggestedExpressions(singer, renderSettings);

        /// <summary>
        /// RVC 的边缘帧需要上下文：句首补 100ms、句尾补 50ms；
        /// 特征帧与音频帧不完全对齐，由输出时长对齐兜底。
        /// </summary>
        public (double HeadMs, double TailMs) PhrasePadding(USinger singer, IEnumerable<UPhoneme> phonemes) => (100, 50);
    }
}
