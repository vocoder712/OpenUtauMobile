// RVC 渲染器：先用源渲染器出源音频，再交给 RVC 管线换音色。
// 声库带引导声库时用 Worldline 唱出真实音素；没有时退回宿主内置正弦源（只能发元音）。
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

        /// <summary>表情支持取两种源渲染器的并集，避免切换声库后界面缺项。</summary>
        public bool SupportsExpression(UExpressionDescriptor descriptor) =>
            Worldline().SupportsExpression(descriptor) || SineRenderer.Instance.SupportsExpression(descriptor);

        public RenderResult Layout(RenderPhrase phrase) => SourceFor(phrase.singer).Layout(phrase);

        /// <summary>
        /// 先用源渲染器出源音频，再交给 RVC 管线；取消令牌在转换前后都检查，避免长乐句继续跑完。
        /// </summary>
        public async Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo,
            CancellationTokenSource cancellation, bool isPreRender = false,
            RenderPhraseEvents? renderEvents = null)
        {
            IRenderer source = SourceFor(phrase.singer);
            var result = await source.Render(phrase, progress, trackNo, cancellation, isPreRender, renderEvents)
                .ConfigureAwait(false);

            if (phrase.singer is not RvcVoiceSinger singer)
            {
                // 渲染器配到了非 RVC 歌手：直接把原因弹出来，避免静默出原音。
                Notify("RVC 渲染器没拿到 RVC 歌手：" + (phrase.singer?.GetType().Name ?? "null"));
                return result;
            }
            if (result.samples == null)
            {
                return result;
            }

            // 宿主可能在预渲染中途取消并释放 CTS，直接取 .Token 会抛 ObjectDisposedException；
            // 提前取一次令牌，之后只用令牌判断取消。
            CancellationToken token = TokenOf(cancellation);
            if (token.IsCancellationRequested)
            {
                return result;
            }

            var pipeline = RvcVoicePipeline.TryGet(singer, out string? error);
            if (pipeline == null)
            {
                Log.Warning("RVC 声库 {Singer} 暂不可用：{Error}", singer.Name, error);
                singer.ReportError("RVC 转换不可用：" + error);
                Notify("RVC 转换不可用：" + error);
                return result;
            }

            try
            {
                progress.Complete(0, $"Track {trackNo + 1}: RVC 转换");
                result.samples = pipeline.Convert(result.samples, phrase, progress, token);
            }
            catch (OperationCanceledException)
            {
                // 宿主取消预渲染属于正常流程；渲染器不能把取消抛出，
                // 否则 RenderEngine 的 task.Wait() 会包成 AggregateException 弹「Failed to render」。
                return result;
            }
            catch (Exception exception)
            {
                // 单个乐句失败不阻断导出，保留源音频并记录原因。
                Log.Error(exception, "RVC 转换失败 {Singer}", singer.Name);
                singer.ReportError("RVC 转换失败：" + exception.Message);
                Notify("RVC 转换失败：" + exception.Message);
            }

            return result;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null!;

        public List<RenderRealCurveResult> LoadRenderedRealCurves(RenderPhrase phrase) => new();

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
            SourceFor(singer).GetSuggestedExpressions(singer, renderSettings);

        /// <summary>
        /// 引导声库与 UTAU 渲染器一致不补白；正弦源需要上下文，句首补 100ms、句尾补 50ms。
        /// </summary>
        public (double HeadMs, double TailMs) PhrasePadding(USinger singer, IEnumerable<UPhoneme> phonemes) =>
            SourceFor(singer) is SineRenderer ? (100, 50) : (0, 0);

        /// <summary>按声库是否带引导声库选择源渲染器。</summary>
        static IRenderer SourceFor(USinger? singer) =>
            singer is RvcVoiceSinger { HasGuide: true } ? Worldline() : SineRenderer.Instance;

        /// <summary>
        /// 引导音频用 WORLDline-R（R1，进程内 WORLD 合成）。
        /// 不用 R2：R2 依赖声码器依赖包且已废弃，缺包时整句渲染直接失败。
        /// </summary>
        static IRenderer Worldline() => Renderers.GetOrCreate(Renderers.WORLDLINE_R);

        /// <summary>安全获取取消令牌；CTS 已释放时退化为不取消。</summary>
        static CancellationToken TokenOf(CancellationTokenSource source)
        {
            try
            {
                return source.Token;
            }
            catch (ObjectDisposedException)
            {
                return CancellationToken.None;
            }
        }

        /// <summary>把失败原因弹成界面警告，渲染线程里不做任何 UI 操作。</summary>
        static void Notify(string message)
        {
            try
            {
                DocManager.Inst.ExecuteCmd(new WarningNotification(
                    "amucn.rvc.render", "RVC 渲染问题", "{0}", message));
            }
            catch (Exception)
            {
                // 通知失败不影响渲染
            }
        }
    }
}
