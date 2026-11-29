// RVC 推理管线：ContentVec 内容特征 → f0（来自乐句）→ 索引混合 → generator。
//
// 关键取舍：f0 不跑 RMVPE，直接用对话句音高曲线，省一个模型和一次整段推理；
// 帧对齐不写死 hop，而是按 contentvec 实际输出长度换算，最后用输出时长对齐到
// 宿主期望的样本数，避免不同采样率模型带来错位。

using System.Collections.Concurrent;
using System.Numerics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;
using Serilog;

namespace RvcVoice
{
    internal sealed class RvcVoicePipeline : IDisposable
    {
        const int SourceSampleRate = 44100;
        const int FeatureSampleRate = 16000;
        const int IndexTopK = 8;
        const int MaxCachedPipelines = 3;

        static readonly ConcurrentDictionary<string, RvcVoicePipeline> cache = new();

        // 内容编码器所有歌手共用，按路径+修改时间缓存 session，避免每句都重新加载 100 MB 模型。
        static readonly ConcurrentDictionary<string, InferenceSession> featureSessions = new();

        static string FeatureKey(string path)
        {
            var info = new FileInfo(path);
            return $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }

        /// <summary>预热共享内容编码器；由发现阶段在后台调用，失败不影响功能。</summary>
        internal static void PrewarmFeature(string? featurePath)
        {
            if (string.IsNullOrEmpty(featurePath))
            {
                return;
            }
            try
            {
                _ = featureSessions.GetOrAdd(FeatureKey(featurePath), _ => Onnx.getInferenceSession(featurePath));
            }
            catch (Exception exception)
            {
                Log.Warning(exception, "预热内容编码器失败 {Path}", featurePath);
            }
        }

        readonly InferenceSession generator;
        readonly InferenceSession contentVec;
        readonly FloatMatrix? index;
        readonly int targetSampleRate;
        readonly int chunkFrames;
        readonly int overlapFrames;
        readonly int samplesPerFrame;
        readonly int featureRepeat;
        readonly object runLock = new();

        RvcVoicePipeline(RvcVoiceSinger singer, FloatMatrix? indexMatrix)
        {
            targetSampleRate = singer.SampleRate;
            chunkFrames = singer.FramesPerChunk;
            overlapFrames = singer.OverlapFrames;
            samplesPerFrame = singer.SamplesPerFrame;
            featureRepeat = Math.Max((int)Math.Round(100.0 / singer.FeatureFps), 1);
            generator = Onnx.getInferenceSession(singer.ModelPath);
            contentVec = featureSessions.GetOrAdd(FeatureKey(singer.FeaturePath!), _ => Onnx.getInferenceSession(singer.FeaturePath!));
            index = indexMatrix;
        }

        /// <summary>按模型路径与修改时间缓存管线；超过上限时淘汰最早条目。</summary>
        internal static RvcVoicePipeline? TryGet(RvcVoiceSinger singer, out string? error)
        {
            error = null;
            if (singer.FeaturePath == null)
            {
                error = "缺少 feature.onnx（ContentVec）";
                return null;
            }

            string modelPath = singer.ModelPath;
            string cacheKey = modelPath + "|" + File.GetLastWriteTimeUtc(modelPath).Ticks;
            if (cache.TryGetValue(cacheKey, out var existing))
            {
                return existing;
            }

            try
            {
                FloatMatrix? matrix = singer.IndexPath != null ? NpyReader.Load(singer.IndexPath) : null;
                // 手机端逐帧暴力检索很贵：行数过多时等距抽样，保住速度、轻微牺牲检索精度。
                const int MaxIndexRows = 8000;
                if (matrix != null && matrix.Rows > MaxIndexRows)
                {
                    var sampled = new float[MaxIndexRows * matrix.Columns];
                    for (int row = 0; row < MaxIndexRows; row++)
                    {
                        int source = (int)((long)row * matrix.Rows / MaxIndexRows);
                        Array.Copy(matrix.Data, (long)source * matrix.Columns, sampled, (long)row * matrix.Columns, matrix.Columns);
                    }
                    Log.Information("索引行数 {Rows} 过多，抽样到 {Max} 行", matrix.Rows, MaxIndexRows);
                    matrix = new FloatMatrix(MaxIndexRows, matrix.Columns, sampled);
                }
                var pipeline = new RvcVoicePipeline(singer, matrix);
                cache[cacheKey] = pipeline;
                if (cache.Count > MaxCachedPipelines)
                {
                    foreach (string stale in cache.Keys.Where(key => key != cacheKey).Take(cache.Count - MaxCachedPipelines))
                    {
                        if (cache.TryRemove(stale, out var removed))
                        {
                            removed.Dispose();
                        }
                    }
                }
                return pipeline;
            }
            catch (Exception exception)
            {
                error = "加载 RVC 模型失败：" + exception.Message;
                Log.Warning(exception, "RVC 模型加载失败 {Model}", modelPath);
                return null;
            }
        }

        /// <summary>把 44.1k 源音频转换成目标音色，输出长度与输入一致。</summary>
        internal float[] Convert(float[] source, RenderPhrase phrase, Progress progress, CancellationToken cancellation)
        {
            lock (runLock)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                int targetLength = source.Length;
                float[] resampled = AudioSampling.Resample(source, SourceSampleRate, FeatureSampleRate);

                progress.Complete(0, "RVC: ContentVec");
                float[] features = ExtractFeatures(resampled, out int frames, out int dimension);
                cancellation.ThrowIfCancellationRequested();
                long vecMs = watch.ElapsedMilliseconds;

                float[] blend = BlendWithPrimaryIndex(features, frames, dimension);
                long indexMs = watch.ElapsedMilliseconds - vecMs;
                // ContentVec 是 50fps，generator 要 100fps：每帧重复 featureRepeat 次。
                int frameCount = frames * featureRepeat;
                blend = RepeatFrames(blend, frames, frameCount, dimension);
                float[] f0 = BuildF0(phrase, frameCount, targetLength);
                long[] coarse = BuildCoarsePitch(f0);
                cancellation.ThrowIfCancellationRequested();

                progress.Complete(0, "RVC: Generator");
                float[] generated = RunGeneratorChunked(blend, frameCount, dimension, f0, coarse, progress);
                long genMs = watch.ElapsedMilliseconds - vecMs - indexMs;
                float[] aligned = AudioSampling.Resample(generated, targetSampleRate, SourceSampleRate);
                Log.Information("RVC 转换 {Position} 帧={Frames} 索引={Rows} vec={Vec}ms 检索={Index}ms 生成={Gen}ms 合计={Total}ms",
                    phrase.position, frameCount, index?.Rows ?? 0, vecMs, indexMs, genMs, watch.ElapsedMilliseconds);
                progress.Complete(0, $"RVC: 完成 {watch.ElapsedMilliseconds}ms（特征{vecMs} 检索{indexMs} 生成{genMs}）");
                return AudioSampling.FitLength(aligned, targetLength);
            }
        }

        static float[] RepeatFrames(float[] features, int frames, int targetFrames, int dimension)
        {
            if (targetFrames == frames)
            {
                return features;
            }
            var result = new float[targetFrames * dimension];
            for (int i = 0; i < targetFrames; i++)
            {
                int source = Math.Min(i * frames / targetFrames, frames - 1);
                Array.Copy(features, source * dimension, result, i * dimension, dimension);
            }
            return result;
        }

        float[] ExtractFeatures(float[] audio16k, out int frames, out int dimension)
        {
            var dims = new[] { 1, audio16k.Length };
            var input = new DenseTensor<float>(audio16k.AsMemory(), dims);
            using var results = contentVec.Run(new[]
            {
                NamedOnnxValue.CreateFromTensor(contentVec.InputNames[0], input),
            });
            var tensor = results.First().AsTensor<float>();
            frames = tensor.Dimensions[1];
            dimension = tensor.Dimensions[2];
            return tensor.ToArray();
        }

        /// <summary>索引检索：top-k 余弦近邻均值与原始特征按 index_rate 混合，再归一化。</summary>
        float[] BlendWithPrimaryIndex(float[] features, int frames, int dimension)
        {
            if (index == null || index.Data.Length == 0)
            {
                return Normalize(features, frames, dimension);
            }
            if (index.Columns != dimension)
            {
                Log.Warning("索引维度 {Columns} 与特征维度 {Dimension} 不一致，已跳过检索", index.Columns, dimension);
                return Normalize(features, frames, dimension);
            }

            var output = new float[features.Length];
            var scores = new float[index.Rows];
            for (int frame = 0; frame < frames; frame++)
            {
                int offset = frame * dimension;
                // 逐帧与索引做内积；手机端矩阵规模有限，直接遍历即可。
                for (int row = 0; row < index.Rows; row++)
                {
                    scores[row] = Dot(features, offset, index.Data, row * dimension, dimension);
                }

                var average = new float[dimension];
                foreach (int row in TopK(scores, IndexTopK))
                {
                    int rowOffset = row * dimension;
                    for (int column = 0; column < dimension; column++)
                    {
                        average[column] += index.Data[rowOffset + column] / IndexTopK;
                    }
                }

                float normSelf = Norm(features, offset, dimension);
                float normAverage = Norm(average, 0, dimension);
                if (normSelf <= 0 || normAverage <= 0)
                {
                    Array.Copy(features, offset, output, offset, dimension);
                    continue;
                }

                const float indexRate = 0.75f;
                for (int column = 0; column < dimension; column++)
                {
                    float value = (1 - indexRate) * (features[offset + column] / normSelf)
                        + indexRate * (average[column] / normAverage);
                    output[offset + column] = value * normSelf;
                }
            }
            return Normalize(output, frames, dimension);
        }

        /// <summary>定长索引向量与查询的内积，走 SIMD 宽度，单帧 768 维约几毫秒。</summary>
        static float Dot(float[] a, int aOffset, float[] b, int bOffset, int length)
        {
            int width = Vector<float>.Count;
            int i = 0;
            var accumulator = Vector<float>.Zero;
            for (; i + width <= length; i += width)
            {
                var left = new Vector<float>(a, aOffset + i);
                var right = new Vector<float>(b, bOffset + i);
                accumulator += left * right;
            }
            float sum = Vector.Dot(accumulator, Vector<float>.One);
            for (; i < length; i++)
            {
                sum += a[aOffset + i] * b[bOffset + i];
            }
            return sum;
        }

        static int[] TopK(float[] scores, int k)
        {
            int[] result = new int[Math.Min(k, scores.Length)];
            for (int i = 0; i < result.Length; i++)
            {
                int best = -1;
                float bestScore = float.MinValue;
                for (int j = 0; j < scores.Length; j++)
                {
                    if (scores[j] > bestScore)
                    {
                        bestScore = scores[j];
                        best = j;
                    }
                }
                result[i] = best;
                scores[best] = float.MinValue;
            }
            return result;
        }

        static float Norm(float[] data, int offset, int length)
        {
            double sum = 0;
            for (int i = 0; i < length; i++)
            {
                sum += (double)data[offset + i] * data[offset + i];
            }
            return (float)Math.Sqrt(sum);
        }

        static float[] Normalize(float[] data, int frames, int dimension)
        {
            for (int frame = 0; frame < frames; frame++)
            {
                int offset = frame * dimension;
                float norm = Norm(data, offset, dimension);
                if (norm <= 0)
                {
                    continue;
                }
                for (int column = 0; column < dimension; column++)
                {
                    data[offset + column] /= norm;
                }
            }
            return data;
        }

        /// <summary>把乐句音高曲线映射到特征帧；总时长按宿主期望样本数换算。</summary>
        float[] BuildF0(RenderPhrase phrase, int frames, int targetLength)
        {
            var f0 = new float[frames];
            if (frames == 0 || phrase.pitches.Length == 0)
            {
                return f0;
            }

            const int pitchInterval = 5;
            int pitchStartTick = phrase.position - phrase.leading;
            double durationMs = targetLength * 1000.0 / SourceSampleRate;
            for (int i = 0; i < frames; i++)
            {
                double positionMs = durationMs * i / frames;
                int ticks = phrase.timeAxis.MsPosToTickPos(positionMs) - pitchStartTick;
                int index = Math.Clamp(ticks / pitchInterval, 0, phrase.pitches.Length - 1);
                f0[i] = (float)MusicMath.ToneToFreq(phrase.pitches[index] * 0.01);
            }
            return f0;
        }

        /// <summary>RVC 的粗音高：把 Hz 映射到 mel 区间后量化到 1..255。</summary>
        static long[] BuildCoarsePitch(float[] f0)
        {
            double melMin = 1127 * Math.Log(1 + 50.0 / 700);
            double melMax = 1127 * Math.Log(1 + 1100.0 / 700);
            var coarse = new long[f0.Length];
            for (int i = 0; i < f0.Length; i++)
            {
                float value = f0[i];
                if (value <= 0)
                {
                    coarse[i] = 0;
                    continue;
                }
                double mel = 1127 * Math.Log(1 + value / 700);
                double mapped = (mel - melMin) * 254 / (melMax - melMin) + 1;
                coarse[i] = (long)Math.Clamp(Math.Round(mapped), 1, 255);
            }
            return coarse;
        }

        /// <summary>
        /// 定长模型的分块推理：窗口长度固定为 chunkFrames，块间留 overlapFrames 帧重叠，
        /// 用线性权重重叠相加，最后按总帧数裁掉多余样本。chunkFrames=0 时退化为单次推理。
        /// </summary>
        float[] RunGeneratorChunked(float[] features, int frames, int dimension, float[] f0, long[] coarse, Progress? progress = null)
        {
            if (chunkFrames <= 0 || frames <= chunkFrames)
            {
                // 定长模型必须喂满 chunkFrames 帧：特征、f0、量化音高三者要一起补齐，
                // 否则张量长度和声明维度对不上（48 vs 256）。
                int target = chunkFrames > 0 ? chunkFrames : frames;
                var single = RunGenerator(
                    PadToChunk(features, frames, dimension, chunkFrames),
                    target,
                    dimension,
                    PadToChunkF0(f0, 0, target),
                    PadToChunkCoarse(coarse, 0, target));
                return TrimToFrames(single, frames);
            }

            int hop = Math.Max(chunkFrames - overlapFrames, 1);
            int totalSamples = frames * samplesPerFrame;
            int chunkSamples = chunkFrames * samplesPerFrame;
            int overlapSamples = overlapFrames * samplesPerFrame;

            float[] accumulated = new float[totalSamples];
            float[] weights = new float[totalSamples];

            int chunkIndex = 0;
            int chunkTotal = Math.Max(1, (frames + hop - 1) / hop);
            for (int start = 0; start < frames; start += hop)
            {
                chunkIndex++;
                progress?.Complete(chunkIndex * 100 / chunkTotal, $"RVC: Generator {chunkIndex}/{chunkTotal}");
                bool isFirst = start == 0;
                int available = frames - start;
                int takeFrames = Math.Min(chunkFrames, available);
                float[] windowFeatures = PadToChunkWindow(features, frames, dimension, start, chunkFrames);
                float[] windowF0 = PadToChunkF0(f0, start, chunkFrames);
                long[] windowCoarse = PadToChunkCoarse(coarse, start, chunkFrames);

                float[] chunk = RunGenerator(windowFeatures, chunkFrames, dimension, windowF0, windowCoarse);
                int baseSample = isFirst ? 0 : start * samplesPerFrame;

                for (int i = 0; i < chunkSamples && baseSample + i < totalSamples; i++)
                {
                    float weight = 1f;
                    if (!isFirst && overlapSamples > 0 && i < overlapSamples)
                    {
                        weight = (float)i / overlapSamples;
                    }
                    if (start + chunkFrames < frames && overlapSamples > 0 && i >= chunkSamples - overlapSamples)
                    {
                        weight = Math.Min(weight, (float)(chunkSamples - i) / overlapSamples);
                    }
                    accumulated[baseSample + i] += chunk[i] * weight;
                    weights[baseSample + i] += weight;
                }

                if (takeFrames < chunkFrames)
                {
                    break;
                }
            }

            for (int i = 0; i < totalSamples; i++)
            {
                if (weights[i] > 1e-6f)
                {
                    accumulated[i] /= weights[i];
                }
            }
            return accumulated;
        }

        float[] PadToChunk(float[] features, int frames, int dimension, int chunk)
        {
            if (chunk <= 0 || frames == chunk)
            {
                return features;
            }
            return PadToChunkWindow(features, frames, dimension, 0, chunk);
        }

        static float[] PadToChunkWindow(float[] features, int frames, int dimension, int start, int chunk)
        {
            var result = new float[chunk * dimension];
            for (int i = 0; i < chunk; i++)
            {
                int sourceFrame = Math.Min(start + i, frames - 1);
                if (sourceFrame < 0)
                {
                    sourceFrame = 0;
                }
                Array.Copy(features, sourceFrame * dimension, result, i * dimension, dimension);
            }
            return result;
        }

        static float[] PadToChunkF0(float[] f0, int start, int chunk)
        {
            var result = new float[chunk];
            for (int i = 0; i < chunk; i++)
            {
                int source = Math.Clamp(start + i, 0, f0.Length - 1);
                result[i] = f0.Length > 0 ? f0[source] : 0f;
            }
            return result;
        }

        static long[] PadToChunkCoarse(long[] coarse, int start, int chunk)
        {
            var result = new long[chunk];
            for (int i = 0; i < chunk; i++)
            {
                int source = Math.Clamp(start + i, 0, coarse.Length - 1);
                result[i] = coarse.Length > 0 ? coarse[source] : 0L;
            }
            return result;
        }

        float[] TrimToFrames(float[] samples, int frames)
        {
            int expected = frames * samplesPerFrame;
            if (samples.Length == expected)
            {
                return samples;
            }
            var result = new float[expected];
            Array.Copy(samples, result, Math.Min(samples.Length, expected));
            return result;
        }

        float[] RunGenerator(float[] features, int frames, int dimension, float[] f0, long[] coarse)
        {
            var inputs = new List<NamedOnnxValue>();
            var phoneTensor = new DenseTensor<float>(features.AsMemory(), new[] { 1, frames, dimension });
            var pitchfTensor = new DenseTensor<float>(f0.AsMemory(), new[] { 1, frames });
            var pitchTensor = new DenseTensor<long>(coarse.AsMemory(), new[] { 1, frames });
            var lengthTensor = new DenseTensor<long>(new long[] { frames }.AsMemory(), new[] { 1 });
            var speakerTensor = new DenseTensor<long>(new long[] { 0 }.AsMemory(), new[] { 1 });

            // 不同导出版本的输入名基本一致；按会话实际签名挑，缺哪个就不喂哪个。
            foreach (string name in generator.InputNames)
            {
                switch (name.ToLowerInvariant())
                {
                    case "phone":
                        inputs.Add(NamedOnnxValue.CreateFromTensor(name, phoneTensor));
                        break;
                    case "pitchf":
                        inputs.Add(NamedOnnxValue.CreateFromTensor(name, pitchfTensor));
                        break;
                    case "pitch":
                        inputs.Add(NamedOnnxValue.CreateFromTensor(name, pitchTensor));
                        break;
                    case "phone_lengths":
                    case "lengths":
                        inputs.Add(NamedOnnxValue.CreateFromTensor(name, lengthTensor));
                        break;
                    case "ds":
                        inputs.Add(NamedOnnxValue.CreateFromTensor(name, speakerTensor));
                        break;
                    default:
                        throw new NotSupportedException("未适配的 generator 输入：" + name);
                }
            }

            using var results = generator.Run(inputs);
            return results.First().AsEnumerable<float>().ToArray();
        }

        public void Dispose()
        {
            generator.Dispose();
            contentVec.Dispose();
        }
    }
}
