using System.Text.Json.Serialization;

namespace SlidePilot.Engine;

public enum DustLevel { Off, Normal, Strong }

/// <summary>JPEG chroma subsampling mode (always 8-bit JPEG from 16-bit scan). 4:4:4 keeps full colour per pixel; 4:2:0 matches CyberView X (~half size).</summary>
public enum JpegSubsampling { Yuv444, Yuv420 }

/// <summary>State of a magazine within an order.</summary>
public enum MagazineState
{
    /// <summary>Nothing scanned yet.</summary>
    Open,
    /// <summary>The engine is scanning this magazine right now.</summary>
    Running,
    /// <summary>The engine paused inside this magazine and waits for "resume".</summary>
    Paused,
    /// <summary>Partly scanned, engine not active on it (stopped, crashed, power loss).</summary>
    Interrupted,
    /// <summary>All positions handled, waiting for the review step.</summary>
    NeedsReview,
    /// <summary>Review finished.</summary>
    Done
}

public enum SlideState
{
    Pending,
    Scanned,
    /// <summary>Slot was empty: no file, the number stays free.</summary>
    Empty,
    /// <summary>Scan failed or was skipped after a pause. Can be rescanned.</summary>
    Failed
}

/// <summary>Scan and development settings of an order. Changes apply from the next slide.</summary>
public sealed class ScanSettings
{
    public int Dpi { get; set; } = 2500;

    /// <summary>Infrared dust and scratch removal ("Magic Touch" in CyberView X). Off also disables the IR channel.</summary>
    public DustLevel Dust { get; set; } = DustLevel.Normal;

    /// <summary>Joint white point for all channels (keeps colour).</summary>
    public bool AutoExposure { get; set; } = true;

    /// <summary>Additionally sets a joint black point.</summary>
    public bool AutoContrast { get; set; }

    /// <summary>Per-channel white and black point (removes a colour cast).</summary>
    public bool AutoBalance { get; set; }

    /// <summary>Crops opaque slide-mount borders using the IR channel (with RGB fallback).</summary>
    public bool AutoCrop { get; set; } = true;

    public int JpegQuality { get; set; } = 100;

    /// <summary>Chroma subsampling for delivery JPEGs: 4:4:4 (full colour) or 4:2:0 (compact, matches CyberView X).</summary>
    public JpegSubsampling JpegSubsampling { get; set; } = JpegSubsampling.Yuv444;

    /// <summary>Keep 16-bit TIFF + IR TIFF so slides can be developed again without rescanning.</summary>
    public bool KeepRaw { get; set; } = true;

    [JsonIgnore] public bool Infrared => Dust != DustLevel.Off;

    /// <summary>Everything that changes how long one slide takes.</summary>
    [JsonIgnore] public string TimingKey => $"dpi={Dpi};ir={(Infrared ? 1 : 0)}";

    /// <summary>Everything that invalidates a cached calibration.</summary>
    [JsonIgnore] public string CalibrationKey => $"dpi={Dpi};ir={(Infrared ? 1 : 0)}";

    public ScanSettings Clone() => (ScanSettings)MemberwiseClone();
}

public sealed class SlideRecord
{
    /// <summary>Slot position in the magazine, 1-based. The file number always equals this.</summary>
    public int Position { get; set; }
    public SlideState State { get; set; } = SlideState.Pending;
    public DateTimeOffset? ScannedAt { get; set; }
    public double DurationSeconds { get; set; }
    /// <summary>Clockwise rotation applied during development: 0, 90, 180 or 270.</summary>
    public int Rotation { get; set; }
    /// <summary>True if the current rotation was applied by an automatic / AI orientation pass.</summary>
    public bool AutoRotated { get; set; }
    /// <summary>Original rotation before the first auto-rotation, used for one-click undo.</summary>
    public int? AutoRotatedFrom { get; set; }
    public bool HasRaw { get; set; }
    public bool HasInfrared { get; set; }
    /// <summary>Review hints, e.g. "dunkel".</summary>
    public List<string> Flags { get; set; } = [];
    public string? Error { get; set; }
    /// <summary>Settings the slide was scanned with (settings can change inside a magazine).</summary>
    public ScanSettings? Settings { get; set; }
}

public sealed class CalibrationEvent
{
    public int Position { get; set; }
    public DateTimeOffset Time { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class Magazine
{
    /// <summary>Order of the magazine within the order, 1-based. Prefix of the folder name.</summary>
    public int Number { get; set; }
    public string Name { get; set; } = "";
    public int Capacity { get; set; } = 50;
    public MagazineState State { get; set; } = MagazineState.Open;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    /// <summary>Set when the scanner reported the end of the magazine before <see cref="Capacity"/>.</summary>
    public int? ActualCount { get; set; }
    public List<SlideRecord> Slides { get; set; } = [];
    public List<CalibrationEvent> Calibrations { get; set; } = [];

    [JsonIgnore] public int EffectiveCount => ActualCount ?? Capacity;
    [JsonIgnore] public int ScannedCount => Slides.Count(s => s.State == SlideState.Scanned);
    [JsonIgnore] public int EmptyCount => Slides.Count(s => s.State == SlideState.Empty);
    [JsonIgnore] public int FailedCount => Slides.Count(s => s.State == SlideState.Failed && s.Position <= EffectiveCount);
    [JsonIgnore] public int HandledCount => Slides.Count(s => s.State != SlideState.Pending && s.Position <= EffectiveCount);
    [JsonIgnore] public int FlaggedCount => Slides.Count(s => s.State == SlideState.Scanned && s.Flags.Count > 0);
    [JsonIgnore] public int AutoRotatedCount => Slides.Count(s => s.State == SlideState.Scanned && s.AutoRotated);
    [JsonIgnore] public bool HasAnyRaw => Slides.Any(s => s.HasRaw);

    /// <summary>First position that still needs a scan, or null when the magazine is complete.</summary>
    public int? FirstOpenPosition()
    {
        foreach (var s in Slides)
        {
            if (s.Position > EffectiveCount) break;
            if (s.State is SlideState.Pending or SlideState.Failed) return s.Position;
        }
        return null;
    }

    public SlideRecord Slide(int position) => Slides[position - 1];
}

public sealed class Order
{
    public string Id { get; set; } = "";
    public string Customer { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Folder below the orders root. Fixed at creation.</summary>
    public string FolderName { get; set; } = "";
    /// <summary>Monotonic next magazine number so removing finished magazines from the list never reuses folder numbers.</summary>
    public int NextMagazineNumber { get; set; }
    public ScanSettings Settings { get; set; } = new();
    public List<Magazine> Magazines { get; set; } = [];

    [JsonIgnore] public int TotalSlots => Magazines.Sum(m => m.EffectiveCount);
    [JsonIgnore] public int HandledSlots => Magazines.Sum(m => m.HandledCount);
    [JsonIgnore] public int FileCount => Magazines.Sum(m => m.ScannedCount);

    public Magazine? Magazine(int number) => Magazines.FirstOrDefault(m => m.Number == number);
}
