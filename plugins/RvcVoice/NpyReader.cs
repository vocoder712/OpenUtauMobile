// 最小 .npy 读取器：RVC 检索索引在手机端只接受预提取的二维矩阵，float32 / float16 均可。

using System.IO;
using System.Text;

namespace RvcVoice
{
    /// <summary>行主序的 float32 二维矩阵。</summary>
    internal sealed class FloatMatrix
    {
        public int Rows { get; }
        public int Columns { get; }
        public float[] Data { get; }

        public FloatMatrix(int rows, int columns, float[] data)
        {
            Rows = rows;
            Columns = columns;
            Data = data;
        }
    }

    internal static class NpyReader
    {
        static readonly byte[] Magic = { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y' };

        /// <summary>
        /// 读取 2 维 little-endian float32 .npy；其他 dtype 或 Fortran 顺序直接拒绝，
        /// 因为转换工具产出的索引固定是这一种形态。
        /// </summary>
        internal static FloatMatrix Load(string path)
        {
            using var stream = File.OpenRead(path);
            var magic = new byte[6];
            stream.ReadExactly(magic, 0, 6);
            if (!magic.AsSpan().SequenceEqual(Magic))
            {
                throw new InvalidDataException("不是 .npy 文件");
            }

            byte major = (byte)stream.ReadByte();
            _ = stream.ReadByte(); // minor
            int headerLength;
            int prefix = major >= 2 ? 4 : 2;
            Span<byte> lengthBytes = stackalloc byte[4];
            stream.ReadExactly(lengthBytes[..prefix]);
            headerLength = prefix == 2
                ? BitConverter.ToUInt16(lengthBytes[..2])
                : (int)BitConverter.ToUInt32(lengthBytes);

            var headerBytes = new byte[headerLength];
            stream.ReadExactly(headerBytes, 0, headerLength);
            string header = Encoding.ASCII.GetString(headerBytes);

            bool isFloat32 = header.Contains("'<f4'") || header.Contains("|f4");
            bool isFloat16 = header.Contains("'<f2'") || header.Contains("|f2");
            if (!isFloat32 && !isFloat16)
            {
                throw new InvalidDataException("索引 dtype 必须是 float32 或 float16：" + header);
            }
            if (header.Contains("True") && header.Contains("fortran_order': True"))
            {
                throw new InvalidDataException("不支持 Fortran 顺序的索引");
            }

            (int rows, int columns) = ParseShape(header);
            long count = (long)rows * columns;
            var data = new float[count];
            for (long i = 0; i < count; i++)
            {
                data[i] = isFloat16 ? (float)stream.ReadHalfLittleEndian() : stream.ReadSingleLittleEndian();
            }

            return new FloatMatrix(rows, columns, data);
        }

        static (int, int) ParseShape(string header)
        {
            int start = header.IndexOf('(');
            int end = header.IndexOf(')');
            if (start < 0 || end < start)
            {
                throw new InvalidDataException("索引缺少 shape");
            }

            string shape = header[(start + 1)..end].Replace(" ", string.Empty);
            string[] parts = shape.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], out int rows) || !int.TryParse(parts[1], out int columns))
            {
                throw new InvalidDataException("索引必须是二维矩阵：" + shape);
            }
            return (rows, columns);
        }

        /// <summary>读 2 字节 float16 并转成 float，手机端索引常用半精度压体积。</summary>
        static Half ReadHalfLittleEndian(this Stream stream)
        {
            Span<byte> buffer = stackalloc byte[2];
            stream.ReadExactly(buffer);
            if (BitConverter.IsLittleEndian)
            {
                return BitConverter.ToHalf(buffer);
            }
            byte high = buffer[0];
            buffer[0] = buffer[1];
            buffer[1] = high;
            return BitConverter.ToHalf(buffer);
        }

        /// <summary>按 little-endian 顺序读取 4 字节浮点，避免依赖平台字节序。</summary>
        static float ReadSingleLittleEndian(this Stream stream)
        {
            Span<byte> buffer = stackalloc byte[4];
            stream.ReadExactly(buffer);
            return BitConverter.IsLittleEndian
                ? BitConverter.ToSingle(buffer)
                : BitConverter.ToSingle(new[] { buffer[3], buffer[2], buffer[1], buffer[0] });
        }
    }
}
