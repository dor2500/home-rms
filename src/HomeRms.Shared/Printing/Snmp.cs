using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HomeRms.Shared.Printing;

/// <summary>An SNMP value: an integer (INTEGER, Counter32, Gauge32, TimeTicks, Counter64), an octet string, an OID, or an exception marker.</summary>
public readonly record struct SnmpValue(byte Tag, long Number = 0, byte[]? Bytes = null, string? Oid = null)
{
    public const byte Integer = 0x02, OctetString = 0x04, Null = 0x05, ObjectId = 0x06, IpAddress = 0x40, Counter32 = 0x41, Gauge32 = 0x42,
        TimeTicks = 0x43, Counter64 = 0x46, NoSuchObject = 0x80, NoSuchInstance = 0x81, EndOfMibView = 0x82;

    public bool IsException => Tag is NoSuchObject or NoSuchInstance or EndOfMibView or Null;
    public bool IsNumber => Tag is Integer or Counter32 or Gauge32 or TimeTicks or Counter64;

    /// <summary>The octet string as text (UTF-8, falling back to Latin-1; trailing NULs dropped).</summary>
    public string Text
    {
        get
        {
            if (IsNumber) return Number.ToString(CultureInfo.InvariantCulture);
            if (Oid is not null) return Oid;
            if (Bytes is null) return "";
            var s = Encoding.UTF8.GetString(Bytes);
            if (s.Contains('�')) s = Encoding.Latin1.GetString(Bytes);
            return s.TrimEnd('\0').Trim();
        }
    }

    public static SnmpValue Int(long v) => new(Integer, v);
    public static SnmpValue Str(string s) => new(OctetString, 0, Encoding.UTF8.GetBytes(s));
}

/// <summary>Malformed BER / SNMP data.</summary>
public sealed class SnmpFormatException(string message) : Exception(message);

/// <summary>One decoded SNMP message.</summary>
public sealed record SnmpMessage(int Version, string Community, byte PduType, int RequestId, int ErrorStatus, int ErrorIndex, IReadOnlyList<(string Oid, SnmpValue Value)> Bindings);

/// <summary>
/// Minimal SNMP v1 / v2c BER codec: GetRequest and GetNextRequest are encoded (Home RMS never builds a SetRequest),
/// responses are decoded. Enough for the Printer-MIB (RFC 3805) and Host-Resources-MIB reads.
/// </summary>
public static class SnmpCodec
{
    public const byte GetRequest = 0xA0, GetNextRequest = 0xA1, GetResponse = 0xA2;

    /// <summary>A GET or GETNEXT request for these OIDs (values NULL).</summary>
    public static byte[] EncodeRequest(byte pduType, int version, string community, int requestId, IEnumerable<string> oids)
    {
        if (pduType is not (GetRequest or GetNextRequest)) throw new ArgumentException("Only GET and GETNEXT requests are built", nameof(pduType));
        var bindings = oids.Select(o => Tlv(0x30, [.. Tlv(SnmpValue.ObjectId, EncodeOid(o)), .. Tlv(SnmpValue.Null, [])])).SelectMany(b => b).ToArray();
        var pdu = Tlv(pduType, [.. Tlv(SnmpValue.Integer, EncodeInt(requestId)), .. Tlv(SnmpValue.Integer, EncodeInt(0)), .. Tlv(SnmpValue.Integer, EncodeInt(0)), .. Tlv(0x30, bindings)]);
        return Tlv(0x30, [.. Tlv(SnmpValue.Integer, EncodeInt(version)), .. Tlv(SnmpValue.OctetString, Encoding.ASCII.GetBytes(community)), .. pdu]);
    }

    /// <summary>Encodes a response (fake agents in tests).</summary>
    public static byte[] EncodeResponse(int version, string community, int requestId, IEnumerable<(string Oid, SnmpValue Value)> bindings, int errorStatus = 0, int errorIndex = 0)
    {
        var vb = bindings.Select(b => Tlv(0x30, [.. Tlv(SnmpValue.ObjectId, EncodeOid(b.Oid)), .. EncodeValue(b.Value)])).SelectMany(x => x).ToArray();
        var pdu = Tlv(GetResponse, [.. Tlv(SnmpValue.Integer, EncodeInt(requestId)), .. Tlv(SnmpValue.Integer, EncodeInt(errorStatus)), .. Tlv(SnmpValue.Integer, EncodeInt(errorIndex)), .. Tlv(0x30, vb)]);
        return Tlv(0x30, [.. Tlv(SnmpValue.Integer, EncodeInt(version)), .. Tlv(SnmpValue.OctetString, Encoding.ASCII.GetBytes(community)), .. pdu]);
    }

    private static byte[] EncodeValue(SnmpValue v) => v.Tag switch
    {
        SnmpValue.Integer or SnmpValue.Counter32 or SnmpValue.Gauge32 or SnmpValue.TimeTicks or SnmpValue.Counter64 => Tlv(v.Tag, EncodeInt(v.Number, unsigned: v.Tag != SnmpValue.Integer)),
        SnmpValue.ObjectId => Tlv(v.Tag, EncodeOid(v.Oid ?? "0.0")),
        _ => Tlv(v.Tag, v.Bytes ?? []),
    };

    public static SnmpMessage Decode(byte[] data)
    {
        var pos = 0;
        var outer = ReadTlv(data, ref pos, 0x30);
        var p = 0;
        var version = (int)ReadIntTlv(outer, ref p);
        var community = Encoding.ASCII.GetString(ReadTlv(outer, ref p, SnmpValue.OctetString));
        if (p >= outer.Length) throw new SnmpFormatException("SNMP PDU missing");
        var pduType = outer[p];
        var pdu = ReadTlv(outer, ref p, pduType);
        var q = 0;
        var requestId = (int)ReadIntTlv(pdu, ref q);
        var errorStatus = (int)ReadIntTlv(pdu, ref q);
        var errorIndex = (int)ReadIntTlv(pdu, ref q);
        var list = ReadTlv(pdu, ref q, 0x30);
        var bindings = new List<(string, SnmpValue)>();
        var r = 0;
        while (r < list.Length)
        {
            var vb = ReadTlv(list, ref r, 0x30);
            var s = 0;
            var oid = DecodeOid(ReadTlv(vb, ref s, SnmpValue.ObjectId));
            if (s >= vb.Length) throw new SnmpFormatException("SNMP value missing");
            var tag = vb[s];
            var content = ReadTlv(vb, ref s, tag);
            var value = tag switch
            {
                SnmpValue.Integer => new SnmpValue(tag, DecodeInt(content, signed: true)),
                SnmpValue.Counter32 or SnmpValue.Gauge32 or SnmpValue.TimeTicks or SnmpValue.Counter64 => new SnmpValue(tag, DecodeInt(content, signed: false)),
                SnmpValue.ObjectId => new SnmpValue(tag, 0, null, DecodeOid(content)),
                _ => new SnmpValue(tag, 0, content),
            };
            bindings.Add((oid, value));
        }
        return new SnmpMessage(version, community, pduType, requestId, errorStatus, errorIndex, bindings);
    }

    // ---------------- BER primitives ----------------

    public static byte[] Tlv(byte tag, byte[] content)
    {
        var len = content.Length;
        byte[] lenBytes = len < 0x80 ? [(byte)len]
            : len <= 0xFF ? [0x81, (byte)len]
            : len <= 0xFFFF ? [0x82, (byte)(len >> 8), (byte)len]
            : [0x83, (byte)(len >> 16), (byte)(len >> 8), (byte)len];
        return [tag, .. lenBytes, .. content];
    }

    public static byte[] EncodeInt(long v, bool unsigned = false)
    {
        var bytes = new List<byte>();
        if (unsigned && v < 0) v &= 0xFFFFFFFF;
        do
        {
            bytes.Insert(0, (byte)(v & 0xFF));
            v >>= 8;
        } while (v != 0 && v != -1);
        // keep the sign bit right: a positive number whose top bit is set needs a leading 0, a negative one a leading FF
        if (v == 0 && (bytes[0] & 0x80) != 0) bytes.Insert(0, 0);
        if (v == -1 && (bytes[0] & 0x80) == 0) bytes.Insert(0, 0xFF);
        return [.. bytes];
    }

    public static long DecodeInt(byte[] b, bool signed)
    {
        if (b.Length == 0 || b.Length > 9) throw new SnmpFormatException("Bad SNMP integer length");
        long v = signed && (b[0] & 0x80) != 0 ? -1 : 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }

    public static byte[] EncodeOid(string oid)
    {
        var parts = oid.Trim('.').Split('.').Select(s => ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new SnmpFormatException($"Bad OID {oid}")).ToArray();
        if (parts.Length < 2 || parts[0] > 2) throw new SnmpFormatException($"Bad OID {oid}");
        var outBytes = new List<byte>();
        void Sub(ulong n)
        {
            var stack = new Stack<byte>();
            stack.Push((byte)(n & 0x7F));
            n >>= 7;
            while (n > 0) { stack.Push((byte)(0x80 | (n & 0x7F))); n >>= 7; }
            outBytes.AddRange(stack);
        }
        Sub(parts[0] * 40 + parts[1]);
        foreach (var n in parts.Skip(2)) Sub(n);
        return [.. outBytes];
    }

    public static string DecodeOid(byte[] b)
    {
        if (b.Length == 0) throw new SnmpFormatException("Empty OID");
        var values = new List<ulong>();
        ulong cur = 0;
        foreach (var x in b)
        {
            cur = (cur << 7) | (ulong)(x & 0x7F);
            if ((x & 0x80) == 0) { values.Add(cur); cur = 0; }
        }
        if (values.Count == 0) throw new SnmpFormatException("Truncated OID");
        var first = values[0];
        var head = first < 80 ? new[] { first / 40, first % 40 } : [2UL, first - 80];
        return string.Join('.', head.Concat(values.Skip(1)));
    }

    private static long ReadIntTlv(byte[] d, ref int pos) => DecodeInt(ReadTlv(d, ref pos, SnmpValue.Integer), signed: true);

    private static byte[] ReadTlv(byte[] d, ref int pos, byte expectedTag)
    {
        if (pos + 2 > d.Length) throw new SnmpFormatException("SNMP data truncated");
        var tag = d[pos++];
        if (tag != expectedTag) throw new SnmpFormatException($"Expected tag 0x{expectedTag:X2}, got 0x{tag:X2}");
        int len = d[pos++];
        if ((len & 0x80) != 0)
        {
            var n = len & 0x7F;
            if (n is 0 or > 3 || pos + n > d.Length) throw new SnmpFormatException("Bad SNMP length");
            len = 0;
            for (var i = 0; i < n; i++) len = (len << 8) | d[pos++];
        }
        if (pos + len > d.Length) throw new SnmpFormatException("SNMP value truncated");
        var content = d.AsSpan(pos, len).ToArray();
        pos += len;
        return content;
    }

    /// <summary>True when <paramref name="oid"/> lies under <paramref name="prefix"/> ("1.3.6.1.2.1.43.11.1.1.6.1.1" under "…43.11.1.1.6").</summary>
    public static bool IsUnder(string oid, string prefix) => oid.StartsWith(prefix + ".", StringComparison.Ordinal);
}

/// <summary>
/// Read-only SNMP client over UDP (v2c by default, v1 on request): GET and a bounded GETNEXT walk. There is no SET.
/// </summary>
public sealed class SnmpClient(string host, string community = "public", int port = 161, int version = 1, TimeSpan? timeout = null, int retries = 1)
{
    private int _requestId = Random.Shared.Next(1, 1 << 20);
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(1.5);

    public async Task<SnmpMessage?> RequestAsync(byte pduType, IReadOnlyList<string> oids, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _requestId);
        var packet = SnmpCodec.EncodeRequest(pduType, version, community, id, oids);
        IPAddress? address = IPAddress.TryParse(host, out var ip) ? ip : (await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        if (address is null) return null;
        using var udp = new UdpClient(address.AddressFamily);
        var endpoint = new IPEndPoint(address, port);
        for (var attempt = 0; attempt <= retries; attempt++)
        {
            await udp.SendAsync(packet, endpoint, ct).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);
            try
            {
                while (true)
                {
                    var answer = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    if (!answer.RemoteEndPoint.Address.Equals(address)) continue;
                    SnmpMessage m;
                    try { m = SnmpCodec.Decode(answer.Buffer); } catch (SnmpFormatException) { continue; }
                    if (m.RequestId == id && m.PduType == SnmpCodec.GetResponse) return m;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // timed out: retry
            }
        }
        return null;
    }

    /// <summary>GET of several OIDs; missing ones are left out.</summary>
    public async Task<Dictionary<string, SnmpValue>> GetAsync(IReadOnlyList<string> oids, CancellationToken ct = default)
    {
        var result = new Dictionary<string, SnmpValue>(StringComparer.Ordinal);
        var m = await RequestAsync(SnmpCodec.GetRequest, oids, ct).ConfigureAwait(false);
        if (m is null) return result;
        if (m.ErrorStatus != 0 && oids.Count > 1)
        {
            // SNMPv1 fails the whole GET when one OID is missing: ask one at a time
            foreach (var oid in oids)
                foreach (var kv in await GetAsync([oid], ct).ConfigureAwait(false)) result[kv.Key] = kv.Value;
            return result;
        }
        foreach (var (oid, value) in m.Bindings)
            if (!value.IsException) result[oid] = value;
        return result;
    }

    /// <summary>GETNEXT walk of a subtree, at most <paramref name="max"/> values.</summary>
    public async Task<Dictionary<string, SnmpValue>> WalkAsync(string prefix, int max = 128, CancellationToken ct = default)
    {
        var result = new Dictionary<string, SnmpValue>(StringComparer.Ordinal);
        var current = prefix;
        for (var i = 0; i < max; i++)
        {
            var m = await RequestAsync(SnmpCodec.GetNextRequest, [current], ct).ConfigureAwait(false);
            if (m is null || m.ErrorStatus != 0 || m.Bindings.Count == 0) break;
            var (oid, value) = m.Bindings[0];
            if (value.IsException || !SnmpCodec.IsUnder(oid, prefix) || oid == current) break;
            result[oid] = value;
            current = oid;
        }
        return result;
    }
}

/// <summary>Printer-MIB (RFC 3805) and Host-Resources-MIB (RFC 2790) reading for printers without IPP.</summary>
public static class PrinterMib
{
    public const string SysDescr = "1.3.6.1.2.1.1.1.0";
    public const string SysName = "1.3.6.1.2.1.1.5.0";
    public const string HrDeviceDescr = "1.3.6.1.2.1.25.3.2.1.3.1";
    public const string HrDeviceStatus = "1.3.6.1.2.1.25.3.2.1.5.1";
    public const string HrPrinterStatus = "1.3.6.1.2.1.25.3.5.1.1.1";
    public const string HrPrinterDetectedErrorState = "1.3.6.1.2.1.25.3.5.1.2.1";
    public const string PrtMarkerLifeCount = "1.3.6.1.2.1.43.10.2.1.4.1.1";
    public const string PrtMarkerSupplies = "1.3.6.1.2.1.43.11.1.1";
    public const string PrtSuppliesType = PrtMarkerSupplies + ".5";
    public const string PrtSuppliesDescription = PrtMarkerSupplies + ".6";
    public const string PrtSuppliesMaxCapacity = PrtMarkerSupplies + ".8";
    public const string PrtSuppliesLevel = PrtMarkerSupplies + ".9";
    public const string PrtSuppliesColorantIndex = PrtMarkerSupplies + ".3";
    public const string PrtMarkerColorantValue = "1.3.6.1.2.1.43.12.1.1.4";
    public const string PrtInput = "1.3.6.1.2.1.43.8.2.1";
    public const string PrtInputMaxCapacity = PrtInput + ".9";
    public const string PrtInputCurrentLevel = PrtInput + ".10";
    public const string PrtInputMediaName = PrtInput + ".12";
    public const string PrtInputName = PrtInput + ".13";
    public const string PrtAlertDescription = "1.3.6.1.2.1.43.18.1.1.8";

    public static readonly IReadOnlyList<string> Scalars = [SysDescr, SysName, HrDeviceDescr, HrDeviceStatus, HrPrinterStatus, HrPrinterDetectedErrorState, PrtMarkerLifeCount];
    public static readonly IReadOnlyList<string> Tables = [PrtSuppliesType, PrtSuppliesDescription, PrtSuppliesMaxCapacity, PrtSuppliesLevel, PrtSuppliesColorantIndex,
        PrtMarkerColorantValue, PrtInputMaxCapacity, PrtInputCurrentLevel, PrtInputMediaName, PrtInputName, PrtAlertDescription];

    /// <summary>hrPrinterDetectedErrorState bits (bit 0 = most significant bit of the first byte) → IPP-style reason keywords.</summary>
    private static readonly string[] ErrorBits =
    [
        "media-low-warning", "media-empty-error", "toner-low-warning", "toner-empty-error", "door-open-error", "media-jam-error",
        "offline-error", "service-requested-error", "input-tray-missing-error", "output-tray-missing-error", "marker-supply-missing-error",
        "output-area-almost-full-warning", "output-area-full-error", "media-empty-error", "service-requested-warning",
    ];

    /// <summary>prtMarkerSuppliesTypeTC values (RFC 3805) → IPP marker-types keywords.</summary>
    public static string SupplyType(long t) => t switch
    {
        3 => "toner", 4 => "waste-toner", 5 => "ink", 6 => "ink-cartridge", 7 => "ink-ribbon", 8 => "waste-ink",
        9 => "opc", 10 => "developer", 15 => "fuser", 20 => "transfer-unit", 21 => "toner-cartridge", 22 => "fuser-oil", _ => "other",
    };

    /// <summary>Reads a set of Printer-MIB values (GETs and walks merged) into a printer status.</summary>
    public static PrinterStatus Parse(IReadOnlyDictionary<string, SnmpValue> v)
    {
        SnmpValue? Get(string oid) => v.TryGetValue(oid, out var x) ? x : null;
        IEnumerable<(string Index, SnmpValue Value)> Column(string prefix) =>
            v.Where(kv => SnmpCodec.IsUnder(kv.Key, prefix)).Select(kv => (kv.Key[(prefix.Length + 1)..], kv.Value)).OrderBy(x => x.Item1, OidIndexComparer.Instance);

        var hrStatus = Get(HrPrinterStatus)?.Number;
        var deviceStatus = Get(HrDeviceStatus)?.Number;
        var state = hrStatus switch
        {
            3 => PrinterState.Idle,
            4 => PrinterState.Printing,
            5 => PrinterState.WarmingUp,
            _ => deviceStatus switch { 2 or 3 => PrinterState.Idle, 5 => PrinterState.Stopped, _ => PrinterState.Unknown },
        };
        if (deviceStatus == 5 && state == PrinterState.Idle) state = PrinterState.Stopped;

        var reasons = new List<string>();
        if (Get(HrPrinterDetectedErrorState)?.Bytes is { } bits)
            for (var i = 0; i < Math.Min(bits.Length * 8, ErrorBits.Length); i++)
                if ((bits[i / 8] & (0x80 >> (i % 8))) != 0) reasons.Add(ErrorBits[i]);
        if (deviceStatus == 3 && reasons.Count == 0) reasons.Add("other-warning");

        // Colorants per (device, colorant index)
        var colorants = Column(PrtMarkerColorantValue).ToDictionary(c => c.Index, c => c.Value.Text, StringComparer.Ordinal);
        var maxes = Column(PrtSuppliesMaxCapacity).ToDictionary(c => c.Index, c => c.Value.Number, StringComparer.Ordinal);
        var levels = Column(PrtSuppliesLevel).ToDictionary(c => c.Index, c => c.Value.Number, StringComparer.Ordinal);
        var typesByIndex = Column(PrtSuppliesType).ToDictionary(c => c.Index, c => c.Value.Number, StringComparer.Ordinal);
        var colorIdx = Column(PrtSuppliesColorantIndex).ToDictionary(c => c.Index, c => c.Value.Number, StringComparer.Ordinal);
        var supplies = new List<PrinterSupply>();
        foreach (var (index, desc) in Column(PrtSuppliesDescription))
        {
            var level = levels.TryGetValue(index, out var l) ? l : -2;
            var max = maxes.TryGetValue(index, out var m) ? m : -2;
            var percent = level switch
            {
                -3 => -3,
                < 0 => -2,
                _ when max > 0 => (int)Math.Clamp(Math.Round(level * 100.0 / max), 0, 100),
                _ when max == -1 || max == -2 => level <= 100 ? (int)level : -2, // some printers report the level in percent with an unknown capacity
                _ => -2,
            };
            string? color = null;
            if (colorIdx.TryGetValue(index, out var ci) && ci > 0)
            {
                var device = index.Split('.')[0];
                if (colorants.TryGetValue($"{device}.{ci}", out var cname)) color = PrinterColors.FromName(cname);
            }
            var type = typesByIndex.TryGetValue(index, out var t) ? SupplyType(t) : "other";
            supplies.Add(new PrinterSupply(desc.Text.Length > 0 ? desc.Text : type, color, type, percent));
        }

        var trays = new List<PrinterTray>();
        var inMax = Column(PrtInputMaxCapacity).ToDictionary(c => c.Index, c => c.Value.Number, StringComparer.Ordinal);
        var inLevel = Column(PrtInputCurrentLevel).ToDictionary(c => c.Index, c => c.Value.Number, StringComparer.Ordinal);
        var inMedia = Column(PrtInputMediaName).ToDictionary(c => c.Index, c => c.Value.Text, StringComparer.Ordinal);
        foreach (var (index, name) in Column(PrtInputName))
            trays.Add(new PrinterTray(name.Text.Length > 0 ? name.Text : "Tray " + index.Split('.').Last(), inMedia.GetValueOrDefault(index) is { Length: > 0 } mn ? mn : null,
                (int)inLevel.GetValueOrDefault(index, -2), (int)inMax.GetValueOrDefault(index, -2)));

        var alerts = Column(PrtAlertDescription).Select(a => a.Value.Text).Where(t => t.Length > 0).Distinct().ToList();
        var model = Get(HrDeviceDescr)?.Text is { Length: > 0 } d ? d : Get(SysDescr)?.Text;
        long? pages = Get(PrtMarkerLifeCount) is { IsNumber: true } lc ? lc.Number : null;
        return new PrinterStatus
        {
            Source = PrinterStatusSource.Snmp,
            State = state,
            Reasons = PrinterReasons.Parse(reasons),
            MakeAndModel = model,
            Name = Get(SysName)?.Text is { Length: > 0 } n ? n : null,
            Supplies = supplies,
            Trays = trays,
            PageCount = pages,
            Alerts = alerts,
        };
    }

    /// <summary>Reads the printer over SNMP (GET of the scalars plus bounded walks of the tables). Null when it does not answer.</summary>
    public static async Task<PrinterStatus?> ReadAsync(string host, string community = "public", int port = 161, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        foreach (var version in new[] { 1, 0 }) // v2c, then v1
        {
            var client = new SnmpClient(host, community, port, version, timeout);
            var values = await client.GetAsync(Scalars, ct).ConfigureAwait(false);
            if (values.Count == 0) continue;
            foreach (var table in Tables)
                foreach (var kv in await client.WalkAsync(table, 64, ct).ConfigureAwait(false)) values[kv.Key] = kv.Value;
            return Parse(values);
        }
        return null;
    }

    /// <summary>Orders "1.10" after "1.9".</summary>
    private sealed class OidIndexComparer : IComparer<string>
    {
        public static readonly OidIndexComparer Instance = new();
        public int Compare(string? x, string? y)
        {
            var a = (x ?? "").Split('.');
            var b = (y ?? "").Split('.');
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                var c = long.TryParse(a[i], out var na) && long.TryParse(b[i], out var nb) ? na.CompareTo(nb) : string.CompareOrdinal(a[i], b[i]);
                if (c != 0) return c;
            }
            return a.Length.CompareTo(b.Length);
        }
    }
}
