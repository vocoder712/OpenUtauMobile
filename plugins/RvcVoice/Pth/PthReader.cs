// 最小 torch 检查点读取器：zip + pickle + 原始张量，用来验证「手机上能不能自己解析 .pth」。
// 只实现 RVC 权重用到的子集，不做通用 pickle。

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace RvcVoice.Pth;

public sealed record StorageRef(string DType, long Key);

public sealed record GlobalRef(string Module, string Name);

public sealed class OrderedDictObj
{
    public Dictionary<string, object?> Items { get; } = new(StringComparer.Ordinal);
    public List<string> Order { get; } = new();
}

public sealed class GenericObj
{
    public GlobalRef? Type { get; init; }
    public object?[] Args { get; init; } = [];
}

public sealed class TensorRef
{
    public StorageRef? Storage { get; init; }
    public long Offset { get; init; }
    public long[] Shape { get; init; } = [];
    public long[] Stride { get; init; } = [];
}

public sealed record TorchTensor(string Name, long[] Shape, float[] Data);

public sealed class PickleReader
{
    private readonly byte[] data;
    private int position;
    private readonly List<object?> stack = new();
    private readonly List<int> marks = new();
    private readonly Dictionary<int, object?> memo = new();

    private PickleReader(byte[] bytes)
    {
        data = bytes;
    }

    public static object? Read(byte[] bytes)
    {
        var reader = new PickleReader(bytes);
        reader.Run();
        return reader.stack.Count > 0 ? reader.stack[^1] : null;
    }

    private byte Next() => data[position++];

    private int ReadInt()
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position, 4));
        position += 4;
        return value;
    }

    private uint ReadUInt() => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position, 4));

    private long ReadLong()
    {
        long value = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(position, 8));
        position += 8;
        return value;
    }

    private byte[] ReadBytes(int length)
    {
        byte[] slice = data.AsSpan(position, length).ToArray();
        position += length;
        return slice;
    }

    private void Push(object? value) => stack.Add(value);

    private object? Pop()
    {
        object? value = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return value;
    }

    private void Run()
    {
        bool trace = Environment.GetEnvironmentVariable("PTH_TRACE") == "1";
        int traced = 0;
        while (position < data.Length)
        {
            int opAt = position;
            byte opcode = Next();
            if (trace && traced++ < 60)
            {
                Console.WriteLine($"  {opAt,6}: 0x{opcode:x2}");
            }
            switch (opcode)
            {
                case 0x80: // PROTO
                    Next();
                    break;
                case 0x95: // FRAME
                    ReadBytes(8);
                    break;
                case 0x2e: // STOP
                    return;
                case 0x28: // MARK
                    marks.Add(stack.Count);
                    break;
                case 0x30: // POP
                    Pop();
                    break;
                case 0x31: // POP_MARK
                    {
                        int m = marks[^1];
                        marks.RemoveAt(marks.Count - 1);
                        stack.RemoveRange(m, stack.Count - m);
                        break;
                    }
                case 0x4e: Push(null); break;                       // NONE
                case 0x88: Push(true); break;                       // NEWTRUE
                case 0x89: Push(false); break;                      // NEWFALSE
                case 0x4b: Push((long)Next()); break;               // BININT1
                case 0x4d: Push((long)BinaryPrimitives.ReadUInt16LittleEndian(ReadBytes(2))); break; // BININT2
                case 0x4a: Push((long)ReadInt()); break;            // BININT
                case 0x8a: // LONG1
                    {
                        int n = Next();
                        Push(ReadLittleEndianSigned(ReadBytes(n)));
                        break;
                    }
                case 0x8b: // LONG4
                    {
                        int n = ReadInt();
                        Push(ReadLittleEndianSigned(ReadBytes(n)));
                        break;
                    }
                case 0x47: Push(BinaryPrimitives.ReadDoubleBigEndian(ReadBytes(8))); break; // BINFLOAT
                case 0x8c: Push(Encoding.UTF8.GetString(ReadBytes(Next()))); break;          // SHORT_BINUNICODE
                case 0x8d: Push(Encoding.UTF8.GetString(ReadBytes((int)ReadLong()))); break;  // BINUNICODE8
                case 0x58: Push(Encoding.UTF8.GetString(ReadBytes(ReadInt()))); break;       // BINUNICODE (proto 2)
                case 0x55: Push(Encoding.Latin1.GetString(ReadBytes(Next()))); break;        // SHORT_BINSTRING
                case 0x54: Push(Encoding.Latin1.GetString(ReadBytes(ReadInt()))); break;     // BINSTRING
                case 0x8e: // BINBYTES8
                    Push(ReadBytes((int)ReadLong()));
                    break;
                case 0x42: // BINBYTES
                    Push(ReadBytes(ReadInt()));
                    break;
                case 0x43: // SHORT_BINBYTES
                    Push(ReadBytes(Next()));
                    break;
                case 0x29: Push(Array.Empty<object?>()); break;     // EMPTY_TUPLE
                case 0x85: // TUPLE1
                    {
                        object? a = Pop();
                        Push(new object?[] { a });
                        break;
                    }
                case 0x86: // TUPLE2
                    {
                        object? b = Pop();
                        object? a = Pop();
                        Push(new object?[] { a, b });
                        break;
                    }
                case 0x87: // TUPLE3
                    {
                        object? c = Pop();
                        object? b = Pop();
                        object? a = Pop();
                        Push(new object?[] { a, b, c });
                        break;
                    }
                case 0x74: // TUPLE
                    Push(TakeMark());
                    break;
                case 0x7d: Push(new OrderedDictObj()); break;       // EMPTY_DICT
                case 0x5d: Push(new List<object?>()); break;        // EMPTY_LIST
                case 0x6c: // LIST
                    {
                        object?[] items = TakeMark();
                        Push(new List<object?>(items));
                        break;
                    }
                case 0x64: // DICT
                    {
                        object?[] items = TakeMark();
                        var dict = new OrderedDictObj();
                        for (int i = 0; i + 1 < items.Length; i += 2)
                        {
                            dict.Items[items[i]?.ToString() ?? string.Empty] = items[i + 1];
                            dict.Order.Add(items[i]?.ToString() ?? string.Empty);
                        }
                        Push(dict);
                        break;
                    }
                case 0x61: // APPEND
                    {
                        object? value = Pop();
                        ((List<object?>)stack[^1]!).Add(value);
                        break;
                    }
                case 0x65: // APPENDS
                    {
                        object?[] items = TakeMark();
                        var list = (List<object?>)stack[^1]!;
                        list.AddRange(items);
                        break;
                    }
                case 0x73: // SETITEM
                    {
                        object? value = Pop();
                        object? key = Pop();
                        var dict = (OrderedDictObj)stack[^1]!;
                        string name = key?.ToString() ?? string.Empty;
                        if (!dict.Items.ContainsKey(name)) dict.Order.Add(name);
                        dict.Items[name] = value;
                        break;
                    }
                case 0x75: // SETITEMS
                    {
                        object?[] items = TakeMark();
                        var dict = (OrderedDictObj)stack[^1]!;
                        for (int i = 0; i + 1 < items.Length; i += 2)
                        {
                            string name = items[i]?.ToString() ?? string.Empty;
                            if (!dict.Items.ContainsKey(name)) dict.Order.Add(name);
                            dict.Items[name] = items[i + 1];
                        }
                        break;
                    }
                case 0x63: // GLOBAL
                    {
                        string module = ReadLineString();
                        string name = ReadLineString();
                        Push(new GlobalRef(module, name));
                        break;
                    }
                case 0x93: // STACK_GLOBAL
                    {
                        string name = Pop()?.ToString() ?? string.Empty;
                        string module = Pop()?.ToString() ?? string.Empty;
                        Push(new GlobalRef(module, name));
                        break;
                    }
                case 0x52: // REDUCE
                    {
                        object? args = Pop();
                        object? callable = Pop();
                        Push(Reduce(callable, args));
                        break;
                    }
                case 0x81: // NEWOBJ
                    {
                        object? args = Pop();
                        object? cls = Pop();
                        Push(new GenericObj { Type = cls as GlobalRef, Args = args as object?[] ?? [] });
                        break;
                    }
                case 0x62: // BUILD
                    {
                        object? state = Pop();
                        object? target = stack[^1];
                        if (target is OrderedDictObj dict && state is OrderedDictObj extra)
                        {
                            foreach (string key in extra.Order)
                            {
                                if (!dict.Items.ContainsKey(key)) dict.Order.Add(key);
                                dict.Items[key] = extra.Items[key];
                            }
                        }
                        break;
                    }
                case 0x51: // BINPERSID：torch 把存储写成 ('storage', 类型, key, location, numel)
                    {
                        object? pid = Pop();
                        if (pid is object?[] tuple && tuple.Length >= 3)
                        {
                            string type = (tuple[1] as GlobalRef)?.Name ?? string.Empty;
                            long key = long.TryParse(tuple[2]?.ToString(), out long parsed) ? parsed : 0;
                            Push(new StorageRef(type, key));
                        }
                        else
                        {
                            Push(new StorageRef(string.Empty, Convert.ToInt64(pid)));
                        }
                        break;
                    }
                case 0x32: // DUP
                    Push(stack[^1]);
                    break;
                case 0x8f: // EMPTY_SET
                    Push(new OrderedDictObj());
                    break;
                case 0x71: // BINPUT
                    memo[Next()] = stack[^1];
                    break;
                case 0x72: // LONG_BINPUT
                    memo[ReadInt()] = stack[^1];
                    break;
                case 0x94: // MEMOIZE
                    memo[memo.Count] = stack[^1];
                    break;
                case 0x68: // BINGET
                    Push(memo[Next()]);
                    break;
                case 0x6a: // LONG_BINGET
                    Push(memo[ReadInt()]);
                    break;
                case 0x69: // INT (text)
                    Push((long)double.Parse(ReadLineString(), System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case 0x46: // FLOAT (text)
                    Push(double.Parse(ReadLineString(), System.Globalization.CultureInfo.InvariantCulture));
                    break;
                default:
                    throw new InvalidDataException($"不支持的 pickle opcode 0x{opcode:x2} @ {position - 1}");
            }
        }
    }

    private string ReadLineString()
    {
        int start = position;
        while (position < data.Length && data[position] != (byte)'\n') position++;
        string text = Encoding.ASCII.GetString(data, start, position - start);
        position++;
        return text;
    }

    private static long ReadLittleEndianSigned(byte[] bytes)
    {
        long value = 0;
        for (int i = bytes.Length - 1; i >= 0; i--)
        {
            value = (value << 8) | bytes[i];
        }
        return value;
    }

    private object?[] TakeMark()
    {
        int mark = marks[^1];
        marks.RemoveAt(marks.Count - 1);
        object?[] items = stack.GetRange(mark, stack.Count - mark).ToArray();
        stack.RemoveRange(mark, stack.Count - mark);
        return items;
    }

    private static object? Reduce(object? callable, object? args)
    {
        if (callable is not GlobalRef global)
        {
            return null;
        }
        object?[] arguments = args as object?[] ?? (args is List<object?> list ? list.ToArray() : []);
        if (global.Name == "_rebuild_tensor_v2" && arguments.Length >= 4)
        {
            return new TensorRef
            {
                Storage = arguments[0] as StorageRef,
                Offset = Convert.ToInt64(arguments[1]),
                Shape = ToLongs(arguments[2]),
                Stride = ToLongs(arguments[3]),
            };
        }
        if (global.Name == "OrderedDict")
        {
            return new OrderedDictObj();
        }
        return new GenericObj { Type = global, Args = arguments };
    }

    private static long[] ToLongs(object? value) =>
        value switch
        {
            object?[] array => Array.ConvertAll(array, item => Convert.ToInt64(item)),
            List<object?> list => list.Select(item => Convert.ToInt64(item)).ToArray(),
            _ => [],
        };
}

public static class TorchCheckpoint
{
    public static (Dictionary<string, TorchTensor> Tensors, Dictionary<string, object?> Meta) Load(string path)
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        ZipArchiveEntry pickleEntry = archive.Entries.First(item =>
            item.FullName.EndsWith("data.pkl", StringComparison.Ordinal));
        string prefix = pickleEntry.FullName[..^"data.pkl".Length];
        using MemoryStream pickleStream = new();
        pickleEntry.Open().CopyTo(pickleStream);
        object? root = PickleReader.Read(pickleStream.ToArray());
        if (root is not OrderedDictObj rootDict)
        {
            throw new InvalidDataException("顶层不是字典");
        }

        Dictionary<string, object?> meta = new(StringComparer.Ordinal);
        foreach (string key in rootDict.Order)
        {
            if (key != "weight")
            {
                meta[key] = rootDict.Items[key];
            }
        }
        if (rootDict.Items.TryGetValue("weight", out object? weightObj) && weightObj is OrderedDictObj weights)
        {
            Dictionary<string, TorchTensor> tensors = new(StringComparer.Ordinal);
            foreach (string name in weights.Order)
            {
                if (weights.Items[name] is not TensorRef reference || reference.Storage == null)
                {
                    continue;
                }
                tensors[name] = ReadTensor(archive, prefix, name, reference);
            }
            return (tensors, meta);
        }

        // 有些导出直接保存 state_dict，没有外层结构。
        Dictionary<string, TorchTensor> flat = new(StringComparer.Ordinal);
        foreach (string name in rootDict.Order)
        {
            if (rootDict.Items[name] is TensorRef reference && reference.Storage != null)
            {
                flat[name] = ReadTensor(archive, prefix, name, reference);
            }
        }
        return (flat, meta);
    }

    private static TorchTensor ReadTensor(ZipArchive archive, string prefix, string name, TensorRef reference)
    {
        StorageRef storage = reference.Storage!;
        ZipArchiveEntry? entry = archive.GetEntry($"{prefix}data/{storage.Key}");
        if (entry == null)
        {
            throw new InvalidDataException($"缺少存储 {storage.Key}（{name}）");
        }
        byte[] raw;
        using (MemoryStream buffer = new())
        {
            entry.Open().CopyTo(buffer);
            raw = buffer.ToArray();
        }
        int elementSize = storage.DType switch
        {
            "FloatStorage" => 4,
            "HalfStorage" => 2,
            "LongStorage" => 8,
            "IntStorage" => 4,
            "DoubleStorage" => 8,
            "ByteStorage" => 1,
            "BoolStorage" => 1,
            _ => 4,
        };
        long count = reference.Shape.Aggregate(1L, (a, b) => a * Math.Max(b, 1));
        float[] values = new float[count];
        bool contiguous = IsContiguous(reference.Shape, reference.Stride);
        for (long i = 0; i < count; i++)
        {
            long index = reference.Offset + (contiguous ? i : ToOffset(i, reference.Shape, reference.Stride));
            int byteOffset = checked((int)(index * elementSize));
            values[i] = storage.DType switch
            {
                "FloatStorage" => BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(byteOffset, 4)),
                "HalfStorage" => (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(byteOffset, 2))),
                "LongStorage" => BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(byteOffset, 8)),
                "IntStorage" => BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(byteOffset, 4)),
                "DoubleStorage" => (float)BinaryPrimitives.ReadDoubleLittleEndian(raw.AsSpan(byteOffset, 8)),
                "ByteStorage" => raw[byteOffset],
                "BoolStorage" => raw[byteOffset] == 0 ? 0f : 1f,
                _ => 0f,
            };
        }
        return new TorchTensor(name, reference.Shape, values);
    }

    private static bool IsContiguous(long[] shape, long[] stride)
    {
        long expected = 1;
        for (int i = shape.Length - 1; i >= 0; i--)
        {
            if (shape[i] > 1 && stride[i] != expected)
            {
                return false;
            }
            expected *= Math.Max(shape[i], 1);
        }
        return true;
    }

    private static long ToOffset(long flatIndex, long[] shape, long[] stride)
    {
        long offset = 0;
        long remaining = flatIndex;
        for (int i = shape.Length - 1; i >= 0; i--)
        {
            long size = Math.Max(shape[i], 1);
            offset += (remaining % size) * stride[i];
            remaining /= size;
        }
        return offset;
    }
}
