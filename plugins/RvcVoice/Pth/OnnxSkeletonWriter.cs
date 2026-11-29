// ONNX 骨架填充：只做 protobuf 的字段级拼接，不解析整张图。
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RvcVoice.Pth;

/// <summary>一个 protobuf 字段的原始字节（含 tag 与长度前缀）。</summary>
public sealed record ProtoField(int Number, int Wire, byte[] Raw);

public static class Proto
{
    public static List<ProtoField> Parse(byte[] message)
    {
        List<ProtoField> fields = new();
        int position = 0;
        while (position < message.Length)
        {
            int start = position;
            ulong tag = ReadVarint(message, ref position);
            int number = (int)(tag >> 3);
            int wire = (int)(tag & 7);
            switch (wire)
            {
                case 0:
                    ReadVarint(message, ref position);
                    break;
                case 1:
                    position += 8;
                    break;
                case 2:
                    {
                        ulong length = ReadVarint(message, ref position);
                        position += (int)length;
                        break;
                    }
                case 5:
                    position += 4;
                    break;
                default:
                    throw new InvalidDataException($"不支持的 wire type {wire}");
            }
            if (position > message.Length)
            {
                throw new InvalidDataException("protobuf 越界");
            }
            fields.Add(new ProtoField(number, wire, message[start..position]));
        }
        return fields;
    }

    public static byte[] Concat(IEnumerable<ProtoField> fields)
    {
        using MemoryStream stream = new();
        foreach (ProtoField field in fields)
        {
            stream.Write(field.Raw);
        }
        return stream.ToArray();
    }

    public static byte[] BytesField(int number, byte[] payload)
    {
        using MemoryStream stream = new();
        WriteVarint(stream, ((ulong)number << 3) | 2);
        WriteVarint(stream, (ulong)payload.Length);
        stream.Write(payload);
        return stream.ToArray();
    }

    public static ulong ReadVarint(byte[] data, ref int position)
    {
        ulong value = 0;
        int shift = 0;
        while (true)
        {
            byte b = data[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }
            shift += 7;
        }
    }

    public static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    /// <summary>取 wire type 2 字段的内容。</summary>
    public static byte[] Payload(byte[] raw)
    {
        int position = 0;
        ReadVarint(raw, ref position);
        int length = (int)ReadVarint(raw, ref position);
        return raw[position..(position + length)];
    }

    /// <summary>取 varint 字段的数值。</summary>
    public static ulong VarintValue(byte[] raw)
    {
        int position = 0;
        ReadVarint(raw, ref position);
        return ReadVarint(raw, ref position);
    }
}

public static class OnnxFill
{
    public sealed record Result(byte[] Model, int Filled, int FromFolded, int Transposed, List<string> Missing);

    public static Result Fill(string templatePath, Dictionary<string, TorchTensor> pth) =>
        Fill(File.ReadAllBytes(templatePath), pth);

    /// <summary>就地把权重写进骨架字节，返回新的模型字节。</summary>
    public static Result Fill(byte[] template, Dictionary<string, TorchTensor> pth, int speakerIndex = 0)
    {
        List<ProtoField> model = Proto.Parse(template);
        // ModelProto.graph = 7（8 是 opset_import）
        ProtoField graphField = model.First(field => field.Number == 7);
        List<ProtoField> graph = Proto.Parse(Proto.Payload(graphField.Raw));

        int filled = 0;
        int folded = 0;
        int transposedCount = 0;
        List<string> missing = new();
        List<ProtoField> rebuilt = new();
        foreach (ProtoField field in graph)
        {
            if (field.Number != 5)
            {
                rebuilt.Add(field);
                continue;
            }
            List<ProtoField> tensor = Proto.Parse(Proto.Payload(field.Raw));
            string name = tensor.Where(item => item.Number == 8)
                .Select(item => Encoding.UTF8.GetString(Proto.Payload(item.Raw)))
                .FirstOrDefault() ?? string.Empty;
            int dataType = tensor.Where(item => item.Number == 2)
                .Select(item => (int)Proto.VarintValue(item.Raw)).FirstOrDefault(1);
            long[] dims = tensor.Where(item => item.Number == 1)
                .SelectMany(item => item.Wire == 2
                    ? (IEnumerable<long>)ParsePacked(Proto.Payload(item.Raw))
                    : [(long)Proto.VarintValue(item.Raw)])
                .ToArray();

            float[]? data = Resolve(pth, name, dims, speakerIndex, out bool wasFolded, out bool wasTransposed);
            if (data == null)
            {
                missing.Add(name);
                rebuilt.Add(field);
                continue;
            }
            filled++;
            if (wasFolded) folded++;
            if (wasTransposed) transposedCount++;

            List<ProtoField> updated = tensor.Where(item => item.Number != 9).ToList();
            updated.Add(new ProtoField(9, 2, Proto.BytesField(9, Encode(data, dataType))));
            rebuilt.Add(new ProtoField(5, 2, Proto.BytesField(5, Proto.Concat(updated))));
        }

        byte[] newGraph = Proto.Concat(rebuilt);
        List<ProtoField> newModel = model
            .Select(field => field.Number == 7 ? new ProtoField(7, 2, Proto.BytesField(7, newGraph)) : field)
            .ToList();
        return new Result(Proto.Concat(newModel), filled, folded, transposedCount, missing);
    }

    private static long[] ParsePacked(byte[] payload)
    {
        List<long> values = new();
        int position = 0;
        while (position < payload.Length)
        {
            values.Add((long)Proto.ReadVarint(payload, ref position));
        }
        return values.ToArray();
    }

    private static byte[] Encode(float[] data, int dataType) => dataType switch
    {
        1 => ToBytes(data, 4, (buffer, value) => BinaryPrimitives.WriteSingleLittleEndian(buffer, value)),
        10 => ToBytes(data, 2, (buffer, value) => BinaryPrimitives.WriteUInt16LittleEndian(buffer, BitConverter.HalfToUInt16Bits((Half)value))),
        _ => throw new InvalidDataException($"不支持的数据类型 {dataType}"),
    };

    private static byte[] ToBytes(float[] data, int size, Action<Span<byte>, float> write)
    {
        byte[] bytes = new byte[data.Length * size];
        for (int i = 0; i < data.Length; i++)
        {
            write(bytes.AsSpan(i * size, size), data[i]);
        }
        return bytes;
    }

    /// <summary>按名字、折叠、转置、说话人裁剪的顺序找对应权重。</summary>
    private static float[]? Resolve(Dictionary<string, TorchTensor> pth, string name, long[] dims, int speakerIndex,
        out bool folded, out bool transposed)
    {
        folded = false;
        transposed = false;
        string key = name.StartsWith("m.", StringComparison.Ordinal) ? name[2..] : name;
        long product = dims.Aggregate(1L, (a, b) => a * b);

        if (pth.TryGetValue(key, out TorchTensor? direct) && direct.Data.Length == product)
        {
            return direct.Data;
        }
        if (key.EndsWith(".weight", StringComparison.Ordinal))
        {
            string stem = key[..^".weight".Length];
            if (pth.TryGetValue(stem + ".weight_g", out TorchTensor? g) &&
                pth.TryGetValue(stem + ".weight_v", out TorchTensor? v))
            {
                float[] w = Fold(v.Data, g.Data, v.Shape);
                if (w.Length == product || w.Length % Math.Max(product, 1) == 0)
                {
                    folded = true;
                    return w.Length == product ? w : w;
                }
            }
        }
        // Linear 导出成 MatMul 常量，形状是 [in, out]；用转置形状找。
        if (dims.Length == 2)
        {
            foreach (var (_, tensor) in pth)
            {
                if (tensor.Shape.Length == 2 && tensor.Shape[0] == dims[1] && tensor.Shape[1] == dims[0])
                {
                    transposed = true;
                    return Transpose(tensor.Data, (int)tensor.Shape[0], (int)tensor.Shape[1]);
                }
            }
        }
        // emb_g 被裁成 1 个说话人：把用户选的那一行写进去，ds 仍然传 0。
        if (key.EndsWith("emb_g.weight", StringComparison.Ordinal) && pth.TryGetValue(key, out TorchTensor? table))
        {
            int columns = table.Shape.Length >= 2 ? (int)table.Shape[1] : (int)product;
            int row = Math.Clamp(speakerIndex, 0, Math.Max((int)(table.Data.Length / Math.Max(columns, 1)) - 1, 0));
            long offset = (long)row * columns;
            if (offset + product <= table.Data.Length)
            {
                return table.Data.Skip((int)offset).Take((int)product).ToArray();
            }
            return table.Data.Take((int)product).ToArray();
        }
        return null;
    }

    private static float[] Transpose(float[] data, int rows, int cols)
    {
        float[] result = new float[data.Length];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                result[c * rows + r] = data[r * cols + c];
            }
        }
        return result;
    }

    /// <summary>weight_norm 折叠：w = g * v / ||v||（对第 0 维以外的所有维求范数）。</summary>
    public static float[] Fold(float[] v, float[] g, long[] shape)
    {
        int rows = (int)Math.Max(shape[0], 1);
        int inner = Math.Max(v.Length / rows, 1);
        float[] w = new float[v.Length];
        for (int r = 0; r < rows; r++)
        {
            double sum = 0;
            for (int i = 0; i < inner; i++)
            {
                double value = v[r * inner + i];
                sum += value * value;
            }
            float norm = (float)Math.Sqrt(sum);
            float scale = norm > 1e-12f ? g[r] / norm : 0f;
            for (int i = 0; i < inner; i++)
            {
                w[r * inner + i] = v[r * inner + i] * scale;
            }
        }
        return w;
    }
}
