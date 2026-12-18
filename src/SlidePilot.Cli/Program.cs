using System.Globalization;
using System.Net.Http.Json;
using System.Resources;
using System.Text.Json;
using SlidePilot.Core.Models;
using SlidePilot.Core.Protocol;
using SlidePilot.Core.Transport;

// slidepilot-cli: command line for the running SlidePilot app. Talks to its local HTTP interface,
// so everything goes through the same scan engine as the UI.

var list = args.ToList();
bool json = Take(list, "--json");
string baseUrl = TakeValue(list, "--url") ?? Environment.GetEnvironmentVariable("SLIDEPILOT_URL") ?? "http://localhost:8080";
string? langOpt = TakeValue(list, "--lang") ?? Environment.GetEnvironmentVariable("SLIDEPILOT_LANG");
CultureInfo uiCulture = (langOpt ?? "").Trim().ToLowerInvariant() switch
{
    "de" => CultureInfo.GetCultureInfo("de-DE"),
    "en" => CultureInfo.GetCultureInfo("en-US"),
    _ => CultureInfo.CurrentUICulture
};
CultureInfo.CurrentUICulture = uiCulture;
var rm = new ResourceManager("SlidePilot.Cli.Resources.CliStrings", typeof(Program).Assembly);
string S(string key) => rm.GetString(key, uiCulture) ?? key;
string F(string key, params object[] p) => string.Format(uiCulture, S(key), p);

string? dpi = TakeValue(list, "--dpi");
string? quality = TakeValue(list, "--quality");
string? subsampling = TakeValue(list, "--subsampling");
bool skip = Take(list, "--skip");
bool inPlace = Take(list, "--in-place");

if (list.Count == 0 || list[0] is "help" or "--help" or "-h")
{
    Console.WriteLine(S("Help"));
    return 0;
}

if (list[0] == "probe")
{
    return await RunUsbProbeAsync();
}

using var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromMinutes(30) };
http.DefaultRequestHeaders.Add("X-SlidePilot", "1");

try
{
    switch (list[0])
    {
        case "status":
            PrintStatus(await Get("api/status"));
            return 0;

        case "watch":
            while (true)
            {
                var s = await Get("api/status");
                PrintStatus(s);
                string state = s.GetProperty("state").GetString()!;
                if (state == "Paused") return 2;
                if (state == "Idle") return 0;
                await Task.Delay(2000);
            }

        case "batch":
        {
            string name = Need(1, "Name");
            int cap = int.Parse(Need(2, "Size"));
            var started = await Post("api/batch/start", new
            {
                name,
                capacity = cap,
                dpi = dpi is null ? (int?)null : int.Parse(dpi),
                jpegQuality = quality is null ? (int?)null : int.Parse(quality),
                jpegSubsampling = subsampling
            });
            if (json) return Raw(started);
            Console.WriteLine(F("StartedFmt", Str(started, "name"), cap, Str(started, "folder")));
            return 0;
        }

        case "magazines":
        {
            var mags = await Get("api/magazines");
            if (json) return Raw(mags);
            foreach (var m in mags.EnumerateArray())
            {
                Console.WriteLine($"{Str(m, "orderId")}/{m.GetProperty("number").GetInt32():D2}  {Str(m, "name"),-22} {m.GetProperty("scanned").GetInt32(),3}/{m.GetProperty("effectiveCount").GetInt32(),-3}  {State(Str(m, "state")),-14}  {m.GetProperty("dpi").GetInt32()} dpi  {Str(m, "folder")}");
            }
            return 0;
        }

        case "orders":
        {
            var orders = await Get("api/orders");
            if (json) return Raw(orders);
            foreach (var o in orders.EnumerateArray())
            {
                Console.WriteLine(F("OrderRowFmt", Str(o, "id"), Str(o, "customer"), o.GetProperty("done").GetInt32(), o.GetProperty("slots").GetInt32(), o.GetProperty("dpi").GetInt32()));
            }
            return 0;
        }

        case "order" when Arg(1) == "new":
        {
            var created = await Post("api/orders", new { customer = Need(2, "Name"), dpi = dpi is null ? (int?)null : int.Parse(dpi) });
            if (json) return Raw(created);
            Console.WriteLine(F("OrderCreatedFmt", Str(created, "id"), Str(created, "customer")));
            return 0;
        }

        case "order" when Arg(1) == "show":
        {
            var order = await Get($"api/orders/{await OrderId(Need(2, "ID"))}");
            if (json) return Raw(order);
            Console.WriteLine($"{Str(order, "customer")} ({Str(order, "id")})");
            foreach (var m in order.GetProperty("magazines").EnumerateArray())
            {
                var slides = m.GetProperty("slides").EnumerateArray().ToList();
                int scanned = slides.Count(x => Str(x, "state") == "Scanned"), empty = slides.Count(x => Str(x, "state") == "Empty"), failed = slides.Count(x => Str(x, "state") == "Failed");
                Console.WriteLine($"  {m.GetProperty("number").GetInt32():D2}  {Str(m, "name"),-28} {m.GetProperty("capacity").GetInt32(),3}  {State(Str(m, "state")),-16} {scanned} ok, {empty} empty, {failed} failed");
            }
            return 0;
        }

        case "magazine" when Arg(1) == "add":
        {
            var mag = await Post($"api/orders/{await OrderId(Need(2, "ID"))}/magazines", new { name = Need(3, "Name"), capacity = int.Parse(Need(4, "Size")) });
            if (json) return Raw(mag);
            Console.WriteLine(F("MagAddedFmt", mag.GetProperty("number").GetInt32(), Str(mag, "name")));
            return 0;
        }

        case "magazine" when Arg(1) == "purge-raw":
        {
            var res = await Post($"api/orders/{await OrderId(Need(2, "ID"))}/magazines/{int.Parse(Need(3, "No"))}/purge-raw?includePreviews=true");
            double mb = res.GetProperty("bytesFreed").GetInt64() / (1024.0 * 1024.0);
            return Ok(res, F("MsgPurgedRawFmt", res.GetProperty("filesDeleted").GetInt32(), mb));
        }

        case "magazine" when Arg(1) == "remove":
            return Ok(await Post($"api/orders/{await OrderId(Need(2, "ID"))}/magazines/{int.Parse(Need(3, "No"))}/remove-from-list"), S("MsgRemovedFromList"));

        case "magazine" when Arg(1) == "rename":
        {
            var res = await Post($"api/orders/{await OrderId(Need(2, "ID"))}/magazines/{int.Parse(Need(3, "No"))}/rename", new { name = Need(4, "Name") });
            return Ok(res, F("MsgRenamedFmt", Str(res, "name"), Str(res, "folder")));
        }

        case "magazine" when Arg(1) == "reviewed":
            return Ok(await Post($"api/orders/{await OrderId(Need(2, "ID"))}/magazines/{int.Parse(Need(3, "No"))}/review?done=true"), S("MsgMarkedReviewed"));

        case "start":
            return Ok(await Post($"api/orders/{await OrderId(Need(1, "ID"))}/magazines/{int.Parse(Need(2, "No"))}/start"), S("MsgStarted"));
        case "pause":
            return Ok(await Post("api/scan/pause"), S("MsgPauseQueued"));
        case "stop":
            return Ok(await Post("api/scan/stop"), S("MsgStopped"));
        case "resume":
            return Ok(await Post($"api/scan/resume?mode={(skip ? "skip" : inPlace ? "in-place" : "retry")}"),
                skip ? S("MsgResumedSkip") : inPlace ? S("MsgResumedInPlace") : S("MsgResumed"));
        case "rescan":
            return Ok(await Post($"api/orders/{await OrderId(Need(1, "ID"))}/magazines/{int.Parse(Need(2, "No"))}/slides/{int.Parse(Need(3, "Slot"))}/rescan"), S("MsgRescanned"));

        case "rotate":
        {
            var res = await Post($"api/orders/{await OrderId(Need(1, "ID"))}/magazines/{int.Parse(Need(2, "No"))}/slides/{int.Parse(Need(3, "Slot"))}/rotate?delta={int.Parse(Need(4, "Delta"))}");
            return Ok(res, F("MsgRotatedFmt", res.GetProperty("rotation").GetInt32()));
        }

        case "undo-auto-rotate":
        {
            string posQ = Arg(3) is { } p ? $"?position={int.Parse(p)}" : "";
            var res = await Post($"api/orders/{await OrderId(Need(1, "ID"))}/magazines/{int.Parse(Need(2, "No"))}/slides/undo-auto-rotate{posQ}");
            return Ok(res, F("MsgUndoAutoRotateFmt", res.GetProperty("reverted").GetInt32()));
        }

        case "device":
        {
            string cmd = Need(1, "Command");
            string path = cmd switch
            {
                "connect" or "next" or "prev" or "reload" or "calibrate" => $"api/device/{cmd}",
                "goto" => $"api/device/goto?pos={int.Parse(Need(2, "Slot"))}",
                "set-position" => $"api/device/set-position?pos={int.Parse(Need(2, "Slot"))}",
                _ => throw new ArgumentException(F("ErrUnknownDeviceCmdFmt", cmd))
            };
            var result = await Post(path);
            if (json) return Raw(result);
            Console.WriteLine(result.TryGetProperty("currentSlide", out var cur)
                ? F("DevicePosFmt", cur.GetInt32(), result.GetProperty("lastFrame").GetBoolean() ? S("DeviceLastFrame") : "")
                : S("MsgDone"));
            return 0;
        }

        case "log":
        {
            var lines = await Get($"api/log?lines={(Arg(1) is { } n ? int.Parse(n) : 40)}");
            foreach (var line in lines.EnumerateArray()) Console.WriteLine(line.GetString());
            return 0;
        }

        case "sim":
            return Ok(await Post($"api/sim/{Need(1, "Kind")}?pos={int.Parse(Need(2, "Slot"))}"), S("MsgScheduled"));

        default:
            Console.Error.WriteLine(F("ErrUnknownCmdFmt", list[0]) + "\n");
            Console.Error.WriteLine(S("Help"));
            return 1;
    }
}
catch (HttpRequestException ex) when (ex.StatusCode is null)
{
    Console.Error.WriteLine(F("ErrUnreachableFmt", baseUrl, ex.Message));
    return 1;
}
catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or HttpRequestException)
{
    Console.Error.WriteLine(F("ErrPrefixFmt", ex.Message));
    return 1;
}

// ------------------------------------------------------------------ helpers

string? Arg(int i) => i < list.Count ? list[i] : null;
string Need(int i, string name) => Arg(i) ?? throw new ArgumentException(F("ErrMissingArgFmt", name));

async Task<JsonElement> Get(string path) => await Read(await http.GetAsync(path));

async Task<JsonElement> Post(string path, object? body = null) =>
    await Read(body is null ? await http.PostAsync(path, null) : await http.PostAsJsonAsync(path, body));

static async Task<JsonElement> Read(HttpResponseMessage response)
{
    string text = await response.Content.ReadAsStringAsync();
    JsonElement doc = default;
    if (text.Length > 0)
    {
        try
        {
            doc = JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"Unerwartete Antwort ({(int)response.StatusCode}): {text[..Math.Min(200, text.Length)]}");
        }
    }
    if (response.IsSuccessStatusCode) return doc;
    string message = doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty("error", out var e) ? e.GetString() ?? "" : $"HTTP {(int)response.StatusCode}";
    throw new InvalidOperationException(message);
}

async Task<string> OrderId(string idOrName)
{
    var orders = (await Get("api/orders")).EnumerateArray().ToList();
    var byId = orders.FirstOrDefault(o => Str(o, "id") == idOrName);
    if (byId.ValueKind == JsonValueKind.Object) return idOrName;
    var byName = orders.Where(o => string.Equals(Str(o, "customer"), idOrName, StringComparison.OrdinalIgnoreCase)).ToList();
    return byName.Count switch
    {
        1 => Str(byName[0], "id"),
        0 => throw new ArgumentException($"Kein Auftrag „{idOrName}“ gefunden."),
        _ => throw new ArgumentException($"Mehrere Aufträge heißen „{idOrName}“. Bitte die ID verwenden (slidepilot orders).")
    };
}

void PrintStatus(JsonElement s)
{
    if (json)
    {
        Raw(s);
        return;
    }
    string state = Str(s, "state");
    string device = $"{Str(s, "device")}{(s.GetProperty("deviceConnected").GetBoolean() ? "" : S("StatusNotConnected"))}";
    if (state == "Idle")
    {
        Console.WriteLine(F("StatusIdleFmt", device, Str(s, "message")).TrimEnd());
        return;
    }
    string finish = s.GetProperty("finishAt").ValueKind == JsonValueKind.String
        ? F("StatusFinishFmt", s.GetProperty("finishAt").GetDateTimeOffset().ToLocalTime().ToString("HH:mm"))
        : "";
    Console.WriteLine(F("StatusActiveFmt",
        state == "Paused" ? S("StatusPaused") : S("StatusRunning"),
        Str(s, "customer"), Str(s, "magazine"),
        s.GetProperty("position").GetInt32(), s.GetProperty("capacity").GetInt32(),
        s.GetProperty("scanned").GetInt32(), s.GetProperty("empty").GetInt32(),
        finish));
    if (state == "Paused") Console.WriteLine($"  {Str(s, "message")}");
}

int Ok(JsonElement result, string text)
{
    if (json) return Raw(result);
    Console.WriteLine(text);
    return 0;
}

static int Raw(JsonElement e)
{
    Console.WriteLine(JsonSerializer.Serialize(e, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    return 0;
}

static string Str(JsonElement e, string name) =>
    e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

string State(string s) => s switch
{
    "Open" => S("StateOpen"),
    "Running" => S("StateRunning"),
    "Paused" => S("StatePaused"),
    "Interrupted" => S("StateInterrupted"),
    "NeedsReview" => S("StateNeedsReview"),
    "Done" => S("StateDone"),
    _ => s
};

static bool Take(List<string> a, string flag) => a.Remove(flag);

static string? TakeValue(List<string> a, string flag)
{
    int i = a.IndexOf(flag);
    if (i < 0 || i + 1 >= a.Count) return null;
    string value = a[i + 1];
    a.RemoveRange(i, 2);
    return value;
}

static async Task<int> RunUsbProbeAsync()
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("`slidepilot probe` unterstützt derzeit nur Windows (usbscan.sys).");
        return 1;
    }

    var allDevices = UsbscanTransport.EnumerateDevices(filterKnownOnly: false);
    Console.WriteLine("## SlidePilot Hardware Probe");
    Console.WriteLine();
    Console.WriteLine($"Gefundene `usbscan.sys`-Geräte: {allDevices.Count}");
    foreach (var d in allDevices)
    {
        bool known = ScannerModelRegistry.IsSupportedUsbId(d.VendorId, d.ProductId);
        Console.WriteLine($"- `{d.DevicePath}`: `VID=0x{d.VendorId:X4}`, `PID=0x{d.ProductId:X4}`, `bcdDevice=0x{d.BcdDevice:X4}` {(known ? "(PIE/Reflecta)" : "(unbekannt)")}");
    }

    if (allDevices.Count == 0)
    {
        Console.WriteLine();
        Console.WriteLine("Kein Scanner unter `\\\\.\\Usbscan0..15` gefunden. Ist das Gerät eingeschaltet, per USB verbunden und der Windows-`usbscan.sys`-Treiber aktiv?");
        return 1;
    }

    var target = allDevices.FirstOrDefault(d => ScannerModelRegistry.IsSupportedUsbId(d.VendorId, d.ProductId), allDevices[0]);
    Console.WriteLine();
    Console.WriteLine($"Verbinde rein lesend mit `{target.DevicePath}` (kein Motortransport)...");
    try
    {
        using var scanner = PieScannerDevice.ConnectUsbscan(target.DevicePath);
        var inq = scanner.Inquiry;
        var st = await scanner.GetStatusAsync();
        var cal = await scanner.ReadCalibrationInfoAsync();
        byte[] block95 = await scanner.ReadHardwareParamBlockAsync();
        var calDesc = CalibrationDescriptor.ParseFromBlock95(block95);

        Console.WriteLine();
        Console.WriteLine("```text");
        Console.WriteLine($"Profile:       {scanner.Profile.DisplayName}");
        Console.WriteLine($"USB:           VID=0x{target.VendorId:X4} PID=0x{target.ProductId:X4} bcd=0x{target.BcdDevice:X4} Path={target.DevicePath}");
        Console.WriteLine($"Vendor/Prod:   '{inq.Vendor}' / '{inq.Product}' | Sig='{inq.Signature}'");
        Console.WriteLine($"Firmware:      '{inq.FirmwareVersion}' | ModelId=0x{inq.PieModelId:X4} | HwRev={inq.HardwareRevision} | Cap64=0x{inq.CapabilityFlags:X2}");
        Console.WriteLine($"Optical:       MaxDPI={inq.MaxOpticalDpi} | MaxWidth={inq.MaxOpticalScanWidthPx} px | ProfileDPIs=[{string.Join(", ", scanner.Profile.SupportedDpis)}]");
        Console.WriteLine($"Status (0xDD): Slide={st.CurrentSlideIndex} FeederReady={st.IsSlideFeederReady} LastFrame={st.IsLastFrame} Flags=0x{st.StatusFlags:X2} Raw={Convert.ToHexString(st.RawBytes)}");
        Console.WriteLine($"Calib  (0xD7): IT=[{string.Join(",", cal.IntegrationTime)}] Gain=[{string.Join(",", cal.Gain)}] ADC=[{string.Join(",", cal.AdcOffset)}] Light=0x{cal.Light:X2}");
        Console.WriteLine($"Block95:       Width={calDesc.WidthPx} px | Lines={calDesc.LineCount} | Bits={calDesc.BitsPerPixel}");
        Console.WriteLine($"INQUIRY[0x24..0x3F]: {Convert.ToHexString(inq.RawBytes.AsSpan(0x24, 0x1C))}");
        Console.WriteLine($"INQUIRY[0x60..0x7F]: {Convert.ToHexString(inq.RawBytes.AsSpan(0x60, 0x20))}");
        Console.WriteLine($"INQUIRY[0x80..0xA3]: {Convert.ToHexString(inq.RawBytes.AsSpan(0x80, 0x24))}");
        Console.WriteLine($"D7[60..102]:         {Convert.ToHexString(cal.RawBytes.AsSpan(60, 43))}");
        Console.WriteLine($"Block95[0..39]:      {Convert.ToHexString(block95.AsSpan(0, 40))}");
        Console.WriteLine("```");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Fehler beim Auslesen von {target.DevicePath}: {ex.Message}");
        Console.Error.WriteLine("Hinweis: Falls SlidePilot.App oder CyberView X noch laufen, zuerst schließen (USB-Zugriff ist exklusiv).");
        return 1;
    }
}
