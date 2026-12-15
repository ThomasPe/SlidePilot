using System.Net.Http.Json;
using System.Text.Json;
using SlidePilot.Core.Models;
using SlidePilot.Core.Protocol;
using SlidePilot.Core.Transport;

// slidepilot: command line for the running SlidePilot app. Talks to its local HTTP interface,
// so everything goes through the same scan engine as the UI.

const string Help = """
    slidepilot-cli – Kommandozeile für die laufende SlidePilot-App

      slidepilot-cli status                                  Zustand des Scanners und des laufenden Magazins
      slidepilot-cli watch                                   Zustand alle 2 s, endet bei Pause oder Ende (Exit-Code 2 bei Pause)
      slidepilot-cli probe                                   Rein lesender USB-Hardware-Dump (INQUIRY/0xDD/0xD7/Block95) für neue Modelle
      slidepilot-cli batch <Name> <Größe> [--dpi N] [--quality N] [--subsampling 444|420]   Neues Magazin anlegen und direkt starten
      slidepilot-cli magazines                               Alle Magazine mit Stand und Ordnerpfad
      slidepilot-cli pause | stop
      slidepilot-cli resume [--skip]                         Fortsetzen; --skip überspringt das aktuelle Fach
      slidepilot-cli device connect|next|prev|reload|calibrate
      slidepilot-cli device goto <Fach>
      slidepilot-cli log [Zeilen]
      slidepilot-cli sim stau|lesefehler|leer|dunkel <Fach>  (nur Simulator)

    Erweitert (Stapel/Gruppen):
      slidepilot-cli orders | order new <Name> [--dpi N] | order show <ID>
      slidepilot-cli magazine add <ID> <Name> <Größe> | start <ID> <Nr> | rescan <ID> <Nr> <Fach>

    Optionen: --url http://localhost:8080 (oder Umgebungsvariable SLIDEPILOT_URL), --json
    """;

var list = args.ToList();
bool json = Take(list, "--json");
string baseUrl = TakeValue(list, "--url") ?? Environment.GetEnvironmentVariable("SLIDEPILOT_URL") ?? "http://localhost:8080";
string? dpi = TakeValue(list, "--dpi");
string? quality = TakeValue(list, "--quality");
string? subsampling = TakeValue(list, "--subsampling");
bool skip = Take(list, "--skip");

if (list.Count == 0 || list[0] is "help" or "--help" or "-h")
{
    Console.WriteLine(Help);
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
            string name = Need(1, "Magazinname");
            int cap = int.Parse(Need(2, "Größe"));
            var started = await Post("api/batch/start", new
            {
                name,
                capacity = cap,
                dpi = dpi is null ? (int?)null : int.Parse(dpi),
                jpegQuality = quality is null ? (int?)null : int.Parse(quality),
                jpegSubsampling = subsampling
            });
            if (json) return Raw(started);
            Console.WriteLine($"Gestartet: {Str(started, "name")} ({cap} Fächer) → {Str(started, "folder")}");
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
                Console.WriteLine($"{Str(o, "id")}  {Str(o, "customer"),-24} {o.GetProperty("done").GetInt32()} von {o.GetProperty("slots").GetInt32()} Fächern, {o.GetProperty("dpi").GetInt32()} dpi");
            }
            return 0;
        }

        case "order" when Arg(1) == "new":
        {
            var created = await Post("api/orders", new { customer = Need(2, "Kunde"), dpi = dpi is null ? (int?)null : int.Parse(dpi) });
            if (json) return Raw(created);
            Console.WriteLine($"Auftrag angelegt: {Str(created, "id")} ({Str(created, "customer")})");
            return 0;
        }

        case "order" when Arg(1) == "show":
        {
            var order = await Get($"api/orders/{await OrderId(Need(2, "Auftrag"))}");
            if (json) return Raw(order);
            Console.WriteLine($"{Str(order, "customer")} ({Str(order, "id")})");
            foreach (var m in order.GetProperty("magazines").EnumerateArray())
            {
                var slides = m.GetProperty("slides").EnumerateArray().ToList();
                int scanned = slides.Count(x => Str(x, "state") == "Scanned"), empty = slides.Count(x => Str(x, "state") == "Empty"), failed = slides.Count(x => Str(x, "state") == "Failed");
                Console.WriteLine($"  {m.GetProperty("number").GetInt32():D2}  {Str(m, "name"),-28} {m.GetProperty("capacity").GetInt32(),3}  {State(Str(m, "state")),-16} {scanned} Dias, {empty} leer, {failed} fehlgeschlagen");
            }
            return 0;
        }

        case "magazine" when Arg(1) == "add":
        {
            var mag = await Post($"api/orders/{await OrderId(Need(2, "Auftrag"))}/magazines", new { name = Need(3, "Name"), capacity = int.Parse(Need(4, "Größe")) });
            if (json) return Raw(mag);
            Console.WriteLine($"Magazin {mag.GetProperty("number").GetInt32():D2} „{Str(mag, "name")}“ hinzugefügt.");
            return 0;
        }

        case "start":
            return Ok(await Post($"api/orders/{await OrderId(Need(1, "Auftrag"))}/magazines/{int.Parse(Need(2, "Magazin-Nr"))}/start"), "Gestartet.");
        case "pause":
            return Ok(await Post("api/scan/pause"), "Pause nach dem laufenden Dia.");
        case "stop":
            return Ok(await Post("api/scan/stop"), "Gestoppt.");
        case "resume":
            return Ok(await Post($"api/scan/resume?mode={(skip ? "skip" : "retry")}"), skip ? "Weiter mit dem nächsten Fach." : "Fortgesetzt.");
        case "rescan":
            return Ok(await Post($"api/orders/{await OrderId(Need(1, "Auftrag"))}/magazines/{int.Parse(Need(2, "Magazin-Nr"))}/slides/{int.Parse(Need(3, "Fach"))}/rescan"), "Nachgescannt.");

        case "device":
        {
            string cmd = Need(1, "Befehl");
            string path = cmd switch
            {
                "connect" or "next" or "prev" or "reload" or "calibrate" => $"api/device/{cmd}",
                "goto" => $"api/device/goto?pos={int.Parse(Need(2, "Fach"))}",
                _ => throw new ArgumentException($"Unbekannter Gerätebefehl „{cmd}“.")
            };
            var result = await Post(path);
            if (json) return Raw(result);
            Console.WriteLine(result.TryGetProperty("currentSlide", out var cur)
                ? $"Scanner steht auf Fach {cur.GetInt32()}{(result.GetProperty("lastFrame").GetBoolean() ? " (letztes Dia)" : "")}."
                : "Erledigt.");
            return 0;
        }

        case "log":
        {
            var lines = await Get($"api/log?lines={(Arg(1) is { } n ? int.Parse(n) : 40)}");
            foreach (var line in lines.EnumerateArray()) Console.WriteLine(line.GetString());
            return 0;
        }

        case "sim":
            return Ok(await Post($"api/sim/{Need(1, "Art")}?pos={int.Parse(Need(2, "Fach"))}"), "Vorgemerkt.");

        default:
            Console.Error.WriteLine($"Unbekannter Befehl „{list[0]}“.\n");
            Console.Error.WriteLine(Help);
            return 1;
    }
}
catch (HttpRequestException ex) when (ex.StatusCode is null)
{
    Console.Error.WriteLine($"SlidePilot ist unter {baseUrl} nicht erreichbar. Läuft die App? ({ex.Message})");
    return 1;
}
catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or HttpRequestException)
{
    Console.Error.WriteLine($"Fehler: {ex.Message}");
    return 1;
}

// ------------------------------------------------------------------ helpers

string? Arg(int i) => i < list.Count ? list[i] : null;
string Need(int i, string name) => Arg(i) ?? throw new ArgumentException($"Angabe fehlt: {name}. Hilfe: slidepilot help");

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
    string device = $"{Str(s, "device")}{(s.GetProperty("deviceConnected").GetBoolean() ? "" : " (nicht verbunden)")}";
    if (state == "Idle")
    {
        Console.WriteLine($"Bereit. Scanner: {device}. {Str(s, "message")}".TrimEnd());
        return;
    }
    string finish = s.GetProperty("finishAt").ValueKind == JsonValueKind.String
        ? $", fertig um {s.GetProperty("finishAt").GetDateTimeOffset().ToLocalTime():HH:mm}"
        : "";
    Console.WriteLine($"{(state == "Paused" ? "PAUSIERT" : "Läuft")}: {Str(s, "customer")} / {Str(s, "magazine")}, Fach {s.GetProperty("position").GetInt32()} von {s.GetProperty("capacity").GetInt32()}, "
                      + $"{s.GetProperty("scanned").GetInt32()} gesichert, {s.GetProperty("empty").GetInt32()} leer{finish}");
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

static string State(string s) => s switch
{
    "Open" => "offen",
    "Running" => "läuft",
    "Paused" => "pausiert",
    "Interrupted" => "unterbrochen",
    "NeedsReview" => "zu kontrollieren",
    "Done" => "fertig",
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
