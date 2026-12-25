using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// slidepilot-mcp: dependency-free MCP stdio server (JSON-RPC 2.0) bridging AI assistants
// to the running SlidePilot app's local HTTP API (including slide preview images).

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

string baseUrl = GetArg(args, "--url") ?? Environment.GetEnvironmentVariable("SLIDEPILOT_URL") ?? "http://localhost:8080";
using var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromMinutes(30) };
http.DefaultRequestHeaders.Add("X-SlidePilot", "1");

var jsonOut = new JsonSerializerOptions
{
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

string? line;
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    line = line.TrimStart('\uFEFF');
    JsonNode? req;
    try
    {
        req = JsonNode.Parse(line);
    }
    catch (JsonException ex)
    {
        WriteError(null, -32700, $"Parse error: {ex.Message}");
        continue;
    }
    if (req is not JsonObject obj) continue;

    JsonNode? id = obj["id"]?.DeepClone();
    string method = obj["method"]?.GetValue<string>() ?? "";
    JsonObject? @params = obj["params"] as JsonObject;

    // Notifications have no "id" and must not receive a response.
    if (id is null) continue;

    try
    {
        JsonNode result = method switch
        {
            "initialize" => HandleInitialize(@params),
            "ping" => new JsonObject(),
            "tools/list" => BuildToolList(),
            "tools/call" => await HandleToolCallAsync(http, @params),
            _ => throw new RpcException(-32601, $"Method not found: {method}")
        };
        WriteResult(id, result);
    }
    catch (RpcException ex)
    {
        WriteError(id, ex.Code, ex.Message);
    }
    catch (Exception ex)
    {
        WriteError(id, -32000, ex.Message);
    }
}

return 0;

void WriteResult(JsonNode id, JsonNode result)
{
    var resp = new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };
    Console.Out.WriteLine(resp.ToJsonString(jsonOut));
    Console.Out.Flush();
}

void WriteError(JsonNode? id, int code, string message)
{
    var resp = new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };
    Console.Out.WriteLine(resp.ToJsonString(jsonOut));
    Console.Out.Flush();
}

static JsonObject HandleInitialize(JsonObject? p)
{
    string proto = p?["protocolVersion"]?.GetValue<string>() ?? "2024-11-05";
    return new JsonObject
    {
        ["protocolVersion"] = proto,
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject()
        },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = "slidepilot-mcp",
            ["version"] = "1.1.0"
        }
    };
}

static JsonObject BuildToolList()
{
    var tools = new JsonArray
    {
        Tool("slidepilot_status", "Get current scanner connection, active magazine progress, ETA, and pause/error state.", Props()),
        Tool("slidepilot_list_magazines", "List all scanned, paused, interrupted, and completed slide magazines with folder paths and slide counts.", Props()),
        Tool("slidepilot_list_slides", "List all slide slots in a magazine with state, flags, rotation, and errors.",
            Props(("orderId", "string", "Batch/order ID from slidepilot_list_magazines"),
                  ("magazineNumber", "integer", "Magazine number")),
            "orderId", "magazineNumber"),
        Tool("slidepilot_start_batch", "Create a new slide magazine batch and immediately start scanning.",
            Props(("name", "string", "Optional magazine name (auto-numbered if omitted)"),
                  ("capacity", "integer", "Number of slide slots (e.g. 36, 50, 100)"),
                  ("dpi", "integer", "Resolution: 250, 500, 1000, 2500, or 5000"),
                  ("dust", "string", "Infrared dust removal: Off, Normal, or Strong"),
                  ("jpegQuality", "integer", "JPEG quality 1..100 (default 100)"),
                  ("jpegSubsampling", "string", "JPEG chroma subsampling: 'Yuv444' (4:4:4 full colour, default) or 'Yuv420' (4:2:0 compact, like CyberView X)"),
                  ("autoExposure", "boolean", "Enable Auto Exposure"),
                  ("autoContrast", "boolean", "Enable Auto Contrast"),
                  ("autoBalance", "boolean", "Enable Auto Balance"),
                  ("autoCrop", "boolean", "Enable IR Auto-Crop"),
                  ("keepRaw", "boolean", "Keep 16-bit raw TIFF + IR files"),
                  ("group", "string", "Optional folder group name (default: Stapel)")),
            "capacity"),
        Tool("slidepilot_pause", "Pause scanning after the current slide finishes.", Props()),
        Tool("slidepilot_resume", "Resume a paused scan (after clearing a jam or user pause).",
            Props(("mode", "string", "One of: 'retry' (default, retry transport), 'in-place' (slide was pushed in manually: sync counter without moving and scan), or 'skip' (skip current slot)"),
                  ("skip", "boolean", "Deprecated shorthand: if true, equivalent to mode='skip'."))),
        Tool("slidepilot_stop", "Stop the running or paused magazine scan. Progress is preserved and can be resumed later.", Props()),
        Tool("slidepilot_device", "Execute a manual scanner hardware command (only when not actively scanning).",
            Props(("action", "string", "One of: connect, next, prev, goto, reload, calibrate"),
                  ("position", "integer", "Target slide slot (required when action is 'goto')")),
            "action"),
        Tool("slidepilot_slide_action", "Rescan, rotate, redevelop, or mark empty a single slide slot.",
            Props(("orderId", "string", "Batch/order ID"),
                  ("magazineNumber", "integer", "Magazine number"),
                  ("position", "integer", "Slide slot position (1..capacity)"),
                  ("action", "string", "One of: rescan, rotate, empty, redevelop"),
                  ("delta", "integer", "Clockwise rotation delta in degrees for action='rotate' (e.g. 90, -90, 180)"),
                  ("autoRotated", "boolean", "For action='rotate': mark as auto-rotated so it can be reviewed or undone (default false)")),
            "orderId", "magazineNumber", "position", "action"),
        Tool("slidepilot_get_slide_preview", "Fetch a scanned slide's JPEG preview image for visual AI inspection (rotation, framing, dust, quality).",
            Props(("orderId", "string", "Batch/order ID"),
                  ("magazineNumber", "integer", "Magazine number"),
                  ("position", "integer", "Slide slot position"),
                  ("size", "string", "Optional: 'klein' (thumbnail, default) or 'vorschau' (larger preview)")),
            "orderId", "magazineNumber", "position"),
        Tool("slidepilot_get_contact_sheet", "Fetch a labeled JPEG contact sheet grid (#001..#025) of a magazine page so you can inspect orientation of up to 25 slides in a single image.",
            Props(("orderId", "string", "Batch/order ID"),
                  ("magazineNumber", "integer", "Magazine number"),
                  ("page", "integer", "1-based page number (default 1)"),
                  ("perPage", "integer", "Slides per contact sheet page, 1..36 (default 25)")),
            "orderId", "magazineNumber"),
        Tool("slidepilot_rotate_batch", "Rotate multiple slides in a magazine in one call (ideal after inspecting a contact sheet). Marks slides as auto-rotated by default so the user can verify or undo them.",
            new JsonObject
            {
                ["orderId"] = new JsonObject { ["type"] = "string", ["description"] = "Batch/order ID" },
                ["magazineNumber"] = new JsonObject { ["type"] = "integer", ["description"] = "Magazine number" },
                ["autoRotated"] = new JsonObject { ["type"] = "boolean", ["description"] = "Mark rotated slides as auto-rotated for Review tab undo (default true)" },
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "List of { position, delta } clockwise rotations (delta: 90, 180, 270, or -90)",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["position"] = new JsonObject { ["type"] = "integer", ["description"] = "1-based slide slot number" },
                            ["delta"] = new JsonObject { ["type"] = "integer", ["description"] = "Clockwise degrees: 90, 180, 270, or -90" }
                        },
                        ["required"] = new JsonArray { "position", "delta" }
                    }
                }
            },
            "orderId", "magazineNumber", "items"),
        Tool("slidepilot_undo_auto_rotate", "Undo automatic/AI rotation on a single slide (if position is given) or on all auto-rotated slides in a magazine.",
            Props(("orderId", "string", "Batch/order ID"),
                  ("magazineNumber", "integer", "Magazine number"),
                  ("position", "integer", "Optional 1-based slide slot; omit to revert all auto-rotated slides in the magazine")),
            "orderId", "magazineNumber"),
        Tool("slidepilot_magazine_action", "Rename a magazine, mark it as reviewed/unreviewed, purge its raw TIFF + preview cache (keeping JPEGs), or remove it from the list (keeping files on disk).",
            Props(("orderId", "string", "Batch/order ID"),
                  ("magazineNumber", "integer", "Magazine number"),
                  ("action", "string", "One of: rename, mark-reviewed, unmark-reviewed, purge-raw, remove-from-list"),
                  ("name", "string", "New magazine name (required when action='rename')"),
                  ("includePreviews", "boolean", "For action='purge-raw': also delete _vorschau preview/thumb cache (default true)")),
            "orderId", "magazineNumber", "action"),
        Tool("slidepilot_log", "Read recent SlidePilot engine and hardware log entries.",
            Props(("lines", "integer", "Number of log lines to return (default 50, max 500)")))
    };
    return new JsonObject { ["tools"] = tools };
}

static async Task<JsonObject> HandleToolCallAsync(HttpClient http, JsonObject? p)
{
    string name = p?["name"]?.GetValue<string>() ?? throw new RpcException(-32602, "Missing tool name.");
    var a = p?["arguments"] as JsonObject ?? new JsonObject();

    try
    {
        switch (name)
        {
            case "slidepilot_status":
                return TextResult(await GetTextAsync(http, "api/status"));

            case "slidepilot_list_magazines":
                return TextResult(await GetTextAsync(http, "api/magazines"));

            case "slidepilot_list_slides":
                return TextResult(await GetTextAsync(http, $"api/orders/{NeedStr(a, "orderId")}/magazines/{NeedInt(a, "magazineNumber")}/slides"));

            case "slidepilot_start_batch":
            {
                var body = new
                {
                    name = OptStr(a, "name"),
                    capacity = NeedInt(a, "capacity"),
                    group = OptStr(a, "group"),
                    dpi = OptInt(a, "dpi"),
                    dust = OptStr(a, "dust"),
                    jpegQuality = OptInt(a, "jpegQuality"),
                    jpegSubsampling = OptStr(a, "jpegSubsampling"),
                    autoExposure = OptBool(a, "autoExposure"),
                    autoContrast = OptBool(a, "autoContrast"),
                    autoBalance = OptBool(a, "autoBalance"),
                    autoCrop = OptBool(a, "autoCrop"),
                    keepRaw = OptBool(a, "keepRaw")
                };
                return TextResult(await PostTextAsync(http, "api/batch/start", body));
            }

            case "slidepilot_pause":
                return TextResult(await PostTextAsync(http, "api/scan/pause"));

            case "slidepilot_resume":
            {
                string mode = OptStr(a, "mode")?.ToLowerInvariant()
                    ?? (OptBool(a, "skip") == true ? "skip" : "retry");
                return TextResult(await PostTextAsync(http, $"api/scan/resume?mode={Uri.EscapeDataString(mode)}"));
            }

            case "slidepilot_stop":
                return TextResult(await PostTextAsync(http, "api/scan/stop"));

            case "slidepilot_device":
            {
                string action = NeedStr(a, "action").ToLowerInvariant();
                string path = action switch
                {
                    "connect" or "next" or "prev" or "reload" or "calibrate" => $"api/device/{action}",
                    "goto" => $"api/device/goto?pos={NeedInt(a, "position")}",
                    _ => throw new ArgumentException($"Unknown device action '{action}'.")
                };
                return TextResult(await PostTextAsync(http, path));
            }

            case "slidepilot_slide_action":
            {
                string oid = NeedStr(a, "orderId");
                int mag = NeedInt(a, "magazineNumber");
                int pos = NeedInt(a, "position");
                string action = NeedStr(a, "action").ToLowerInvariant();
                string path = action switch
                {
                    "rescan" => $"api/orders/{oid}/magazines/{mag}/slides/{pos}/rescan",
                    "rotate" => $"api/orders/{oid}/magazines/{mag}/slides/{pos}/rotate?delta={OptInt(a, "delta") ?? 90}&autoRotated={(OptBool(a, "autoRotated") == true ? "true" : "false")}",
                    "empty" => $"api/orders/{oid}/magazines/{mag}/slides/{pos}/empty",
                    "redevelop" => $"api/orders/{oid}/magazines/{mag}/slides/{pos}/redevelop",
                    _ => throw new ArgumentException($"Unknown slide action '{action}'.")
                };
                return TextResult(await PostTextAsync(http, path));
            }

            case "slidepilot_get_contact_sheet":
            {
                string oid = NeedStr(a, "orderId");
                int mag = NeedInt(a, "magazineNumber");
                int page = OptInt(a, "page") ?? 1;
                int perPage = OptInt(a, "perPage") ?? 25;
                using var resp = await http.GetAsync($"api/orders/{oid}/magazines/{mag}/contact-sheet?page={page}&perPage={perPage}");
                if (!resp.IsSuccessStatusCode)
                {
                    string err = await resp.Content.ReadAsStringAsync();
                    return ErrorResult(ExtractError(err, (int)resp.StatusCode));
                }
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                string pCur = Header(resp, "X-Page") ?? page.ToString();
                string pTot = Header(resp, "X-Total-Pages") ?? "?";
                string pFirst = Header(resp, "X-First-Position") ?? "?";
                string pLast = Header(resp, "X-Last-Position") ?? "?";
                string scanned = Header(resp, "X-Scanned-Positions") ?? "";
                return new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = $"Contact sheet page {pCur}/{pTot}: slots #{pFirst}–#{pLast} (scanned: {(string.IsNullOrEmpty(scanned) ? "none" : scanned)})."
                        },
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = Convert.ToBase64String(bytes),
                            ["mimeType"] = "image/jpeg"
                        }
                    }
                };
            }

            case "slidepilot_rotate_batch":
            {
                string oid = NeedStr(a, "orderId");
                int mag = NeedInt(a, "magazineNumber");
                bool autoRotated = OptBool(a, "autoRotated") ?? true;
                if (a["items"] is not JsonArray arr)
                    throw new ArgumentException("Missing required array parameter 'items'.");
                var items = new List<object>();
                foreach (var node in arr)
                {
                    if (node is not JsonObject itemObj) continue;
                    items.Add(new { position = NeedInt(itemObj, "position"), delta = NeedInt(itemObj, "delta") });
                }
                return TextResult(await PostTextAsync(http, $"api/orders/{oid}/magazines/{mag}/slides/rotate-batch", new { items, autoRotated }));
            }

            case "slidepilot_undo_auto_rotate":
            {
                string oid = NeedStr(a, "orderId");
                int mag = NeedInt(a, "magazineNumber");
                int? pos = OptInt(a, "position");
                string path = $"api/orders/{oid}/magazines/{mag}/slides/undo-auto-rotate" + (pos is not null ? $"?position={pos.Value}" : "");
                return TextResult(await PostTextAsync(http, path));
            }

            case "slidepilot_magazine_action":
            {
                string oid = NeedStr(a, "orderId");
                int mag = NeedInt(a, "magazineNumber");
                string action = NeedStr(a, "action").ToLowerInvariant();
                if (action == "rename")
                {
                    string newName = NeedStr(a, "name");
                    return TextResult(await PostTextAsync(http, $"api/orders/{oid}/magazines/{mag}/rename", new { name = newName }));
                }
                string path = action switch
                {
                    "mark-reviewed" => $"api/orders/{oid}/magazines/{mag}/review?done=true",
                    "unmark-reviewed" => $"api/orders/{oid}/magazines/{mag}/review?done=false",
                    "purge-raw" => $"api/orders/{oid}/magazines/{mag}/purge-raw?includePreviews={(OptBool(a, "includePreviews") ?? true ? "true" : "false")}",
                    "remove-from-list" => $"api/orders/{oid}/magazines/{mag}/remove-from-list",
                    _ => throw new ArgumentException($"Unknown magazine action '{action}'.")
                };
                return TextResult(await PostTextAsync(http, path));
            }

            case "slidepilot_get_slide_preview":
            {
                string oid = NeedStr(a, "orderId");
                int mag = NeedInt(a, "magazineNumber");
                int pos = NeedInt(a, "position");
                string kind = OptStr(a, "size") is "vorschau" ? "vorschau" : "klein";
                using var resp = await http.GetAsync($"media/{oid}/{mag}/{pos}/{kind}");
                if (!resp.IsSuccessStatusCode)
                {
                    return ErrorResult($"Preview not found (HTTP {(int)resp.StatusCode}) for {oid}/mag {mag}/slot {pos}.");
                }
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                return new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = Convert.ToBase64String(bytes),
                            ["mimeType"] = "image/jpeg"
                        }
                    }
                };
            }

            case "slidepilot_log":
            {
                int lines = OptInt(a, "lines") ?? 50;
                return TextResult(await GetTextAsync(http, $"api/log?lines={Math.Clamp(lines, 1, 500)}"));
            }

            default:
                throw new RpcException(-32602, $"Unknown tool: {name}");
        }
    }
    catch (HttpRequestException ex)
    {
        return ErrorResult($"SlidePilot app is not reachable ({ex.Message}). Make sure SlidePilot is running.");
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        return ErrorResult(ex.Message);
    }
}

static async Task<string> GetTextAsync(HttpClient http, string path)
{
    using var resp = await http.GetAsync(path);
    string text = await resp.Content.ReadAsStringAsync();
    if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(ExtractError(text, (int)resp.StatusCode));
    return text;
}

static async Task<string> PostTextAsync(HttpClient http, string path, object? body = null)
{
    using var resp = body is null ? await http.PostAsync(path, null) : await http.PostAsJsonAsync(path, body);
    string text = await resp.Content.ReadAsStringAsync();
    if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(ExtractError(text, (int)resp.StatusCode));
    return text;
}

static string ExtractError(string text, int status)
{
    try
    {
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e))
            return e.GetString() ?? $"HTTP {status}";
    }
    catch { /* ignore */ }
    return string.IsNullOrWhiteSpace(text) ? $"HTTP {status}" : text;
}

static JsonObject TextResult(string text) => new()
{
    ["content"] = new JsonArray
    {
        new JsonObject { ["type"] = "text", ["text"] = text }
    }
};

static JsonObject ErrorResult(string text) => new()
{
    ["isError"] = true,
    ["content"] = new JsonArray
    {
        new JsonObject { ["type"] = "text", ["text"] = text }
    }
};

static JsonObject Tool(string name, string description, JsonObject properties, params string[] required)
{
    var schema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = properties
    };
    if (required.Length > 0)
    {
        var req = new JsonArray();
        foreach (string r in required) req.Add(r);
        schema["required"] = req;
    }
    return new JsonObject
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = schema
    };
}

static JsonObject Props(params (string Name, string Type, string Desc)[] items)
{
    var o = new JsonObject();
    foreach (var (n, t, d) in items)
        o[n] = new JsonObject { ["type"] = t, ["description"] = d };
    return o;
}

static string NeedStr(JsonObject a, string key) =>
    OptStr(a, key) ?? throw new ArgumentException($"Missing required parameter '{key}'.");

static string? OptStr(JsonObject a, string key) =>
    a[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

static int NeedInt(JsonObject a, string key) =>
    OptInt(a, key) ?? throw new ArgumentException($"Missing required integer parameter '{key}'.");

static int? OptInt(JsonObject a, string key) =>
    a[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

static bool? OptBool(JsonObject a, string key) =>
    a[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

static string? Header(HttpResponseMessage resp, string name) =>
    resp.Headers.TryGetValues(name, out var vals) ? vals.FirstOrDefault() : null;

static string? GetArg(string[] a, string name)
{
    int idx = Array.IndexOf(a, name);
    return idx >= 0 && idx + 1 < a.Length ? a[idx + 1] : null;
}

sealed class RpcException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}
