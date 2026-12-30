using System.Text;

namespace OfflineAnswer.Foundations;

// Read-only, single-file text profile. Unknown layouts are never sent to the loader.
internal static class GgufInspector
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal static string Inspect(Stream stream, CancellationToken token)
    {
        using var reader = new BinaryReader(stream, Utf8, leaveOpen: true);
        long bound = Math.Min(stream.Length, 128L << 20);
        long available = 2_000_000;
        long stringBudget = 2 << 20;
        void Check(ulong size)
        {
            token.ThrowIfCancellationRequested();
            if (stream.Position > bound || size > (ulong)(bound - stream.Position)) throw new InvalidDataException();
        }
        uint U32() { Check(4); return reader.ReadUInt32(); }
        ulong U64() { Check(8); return reader.ReadUInt64(); }
        string Name()
        {
            ulong size = U64();
            Check(size);
            if (size is 0 or > 4096 || (stringBudget -= (long)size) < 0) throw new InvalidDataException();
            return Utf8.GetString(reader.ReadBytes((int)size));
        }
        void Skip(uint type, ulong count, int depth)
        {
            if (depth > 4 || count > (ulong)available) throw new InvalidDataException();
            available -= (long)count;
            int width = type switch
            {
                0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8,
                8 or 9 => 0, _ => throw new NotSupportedException()
            };
            if (width != 0)
            {
                ulong bytes = count * (ulong)width;
                Check(bytes);
                stream.Position += (long)bytes;
                return;
            }
            for (ulong i = 0; i < count; i++)
            {
                if (type == 9) Skip(U32(), U64(), depth + 1);
                else
                {
                    ulong length = U64();
                    Check(length);
                    if (length > 4 << 20) throw new InvalidDataException();
                    stream.Position += (long)length;
                }
            }
        }

        if (U32() != 0x46554747 || U32() is not (2 or 3)) throw new InvalidDataException();
        ulong tensors = U64(), keys = U64();
        if (tensors is 0 or > 32768 || keys > 32768) throw new InvalidDataException();
        string? architecture = null;
        uint alignment = 32;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (ulong i = 0; i < keys; i++)
        {
            string key = Name();
            if (!seen.Add(key)) throw new InvalidDataException();
            uint type = U32();
            switch (key)
            {
                case "general.architecture" when type == 8: architecture = Name(); break;
                case "general.alignment" when type == 4: alignment = U32(); break;
                case "general.alignment" or "general.architecture": throw new InvalidDataException();
                case "split.no" when type == 2:
                    Check(2);
                    if (reader.ReadUInt16() != 0) throw new InvalidDataException();
                    break;
                case "split.no": throw new InvalidDataException();
                case "split.count" when type == 2:
                    Check(2);
                    if (reader.ReadUInt16() != 1) throw new NotSupportedException();
                    break;
                case "split.count": throw new NotSupportedException();
                default: Skip(type, 1, 0); break;
            }
        }
        if (architecture == null || alignment is 0 or > 65536 || (alignment & (alignment - 1)) != 0)
            throw new InvalidDataException();
        seen.Clear();
        var ranges = new List<(ulong Start, ulong End)>();
        for (ulong i = 0; i < tensors; i++)
        {
            if (!seen.Add(Name())) throw new InvalidDataException();
            uint rank = U32();
            if (rank is 0 or > 4) throw new InvalidDataException();
            ulong elements = 1, row = 0;
            for (int j = 0; j < rank; j++)
            {
                ulong dim = U64();
                if (dim == 0 || dim > (ulong)long.MaxValue / elements) throw new InvalidDataException();
                elements *= dim;
                if (j == 0) row = dim;
            }
            (int block, int bytes) = U32() switch
            {
                0 => (1, 4), 1 or 30 => (1, 2), 2 => (32, 18), 3 => (32, 20),
                6 => (32, 22), 7 => (32, 24), 8 => (32, 34), 10 => (256, 84),
                11 => (256, 110), 12 => (256, 144), 13 => (256, 176), 14 => (256, 210),
                _ => throw new NotSupportedException()
            };
            ulong start = U64();
            if (start % alignment != 0 || row % (uint)block != 0 || start >= (ulong)stream.Length ||
                elements / (uint)block > ((ulong)stream.Length - start) / (uint)bytes) throw new InvalidDataException();
            ranges.Add((start, start + elements / (uint)block * (uint)bytes));
        }
        long data = (stream.Position + alignment - 1) & -(long)alignment;
        ulong previous = 0;
        ranges.Sort();
        foreach (var range in ranges)
        {
            if (range.Start < previous || data > stream.Length || range.End > (ulong)(stream.Length - data))
                throw new InvalidDataException();
            previous = range.End;
        }
        return architecture;
    }
}
