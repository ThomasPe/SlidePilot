using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SlidePilot.Engine;

/// <summary>Folder and file names. One place, so numbering can never drift from the slot position.</summary>
public static class Naming
{
    private static readonly char[] Invalid = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    /// <summary>Makes a text safe as a Windows folder or file name.</summary>
    public static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            sb.Append(c < 32 || Array.IndexOf(Invalid, c) >= 0 ? '-' : c);
        }
        string s = sb.ToString().TrimEnd('.', ' ');
        return s.Length == 0 ? "Unbenannt" : s;
    }

    /// <summary>Whitespace-insensitive key for duplicate magazine name detection (e.g. "Magazin 19A" == "Magazin 19 A").</summary>
    public static string NormalizeNameKey(string name) =>
        string.Concat(Sanitize(name).Where(c => !char.IsWhiteSpace(c)));

    public static string OrderFolder(DateTimeOffset createdAt, string customer) => $"{createdAt:yyyy-MM} {Sanitize(customer)}";
    public static string MagazineFolder(Magazine m) => $"{m.Number:D2} {Sanitize(m.Name)}";
    public static string JpegFile(Magazine m, int position) => $"{Sanitize(m.Name)}_{position:D3}.jpg";
    public static string RawFile(int position) => $"{position:D3}.tif";
    public static string InfraredFile(int position) => $"{position:D3}_ir.tif";
    public static string PreviewFile(int position) => $"{position:D3}.jpg";
    public static string ThumbFile(int position) => $"{position:D3}_k.jpg";

    public const string RawFolder = "_roh";
    public const string PreviewFolder = "_vorschau";
    public const string JournalFile = "auftrag.json";
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Writes via a temp file and rename, so a crash never leaves half a journal.</summary>
    public static void WriteAtomic<T>(string path, T value)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    public static T? Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path, Encoding.UTF8), Options);
}

/// <summary>Orders on disk: one folder per order with <c>auftrag.json</c> as journal.</summary>
public sealed class OrderStore
{
    private readonly object _gate = new();
    private readonly List<Order> _orders = [];

    public string Root { get; }
    public string OrdersRoot => Path.Combine(Root, "Aufträge");

    public OrderStore(string root)
    {
        Root = root;
        Directory.CreateDirectory(OrdersRoot);
        Load();
    }

    private void Load()
    {
        foreach (string dir in Directory.EnumerateDirectories(OrdersRoot))
        {
            string journal = Path.Combine(dir, Naming.JournalFile);
            if (!File.Exists(journal)) continue;
            try
            {
                var order = Json.Read<Order>(journal);
                if (order is null) continue;
                order.FolderName = Path.GetFileName(dir);
                // A magazine can only be "running" or "paused" while an engine works on it.
                // After a restart those states mean the app died mid-magazine.
                foreach (var m in order.Magazines)
                {
                    if (m.State is MagazineState.Running or MagazineState.Paused) m.State = MagazineState.Interrupted;
                }
                _orders.Add(order);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // A damaged journal must not block the other orders. It stays on disk for inspection.
                LoadErrors.Add($"{journal}: {ex.Message}");
            }
        }
    }

    public List<string> LoadErrors { get; } = [];

    public IReadOnlyList<Order> Orders
    {
        get { lock (_gate) return _orders.OrderByDescending(o => o.CreatedAt).ToList(); }
    }

    public Order? Find(string id)
    {
        lock (_gate) return _orders.FirstOrDefault(o => o.Id == id);
    }

    /// <summary>
    /// Returns the existing batch container for <paramref name="groupName"/> (default: "Stapel") or creates it.
    /// Keeps the batch-first workflow free of customer/order bureaucracy while preserving the full journal format.
    /// </summary>
    public Order GetOrCreateBatchGroup(string? groupName, ScanSettings defaults)
    {
        string name = string.IsNullOrWhiteSpace(groupName) ? "Stapel" : groupName.Trim();
        lock (_gate)
        {
            var existing = _orders
                .OrderByDescending(o => o.CreatedAt)
                .FirstOrDefault(o => string.Equals(o.Customer, name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) return existing;
        }
        return Create(name, defaults);
    }

    /// <summary>Suggests the next unused magazine name like "Magazin 01", "Magazin 02", ...</summary>
    public string SuggestNextMagazineName(string? groupName = null)
    {
        string name = string.IsNullOrWhiteSpace(groupName) ? "Stapel" : groupName.Trim();
        lock (_gate)
        {
            var existing = _orders
                .OrderByDescending(o => o.CreatedAt)
                .FirstOrDefault(o => string.Equals(o.Customer, name, StringComparison.OrdinalIgnoreCase));
            int next = existing is null
                ? 1
                : Math.Max(existing.NextMagazineNumber, existing.Magazines.Count == 0 ? 1 : existing.Magazines.Max(m => m.Number) + 1);
            string? orderDir = existing is null ? null : OrderDir(existing);
            while (existing is not null && (
                       existing.Magazines.Any(m => string.Equals(Naming.Sanitize(m.Name), $"Magazin {next:D2}", StringComparison.OrdinalIgnoreCase))
                       || (orderDir is not null && Directory.Exists(orderDir)
                           && Directory.EnumerateDirectories(orderDir).Any(d =>
                               Path.GetFileName(d).EndsWith($" Magazin {next:D2}", StringComparison.OrdinalIgnoreCase)))))
            {
                next++;
            }
            return $"Magazin {next:D2}";
        }
    }

    public Order Create(string customer, ScanSettings settings, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(customer)) throw new ArgumentException("Kundenname fehlt.");
        lock (_gate)
        {
            var created = now ?? DateTimeOffset.Now;
            string folder = Naming.OrderFolder(created, customer);
            string unique = folder;
            for (int i = 2; Directory.Exists(Path.Combine(OrdersRoot, unique)); i++) unique = $"{folder} ({i})";

            var order = new Order
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Customer = customer.Trim(),
                CreatedAt = created,
                FolderName = unique,
                Settings = settings.Clone()
            };
            Directory.CreateDirectory(OrderDir(order));
            _orders.Add(order);
            SaveLocked(order);
            return order;
        }
    }

    public Magazine AddMagazine(Order order, string name, int capacity)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Magazinname fehlt.");
        if (capacity is < 1 or > 200) throw new ArgumentException("Magazingröße muss zwischen 1 und 200 liegen.");
        lock (_gate)
        {
            string key = Naming.NormalizeNameKey(name);
            if (order.Magazines.Any(m => string.Equals(Naming.NormalizeNameKey(m.Name), key, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"Ein Magazin mit dem Namen „{name}“ gibt es in diesem Auftrag schon.");
            }
            int nextNum = Math.Max(
                order.NextMagazineNumber,
                order.Magazines.Count == 0 ? 1 : order.Magazines.Max(m => m.Number) + 1);
            var mag = new Magazine
            {
                Number = nextNum,
                Name = name.Trim(),
                Capacity = capacity,
                Slides = Enumerable.Range(1, capacity).Select(p => new SlideRecord { Position = p }).ToList()
            };
            while (Directory.Exists(MagazineDir(order, mag)))
            {
                mag.Number++;
            }
            order.NextMagazineNumber = mag.Number + 1;
            // Replace the list instead of adding, so readers on other threads never see a list being modified.
            order.Magazines = [.. order.Magazines, mag];
            SaveLocked(order);
            return mag;
        }
    }

    /// <summary>
    /// Renames a non-active magazine in <c>auftrag.json</c> and renames its delivery folder, delivery JPEGs,
    /// <c>_roh</c> folder, and <c>_vorschau</c> folder consistently.
    /// </summary>
    public void RenameMagazine(Order order, int number, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("Magazinname fehlt.");
        string trimmed = newName.Trim();
        lock (_gate)
        {
            var mag = order.Magazine(number) ?? throw new ArgumentException("Magazin nicht gefunden.");
            if (mag.State is MagazineState.Running or MagazineState.Paused)
                throw new InvalidOperationException("Ein laufendes oder pausiertes Magazin kann nicht umbenannt werden.");
            if (string.Equals(mag.Name, trimmed, StringComparison.Ordinal)) return;

            string newKey = Naming.NormalizeNameKey(trimmed);
            if (order.Magazines.Any(m => m.Number != number
                && string.Equals(Naming.NormalizeNameKey(m.Name), newKey, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"Ein Magazin mit dem Namen „{trimmed}“ gibt es in diesem Auftrag schon.");
            }

            string oldClean = Naming.Sanitize(mag.Name);
            string newClean = Naming.Sanitize(trimmed);
            string oldMagDir = MagazineDir(order, mag);
            string oldRawDir = RawDir(order, mag);
            string oldPrevDir = PreviewDir(order, mag);

            var previewMag = new Magazine { Number = mag.Number, Name = trimmed };
            string newMagDir = MagazineDir(order, previewMag);
            string newRawDir = RawDir(order, previewMag);
            string newPrevDir = PreviewDir(order, previewMag);

            if (!string.Equals(oldMagDir, newMagDir, StringComparison.OrdinalIgnoreCase) && Directory.Exists(newMagDir))
                throw new InvalidOperationException($"Zielordner „{Path.GetFileName(newMagDir)}“ existiert bereits.");

            MoveDirSafe(oldMagDir, newMagDir);
            MoveDirSafe(oldRawDir, newRawDir);
            MoveDirSafe(oldPrevDir, newPrevDir);

            // Rename delivery JPEGs inside the magazine folder so filenames match the new magazine name.
            if (Directory.Exists(newMagDir) && !string.Equals(oldClean, newClean, StringComparison.Ordinal))
            {
                string oldPrefix = oldClean + "_";
                string newPrefix = newClean + "_";
                foreach (string file in Directory.EnumerateFiles(newMagDir, "*.jpg").ToList())
                {
                    string fileName = Path.GetFileName(file);
                    if (!fileName.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string target = Path.Combine(newMagDir, newPrefix + fileName[oldPrefix.Length..]);
                    MoveFileSafe(file, target);
                }
            }

            mag.Name = trimmed;
            SaveLocked(order);
        }
    }

    private static void MoveDirSafe(string src, string dst)
    {
        if (!Directory.Exists(src) || string.Equals(src, dst, StringComparison.Ordinal)) return;
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            string tmp = src + ".rename-" + Guid.NewGuid().ToString("N")[..6];
            Directory.Move(src, tmp);
            Directory.Move(tmp, dst);
        }
        else
        {
            Directory.Move(src, dst);
        }
    }

    private static void MoveFileSafe(string src, string dst)
    {
        if (string.Equals(src, dst, StringComparison.Ordinal)) return;
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            string tmp = src + ".rename-" + Guid.NewGuid().ToString("N")[..6];
            File.Move(src, tmp);
            File.Move(tmp, dst);
        }
        else
        {
            File.Move(src, dst, overwrite: false);
        }
    }

    /// <summary>Removes a magazine that has not been scanned yet.</summary>
    public void RemoveMagazine(Order order, int number)
    {
        lock (_gate)
        {
            var mag = order.Magazine(number) ?? throw new ArgumentException("Magazin nicht gefunden.");
            if (mag.State != MagazineState.Open || mag.HandledCount > 0)
            {
                throw new InvalidOperationException("Nur ungescannte Magazine lassen sich entfernen.");
            }
            order.NextMagazineNumber = Math.Max(order.NextMagazineNumber, order.Magazines.Max(m => m.Number) + 1);
            order.Magazines = order.Magazines.Where(m => m.Number != number).ToList();
            SaveLocked(order);
        }
    }

    /// <summary>
    /// Removes a magazine entry from <c>auftrag.json</c> without deleting any scanned JPEG files on disk.
    /// Keeps <see cref="Order.NextMagazineNumber"/> monotonic so future magazines never collide with existing folders.
    /// </summary>
    public void RemoveFromList(Order order, int number)
    {
        lock (_gate)
        {
            var mag = order.Magazine(number) ?? throw new ArgumentException("Magazin nicht gefunden.");
            if (mag.State is MagazineState.Running or MagazineState.Paused)
                throw new InvalidOperationException("Ein laufendes oder pausiertes Magazin kann nicht entfernt werden.");
            order.NextMagazineNumber = Math.Max(order.NextMagazineNumber, order.Magazines.Max(m => m.Number) + 1);
            order.Magazines = order.Magazines.Where(m => m.Number != number).ToList();
            SaveLocked(order);
        }
    }

    /// <summary>Computes the total size on disk of raw TIFFs (<c>_roh</c>) and optionally previews (<c>_vorschau</c>) for a magazine.</summary>
    public (int Files, long Bytes) MeasureRawAndPreview(Order order, Magazine mag, bool includePreviews = true)
    {
        int files = 0;
        long bytes = 0;
        void SumDir(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.EnumerateFiles(dir))
            {
                files++;
                bytes += new FileInfo(f).Length;
            }
        }
        SumDir(RawDir(order, mag));
        if (includePreviews) SumDir(PreviewDir(order, mag));
        return (files, bytes);
    }

    /// <summary>
    /// Deletes raw 16-bit TIFF + IR files (<c>_roh</c>) and optionally preview/thumbnail cache (<c>_vorschau</c>)
    /// for a magazine, leaving all delivery JPEGs untouched.
    /// </summary>
    public PurgeResult PurgeRawFiles(Order order, Magazine mag, bool includePreviews = true)
    {
        lock (_gate)
        {
            if (mag.State is MagazineState.Running or MagazineState.Paused)
                throw new InvalidOperationException("Rohdaten eines laufenden oder pausierten Magazins können nicht gelöscht werden.");

            int filesDeleted = 0;
            long bytesFreed = 0;

            void DeleteDir(string dir, string parentDir)
            {
                if (!Directory.Exists(dir)) return;
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    long len = new FileInfo(f).Length;
                    File.Delete(f);
                    filesDeleted++;
                    bytesFreed += len;
                }
                try { Directory.Delete(dir, recursive: false); } catch (IOException) { }
                try
                {
                    if (Directory.Exists(parentDir) && !Directory.EnumerateFileSystemEntries(parentDir).Any())
                        Directory.Delete(parentDir, recursive: false);
                }
                catch (IOException) { }
            }

            DeleteDir(RawDir(order, mag), Path.Combine(OrderDir(order), Naming.RawFolder));
            if (includePreviews)
                DeleteDir(PreviewDir(order, mag), Path.Combine(OrderDir(order), Naming.PreviewFolder));

            foreach (var s in mag.Slides)
            {
                s.HasRaw = false;
                s.HasInfrared = false;
            }
            SaveLocked(order);
            return new PurgeResult(filesDeleted, bytesFreed);
        }
    }

    public void Save(Order order)
    {
        lock (_gate) SaveLocked(order);
    }

    private void SaveLocked(Order order) => Json.WriteAtomic(Path.Combine(OrderDir(order), Naming.JournalFile), order);

    public string OrderDir(Order o) => Path.Combine(OrdersRoot, o.FolderName);
    public string MagazineDir(Order o, Magazine m) => Path.Combine(OrderDir(o), Naming.MagazineFolder(m));
    public string RawDir(Order o, Magazine m) => Path.Combine(OrderDir(o), Naming.RawFolder, Naming.MagazineFolder(m));
    public string PreviewDir(Order o, Magazine m) => Path.Combine(OrderDir(o), Naming.PreviewFolder, Naming.MagazineFolder(m));

    public string JpegPath(Order o, Magazine m, int pos) => Path.Combine(MagazineDir(o, m), Naming.JpegFile(m, pos));
    public string RawPath(Order o, Magazine m, int pos) => Path.Combine(RawDir(o, m), Naming.RawFile(pos));
    public string InfraredPath(Order o, Magazine m, int pos) => Path.Combine(RawDir(o, m), Naming.InfraredFile(pos));
    public string PreviewPath(Order o, Magazine m, int pos) => Path.Combine(PreviewDir(o, m), Naming.PreviewFile(pos));
    public string ThumbPath(Order o, Magazine m, int pos) => Path.Combine(PreviewDir(o, m), Naming.ThumbFile(pos));

    /// <summary>Deletes every file that belongs to one slot (used for empty slots and before a rescan).</summary>
    public void DeleteSlideFiles(Order o, Magazine m, int pos)
    {
        foreach (string p in new[] { JpegPath(o, m, pos), RawPath(o, m, pos), InfraredPath(o, m, pos), PreviewPath(o, m, pos), ThumbPath(o, m, pos) })
        {
            if (File.Exists(p)) File.Delete(p);
        }
    }
}

public sealed record PurgeResult(int FilesDeleted, long BytesFreed);

/// <summary>Measured seconds per slide, per settings combination. Basis for the finish time.</summary>
public sealed class DurationStats
{
    private const int Keep = 200;
    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, List<double>> _data = [];

    public DurationStats(string path)
    {
        _path = path;
        if (File.Exists(path))
        {
            try { _data = Json.Read<Dictionary<string, List<double>>>(path) ?? []; }
            catch (Exception ex) when (ex is JsonException or IOException) { _data = []; }
        }
    }

    public void Add(string key, double seconds)
    {
        lock (_gate)
        {
            if (!_data.TryGetValue(key, out var list)) _data[key] = list = [];
            list.Add(Math.Round(seconds, 1));
            if (list.Count > Keep) list.RemoveRange(0, list.Count - Keep);
            Json.WriteAtomic(_path, _data);
        }
    }

    /// <summary>Typical seconds per slide for these settings, or null if never measured.</summary>
    public double? Median(string key)
    {
        lock (_gate)
        {
            if (!_data.TryGetValue(key, out var list) || list.Count == 0) return null;
            var sorted = list.OrderBy(x => x).ToList();
            int n = sorted.Count;
            return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
        }
    }
}
