using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace TypeWhisper.Plugin.FishAudio;

/// <summary>
/// The part of MessagePack that Fish Audio's realtime speech-to-text WebSocket uses: maps with string keys, arrays,
/// strings, binary, integers, floats, booleans and nil. Extension types are refused.
/// https://github.com/msgpack/msgpack/blob/master/spec.md
/// </summary>
/// <remarks>
/// <see cref="Encode"/> takes <c>null</c>, <see cref="bool"/>, the integer types, <see cref="float"/>,
/// <see cref="double"/>, <see cref="string"/>, <see cref="byte"/> arrays and <see cref="ReadOnlyMemory{T}"/> of bytes,
/// lists and string-keyed maps, which it writes in their enumeration order. <see cref="Decode"/> returns <c>null</c>,
/// <see cref="bool"/>, <see cref="long"/> (<see cref="ulong"/> above <see cref="long.MaxValue"/>), <see cref="double"/>,
/// <see cref="string"/>, <see cref="byte"/> arrays, <see cref="List{T}"/> and <see cref="Dictionary{TKey,TValue}"/>.
/// </remarks>
internal static class MessagePack
{
    /// <summary>Nesting deeper than this is refused, so a hostile message cannot exhaust the stack.</summary>
    internal const int MaximumDepth = 64;

    internal static byte[] Encode(object? value)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        Write(buffer, value, 0);
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(ArrayBufferWriter<byte> buffer, object? value, int depth)
    {
        if (depth > MaximumDepth) throw new InvalidDataException("MessagePack value is nested too deeply.");
        switch (value)
        {
            case null: Byte(buffer, 0xC0); break;
            case bool flag: Byte(buffer, flag ? (byte)0xC3 : (byte)0xC2); break;
            case string text:
                var utf8 = Encoding.UTF8.GetBytes(text);
                Header(buffer, utf8.Length, 0xA0, 32, 0xD9, 0xDA, 0xDB);
                buffer.Write(utf8);
                break;
            case byte[] bytes: Binary(buffer, bytes); break;
            case ReadOnlyMemory<byte> memory: Binary(buffer, memory.Span); break;
            case Memory<byte> memory: Binary(buffer, memory.Span); break;
            case float single: Double(buffer, single); break;
            case double number: Double(buffer, number); break;
            case ulong large when large > long.MaxValue:
                Byte(buffer, 0xCF);
                BinaryPrimitives.WriteUInt64BigEndian(buffer.GetSpan(8), large);
                buffer.Advance(8);
                break;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                Integer(buffer, Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                break;
            case IEnumerable<KeyValuePair<string, object?>> map:
                var entries = map as ICollection<KeyValuePair<string, object?>> ?? map.ToList();
                Header(buffer, entries.Count, 0x80, 16, null, 0xDE, 0xDF);
                foreach (var (key, item) in entries)
                {
                    Write(buffer, key ?? throw new InvalidDataException("MessagePack map keys must be strings."), depth + 1);
                    Write(buffer, item, depth + 1);
                }
                break;
            case System.Collections.IEnumerable list:
                var items = list.Cast<object?>().ToList();
                Header(buffer, items.Count, 0x90, 16, null, 0xDC, 0xDD);
                foreach (var item in items) Write(buffer, item, depth + 1);
                break;
            default: throw new ArgumentException($"MessagePack cannot encode {value.GetType().Name}.", nameof(value));
        }
    }

    private static void Byte(ArrayBufferWriter<byte> buffer, byte value)
    {
        buffer.GetSpan(1)[0] = value;
        buffer.Advance(1);
    }

    private static void Binary(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> bytes)
    {
        Header(buffer, bytes.Length, null, 0, 0xC4, 0xC5, 0xC6);
        buffer.Write(bytes);
    }

    private static void Double(ArrayBufferWriter<byte> buffer, double value)
    {
        Byte(buffer, 0xCB);
        BinaryPrimitives.WriteDoubleBigEndian(buffer.GetSpan(8), value);
        buffer.Advance(8);
    }

    /// <summary>The smallest encoding of <paramref name="value"/>.</summary>
    private static void Integer(ArrayBufferWriter<byte> buffer, long value)
    {
        var span = buffer.GetSpan(9);
        int length;
        switch (value)
        {
            case >= 0 and <= 0x7F: span[0] = (byte)value; length = 1; break;
            case >= -32 and < 0: span[0] = (byte)(sbyte)value; length = 1; break;
            case >= 0 and <= byte.MaxValue: span[0] = 0xCC; span[1] = (byte)value; length = 2; break;
            case >= 0 and <= ushort.MaxValue: span[0] = 0xCD; BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)value); length = 3; break;
            case >= 0 and <= uint.MaxValue: span[0] = 0xCE; BinaryPrimitives.WriteUInt32BigEndian(span[1..], (uint)value); length = 5; break;
            case >= 0: span[0] = 0xCF; BinaryPrimitives.WriteUInt64BigEndian(span[1..], (ulong)value); length = 9; break;
            case >= sbyte.MinValue: span[0] = 0xD0; span[1] = (byte)(sbyte)value; length = 2; break;
            case >= short.MinValue: span[0] = 0xD1; BinaryPrimitives.WriteInt16BigEndian(span[1..], (short)value); length = 3; break;
            case >= int.MinValue: span[0] = 0xD2; BinaryPrimitives.WriteInt32BigEndian(span[1..], (int)value); length = 5; break;
            default: span[0] = 0xD3; BinaryPrimitives.WriteInt64BigEndian(span[1..], value); length = 9; break;
        }
        buffer.Advance(length);
    }

    /// <summary>The header of a str, bin, array or map: the fix variant below <paramref name="fixLimit"/>, then 8, 16 and 32-bit lengths.</summary>
    private static void Header(ArrayBufferWriter<byte> buffer, int count, byte? fixPrefix, int fixLimit, byte? size8, byte size16, byte size32)
    {
        var span = buffer.GetSpan(5);
        if (fixPrefix is { } prefix && count < fixLimit) { span[0] = (byte)(prefix | count); buffer.Advance(1); }
        else if (size8 is { } eight && count <= byte.MaxValue) { span[0] = eight; span[1] = (byte)count; buffer.Advance(2); }
        else if (count <= ushort.MaxValue) { span[0] = size16; BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)count); buffer.Advance(3); }
        else { span[0] = size32; BinaryPrimitives.WriteUInt32BigEndian(span[1..], (uint)count); buffer.Advance(5); }
    }

    /// <summary>Decodes one value that fills all of <paramref name="data"/>. Integer map keys become strings.</summary>
    /// <exception cref="InvalidDataException">The data is truncated, has trailing bytes or uses an unsupported type.</exception>
    internal static object? Decode(ReadOnlySpan<byte> data)
    {
        var reader = new Reader(data);
        var value = reader.Read(0);
        if (!reader.AtEnd) throw new InvalidDataException("MessagePack data has trailing bytes.");
        return value;
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;

        public readonly bool AtEnd => _offset == _data.Length;

        public object? Read(int depth)
        {
            if (depth > MaximumDepth) throw new InvalidDataException("MessagePack value is nested too deeply.");
            var type = Take(1)[0];
            return type switch
            {
                <= 0x7F => (long)type,
                <= 0x8F => Map(type & 0x0F, depth),
                <= 0x9F => Array(type & 0x0F, depth),
                <= 0xBF => String(type & 0x1F),
                >= 0xE0 => (long)(sbyte)type,
                0xC0 => null,
                0xC2 => false,
                0xC3 => true,
                0xC4 => Take(Length(1)).ToArray(),
                0xC5 => Take(Length(2)).ToArray(),
                0xC6 => Take(Length(4)).ToArray(),
                0xCA => (double)BinaryPrimitives.ReadSingleBigEndian(Take(4)),
                0xCB => BinaryPrimitives.ReadDoubleBigEndian(Take(8)),
                0xCC => (long)Take(1)[0],
                0xCD => (long)BinaryPrimitives.ReadUInt16BigEndian(Take(2)),
                0xCE => (long)BinaryPrimitives.ReadUInt32BigEndian(Take(4)),
                0xCF => Unsigned(BinaryPrimitives.ReadUInt64BigEndian(Take(8))),
                0xD0 => (long)(sbyte)Take(1)[0],
                0xD1 => (long)BinaryPrimitives.ReadInt16BigEndian(Take(2)),
                0xD2 => (long)BinaryPrimitives.ReadInt32BigEndian(Take(4)),
                0xD3 => BinaryPrimitives.ReadInt64BigEndian(Take(8)),
                0xD9 => String(Length(1)),
                0xDA => String(Length(2)),
                0xDB => String(Length(4)),
                0xDC => Array(Length(2), depth),
                0xDD => Array(Length(4), depth),
                0xDE => Map(Length(2), depth),
                0xDF => Map(Length(4), depth),
                _ => throw new InvalidDataException($"MessagePack type 0x{type:X2} is not supported.")
            };
        }

        private static object Unsigned(ulong value) => value <= long.MaxValue ? (long)value : value;

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > _data.Length - _offset) throw new InvalidDataException("MessagePack data ended early.");
            var slice = _data.Slice(_offset, count);
            _offset += count;
            return slice;
        }

        private int Length(int bytes)
        {
            var span = Take(bytes);
            var length = bytes switch
            {
                1 => span[0],
                2 => BinaryPrimitives.ReadUInt16BigEndian(span),
                _ => BinaryPrimitives.ReadUInt32BigEndian(span)
            };
            // No length can exceed what is left, so a corrupt header cannot reserve memory.
            if (length > (uint)(_data.Length - _offset)) throw new InvalidDataException("MessagePack data ended early.");
            return (int)length;
        }

        private string String(int count)
        {
            try { return new UTF8Encoding(false, true).GetString(Take(count)); }
            catch (DecoderFallbackException) { throw new InvalidDataException("MessagePack string is not UTF-8."); }
        }

        private List<object?> Array(int count, int depth)
        {
            // Each element takes at least one byte.
            if (count > _data.Length - _offset) throw new InvalidDataException("MessagePack data ended early.");
            var items = new List<object?>(count);
            for (var i = 0; i < count; i++) items.Add(Read(depth + 1));
            return items;
        }

        private Dictionary<string, object?> Map(int count, int depth)
        {
            // Each entry takes at least two bytes.
            if (count > (_data.Length - _offset) / 2) throw new InvalidDataException("MessagePack data ended early.");
            var map = new Dictionary<string, object?>(count, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                var key = Read(depth + 1) switch
                {
                    string text => text,
                    long number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ulong number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => throw new InvalidDataException("MessagePack map keys must be strings or integers.")
                };
                map[key] = Read(depth + 1);
            }
            return map;
        }
    }
}
