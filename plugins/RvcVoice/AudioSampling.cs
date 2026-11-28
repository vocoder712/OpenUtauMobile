// 采样率转换：只用线性插值与抽取平均，避免为一次推理引入额外重采样库。
// 质量取舍写在注释里，后续若听感不够再换 polyphase。

namespace RvcVoice
{
    internal static class AudioSampling
    {
        /// <summary>把单声道波形从 fromRate 重采样到 toRate。</summary>
        internal static float[] Resample(float[] source, int fromRate, int toRate)
        {
            if (source.Length == 0 || fromRate == toRate)
            {
                return source;
            }

            if (toRate < fromRate)
            {
                // 降采样：先做整数窗口均值抑制混叠，再线性取样。
                int factor = Math.Max(1, (int)Math.Round((double)fromRate / toRate));
                int reducedLength = source.Length / factor;
                var reduced = new float[reducedLength];
                for (int i = 0; i < reducedLength; i++)
                {
                    float sum = 0;
                    int start = i * factor;
                    for (int j = 0; j < factor; j++)
                    {
                        sum += source[start + j];
                    }
                    reduced[i] = sum / factor;
                }
                return ResampleByLinear(reduced, fromRate / factor, toRate);
            }

            return ResampleByLinear(source, fromRate, toRate);
        }

        static float[] ResampleByLinear(float[] source, int fromRate, int toRate)
        {
            double ratio = (double)fromRate / toRate;
            int length = (int)Math.Round(source.Length / ratio);
            var result = new float[Math.Max(1, length)];
            for (int i = 0; i < result.Length; i++)
            {
                double position = i * ratio;
                int index = (int)Math.Floor(position);
                double fraction = position - index;
                float a = source[Math.Min(index, source.Length - 1)];
                float b = source[Math.Min(index + 1, source.Length - 1)];
                result[i] = (float)(a + (b - a) * fraction);
            }
            return result;
        }

        /// <summary>把波形缩放到指定样本数；用于把生成结果对齐到宿主期望的乐句时长。</summary>
        internal static float[] FitLength(float[] source, int targetLength)
        {
            if (targetLength <= 0 || source.Length == 0)
            {
                return new float[Math.Max(0, targetLength)];
            }
            if (source.Length == targetLength)
            {
                return source;
            }

            double ratio = (double)source.Length / targetLength;
            var result = new float[targetLength];
            for (int i = 0; i < targetLength; i++)
            {
                double position = i * ratio;
                int index = Math.Min((int)Math.Floor(position), source.Length - 2);
                double fraction = position - index;
                float a = source[index];
                float b = source[index + 1];
                result[i] = (float)(a + (b - a) * fraction);
            }
            return result;
        }
    }
}
