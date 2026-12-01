namespace costats.Infrastructure.Providers.Antigravity;

/// <summary>
/// Schema-less protobuf wire decoder: maps each field number to its varint and
/// length-delimited values. Fixed-width fields are skipped.
/// </summary>
internal sealed class ProtoFields
{
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds() - 1;

    private readonly Dictionary<int, List<long>> _varints = [];
    private readonly Dictionary<int, List<ReadOnlyMemory<byte>>> _bytes = [];

    public static ProtoFields Empty { get; } = new();

    public static ProtoFields Parse(ReadOnlyMemory<byte> message)
    {
        var result = new ProtoFields();
        var span = message.Span;
        var offset = 0;

        while (offset < span.Length)
        {
            var tag = ReadVarint(span, ref offset);
            var number = (int)(tag >> 3);
            if (number <= 0)
            {
                throw new FormatException("Invalid protobuf field number");
            }

            switch (tag & 7)
            {
                case 0:
                    Add(result._varints, number, (long)ReadVarint(span, ref offset));
                    break;
                case 1:
                    offset = Advance(span, offset, 8);
                    break;
                case 5:
                    offset = Advance(span, offset, 4);
                    break;
                case 2:
                    var length = ReadVarint(span, ref offset);
                    if (length > (ulong)(span.Length - offset))
                    {
                        throw new FormatException("Truncated protobuf field");
                    }

                    Add(result._bytes, number, message.Slice(offset, (int)length));
                    offset += (int)length;
                    break;
                default:
                    throw new FormatException("Unsupported protobuf wire type");
            }
        }

        return result;
    }

    public long Number(int field) =>
        _varints.TryGetValue(field, out var values) ? values[0] : 0;

    public ReadOnlyMemory<byte>? Bytes(int field) =>
        _bytes.TryGetValue(field, out var values) ? values[0] : null;

    public IReadOnlyList<ReadOnlyMemory<byte>> AllBytes(int field) =>
        _bytes.TryGetValue(field, out var values) ? values : [];

    public ProtoFields Nested(int field) =>
        Bytes(field) is { } bytes ? Parse(bytes) : Empty;

    public string Text(int field) =>
        Bytes(field) is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes.Span).Trim() : string.Empty;

    /// <summary>A google.protobuf.Timestamp, or null when unset.</summary>
    public DateTimeOffset? Timestamp()
    {
        var seconds = Number(1);
        return seconds > 0 && seconds <= MaxUnixSeconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(Math.Clamp(Number(2), 0, 999_999_999) / 100)
            : null;
    }

    private static void Add<T>(Dictionary<int, List<T>> map, int field, T value)
    {
        if (!map.TryGetValue(field, out var list))
        {
            list = [];
            map[field] = list;
        }

        list.Add(value);
    }

    private static int Advance(ReadOnlySpan<byte> span, int offset, int length)
    {
        if (length > span.Length - offset)
        {
            throw new FormatException("Truncated protobuf field");
        }

        return offset + length;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> span, ref int offset)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (offset >= span.Length)
            {
                throw new FormatException("Truncated protobuf varint");
            }

            var b = span[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                return value;
            }
        }

        throw new FormatException("Invalid protobuf varint");
    }
}
