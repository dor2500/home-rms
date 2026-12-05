using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HomeRms.Shared.Devices;
using HomeRms.Shared.Printing;

/// <summary>
/// Printers and quick commands (HomeRms.Shared/Printing, Devices/QuickCommands): the IPP codec (round trip, marker /
/// tray / job parsing), the SNMP BER codec and Printer-MIB parsing, a local fake IPP printer (Get-Printer-Attributes,
/// Print-Job, Get-Jobs, Cancel-Job, "cancel my jobs" leaving other users' jobs alone), a fake SNMP agent, the test page
/// and raster encoders, the print planner, printer alerts, quick request building (Home Assistant, Pi-hole, Proxmox,
/// Shelly, Tasmota, ESPHome, custom), confirmation flags on destructive presets, and secret storage.
/// Nothing here touches a real device.
/// </summary>
internal static class PrinterChecks
{
    public static void Run(Action<bool, string> check)
    {
        IppCodec(check);
        SnmpCodecChecks(check);
        Documents(check);
        Alerts(check);
        QuickRequestChecks(check);
        PresetChecks(check);
        SecretChecks(check);
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        await FakeIppPrinter(check);
        await FakeSnmpAgent(check);
        await QuickRunnerFakes(check);
    }

    // ==================== IPP ====================

    private static IppMessage SampleAttributes()
    {
        var m = new IppMessage { Code = IppStatus.Ok, RequestId = 7 };
        m.Group(IppTag.OperationGroup).Add("attributes-charset", new IppValue(IppTag.Charset, "utf-8"))
            .Add("attributes-natural-language", new IppValue(IppTag.NaturalLanguage, "en"));
        var size = new IppCollection();
        size.Members.Add(new IppAttribute("x-dimension", IppValue.Int(21000)));
        size.Members.Add(new IppAttribute("y-dimension", IppValue.Int(29700)));
        var col = new IppCollection();
        col.Members.Add(new IppAttribute("media-size", IppValue.Collection(size)));
        col.Members.Add(new IppAttribute("media-source", IppValue.Keyword("main")));
        m.Group(IppTag.PrinterGroup)
            .Add("printer-state", IppValue.Enum(3))
            .Add("printer-state-reasons", IppValue.Keyword("media-empty-warning"), IppValue.Keyword("toner-low-report"))
            .Add("printer-make-and-model", IppValue.Text("Fake ColorJet 3000"))
            .Add("printer-info", new IppValue(IppTag.TextWithLanguage, "Office ColorJet"))
            .Add("marker-names", IppValue.Name("Cyan ink"), IppValue.Name("Magenta ink"), IppValue.Name("Yellow ink"), IppValue.Name("Black ink"), IppValue.Name("Waste ink"))
            .Add("marker-colors", IppValue.Name("#00FFFF"), IppValue.Name("#FF00FF"), IppValue.Name("#FFFF00"), IppValue.Name("#000000"), IppValue.Name("none"))
            .Add("marker-types", IppValue.Keyword("ink-cartridge"), IppValue.Keyword("ink-cartridge"), IppValue.Keyword("ink-cartridge"), IppValue.Keyword("ink-cartridge"), IppValue.Keyword("waste-ink"))
            .Add("marker-levels", IppValue.Int(80), IppValue.Int(12), IppValue.Int(0), IppValue.Int(-3), IppValue.Int(95))
            .Add("marker-low-levels", IppValue.Int(10), IppValue.Int(10), IppValue.Int(10), IppValue.Int(10), IppValue.Int(0))
            .Add("printer-input-tray", new IppValue(IppTag.OctetString, @"type=sheetFeedAutoRemovableTray;mediafeed=116929;mediaxfeed=82677;maxcapacity=250;level=40;status=0;name=Tray\ 1\;A;"))
            .Add("media-col-ready", IppValue.Collection(col))
            .Add("media-ready", IppValue.Keyword("iso_a4_210x297mm"))
            .Add("media-default", IppValue.Keyword("iso_a4_210x297mm"))
            .Add("queued-job-count", IppValue.Int(2))
            .Add("printer-impressions-completed", IppValue.Int(12345))
            .Add("printer-uri-supported", IppValue.Uri("ipp://printer.local/ipp/print"), IppValue.Uri("ipps://printer.local/ipp/print"))
            .Add("document-format-supported", IppValue.Mime("application/pdf"), IppValue.Mime("image/jpeg"), IppValue.Mime("image/pwg-raster"))
            .Add("color-supported", IppValue.Bool(true))
            .Add("sides-supported", IppValue.Keyword("one-sided"), IppValue.Keyword("two-sided-long-edge"), IppValue.Keyword("two-sided-short-edge"))
            .Add("copies-supported", new IppValue(IppTag.RangeOfInteger, new IppRange(1, 99)))
            .Add("pwg-raster-document-resolution-supported", new IppValue(IppTag.Resolution, new IppResolution(300, 300, 3)), new IppValue(IppTag.Resolution, new IppResolution(600, 600, 3)));
        return m;
    }

    private static void IppCodec(Action<bool, string> check)
    {
        var req = IppRequests.GetPrinterAttributes("ipp://printer.local/ipp/print", "alice");
        var bytes = req.Encode();
        check(bytes[0] == 1 && bytes[1] == 1 && BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(2)) == IppOperation.GetPrinterAttributes && bytes[8] == IppTag.OperationGroup,
            "ipp: Get-Printer-Attributes header (version 1.1, operation 0x000B, operation group first)");
        var back = IppMessage.Decode(bytes);
        var op = back.Group(IppTag.OperationGroup);
        check(op.Attributes.Select(a => a.Name).Take(3).SequenceEqual(["attributes-charset", "attributes-natural-language", "printer-uri"]),
            "ipp: charset, natural-language, printer-uri come first (RFC 8011 order)");
        check(op["requesting-user-name"]?.Strings.Single() == "alice"
              && op["requested-attributes"]?.Strings.Contains("marker-levels") == true
              && op["requested-attributes"]?.Strings.Contains("printer-input-tray") == true
              && op["requested-attributes"]?.Strings.Contains("document-format-supported") == true,
            "ipp: request asks for markers, trays and formats by name");

        var sample = SampleAttributes();
        var round = IppMessage.Decode(sample.Encode());
        check(round.Code == IppStatus.Ok && round.RequestId == 7 && round.Encode().SequenceEqual(sample.Encode()), "ipp: response round trip is byte-identical");
        var col = round.Find("media-col-ready")?.Values.Single().Value as IppCollection;
        check(col?["media-size"]?.Values.Single().Value is IppCollection size && size["x-dimension"]?.Ints.Single() == 21000, "ipp: nested collections decode");
        check(round.Find("printer-info")?.Strings.Single() == "Office ColorJet", "ipp: textWithLanguage decodes to its text");

        var s = IppRequests.ParseStatus(round);
        check(s.State == PrinterState.Idle && s.MakeAndModel == "Fake ColorJet 3000" && s.Name == "Office ColorJet", "ipp parse: state, model, name");
        check(s.Supplies.Count == 5 && s.Supplies[0].Color == "#00FFFF" && s.Supplies[0].Percent == 80 && s.Supplies[0].Condition == SupplyCondition.Ok,
            "ipp parse: cyan at 80 % with its colour");
        check(s.Supplies[1].Condition == SupplyCondition.Low && s.Supplies[1].LowLevel == PrinterSupply.DefaultLowLevel,
            "ipp parse: magenta at 12 % is low (printer's 10 % raised to the 15 % floor)");
        check(s.Supplies[2].Condition == SupplyCondition.Empty, "ipp parse: yellow at 0 % is empty");
        check(s.Supplies[3].Condition == SupplyCondition.Ok && !s.Supplies[3].HasPercent && s.Supplies[3].LevelText == "Some left", "ipp parse: -3 = some remaining (OK, no gauge number)");
        check(s.Supplies[4].IsWaste && s.Supplies[4].Condition == SupplyCondition.Ok, "ipp parse: a waste box is never 'low'");
        check(new PrinterSupply("x", null, "toner", -2).Condition == SupplyCondition.Unknown && new PrinterSupply("x", null, "toner", -2).LevelText == "Unknown",
            "supply: -2 = unknown");
        check(s.Trays.Count == 1 && s.Trays[0].Name == "Tray 1;A" && s.Trays[0].Level == 40 && s.Trays[0].MaxCapacity == 250 && s.Trays[0].Media is not null,
            "ipp parse: printer-input-tray (escaped name, level / capacity, paper size from mediafeed)");
        check(s.QueuedJobs == 2 && s.PageCount == 12345 && s.ColorSupported && s.SupportsDuplex && s.MaxCopies == 99, "ipp parse: queue, page count, colour, duplex, copies");
        check(s.DocumentFormats.Contains("image/pwg-raster") && s.PwgResolutions.SequenceEqual([300, 600]) && s.PrinterUris.Count == 2, "ipp parse: formats, raster resolutions, URIs");
        check(s.Reasons.Any(r => r.Base == "media-empty" && r.Severity == ReasonSeverity.Warning) && s.Reasons.Any(r => r.Severity == ReasonSeverity.Info),
            "ipp parse: state reasons with severity suffixes");
        check(PrinterReasons.Describe("media-jam-error") == "Paper jam" && PrinterReasons.SeverityOf("media-jam") == ReasonSeverity.Error, "reasons: plain text and severity without suffix");

        var noTray = SampleAttributes();
        noTray.Group(IppTag.PrinterGroup).Attributes.RemoveAll(a => a.Name == "printer-input-tray");
        var s2 = IppRequests.ParseStatus(IppMessage.Decode(noTray.Encode()));
        check(s2.Trays.Count == 1 && s2.Trays[0].Media is not null && s2.Trays[0].Level == -2, "ipp parse: trays fall back to media-col-ready (size from dimensions)");

        var print = IppRequests.PrintJob("ipp://p/ipp/print", "bob", "doc.pdf", "application/pdf", [1, 2, 3],
            new PrintSettings { Copies = 3, ColorMode = "monochrome", Sides = "two-sided-long-edge", Media = "iso_a4_210x297mm" }, s);
        var pd = IppMessage.Decode(print.Encode());
        var job = pd.GroupsOf(IppTag.JobGroup).FirstOrDefault();
        check(pd.Code == IppOperation.PrintJob && pd.Data.SequenceEqual(new byte[] { 1, 2, 3 }) && pd.Operation["document-format"]?.Strings.Single() == "application/pdf"
              && job?["copies"]?.Ints.Single() == 3 && job["sides"]?.Strings.Single() == "two-sided-long-edge",
            "ipp: Print-Job carries the document after the attributes, with copies and sides");
        var mono = new PrinterStatus { DocumentFormats = ["application/pdf"], SidesSupported = ["one-sided"], MaxCopies = 1 };
        var pd2 = IppMessage.Decode(IppRequests.PrintJob("ipp://p/", "bob", "d", "application/pdf", [], new PrintSettings { Copies = 5, Sides = "two-sided-long-edge" }, mono).Encode());
        var job2 = pd2.GroupsOf(IppTag.JobGroup).FirstOrDefault();
        check(job2?["sides"] is null && job2?["copies"] is null, "ipp: options the printer does not support are left out");

        var gj = IppMessage.Decode(IppRequests.GetJobs("ipp://p/", "bob", myJobs: true, completed: false).Encode());
        check(gj.Code == IppOperation.GetJobs && gj.Operation["my-jobs"]?.Values.Single().Value is true && gj.Operation["which-jobs"]?.Strings.Single() == "not-completed",
            "ipp: Get-Jobs my-jobs / not-completed");
        var cj = IppMessage.Decode(IppRequests.CancelJob("ipp://p/", "bob", 42).Encode());
        check(cj.Code == IppOperation.CancelJob && cj.Operation["job-id"]?.Ints.Single() == 42, "ipp: Cancel-Job carries job-id");

        check(Throws<IppFormatException>(() => IppMessage.Decode([1, 1, 0])) && Throws<IppFormatException>(() => IppMessage.Decode(Truncated(sample.Encode()))),
            "ipp: truncated messages are rejected, not misread");
        check(IppClient.ToHttp(new Uri("ipp://printer.local/ipp/print")).AbsoluteUri == "http://printer.local:631/ipp/print"
              && IppClient.ToHttp(new Uri("ipps://printer.local/ipp/print")).AbsoluteUri == "https://printer.local:631/ipp/print",
            "ipp: ipp → http:631, ipps → https:631");
        check(IppRequests.ParseInputTray("name=Manual;level=-2;maxcapacity=-2") is { Name: "Manual", Level: -2 }, "ipp: a tray without a measurable level");
    }

    private static byte[] Truncated(byte[] b) => b.Take(b.Length / 2).ToArray();

    private static bool Throws<T>(Action a) where T : Exception
    {
        try { a(); return false; }
        catch (T) { return true; }
        catch { return false; }
    }

    // ==================== SNMP ====================

    private static Dictionary<string, SnmpValue> SampleMib() => new()
    {
        [PrinterMib.SysDescr] = SnmpValue.Str("Fake LaserMono 200"),
        [PrinterMib.SysName] = SnmpValue.Str("hallway-laser"),
        [PrinterMib.HrDeviceDescr] = SnmpValue.Str("Fake LaserMono 200 series"),
        [PrinterMib.HrDeviceStatus] = SnmpValue.Int(3),          // warning
        [PrinterMib.HrPrinterStatus] = SnmpValue.Int(3),         // idle
        [PrinterMib.HrPrinterDetectedErrorState] = new SnmpValue(SnmpValue.OctetString, 0, [0x20, 0x00]), // lowToner (bit 2)
        [PrinterMib.PrtMarkerLifeCount] = new SnmpValue(SnmpValue.Counter32, 48211),
        [PrinterMib.PrtSuppliesDescription + ".1.1"] = SnmpValue.Str("Black Toner Cartridge"),
        [PrinterMib.PrtSuppliesType + ".1.1"] = SnmpValue.Int(3),          // toner
        [PrinterMib.PrtSuppliesMaxCapacity + ".1.1"] = SnmpValue.Int(3000),
        [PrinterMib.PrtSuppliesLevel + ".1.1"] = SnmpValue.Int(240),       // 8 %
        [PrinterMib.PrtSuppliesColorantIndex + ".1.1"] = SnmpValue.Int(1),
        [PrinterMib.PrtSuppliesDescription + ".1.2"] = SnmpValue.Str("Drum Unit"),
        [PrinterMib.PrtSuppliesType + ".1.2"] = SnmpValue.Int(9),          // opc
        [PrinterMib.PrtSuppliesMaxCapacity + ".1.2"] = SnmpValue.Int(-2),
        [PrinterMib.PrtSuppliesLevel + ".1.2"] = SnmpValue.Int(-3),
        [PrinterMib.PrtSuppliesColorantIndex + ".1.2"] = SnmpValue.Int(0),
        [PrinterMib.PrtMarkerColorantValue + ".1.1"] = SnmpValue.Str("black"),
        [PrinterMib.PrtInputName + ".1.1"] = SnmpValue.Str("Tray 1"),
        [PrinterMib.PrtInputMaxCapacity + ".1.1"] = SnmpValue.Int(250),
        [PrinterMib.PrtInputCurrentLevel + ".1.1"] = SnmpValue.Int(0),
        [PrinterMib.PrtInputMediaName + ".1.1"] = SnmpValue.Str("A4"),
        [PrinterMib.PrtAlertDescription + ".1.5"] = SnmpValue.Str("Toner Low"),
    };

    private static void SnmpCodecChecks(Action<bool, string> check)
    {
        foreach (var oid in new[] { "1.3.6.1.2.1.43.11.1.1.9.1.1", "1.3.6.1.4.1.11.2.3.9.4.2.1.1.3.3.0", "2.999.3", "1.3.6.1.2.1.1.1.0" })
            check(SnmpCodec.DecodeOid(SnmpCodec.EncodeOid(oid)) == oid, $"snmp: OID round trip {oid}");
        check(SnmpCodec.EncodeOid("1.3.6.1.4.1.311").SequenceEqual(new byte[] { 0x2B, 6, 1, 4, 1, 0x82, 0x37 }), "snmp: OID base-128 encoding (311 → 82 37)");
        foreach (var v in new long[] { 0, 127, 128, 255, 256, -1, -129, int.MaxValue, int.MinValue })
            check(SnmpCodec.DecodeInt(SnmpCodec.EncodeInt(v), signed: true) == v, $"snmp: INTEGER round trip {v}");
        check(SnmpCodec.EncodeInt(128).SequenceEqual(new byte[] { 0, 0x80 }), "snmp: 128 gets a leading zero (stays positive)");
        check(SnmpCodec.DecodeInt([0xFF, 0xFF, 0xFF, 0xFE], signed: false) == 4294967294, "snmp: Counter32 / Gauge32 are unsigned");

        var req = SnmpCodec.EncodeRequest(SnmpCodec.GetRequest, 1, "public", 1234, [PrinterMib.SysDescr, PrinterMib.HrPrinterStatus]);
        check(req[0] == 0x30, "snmp: message is a SEQUENCE");
        var decoded = SnmpCodec.Decode(req);
        check(decoded.Version == 1 && decoded.Community == "public" && decoded.PduType == SnmpCodec.GetRequest && decoded.RequestId == 1234
              && decoded.Bindings.Select(b => b.Oid).SequenceEqual([PrinterMib.SysDescr, PrinterMib.HrPrinterStatus]) && decoded.Bindings.All(b => b.Value.Tag == SnmpValue.Null),
            "snmp: GetRequest round trip (v2c, community, request id, NULL values)");
        var resp = SnmpCodec.Decode(SnmpCodec.EncodeResponse(1, "public", 99, SampleMib().Select(kv => (kv.Key, kv.Value))));
        check(resp.PduType == SnmpCodec.GetResponse && resp.Bindings.Count == SampleMib().Count
              && resp.Bindings.First(b => b.Oid == PrinterMib.PrtMarkerLifeCount).Value is { Tag: SnmpValue.Counter32, Number: 48211 },
            "snmp: GetResponse round trip keeps types");
        check(Throws<SnmpFormatException>(() => SnmpCodec.Decode(req.Take(req.Length - 3).ToArray())), "snmp: truncated packets are rejected");
        check(SnmpCodec.IsUnder("1.3.6.1.2.1.43.11.1.1.9.1.1", PrinterMib.PrtSuppliesLevel) && !SnmpCodec.IsUnder("1.3.6.1.2.1.43.11.1.1.90", PrinterMib.PrtSuppliesLevel),
            "snmp: subtree test is per arc, not per character");

        var s = PrinterMib.Parse(SampleMib());
        check(s.Source == PrinterStatusSource.Snmp && s.State == PrinterState.Idle && s.MakeAndModel == "Fake LaserMono 200 series" && s.Name == "hallway-laser",
            "printer-mib: state, model, name");
        check(s.Supplies.Count == 2 && s.Supplies[0].Percent == 8 && s.Supplies[0].Condition == SupplyCondition.Low && s.Supplies[0].Color is not null,
            "printer-mib: toner 240/3000 = 8 % (low), colour from the colorant table");
        check(s.Supplies[1].Level == -3 && s.Supplies[1].Condition == SupplyCondition.Ok, "printer-mib: drum level -3 = some remaining");
        check(s.Reasons.Any(r => r.Base == "toner-low"), "printer-mib: hrPrinterDetectedErrorState lowToner bit → toner-low");
        check(s.Trays.Count == 1 && s.Trays[0].IsEmpty && s.Trays[0].MaxCapacity == 250, "printer-mib: empty input tray");
        check(s.PageCount == 48211 && s.Alerts.SequenceEqual(["Toner Low"]), "printer-mib: page counter and alert table text");
    }

    // ==================== Documents ====================

    private static void Documents(Action<bool, string> check)
    {
        var pdf = TestPage.Pdf("Office ColorJet", new DateTime(2026, 12, 5, 10, 30, 0), color: true, "iso_a4_210x297mm");
        var text = Encoding.Latin1.GetString(pdf);
        check(text.StartsWith("%PDF-1.4") && text.TrimEnd().EndsWith("%%EOF") && text.Contains("/Type /Catalog") && text.Contains("Home RMS test page"),
            "test page: a PDF with catalog, trailer and title");
        var xref = text.LastIndexOf("startxref", StringComparison.Ordinal);
        var xrefAt = int.Parse(text[(xref + 9)..].Trim().Split('\n')[0].Trim());
        check(text.Substring(xrefAt, 4) == "xref", "test page: startxref points at the xref table");
        check(TestPage.Bars.Count >= 7 && TestPage.Bars.Any(b => b.Name == "Cyan") && TestPage.Bars.Any(b => b.Name == "Black"), "test page: CMYK + RGB colour bars");
        var gray = Encoding.Latin1.GetString(TestPage.Pdf("x", DateTime.Now, color: false));
        check(gray.Contains("black & white") || gray.Contains("black &amp; white"), "test page: black & white variant");

        check(PdfWriter.FromText("Hello\nworld", "notes.txt") is { Length: > 100 } && PdfWriter.FromText("שלום", "he.txt") is null,
            "text → PDF: Latin text converts, Hebrew goes the raster way");

        var page = new RasterPage(37, 23, color: true, dpi: 300);
        var rnd = new Random(5);
        for (var y = 0; y < page.Height; y++)
        for (var x = 0; x < page.Width; x++)
        {
            var i = (y * page.Width + x) * 3;
            if (y < 10) { page.Pixels[i] = 255; page.Pixels[i + 1] = 255; page.Pixels[i + 2] = 255; } // repeated rows
            else if (x % 7 == 0) { page.Pixels[i] = (byte)rnd.Next(256); page.Pixels[i + 1] = (byte)rnd.Next(256); page.Pixels[i + 2] = (byte)rnd.Next(256); }
            else { page.Pixels[i] = 10; page.Pixels[i + 1] = 20; page.Pixels[i + 2] = 30; }
        }
        var pwg = RasterEncoder.EncodePwg([page, page.ToGray()], "iso_a4_210x297mm", duplex: true);
        check(Encoding.ASCII.GetString(pwg, 0, 4) == "RaS2" && Encoding.ASCII.GetString(pwg, 4, 9) == "PwgRaster", "pwg: sync word and header name");
        var h = pwg.AsSpan(4);
        check(BinaryPrimitives.ReadUInt32BigEndian(h[372..]) == 37 && BinaryPrimitives.ReadUInt32BigEndian(h[376..]) == 23 && BinaryPrimitives.ReadUInt32BigEndian(h[388..]) == 24
              && BinaryPrimitives.ReadUInt32BigEndian(h[400..]) == 19 && BinaryPrimitives.ReadUInt32BigEndian(h[452..]) == 2 && BinaryPrimitives.ReadUInt32BigEndian(h[272..]) == 1,
            "pwg: width, height, 24 bpp sRGB, 2 pages, duplex");
        var pos = 4 + RasterEncoder.PwgHeaderSize;
        var px = RasterEncoder.DecodeLines(pwg, ref pos, 37, 23, 3);
        check(px.SequenceEqual(page.Pixels), "pwg: page 1 decodes back to the same pixels");
        var gray2 = page.ToGray();
        var h2 = pwg.AsSpan(pos);
        pos += RasterEncoder.PwgHeaderSize;
        var px2 = RasterEncoder.DecodeLines(pwg, ref pos, 37, 23, 1);
        check(BinaryPrimitives.ReadUInt32BigEndian(h2[400..]) == 18 && px2.SequenceEqual(gray2.Pixels) && pos == pwg.Length, "pwg: page 2 (sGray) decodes and ends the file");

        var urf = RasterEncoder.EncodeUrf([page]);
        check(Encoding.ASCII.GetString(urf, 0, 7) == "UNIRAST" && BinaryPrimitives.ReadUInt32BigEndian(urf.AsSpan(8)) == 1, "urf: magic and page count");
        var upos = 12 + 32;
        check(urf[12] == 24 && BinaryPrimitives.ReadUInt32BigEndian(urf.AsSpan(12 + 12)) == 37 && RasterEncoder.DecodeLines(urf, ref upos, 37, 23, 3).SequenceEqual(page.Pixels),
            "urf: page header and pixels");

        string[] all = [PrintPlanner.Pdf, PrintPlanner.Jpeg, PrintPlanner.Pwg];
        string[] rasterOnly = [PrintPlanner.Urf, PrintPlanner.Jpeg];
        check(PrintPlanner.Plan(PrintSourceKind.Pdf, all) is { Route: PrintRoute.AsIs, Format: PrintPlanner.Pdf }, "plan: PDF to a PDF printer as is");
        check(PrintPlanner.Plan(PrintSourceKind.Pdf, rasterOnly) is { Route: PrintRoute.Raster, Format: PrintPlanner.Urf }, "plan: PDF to an AirPrint-only printer as Apple raster");
        check(PrintPlanner.Plan(PrintSourceKind.Pdf, [PrintPlanner.Jpeg]) is { Route: PrintRoute.Unsupported }, "plan: multi-page PDF cannot go as JPEG");
        check(PrintPlanner.Plan(PrintSourceKind.Png, rasterOnly) is { Route: PrintRoute.Raster, Format: PrintPlanner.Urf }
              && PrintPlanner.Plan(PrintSourceKind.Jpeg, rasterOnly) is { Route: PrintRoute.AsIs }, "plan: pictures (PNG converted, JPEG as is)");
        check(PrintPlanner.Plan(PrintSourceKind.Text, all) is { Route: PrintRoute.TextToPdf } && PrintPlanner.Plan(PrintSourceKind.Text, all, textIsLatin: false) is { Route: PrintRoute.Raster, Format: PrintPlanner.Pwg },
            "plan: text → PDF, Hebrew text → raster");
        check(PrintPlanner.Plan(PrintSourceKind.Office, all) is { Route: PrintRoute.Unsupported, Reason: { } r } && r.Contains("PDF"), "plan: Office files explain how to print");
        check(PrintPlanner.KindOf("A.JPG") == PrintSourceKind.Jpeg && PrintPlanner.KindOf("x.docx") == PrintSourceKind.Office && PrintPlanner.KindOf("x.bin") == PrintSourceKind.Unknown,
            "plan: file kinds from extensions");
    }

    // ==================== Alerts ====================

    private static void Alerts(Action<bool, string> check)
    {
        var t = new PrinterAlertTracker();
        PrinterStatus S(int black, params string[] reasons) => new()
        {
            Supplies = [new PrinterSupply("Black toner", "#000000", "toner", black)],
            Reasons = PrinterReasons.Parse(reasons),
        };
        var a1 = t.Update("p1", "Laser", S(50));
        var a2 = t.Update("p1", "Laser", S(14));
        var a3 = t.Update("p1", "Laser", S(13));
        var a4 = t.Update("p1", "Laser", S(0, "media-jam-error"));
        var a5 = t.Update("p1", "Laser", S(0, "media-jam-error", "toner-empty-error"));
        check(a1.Count == 0, "alerts: nothing while toner is fine");
        check(a2.Count == 1 && !a2[0].Critical && a2[0].Detail.Contains("14%"), "alerts: toner at 14 % → one low warning");
        check(a3.Count == 0, "alerts: still low → not repeated");
        check(a4.Count == 2 && a4.All(a => a.Critical) && a4.Any(a => a.Detail.Contains("Paper jam")), "alerts: empty toner and a jam → two critical alerts");
        check(a5.Count == 0, "alerts: toner-empty reason is covered by the level (no duplicate)");
        var snap = t.Snapshot("p1");
        var t2 = new PrinterAlertTracker();
        t2.Restore("p1", snap);
        check(t2.Update("p1", "Laser", S(0, "media-jam-error")).Count == 0, "alerts: snapshot survives a restart (no repeat after relaunch)");
        check(t2.Update("p1", "Laser", S(100)).Count == 0 && t2.Update("p1", "Laser", S(10)).Count == 1, "alerts: cleared then low again → reported again");
        check(t.Update("p2", "Idle", S(-2, "power-save-report", "sleep")).Count == 0, "alerts: unknown level and sleep are not alerts");
    }

    // ==================== Quick commands ====================

    private static void QuickRequestChecks(Action<bool, string> check)
    {
        var baseUri = new Uri("http://192.168.1.50:8123/");
        var ha = QuickRequests.HaRestart("tok");
        check(ha.Method == "POST" && ha.Path == "/api/services/homeassistant/restart" && ha.Header("Authorization") == "Bearer tok" && ha.Body == "{}",
            "quick: HA restart = POST /api/services/homeassistant/restart with a bearer token");
        check(QuickRequests.HaReloadAutomations("t").Path == "/api/services/automation/reload" && QuickRequests.HaApiRoot("t").Path == "/api/" && QuickRequests.HaConfig("t").Path == "/api/config",
            "quick: HA status / reload automations paths");
        using (var msg = ha.ToHttpRequest(baseUri))
            check(msg.RequestUri!.AbsoluteUri == "http://192.168.1.50:8123/api/services/homeassistant/restart" && msg.Content!.Headers.ContentType!.MediaType == "application/json",
                "quick: request resolves against the device and sends JSON");

        var auth = QuickRequests.PiHoleV6Auth("pw\"x");
        check(auth.Method == "POST" && auth.Path == "/api/auth" && System.Text.Json.Nodes.JsonNode.Parse(auth.Body!)!["password"]!.GetValue<string>() == "pw\"x",
            "quick: Pi-hole v6 sign-in body is valid JSON (quotes escaped)");
        var off = QuickRequests.PiHoleV6SetBlocking("SID1", enabled: false, seconds: 300);
        var offJson = System.Text.Json.Nodes.JsonNode.Parse(off.Body!)!;
        check(off.Path == "/api/dns/blocking" && off.Header("X-FTL-SID") == "SID1" && offJson["blocking"]!.GetValue<bool>() == false && offJson["timer"]!.GetValue<int>() == 300,
            "quick: Pi-hole v6 pause = POST /api/dns/blocking {blocking:false, timer:300} with the session id");
        var on = System.Text.Json.Nodes.JsonNode.Parse(QuickRequests.PiHoleV6SetBlocking("S", true).Body!)!;
        check(on["blocking"]!.GetValue<bool>() && on["timer"] is null, "quick: Pi-hole v6 enable has no timer");
        check(QuickRequests.PiHoleV6Summary("S").Path == "/api/stats/summary", "quick: Pi-hole v6 summary path");
        var v5 = QuickRequests.PiHoleV5Disable("ab&c", 300);
        check(v5.Path == "/admin/api.php?disable=300&auth=ab%26c" && QuickRequests.PiHoleV5Enable("k").Path == "/admin/api.php?enable&auth=k",
            "quick: Pi-hole v5 disable / enable with the token escaped");
        check(v5.Display == "GET /admin/api.php?disable=300&auth=***" && QuickRequests.Redact("/x?password=1&a=2") == "/x?password=***&a=2",
            "quick: secrets in query strings are hidden in logs");

        var pve = QuickRequests.ProxmoxNodes("root@pam!homerms=1234-abcd");
        check(pve.Path == "/api2/json/nodes" && pve.Header("Authorization") == "PVEAPIToken=root@pam!homerms=1234-abcd", "quick: Proxmox token header");
        check(Throws<QuickCommandException>(() => QuickRequests.ProxmoxNodes("hunter2")), "quick: a Proxmox password (not a token) is refused");

        check(QuickRequests.ShellyToggle(1).Path == "/relay/0?turn=toggle" && QuickRequests.ShellyToggle(2, 1).Path == "/rpc/Switch.Toggle?id=1"
              && QuickRequests.ShellyReboot(1).Path == "/reboot" && QuickRequests.ShellyReboot(3).Path == "/rpc/Shelly.Reboot" && QuickRequests.ShellyStatus(2).Path == "/rpc/Shelly.GetStatus",
            "quick: Shelly Gen 1 / Gen 2+ paths");
        check(QuickRequests.TasmotaStatus().Path == "/cm?cmnd=Status%200" && QuickRequests.TasmotaToggle().Path == "/cm?cmnd=Power%20Toggle"
              && QuickRequests.TasmotaToggle("2").Path == "/cm?cmnd=Power2%20Toggle" && QuickRequests.TasmotaRestart().Path == "/cm?cmnd=Restart%201",
            "quick: Tasmota commands escaped in /cm?cmnd=");
        check(QuickRequests.EspHomeToggle("relay").Method == "POST" && QuickRequests.EspHomeToggle("relay").Path == "/switch/relay/toggle"
              && QuickRequests.EspHomeRestart().Path == "/button/restart/press" && Throws<QuickCommandException>(() => QuickRequests.EspHomeToggle("../x")),
            "quick: ESPHome toggle / restart, id validated");

        var c = new CustomQuickCommand { Name = "Reboot router", Method = "post", Path = "/cgi/reboot", Body = "{\"a\":1}", RequiresConfirmation = true };
        c.Headers.Add(new QuickHeader { Name = "X-Plain", Value = "1" });
        var secret = new QuickHeader { Name = "Authorization" };
        secret.SetValue("Bearer s3cret", secret: true);
        c.Headers.Add(secret);
        var cr = QuickRequests.Custom(c);
        check(cr.Method == "POST" && cr.Header("Authorization") == "Bearer s3cret" && cr.Header("X-Plain") == "1" && cr.Body == "{\"a\":1}",
            "quick: custom command (method normalised, secret header decrypted for sending)");
        check(QuickRequests.Custom(new CustomQuickCommand { Method = "GET", Path = "/x", Body = "ignored" }).Body is null, "quick: GET never sends a body");
        check(Throws<QuickCommandException>(() => QuickRequests.Custom(new CustomQuickCommand { Method = "TRACE", Path = "/" })), "quick: unsupported method refused");
        var badHeader = new CustomQuickCommand { Path = "/" };
        badHeader.Headers.Add(new QuickHeader { Name = "X-A", Value = "1\r\nX-Injected: 1" });
        check(Throws<QuickCommandException>(() => QuickRequests.Custom(badHeader)), "quick: header injection (CR/LF) refused");
        check(Throws<QuickCommandException>(() => new QuickHttpRequest("GET", "http://evil.example/x").ResolveUrl(baseUri))
              && new QuickHttpRequest("GET", "http://192.168.1.50:8080/x").ResolveUrl(baseUri).Port == 8080
              && Throws<QuickCommandException>(() => new QuickHttpRequest("GET", "relative").ResolveUrl(baseUri)),
            "quick: a command can only call its own device");
    }

    private static NetworkDeviceProfile Dev(string product, DeviceCategory cat = DeviceCategory.SmartHomeHub, string url = "http://192.168.1.60/") =>
        new() { Name = product, Url = url, Product = product, Category = cat };

    private static void PresetChecks(Action<bool, string> check)
    {
        var devices = new[]
        {
            Dev("Home Assistant", url: "http://192.168.1.2:8123/"), Dev("Pi-hole", DeviceCategory.DnsFilter), Dev("Proxmox VE", DeviceCategory.Hypervisor),
            Dev("Shelly", DeviceCategory.SmartHomeHub), Dev("Tasmota", DeviceCategory.SmartHomeHub), Dev("ESPHome", DeviceCategory.SmartHomeHub), Dev("", DeviceCategory.Printer),
            Dev("", DeviceCategory.Router),
        };
        string[] destructiveIds = [QuickPresets.HaRestart, QuickPresets.HaReloadAutomations, QuickPresets.PiHoleDisable, QuickPresets.PiHoleDisable5,
            QuickPresets.PrinterCancelMine, QuickPresets.ShellyToggle, QuickPresets.ShellyReboot, QuickPresets.TasmotaToggle, QuickPresets.TasmotaRestart,
            QuickPresets.EspHomeToggle, QuickPresets.EspHomeRestart];
        var all = devices.SelectMany(QuickPresets.For).ToList();
        check(destructiveIds.All(id => all.Any(a => a.Id == id)), "presets: every destructive action exists for its device kind");
        check(all.Where(a => destructiveIds.Contains(a.Id)).All(a => a.Destructive && a.RequiresConfirmation && !string.IsNullOrWhiteSpace(a.ConfirmText)),
            "presets: restart / reboot / toggle / disable / cancel all ask for confirmation, with a question");
        check(all.Where(a => !destructiveIds.Contains(a.Id)).All(a => !a.Destructive), "presets: read-only actions run without asking");
        check(devices.All(d => QuickPresets.For(d).Any(a => a.Kind == QuickActionKind.Ping) && QuickPresets.For(d).Any(a => a.Kind == QuickActionKind.OpenWeb)),
            "presets: every device has Ping and Open web UI");
        check(QuickPresets.For(devices[^1]).All(a => a.Kind is QuickActionKind.Ping or QuickActionKind.WebPort or QuickActionKind.OpenWeb or QuickActionKind.WakeOnLan),
            "presets: a router gets only the generic actions (reboot only via a custom command)");
        var wake = Dev("", DeviceCategory.Nas);
        wake.Mac = "64:95:6C:12:34:56";
        check(QuickPresets.For(wake).Any(a => a.Kind == QuickActionKind.WakeOnLan) && !QuickPresets.For(devices[^1]).Any(a => a.Kind == QuickActionKind.WakeOnLan),
            "presets: Wake-on-LAN only with a known MAC");
        check(QuickPresets.For(devices[0]).Where(a => a.Kind == QuickActionKind.DeviceApi).All(a => a.NeedsToken), "presets: Home Assistant actions need a token");
        var c = new CustomQuickCommand { Name = "Reboot", RequiresConfirmation = true };
        check(QuickPresets.ConfirmTextFor(c, devices[^1]) is { } q && q.Contains("Reboot") && QuickPresets.ConfirmTextFor(new CustomQuickCommand { Name = "x" }, devices[^1]) is null,
            "presets: custom commands confirm only when marked");
    }

    private static void SecretChecks(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "homerms-printer-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var d = Dev("Pi-hole", DeviceCategory.DnsFilter);
            d.SetToken("pihole-app-password");
            d.SetSshPassword("ssh-pass");
            d.SshUser = "pi";
            d.PrinterUri = "ipp://192.168.1.60/ipp/print";
            d.PrinterAlertState = "low:Black|reason:media-jam";
            var cmd = new CustomQuickCommand { Name = "Gravity update", Kind = QuickCommandKind.Ssh, SshCommand = "pihole -g", RequiresConfirmation = true };
            var h = new QuickHeader { Name = "Authorization" };
            h.SetValue("Bearer header-secret", secret: true);
            cmd.Headers.Add(h);
            d.QuickCommands.Add(cmd);
            var store = new NetworkDeviceStore(Path.Combine(dir, "devices.json"));
            store.Save([d]);
            var json = File.ReadAllText(store.FilePath);
            check(!json.Contains("pihole-app-password") && !json.Contains("ssh-pass") && !json.Contains("header-secret"), "secrets: token, SSH password and secret header are not in devices.json");
            check(json.Contains("\"ssh\"") && json.Contains("pihole -g"), "secrets: custom command saved (kind as text)");
            var back = store.Load().Single();
            var bc = back.QuickCommands.Single();
            check(back.GetToken() == "pihole-app-password" && back.GetSshPassword() == "ssh-pass" && back.SshUser == "pi" && back.PrinterUri == d.PrinterUri
                  && back.PrinterAlertState == d.PrinterAlertState, "secrets: round trip through DPAPI and devices.json");
            check(bc.Kind == QuickCommandKind.Ssh && bc.RequiresConfirmation && bc.Headers.Single().GetValue() == "Bearer header-secret" && bc.Headers.Single().Value.Length == 0,
                "secrets: secret header decrypts, its plain value stays empty");
            var plain = new QuickHeader();
            plain.SetValue("visible", secret: false);
            check(plain.Value == "visible" && plain.ProtectedValue.Length == 0 && plain.GetValue() == "visible", "secrets: plain header stays plain");
            var other = new QuickHeader { Name = "x", IsSecret = true, ProtectedValue = d.ProtectedToken };
            check(other.GetValue() != "pihole-app-password", "secrets: values are bound to their purpose (different DPAPI entropy)");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ==================== Fake IPP printer ====================

    private sealed record FakeJob(int Id, string Name, string User, string Format, byte[] Data)
    {
        public int State { get; set; } = 3;
    }

    private static async Task FakeIppPrinter(Action<bool, string> check)
    {
        var jobs = new List<FakeJob> { new(1, "someone-elses.pdf", "someone-else", "application/pdf", []) };
        var requests = new List<(string Path, short Op)>();
        await using var server = await BinaryHttpServer.StartAsync((path, body) =>
        {
            if (path != "/ipp/print") return (404, "text/plain", "not here"u8.ToArray());
            var req = IppMessage.Decode(body);
            lock (requests) requests.Add((path, req.Code));
            var user = req.Operation["requesting-user-name"]?.Strings.FirstOrDefault() ?? "";
            var res = new IppMessage { Code = IppStatus.Ok, RequestId = req.RequestId };
            res.Group(IppTag.OperationGroup).Add("attributes-charset", new IppValue(IppTag.Charset, "utf-8"))
                .Add("attributes-natural-language", new IppValue(IppTag.NaturalLanguage, "en"));
            lock (jobs)
            {
                switch (req.Code)
                {
                    case IppOperation.GetPrinterAttributes:
                        foreach (var a in SampleAttributes().Group(IppTag.PrinterGroup).Attributes) res.Group(IppTag.PrinterGroup).Attributes.Add(a);
                        break;
                    case IppOperation.PrintJob:
                    {
                        var format = req.Operation["document-format"]?.Strings.FirstOrDefault() ?? "application/octet-stream";
                        if (format == "application/postscript") { res.Code = IppStatus.DocumentFormatNotSupported; break; }
                        var job = new FakeJob(jobs.Max(j => j.Id) + 1, req.Operation["job-name"]?.Strings.FirstOrDefault() ?? "", user, format, req.Data);
                        jobs.Add(job);
                        var g = new IppGroup(IppTag.JobGroup);
                        g.Add("job-id", IppValue.Int(job.Id)).Add("job-state", IppValue.Enum(3));
                        res.Groups.Add(g);
                        break;
                    }
                    case IppOperation.GetJobs:
                    {
                        var mine = req.Operation["my-jobs"]?.Values.FirstOrDefault().Value is true;
                        foreach (var j in jobs.Where(j => j.State < 7 && (!mine || j.User == user)))
                        {
                            var g = new IppGroup(IppTag.JobGroup);
                            g.Add("job-id", IppValue.Int(j.Id)).Add("job-name", IppValue.Name(j.Name)).Add("job-originating-user-name", IppValue.Name(j.User))
                                .Add("job-state", IppValue.Enum(j.State)).Add("time-at-creation", IppValue.Int(1_780_000_000));
                            res.Groups.Add(g);
                        }
                        break;
                    }
                    case IppOperation.CancelJob:
                    {
                        var id = req.Operation["job-id"]?.Ints.FirstOrDefault() ?? 0;
                        var j = jobs.FirstOrDefault(x => x.Id == id);
                        if (j is null) res.Code = IppStatus.NotFound;
                        else if (j.User != user) res.Code = IppStatus.NotAuthorized;
                        else j.State = 7;
                        break;
                    }
                    default:
                        res.Code = 0x0501; // operation not supported
                        break;
                }
            }
            return (200, "application/ipp", res.Encode());
        });

        var found = await IppClient.FindAsync("127.0.0.1", port: server.Port);
        check(found is not null && found.PrinterUri.AbsoluteUri == $"ipp://127.0.0.1:{server.Port}/ipp/print", "fake printer: found on the first common path (/ipp/print)");
        using var ipp = new IppClient(new Uri($"ipp://127.0.0.1:{server.Port}/ipp/print"), "alice");
        found?.Dispose();
        var status = await ipp.GetStatusAsync();
        check(status.Source == PrinterStatusSource.Ipp && status.Supplies.Count == 5 && status.Trays.Count == 1 && status.MakeAndModel == "Fake ColorJet 3000",
            "fake printer: Get-Printer-Attributes over HTTP → full status");

        var pdf = TestPage.Pdf("Fake", DateTime.Now);
        var id = await ipp.PrintAsync(pdf, PrintPlanner.Pdf, new PrintSettings { Copies = 2, Sides = "two-sided-long-edge" }, "Home RMS test page", status);
        FakeJob? printed;
        lock (jobs) printed = jobs.FirstOrDefault(j => j.Id == id);
        check(id > 1 && printed is not null && printed.Data.SequenceEqual(pdf) && printed.User == "alice" && printed.Format == PrintPlanner.Pdf,
            "fake printer: Print-Job delivers the exact document bytes under the user's name");
        await ipp.PrintAsync([1, 2, 3], PrintPlanner.Pwg, new PrintSettings(), "raster", status);

        var listed = await ipp.GetJobsAsync();
        check(listed.Count == 3 && listed.Count(j => j.IsMine("alice")) == 2 && listed.All(j => j.IsActive) && listed[0].CreatedUtc is not null,
            "fake printer: Get-Jobs lists everyone's jobs, two of them ours");
        var refused = false;
        try { await ipp.CancelJobAsync(1); }
        catch (PrinterException ex) { refused = ex.Code == PrinterErrorCode.NotAuthorized; }
        check(refused, "fake printer: cancelling someone else's job is refused (NotAuthorized)");
        var cancelled = await ipp.CancelMyJobsAsync();
        var left = await ipp.GetJobsAsync();
        check(cancelled == 2 && left.Count == 1 && left[0].User == "someone-else", "fake printer: Cancel all my jobs leaves other users' jobs alone");

        var badFormat = false;
        try { await ipp.PrintAsync([0x25], PrintPlanner.PostScript, new PrintSettings(), "ps", status); }
        catch (PrinterException ex) { badFormat = ex.Code == PrinterErrorCode.FormatNotSupported; }
        check(badFormat, "fake printer: document-format-not-supported becomes a plain error");

        using var wrongPath = new IppClient(new Uri($"ipp://127.0.0.1:{server.Port}/nothing"));
        var notFound = false;
        try { await wrongPath.GetStatusAsync(); }
        catch (PrinterException ex) { notFound = ex.Code == PrinterErrorCode.BadResponse; }
        check(notFound, "fake printer: HTTP 404 on a wrong path is reported, not parsed");
        lock (requests)
            check(requests.All(r => r.Op is IppOperation.GetPrinterAttributes or IppOperation.PrintJob or IppOperation.GetJobs or IppOperation.CancelJob),
                "fake printer: only the four IPP operations Home RMS uses were sent");

        var closed = FreeTcpPort();
        check(await IppClient.FindAsync("127.0.0.1", port: closed) is null, "fake printer: a closed port 631 → no printer (no request sent)");
    }

    private static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // ==================== Fake SNMP agent ====================

    private static async Task FakeSnmpAgent(Action<bool, string> check)
    {
        var mib = SampleMib();
        var sorted = mib.Keys.OrderBy(k => k, OidComparer.Instance).ToList();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var pduTypes = new List<byte>();
        var communities = new HashSet<string>();
        using var stop = new CancellationTokenSource();
        var loop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync(stop.Token); } catch { return; }
                var req = SnmpCodec.Decode(r.Buffer);
                lock (pduTypes) { pduTypes.Add(req.PduType); communities.Add(req.Community); }
                var answers = new List<(string, SnmpValue)>();
                foreach (var (oid, _) in req.Bindings)
                {
                    if (req.PduType == SnmpCodec.GetRequest)
                        answers.Add((oid, mib.TryGetValue(oid, out var v) ? v : new SnmpValue(SnmpValue.NoSuchObject)));
                    else
                    {
                        var next = sorted.FirstOrDefault(k => OidComparer.Instance.Compare(k, oid) > 0);
                        answers.Add(next is null ? (oid, new SnmpValue(SnmpValue.EndOfMibView)) : (next, mib[next]));
                    }
                }
                var bytes = SnmpCodec.EncodeResponse(req.Version, req.Community, req.RequestId, answers);
                await udp.SendAsync(bytes, r.RemoteEndPoint);
            }
        });
        var status = await PrinterMib.ReadAsync("127.0.0.1", port: port, timeout: TimeSpan.FromSeconds(2));
        stop.Cancel();
        udp.Close();
        try { await loop; } catch { }
        check(status is not null && status.Supplies.Count == 2 && status.Supplies[0].Percent == 8 && status.Trays.Count == 1 && status.PageCount == 48211,
            "fake SNMP agent: Printer-MIB read over UDP (scalars by GET, tables by GETNEXT walk)");
        lock (pduTypes)
            check(pduTypes.All(t => t is SnmpCodec.GetRequest or SnmpCodec.GetNextRequest) && communities.SetEquals(["public"]),
                "fake SNMP agent: only GET / GETNEXT with community 'public' (never SET)");
    }

    private sealed class OidComparer : IComparer<string>
    {
        public static readonly OidComparer Instance = new();
        public int Compare(string? a, string? b)
        {
            var x = a!.Split('.').Select(long.Parse).ToArray();
            var y = b!.Split('.').Select(long.Parse).ToArray();
            for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
                if (x[i] != y[i]) return x[i].CompareTo(y[i]);
            return x.Length.CompareTo(y.Length);
        }
    }

    // ==================== Quick commands against fakes ====================

    private static async Task QuickRunnerFakes(Action<bool, string> check)
    {
        var seen = new List<MiniHttpServer.Request>();
        await using var server = await MiniHttpServer.StartAsync(r =>
        {
            lock (seen) seen.Add(r);
            return r.Path switch
            {
                "/api/auth" when r.Method == "POST" => (200, "application/json", "{\"session\":{\"valid\":true,\"sid\":\"SID42\"}}"),
                "/api/auth" when r.Method == "DELETE" => (204, "application/json", ""),
                "/api/stats/summary" => r.Headers.GetValueOrDefault("x-ftl-sid") == "SID42"
                    ? (200, "application/json", "{\"queries\":{\"total\":1000,\"blocked\":250,\"percent_blocked\":25.0},\"gravity\":{\"domains_being_blocked\":123456}}")
                    : (401, "application/json", "{}"),
                "/api/dns/blocking" when r.Method == "GET" => (200, "application/json", "{\"blocking\":\"enabled\",\"timer\":null}"),
                "/api/dns/blocking" when r.Method == "POST" => (200, "application/json", "{\"blocking\":\"disabled\",\"timer\":300}"),
                "/api/" => r.Headers.GetValueOrDefault("authorization") == "Bearer good" ? (200, "application/json", "{\"message\":\"API running.\"}") : (401, "text/plain", "401"),
                "/api/config" => (200, "application/json", "{\"version\":\"2026.11.3\",\"location_name\":\"Home\"}"),
                "/shelly" => (200, "application/json", "{\"gen\":2,\"id\":\"shellyplus1-abc\"}"),
                "/rpc/Switch.Toggle?id=0" => (200, "application/json", "{\"was_on\":false}"),
                "/cm?cmnd=Power%20Toggle" => (200, "application/json", "{\"POWER\":\"ON\"}"),
                "/custom/path" => (418, "text/plain", "short and stout"),
                _ => (404, "text/plain", "nope"),
            };
        });
        var url = $"http://127.0.0.1:{server.Port}/";
        var runner = new QuickCommandRunner();

        var pihole = Dev("Pi-hole", DeviceCategory.DnsFilter, url);
        pihole.SetToken("app-pw");
        var st = await runner.RunPresetAsync(pihole, QuickPresets.For(pihole).First(a => a.Id == QuickPresets.PiHoleStatus));
        check(st.Ok && st.Summary.Contains("25") && st.StatusCode == 200, "quick fake: Pi-hole v6 status (sign-in, summary, blocked share)");
        var pause = await runner.RunPresetAsync(pihole, QuickPresets.For(pihole).First(a => a.Id == QuickPresets.PiHoleDisable5));
        MiniHttpServer.Request? post;
        lock (seen) post = seen.LastOrDefault(r => r.Path == "/api/dns/blocking" && r.Method == "POST");
        check(pause.Ok && post is not null && post.Headers.GetValueOrDefault("x-ftl-sid") == "SID42" && post.Body.Contains("\"timer\":300"),
            "quick fake: Pi-hole pause sends blocking=false with a 300 s timer and the session id");
        lock (seen) check(seen.Count(r => r.Path == "/api/auth" && r.Method == "DELETE") >= 2, "quick fake: Pi-hole sessions are signed out after each action");

        var ha = Dev("Home Assistant", url: url);
        ha.SetToken("good");
        var has = await runner.RunPresetAsync(ha, QuickPresets.For(ha).First(a => a.Id == QuickPresets.HaStatus));
        check(has.Ok && has.Summary.Contains("2026.11.3"), "quick fake: Home Assistant status (/api/ + /api/config)");
        ha.SetToken("bad");
        var hab = await runner.RunPresetAsync(ha, QuickPresets.For(ha).First(a => a.Id == QuickPresets.HaStatus));
        check(!hab.Ok && hab.Summary.Contains("refused"), "quick fake: a wrong Home Assistant token is a plain error");
        ha.SetToken(null);
        var han = await runner.RunPresetAsync(ha, QuickPresets.For(ha).First(a => a.Id == QuickPresets.HaRestart));
        int restartCalls;
        lock (seen) restartCalls = seen.Count(r => r.Path.Contains("restart"));
        check(!han.Ok && restartCalls == 0, "quick fake: without a token nothing is sent");

        var shelly = Dev("Shelly", DeviceCategory.SmartHomeHub, url);
        var tog = await runner.RunPresetAsync(shelly, QuickPresets.For(shelly).First(a => a.Id == QuickPresets.ShellyToggle));
        check(tog.Ok, "quick fake: Shelly Gen 2 toggle (generation detected from /shelly)");
        var tas = Dev("Tasmota", DeviceCategory.SmartHomeHub, url);
        var tt = await runner.RunPresetAsync(tas, QuickPresets.For(tas).First(a => a.Id == QuickPresets.TasmotaToggle));
        check(tt.Ok && tt.Summary == "Relay is on", "quick fake: Tasmota toggle reports the new state");

        var custom = new CustomQuickCommand { Name = "Teapot", Method = "PUT", Path = "/custom/path", Body = "{\"x\":1}" };
        var tok = new QuickHeader { Name = "Authorization" };
        tok.SetValue("Bearer hidden", secret: true);
        custom.Headers.Add(tok);
        var cr = await runner.RunCustomHttpAsync(Dev("", DeviceCategory.Router, url), custom);
        MiniHttpServer.Request? put;
        lock (seen) put = seen.LastOrDefault(r => r.Path == "/custom/path");
        check(!cr.Ok && cr.StatusCode == 418 && cr.Detail.Contains("short and stout") && put?.Method == "PUT" && put.Headers.GetValueOrDefault("authorization") == "Bearer hidden"
              && put.Body == "{\"x\":1}", "quick fake: custom HTTP command (method, secret header, body; status and body in the result)");
        check(!cr.Detail.Contains("Bearer hidden") && !cr.Summary.Contains("Bearer hidden"), "quick fake: the secret header is not echoed into the result");

        var port = await runner.WebPortAsync(Dev("", DeviceCategory.Router, url), "Check web port");
        check(port.Ok && port.Summary.Contains(server.Port.ToString()), "quick fake: web port check");
    }
}

/// <summary>A loopback HTTP/1.1 server with binary request and response bodies (the fake IPP printer).</summary>
internal sealed class BinaryHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public int Port { get; }

    private BinaryHttpServer(TcpListener listener, Func<string, byte[], (int Status, string Type, byte[] Body)> handler)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); } catch { return; }
                _ = Task.Run(() => ServeAsync(client, handler));
            }
        });
    }

    public static Task<BinaryHttpServer> StartAsync(Func<string, byte[], (int Status, string Type, byte[] Body)> handler)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return Task.FromResult(new BinaryHttpServer(l, handler));
    }

    private static async Task ServeAsync(TcpClient client, Func<string, byte[], (int Status, string Type, byte[] Body)> handler)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                while (true) // keep-alive: HttpClient reuses the connection
                {
                    var head = new MemoryStream();
                    var one = new byte[1];
                    while (!head.ToArray().AsSpan().EndsWith("\r\n\r\n"u8) && head.Length < 65536)
                    {
                        if (await stream.ReadAsync(one) == 0) return;
                        head.WriteByte(one[0]);
                    }
                    var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
                    var path = lines[0].Split(' ')[1];
                    var headers = lines.Skip(1).Where(l => l.Contains(':')).ToDictionary(l => l[..l.IndexOf(':')].Trim().ToLowerInvariant(), l => l[(l.IndexOf(':') + 1)..].Trim());
                    byte[] body;
                    if (int.TryParse(headers.GetValueOrDefault("content-length"), out var n))
                    {
                        body = new byte[n];
                        for (var read = 0; read < n;)
                        {
                            var got = await stream.ReadAsync(body.AsMemory(read));
                            if (got == 0) return;
                            read += got;
                        }
                    }
                    else body = [];
                    var (status, type, payload) = handler(path, body);
                    var response = $"HTTP/1.1 {status} X\r\nContent-Type: {type}\r\nContent-Length: {payload.Length}\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    await stream.WriteAsync(payload);
                }
            }
            catch { /* a broken check connection */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _loop; } catch { }
    }
}
