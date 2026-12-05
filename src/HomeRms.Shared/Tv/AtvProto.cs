using System.Text;

namespace HomeRms.Shared.Tv;

/// <summary>One protobuf field: a number with an integer, string, bytes or nested-message value.</summary>
public readonly record struct PField(int Number, object Value)
{
    public static PField Int(int number, long value) => new(number, value);
    public static PField Str(int number, string value) => new(number, value);
    public static PField Bytes(int number, byte[] value) => new(number, value);
    public static PField Msg(int number, params PField[] fields) => new(number, fields);
}

/// <summary>
/// Minimal protobuf for the Android TV Remote v2 protocol, written by hand like the reference (androidtv.js):
/// messages are lists of fields; zero integers are left out as proto3 does; decoding keeps the last value of each
/// field (an integer, or the raw bytes of anything length-delimited). Every message on both ports is prefixed with
/// its length as a varint.
/// </summary>
public static class AtvProto
{
    public static void WriteVarint(Stream s, ulong value)
    {
        while (value > 127)
        {
            s.WriteByte((byte)((value & 127) | 128));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    public static byte[] Encode(IEnumerable<PField> fields)
    {
        using var ms = new MemoryStream();
        foreach (var f in fields)
        {
            switch (f.Value)
            {
                case int or long or uint or ulong:
                    var n = Convert.ToInt64(f.Value);
                    if (n == 0) continue;
                    WriteVarint(ms, (ulong)f.Number << 3);
                    WriteVarint(ms, unchecked((ulong)n));
                    break;
                default:
                    var bytes = f.Value switch
                    {
                        string s => Encoding.UTF8.GetBytes(s),
                        byte[] b => b,
                        PField[] nested => Encode(nested),
                        IEnumerable<PField> nested => Encode(nested),
                        _ => throw new ArgumentException($"Unsupported protobuf value {f.Value.GetType().Name}"),
                    };
                    WriteVarint(ms, ((ulong)f.Number << 3) | 2);
                    WriteVarint(ms, (ulong)bytes.Length);
                    ms.Write(bytes);
                    break;
            }
        }
        return ms.ToArray();
    }

    /// <summary>Reads a varint at <paramref name="offset"/>; null when the buffer ends inside it.</summary>
    public static (ulong Value, int Next)? ReadVarint(ReadOnlySpan<byte> buffer, int offset)
    {
        ulong value = 0;
        var shift = 0;
        while (offset < buffer.Length && shift < 64)
        {
            var b = buffer[offset++];
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return (value, offset);
            shift += 7;
        }
        return null;
    }

    /// <summary>Field number → last value (<see cref="ulong"/> or <see cref="byte"/>[]).</summary>
    public static Dictionary<int, object> Decode(ReadOnlySpan<byte> buffer)
    {
        var fields = new Dictionary<int, object>();
        var offset = 0;
        while (offset < buffer.Length)
        {
            var tag = ReadVarint(buffer, offset) ?? throw Broken();
            var wire = (int)(tag.Value & 7);
            var number = (int)(tag.Value >> 3);
            offset = tag.Next;
            switch (wire)
            {
                case 0:
                    var v = ReadVarint(buffer, offset) ?? throw Broken();
                    fields[number] = v.Value;
                    offset = v.Next;
                    break;
                case 2:
                    var size = ReadVarint(buffer, offset) ?? throw Broken();
                    if (size.Value > (ulong)(buffer.Length - size.Next)) throw Broken();
                    fields[number] = buffer.Slice(size.Next, (int)size.Value).ToArray();
                    offset = size.Next + (int)size.Value;
                    break;
                case 1: offset += 8; break;
                case 5: offset += 4; break;
                default: throw Broken();
            }
        }
        return fields;
    }

    private static TvException Broken() => new(TvErrorCode.RequestFailed, "The TV sent a broken message");

    public static byte[] Frame(params PField[] fields)
    {
        var body = Encode(fields);
        using var ms = new MemoryStream();
        WriteVarint(ms, (ulong)body.Length);
        ms.Write(body);
        return ms.ToArray();
    }

    public static ulong Int(this Dictionary<int, object> msg, int field) => msg.TryGetValue(field, out var v) && v is ulong u ? u : 0;
    public static byte[]? Bytes(this Dictionary<int, object> msg, int field) => msg.TryGetValue(field, out var v) ? v as byte[] : null;
    public static Dictionary<int, object> Sub(this Dictionary<int, object> msg, int field) => msg.Bytes(field) is { } b ? Decode(b) : [];
    public static string? Str(this Dictionary<int, object> msg, int field) => msg.Bytes(field) is { } b ? Encoding.UTF8.GetString(b) : null;
}

/// <summary>Splits a byte stream into length-prefixed protobuf messages.</summary>
public sealed class AtvFrameReader
{
    private byte[] _pending = [];

    /// <summary>Adds received bytes and returns every complete message.</summary>
    public List<Dictionary<int, object>> Push(ReadOnlySpan<byte> chunk)
    {
        var all = new byte[_pending.Length + chunk.Length];
        _pending.CopyTo(all, 0);
        chunk.CopyTo(all.AsSpan(_pending.Length));
        var messages = new List<Dictionary<int, object>>();
        var offset = 0;
        while (true)
        {
            var size = AtvProto.ReadVarint(all, offset);
            if (size is null || (ulong)(all.Length - size.Value.Next) < size.Value.Value) break;
            if (size.Value.Value > TvNet.MaxResponseBytes) throw new TvException(TvErrorCode.RequestFailed, "The TV sent a broken message");
            messages.Add(AtvProto.Decode(all.AsSpan(size.Value.Next, (int)size.Value.Value)));
            offset = size.Value.Next + (int)size.Value.Value;
        }
        _pending = all[offset..];
        return messages;
    }
}
