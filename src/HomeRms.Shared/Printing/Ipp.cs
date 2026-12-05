using System.Buffers.Binary;
using System.Text;

namespace HomeRms.Shared.Printing;

/// <summary>IPP value tags (RFC 8010 §3.5) used by the minimal encoder / decoder.</summary>
public static class IppTag
{
    // Delimiters
    public const byte OperationGroup = 0x01;
    public const byte JobGroup = 0x02;
    public const byte EndOfAttributes = 0x03;
    public const byte PrinterGroup = 0x04;
    public const byte UnsupportedGroup = 0x05;

    // Out-of-band
    public const byte Unsupported = 0x10;
    public const byte Unknown = 0x12;
    public const byte NoValue = 0x13;

    // Integers
    public const byte Integer = 0x21;
    public const byte Boolean = 0x22;
    public const byte Enum = 0x23;

    // Octet strings
    public const byte OctetString = 0x30;
    public const byte DateTime = 0x31;
    public const byte Resolution = 0x32;
    public const byte RangeOfInteger = 0x33;
    public const byte BeginCollection = 0x34;
    public const byte TextWithLanguage = 0x35;
    public const byte NameWithLanguage = 0x36;
    public const byte EndCollection = 0x37;

    // Character strings
    public const byte Text = 0x41;
    public const byte Name = 0x42;
    public const byte Keyword = 0x44;
    public const byte Uri = 0x45;
    public const byte UriScheme = 0x46;
    public const byte Charset = 0x47;
    public const byte NaturalLanguage = 0x48;
    public const byte MimeMediaType = 0x49;
    public const byte MemberAttrName = 0x4A;

    public static bool IsDelimiter(byte tag) => tag < 0x10;
}

/// <summary>IPP operation ids (RFC 8011 §5.4.15) used by Home RMS.</summary>
public static class IppOperation
{
    public const short PrintJob = 0x0002;
    public const short ValidateJob = 0x0004;
    public const short CancelJob = 0x0008;
    public const short GetJobAttributes = 0x0009;
    public const short GetJobs = 0x000A;
    public const short GetPrinterAttributes = 0x000B;
}

/// <summary>IPP status codes (RFC 8011 §B) the client reports in plain language.</summary>
public static class IppStatus
{
    public const short Ok = 0x0000;
    public const short OkIgnoredOrSubstituted = 0x0001;
    public const short BadRequest = 0x0400;
    public const short Forbidden = 0x0401;
    public const short NotAuthenticated = 0x0402;
    public const short NotAuthorized = 0x0403;
    public const short NotPossible = 0x0404;
    public const short NotFound = 0x0406;
    public const short DocumentFormatNotSupported = 0x040A;
    public const short AttributesOrValuesNotSupported = 0x040B;
    public const short ServerErrorBusy = 0x0507;
    public const short NotAcceptingJobs = 0x0506;

    public static bool IsSuccess(short code) => code is >= 0 and <= 0x00FF;
}

/// <summary>A rangeOfInteger value ("copies-supported": 1–99).</summary>
public readonly record struct IppRange(int Lower, int Upper);

/// <summary>A resolution value (cross-feed × feed, units 3 = dots per inch, 4 = dots per cm).</summary>
public readonly record struct IppResolution(int CrossFeed, int Feed, byte Units)
{
    public int Dpi => Units == 4 ? (int)Math.Round(CrossFeed * 2.54) : CrossFeed;
}

/// <summary>One value of an attribute; <see cref="Value"/> is int, bool, string, byte[], IppRange, IppResolution or IppCollection (null for out-of-band).</summary>
public readonly record struct IppValue(byte Tag, object? Value)
{
    public static IppValue Int(int v) => new(IppTag.Integer, v);
    public static IppValue Enum(int v) => new(IppTag.Enum, v);
    public static IppValue Bool(bool v) => new(IppTag.Boolean, v);
    public static IppValue Keyword(string v) => new(IppTag.Keyword, v);
    public static IppValue Name(string v) => new(IppTag.Name, v);
    public static IppValue Text(string v) => new(IppTag.Text, v);
    public static IppValue Uri(string v) => new(IppTag.Uri, v);
    public static IppValue Mime(string v) => new(IppTag.MimeMediaType, v);
    public static IppValue Collection(IppCollection c) => new(IppTag.BeginCollection, c);

    public int? AsInt => Value is int i ? i : null;
    public string? AsString => Value switch { string s => s, byte[] b => Encoding.UTF8.GetString(b), _ => null };
}

/// <summary>An attribute: a name and one or more values (RFC 8010 "additional values").</summary>
public sealed class IppAttribute(string name, IEnumerable<IppValue> values)
{
    public string Name { get; } = name;
    public List<IppValue> Values { get; } = [.. values];

    public IppAttribute(string name, params IppValue[] values) : this(name, (IEnumerable<IppValue>)values) { }

    public IEnumerable<string> Strings => Values.Select(v => v.AsString).OfType<string>();
    public IEnumerable<int> Ints => Values.Select(v => v.AsInt).OfType<int>();
    public override string ToString() => $"{Name} = {string.Join(", ", Values.Select(v => v.Value))}";
}

/// <summary>A collection value ("media-col"): member attributes, possibly nested.</summary>
public sealed class IppCollection
{
    public List<IppAttribute> Members { get; } = [];
    public IppAttribute? this[string name] => Members.FirstOrDefault(m => m.Name == name);
}

/// <summary>An attribute group (operation, job, printer, unsupported).</summary>
public sealed class IppGroup(byte tag)
{
    public byte Tag { get; } = tag;
    public List<IppAttribute> Attributes { get; } = [];
    public IppAttribute? this[string name] => Attributes.FirstOrDefault(a => a.Name == name);

    public IppGroup Add(string name, params IppValue[] values)
    {
        Attributes.Add(new IppAttribute(name, values));
        return this;
    }
}

/// <summary>Malformed IPP data.</summary>
public sealed class IppFormatException(string message) : Exception(message);

/// <summary>
/// An IPP request or response (RFC 8010): version, operation id / status code, request id, attribute groups and the
/// document data that follows the end-of-attributes tag. <see cref="Encode"/> and <see cref="Decode"/> are exact
/// inverses for every value type Home RMS reads or writes (collections included).
/// </summary>
public sealed class IppMessage
{
    /// <summary>Major / minor version: 1.1 is understood by every IPP printer (IPP Everywhere printers also take 2.0).</summary>
    public byte Major { get; set; } = 1;
    public byte Minor { get; set; } = 1;
    /// <summary>The operation id in a request, the status code in a response.</summary>
    public short Code { get; set; }
    public int RequestId { get; set; } = 1;
    public List<IppGroup> Groups { get; } = [];
    public byte[] Data { get; set; } = [];

    public IppGroup Operation => Group(IppTag.OperationGroup);

    /// <summary>The first group with this tag (created at the end when missing).</summary>
    public IppGroup Group(byte tag)
    {
        var g = Groups.FirstOrDefault(x => x.Tag == tag);
        if (g is null) Groups.Add(g = new IppGroup(tag));
        return g;
    }

    /// <summary>All groups with this tag (Get-Jobs answers one job group per job).</summary>
    public IEnumerable<IppGroup> GroupsOf(byte tag) => Groups.Where(g => g.Tag == tag);

    /// <summary>First attribute of that name in any group.</summary>
    public IppAttribute? Find(string name) => Groups.SelectMany(g => g.Attributes).FirstOrDefault(a => a.Name == name);

    /// <summary>A request with the attributes every operation starts with (charset, language, printer-uri, user).</summary>
    public static IppMessage Request(short operation, string printerUri, string? userName, int requestId = 1)
    {
        var m = new IppMessage { Code = operation, RequestId = requestId };
        var op = m.Operation;
        op.Add("attributes-charset", new IppValue(IppTag.Charset, "utf-8"));
        op.Add("attributes-natural-language", new IppValue(IppTag.NaturalLanguage, "en"));
        op.Add("printer-uri", IppValue.Uri(printerUri));
        if (!string.IsNullOrEmpty(userName)) op.Add("requesting-user-name", IppValue.Name(userName));
        return m;
    }

    // ================= Encoding =================

    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(Major);
        ms.WriteByte(Minor);
        WriteU16(ms, (ushort)Code);
        WriteI32(ms, RequestId);
        foreach (var g in Groups)
        {
            ms.WriteByte(g.Tag);
            foreach (var a in g.Attributes) WriteAttribute(ms, a.Name, a.Values);
        }
        ms.WriteByte(IppTag.EndOfAttributes);
        ms.Write(Data);
        return ms.ToArray();
    }

    private static void WriteAttribute(Stream s, string name, IReadOnlyList<IppValue> values)
    {
        if (values.Count == 0) values = [new IppValue(IppTag.NoValue, null)];
        for (var i = 0; i < values.Count; i++) WriteValue(s, i == 0 ? name : "", values[i]);
    }

    private static void WriteValue(Stream s, string name, IppValue v)
    {
        if (v.Value is IppCollection c)
        {
            WriteRaw(s, IppTag.BeginCollection, name, []);
            foreach (var member in c.Members)
            {
                WriteRaw(s, IppTag.MemberAttrName, "", Encoding.UTF8.GetBytes(member.Name));
                for (var i = 0; i < member.Values.Count; i++) WriteValue(s, "", member.Values[i]);
            }
            WriteRaw(s, IppTag.EndCollection, "", []);
            return;
        }
        WriteRaw(s, v.Tag, name, v.Tag is IppTag.TextWithLanguage or IppTag.NameWithLanguage && v.Value is string t ? WithLanguage("en", t) : ValueBytes(v));
    }

    /// <summary>textWithLanguage / nameWithLanguage: a 2-byte length + language, then a 2-byte length + the text.</summary>
    private static byte[] WithLanguage(string language, string text)
    {
        var l = Encoding.ASCII.GetBytes(language);
        var t = Encoding.UTF8.GetBytes(text);
        var b = new byte[4 + l.Length + t.Length];
        BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)l.Length);
        l.CopyTo(b, 2);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2 + l.Length), (ushort)t.Length);
        t.CopyTo(b, 4 + l.Length);
        return b;
    }

    private static byte[] ValueBytes(IppValue v)
    {
        switch (v.Value)
        {
            case null: return [];
            case int i:
                var b4 = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(b4, i);
                return b4;
            case bool b: return [(byte)(b ? 1 : 0)];
            case string str: return Encoding.UTF8.GetBytes(str);
            case byte[] raw: return raw;
            case IppRange r:
                var b8 = new byte[8];
                BinaryPrimitives.WriteInt32BigEndian(b8, r.Lower);
                BinaryPrimitives.WriteInt32BigEndian(b8.AsSpan(4), r.Upper);
                return b8;
            case IppResolution res:
                var b9 = new byte[9];
                BinaryPrimitives.WriteInt32BigEndian(b9, res.CrossFeed);
                BinaryPrimitives.WriteInt32BigEndian(b9.AsSpan(4), res.Feed);
                b9[8] = res.Units;
                return b9;
            default: throw new IppFormatException($"Unsupported IPP value type {v.Value.GetType().Name}");
        }
    }

    private static void WriteRaw(Stream s, byte tag, string name, byte[] value)
    {
        var n = Encoding.UTF8.GetBytes(name);
        if (n.Length > ushort.MaxValue || value.Length > ushort.MaxValue) throw new IppFormatException("IPP attribute too long");
        s.WriteByte(tag);
        WriteU16(s, (ushort)n.Length);
        s.Write(n);
        WriteU16(s, (ushort)value.Length);
        s.Write(value);
    }

    private static void WriteU16(Stream s, ushort v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
    private static void WriteI32(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }

    // ================= Decoding =================

    /// <summary>Parses an IPP message; throws <see cref="IppFormatException"/> on truncated or malformed data.</summary>
    public static IppMessage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 9) throw new IppFormatException("IPP message too short");
        var m = new IppMessage
        {
            Major = data[0],
            Minor = data[1],
            Code = BinaryPrimitives.ReadInt16BigEndian(data[2..]),
            RequestId = BinaryPrimitives.ReadInt32BigEndian(data[4..]),
        };
        var pos = 8;
        IppGroup? group = null;
        IppAttribute? last = null;
        // Collections being read: the collection and the member whose values are being added
        var stack = new Stack<(IppCollection Coll, IppAttribute? Member, IppAttribute Owner)>();
        while (true)
        {
            if (pos >= data.Length) throw new IppFormatException("IPP message ends before end-of-attributes");
            var tag = data[pos++];
            if (tag == IppTag.EndOfAttributes)
            {
                if (stack.Count > 0) throw new IppFormatException("IPP collection not closed");
                m.Data = data[pos..].ToArray();
                return m;
            }
            if (IppTag.IsDelimiter(tag))
            {
                if (stack.Count > 0) throw new IppFormatException("IPP group inside a collection");
                group = new IppGroup(tag);
                m.Groups.Add(group);
                last = null;
                continue;
            }
            if (group is null) throw new IppFormatException("IPP attribute outside a group");
            var name = ReadString(data, ref pos);
            var value = ReadBlock(data, ref pos);

            if (stack.Count > 0)
            {
                var (coll, member, owner) = stack.Peek();
                if (tag == IppTag.EndCollection)
                {
                    stack.Pop();
                    continue;
                }
                if (tag == IppTag.MemberAttrName)
                {
                    var mem = new IppAttribute(Encoding.UTF8.GetString(value));
                    coll.Members.Add(mem);
                    stack.Pop();
                    stack.Push((coll, mem, owner));
                    continue;
                }
                if (member is null) throw new IppFormatException("IPP collection value without a member name");
                if (tag == IppTag.BeginCollection)
                {
                    var nested = new IppCollection();
                    member.Values.Add(IppValue.Collection(nested));
                    stack.Push((nested, null, member));
                    continue;
                }
                member.Values.Add(ParseValue(tag, value));
                continue;
            }

            if (tag == IppTag.EndCollection || tag == IppTag.MemberAttrName) throw new IppFormatException("IPP collection member outside a collection");
            IppAttribute target;
            if (name.Length == 0)
            {
                target = last ?? throw new IppFormatException("IPP additional value without an attribute");
            }
            else
            {
                target = new IppAttribute(name);
                group.Attributes.Add(target);
                last = target;
            }
            if (tag == IppTag.BeginCollection)
            {
                var coll = new IppCollection();
                target.Values.Add(IppValue.Collection(coll));
                stack.Push((coll, null, target));
                continue;
            }
            target.Values.Add(ParseValue(tag, value));
        }
    }

    private static IppValue ParseValue(byte tag, byte[] v) => tag switch
    {
        IppTag.Integer or IppTag.Enum => v.Length == 4 ? new IppValue(tag, BinaryPrimitives.ReadInt32BigEndian(v)) : throw new IppFormatException("IPP integer must be 4 bytes"),
        IppTag.Boolean => v.Length == 1 ? new IppValue(tag, v[0] != 0) : throw new IppFormatException("IPP boolean must be 1 byte"),
        IppTag.RangeOfInteger => v.Length == 8
            ? new IppValue(tag, new IppRange(BinaryPrimitives.ReadInt32BigEndian(v), BinaryPrimitives.ReadInt32BigEndian(v.AsSpan(4))))
            : throw new IppFormatException("IPP range must be 8 bytes"),
        IppTag.Resolution => v.Length == 9
            ? new IppValue(tag, new IppResolution(BinaryPrimitives.ReadInt32BigEndian(v), BinaryPrimitives.ReadInt32BigEndian(v.AsSpan(4)), v[8]))
            : throw new IppFormatException("IPP resolution must be 9 bytes"),
        IppTag.Unsupported or IppTag.Unknown or IppTag.NoValue => new IppValue(tag, null),
        IppTag.TextWithLanguage or IppTag.NameWithLanguage => new IppValue(tag, ReadWithLanguage(v)),
        IppTag.OctetString or IppTag.DateTime => new IppValue(tag, v),
        >= 0x40 and <= 0x5F => new IppValue(tag, Encoding.UTF8.GetString(v)),
        _ => new IppValue(tag, v),
    };

    /// <summary>textWithLanguage: a 2-byte length + language, then a 2-byte length + the text.</summary>
    private static string ReadWithLanguage(byte[] v)
    {
        if (v.Length < 4) return Encoding.UTF8.GetString(v);
        var langLen = BinaryPrimitives.ReadUInt16BigEndian(v);
        var at = 2 + langLen;
        if (at + 2 > v.Length) return "";
        var textLen = BinaryPrimitives.ReadUInt16BigEndian(v.AsSpan(at));
        return at + 2 + textLen <= v.Length ? Encoding.UTF8.GetString(v, at + 2, textLen) : "";
    }

    private static string ReadString(ReadOnlySpan<byte> d, ref int pos) => Encoding.UTF8.GetString(ReadBlock(d, ref pos));

    private static byte[] ReadBlock(ReadOnlySpan<byte> d, ref int pos)
    {
        if (pos + 2 > d.Length) throw new IppFormatException("IPP length truncated");
        var len = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
        pos += 2;
        if (pos + len > d.Length) throw new IppFormatException("IPP value truncated");
        var block = d.Slice(pos, len).ToArray();
        pos += len;
        return block;
    }
}
