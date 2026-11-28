// FAISS 索引读取：把 IVF + Flat 的检索索引还原成特征矩阵，供手机端检索使用。
// 只支持 faiss 新版 write_index 的布局（fourcc "IwFl" + "ilar"/"full"），其它格式明确拒绝。

using System.Buffers.Binary;
using System.Text;

namespace RvcVoice;

/// <summary>把 FAISS 的 IVF-Flat 索引解析成行主序特征矩阵。</summary>
internal static class FaissIndexReader
{
    private const int MetricInnerProduct = 1;

    /// <summary>读取索引；返回行数等于 ntotal、列数等于维度的矩阵。</summary>
    internal static FloatMatrix Load(string path)
    {
        using FileStream stream = File.OpenRead(path);
        using BinaryReader reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

        string fourcc = ReadFourCC(reader);
        if (fourcc != "IwFl")
        {
            throw new InvalidDataException($"只支持 IVF-Flat 索引（当前是 {fourcc}）。");
        }
        int dimension = reader.ReadInt32();
        long total = reader.ReadInt64();
        _ = reader.ReadInt64();
        _ = reader.ReadInt64();
        _ = reader.ReadByte();
        int metric = reader.ReadInt32();
        if (dimension <= 0 || total <= 0)
        {
            throw new InvalidDataException("索引维度或向量数无效。");
        }

        long nlist = reader.ReadInt64();
        _ = reader.ReadInt64(); // nprobe

        // 量化器：IndexFlat，存 nlist 个质心。
        string quantizerFourcc = ReadFourCC(reader);
        if (quantizerFourcc is not ("IxFI" or "IxF2" or "IxFl"))
        {
            throw new InvalidDataException($"量化器类型 {quantizerFourcc} 暂不支持。");
        }
        int quantizerDimension = reader.ReadInt32();
        long quantizerCount = reader.ReadInt64();
        _ = reader.ReadInt64();
        _ = reader.ReadInt64();
        _ = reader.ReadByte();
        _ = reader.ReadInt32();
        long centroidElements = reader.ReadInt64();
        if (centroidElements != quantizerCount * quantizerDimension)
        {
            throw new InvalidDataException("质心数量与维度不一致。");
        }
        float[] centroids = ReadFloats(reader, centroidElements);

        // 直接映射（当前索引都写 0）+ 倒排表头。
        _ = reader.ReadInt64();
        _ = reader.ReadByte();
        string listsFourcc = ReadFourCC(reader);
        if (listsFourcc != "ilar")
        {
            throw new InvalidDataException($"倒排表格式 {listsFourcc} 暂不支持（需要 il00 的新版布局）。");
        }
        _ = reader.ReadInt64(); // nlist
        long codeSize = reader.ReadInt64();
        string layout = ReadFourCC(reader);
        if (layout != "full")
        {
            throw new InvalidDataException($"列表布局 {layout} 暂不支持。");
        }
        long lists = reader.ReadInt64();
        if (lists != nlist || codeSize != dimension * sizeof(float))
        {
            throw new InvalidDataException("倒排表参数与索引头不一致。");
        }
        long[] sizes = new long[lists];
        long sum = 0;
        for (long i = 0; i < lists; i++)
        {
            sizes[i] = reader.ReadInt64();
            sum += sizes[i];
        }
        if (sum != total)
        {
            throw new InvalidDataException($"倒排表向量数 {sum} 与索引头 {total} 不一致。");
        }

        float[] data = new float[total * dimension];
        bool hasResidual = metric != MetricInnerProduct && metric == 0;
        for (long list = 0; list < lists; list++)
        {
            long size = sizes[list];
            float[] codes = ReadFloats(reader, size * dimension);
            long[] ids = new long[size];
            for (long k = 0; k < size; k++)
            {
                ids[k] = reader.ReadInt64();
            }
            for (long k = 0; k < size; k++)
            {
                long id = ids[k];
                if (id < 0 || id >= total)
                {
                    throw new InvalidDataException($"向量编号 {id} 越界。");
                }
                long target = id * dimension;
                long source = k * dimension;
                if (hasResidual)
                {
                    long centroidBase = list * dimension;
                    for (int c = 0; c < dimension; c++)
                    {
                        data[target + c] = codes[source + c] + centroids[centroidBase + c];
                    }
                }
                else
                {
                    Array.Copy(codes, source, data, target, dimension);
                }
            }
        }
        return new FloatMatrix((int)total, dimension, data);
    }

    /// <summary>按 float16 写出 npy，体积约为 float32 的一半。</summary>
    internal static void WriteNpy16(string path, FloatMatrix matrix)
    {
        string header = $"{{'descr': '<f2', 'fortran_order': False, 'shape': ({matrix.Rows}, {matrix.Columns}), }}";
        int padding = 64 - (10 + header.Length + 1) % 64;
        header = header.PadRight(header.Length + padding) + "\n";
        using FileStream stream = File.Create(path);
        using BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write((byte)0x93);
        writer.Write("NUMPY"u8);
        writer.Write((byte)1);
        writer.Write((byte)0);
        writer.Write((ushort)header.Length);
        writer.Write(Encoding.ASCII.GetBytes(header));
        foreach (float value in matrix.Data)
        {
            writer.Write(BitConverter.HalfToUInt16Bits((Half)value));
        }
    }

    private static string ReadFourCC(BinaryReader reader) =>
        Encoding.ASCII.GetString(reader.ReadBytes(4));

    private static float[] ReadFloats(BinaryReader reader, long count)
    {
        byte[] bytes = reader.ReadBytes(checked((int)(count * sizeof(float))));
        float[] values = new float[count];
        for (long i = 0; i < count; i++)
        {
            values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan((int)(i * 4), 4));
        }
        return values;
    }
}
