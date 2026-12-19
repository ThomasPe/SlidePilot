using SlidePilot.Engine;
using Xunit;

namespace SlidePilot.Tests;

/// <summary>A complete engine on a temp folder with the simulator, as fast as it goes.</summary>
public sealed class TestEnv : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "slidepilot-test-" + Guid.NewGuid().ToString("N")[..8]);
    public SimulatorOptions Sim { get; } = new() { SlideDelay = TimeSpan.Zero, MagazineCapacity = 6 };
    public EngineOptions Options { get; } = new() { MinFreeBytes = 0, ReminderMinutes = 60 };
    public RecordingNotifier Notifier { get; } = new();
    public EngineLog Log { get; } = new(null);
    public OrderStore Store { get; private set; }
    public ScanEngine Engine { get; private set; }

    public TestEnv()
    {
        Store = new OrderStore(Root);
        Engine = NewEngine();
    }

    private ScanEngine NewEngine() =>
        new(Store, new DurationStats(Path.Combine(Root, "zeiten.json")), new SimulatorFactory(Sim), Notifier, Options, Log);

    /// <summary>Simulates an app restart: everything is read from disk again.</summary>
    public void Restart()
    {
        Engine.Dispose();
        Store = new OrderStore(Root);
        Engine = NewEngine();
    }

    public (Order Order, Magazine Magazine) NewMagazine(int capacity = 6, string name = "Italien 1978")
    {
        var order = Store.Create("Müller", new ScanSettings());
        return (order, Store.AddMagazine(order, name, capacity));
    }

    public async Task WaitForAsync(Func<EngineStatus, bool> condition, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition(Engine.GetStatus())) return;
            await Task.Delay(20);
        }
        var s = Engine.GetStatus();
        throw new TimeoutException($"Condition not reached. State={s.State}, reason={s.PauseReason}, pos={s.Position}, msg={s.Message}\n{string.Join("\n", Log.Tail(20))}");
    }

    public Task WaitIdleAsync() => WaitForAsync(s => s.State == EngineState.Idle);

    public void Dispose()
    {
        Engine.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp files are harmless.
        }
    }
}

public sealed class RecordingNotifier : INotifier
{
    public List<EngineNotification> Sent { get; } = [];

    public Task NotifyAsync(EngineNotification notification, CancellationToken ct)
    {
        lock (Sent) Sent.Add(notification);
        return Task.CompletedTask;
    }
}

public class EngineTests
{
    [Fact]
    public async Task FullMagazine_FileNumberEqualsSlot_EmptySlotLeavesGap()
    {
        using var env = new TestEnv();
        env.Sim.EmptyAt.Add(3);
        var (order, mag) = env.NewMagazine();

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.Equal(MagazineState.NeedsReview, mag.State);
        Assert.Equal(5, mag.ScannedCount);
        Assert.Equal(1, mag.EmptyCount);
        Assert.Equal(SlideState.Empty, mag.Slide(3).State);
        foreach (int pos in new[] { 1, 2, 4, 5, 6 })
        {
            Assert.True(File.Exists(env.Store.JpegPath(order, mag, pos)), $"JPEG {pos} fehlt");
            Assert.True(File.Exists(env.Store.RawPath(order, mag, pos)), $"Rohdatei {pos} fehlt");
            Assert.True(File.Exists(env.Store.InfraredPath(order, mag, pos)), $"IR-Datei {pos} fehlt");
            Assert.True(File.Exists(env.Store.ThumbPath(order, mag, pos)), $"Miniatur {pos} fehlt");
        }
        Assert.False(File.Exists(env.Store.JpegPath(order, mag, 3)));
        Assert.False(File.Exists(env.Store.RawPath(order, mag, 3)));
        Assert.Equal("Italien 1978_004.jpg", Path.GetFileName(env.Store.JpegPath(order, mag, 4)));
        Assert.Contains("magazin_fertig", env.Notifier.Sent.Select(n => n.Event));
    }

    [Fact]
    public async Task Jam_PausesWithoutLosingPosition_AndResumeRetriesSameSlot()
    {
        using var env = new TestEnv();
        env.Sim.JamAt.Add(4);
        var (order, mag) = env.NewMagazine();

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.State == EngineState.Paused);

        var paused = env.Engine.GetStatus();
        Assert.Equal(PauseReason.Transport, paused.PauseReason);
        Assert.Equal(4, paused.Position);
        Assert.Equal(MagazineState.Paused, mag.State);
        Assert.Equal(3, mag.ScannedCount);
        Assert.Contains("pausiert", env.Notifier.Sent.Select(n => n.Event));

        env.Engine.Resume(ResumeMode.RetryCurrent);
        await env.WaitIdleAsync();

        Assert.Equal(6, mag.ScannedCount);
        Assert.Equal(MagazineState.NeedsReview, mag.State);
        // A short pause must not trigger a new calibration.
        Assert.Single(mag.Calibrations);
    }

    [Fact]
    public async Task Jam_Skip_MarksSlotFailed_AndRestartScansOnlyThatSlot()
    {
        using var env = new TestEnv();
        env.Sim.JamAt.Add(4);
        var (order, mag) = env.NewMagazine();

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.State == EngineState.Paused);
        env.Engine.Resume(ResumeMode.SkipCurrent);
        await env.WaitIdleAsync();

        Assert.Equal(SlideState.Failed, mag.Slide(4).State);
        Assert.Equal(5, mag.ScannedCount);
        Assert.False(File.Exists(env.Store.JpegPath(order, mag, 4)));
        var firstScan = mag.Slide(5).ScannedAt;

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.Equal(SlideState.Scanned, mag.Slide(4).State);
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 4)));
        Assert.Equal(firstScan, mag.Slide(5).ScannedAt);
    }

    [Fact]
    public async Task ReadErrorInScan_IsRetriedOnceWithoutPause()
    {
        using var env = new TestEnv();
        env.Sim.SlideDelay = TimeSpan.FromMilliseconds(40);
        env.Sim.ScanErrorAt.Add(2);
        var (order, mag) = env.NewMagazine(capacity: 3);
        env.Sim.MagazineCapacity = 3;

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.Equal(3, mag.ScannedCount);
        Assert.DoesNotContain("pausiert", env.Notifier.Sent.Select(n => n.Event));
    }

    [Fact]
    public async Task StopAndAppRestart_ContinuesAtFirstOpenSlot()
    {
        using var env = new TestEnv();
        env.Sim.SlideDelay = TimeSpan.FromMilliseconds(60);
        var (order, mag) = env.NewMagazine();

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.Scanned >= 2);
        env.Engine.Stop();
        await env.WaitIdleAsync();
        int done = mag.ScannedCount;
        Assert.InRange(done, 2, 5);
        Assert.Equal(MagazineState.Interrupted, mag.State);

        env.Restart();
        var order2 = env.Store.Find(order.Id)!;
        var mag2 = order2.Magazine(mag.Number)!;
        Assert.Equal(done, mag2.ScannedCount);
        Assert.Equal(done + 1, mag2.FirstOpenPosition());

        env.Engine.StartMagazine(order2.Id, mag2.Number);
        await env.WaitIdleAsync();
        Assert.Equal(6, mag2.ScannedCount);
        Assert.Equal(MagazineState.NeedsReview, mag2.State);
    }

    [Fact]
    public async Task MagazineShorterThanEntered_EndsEarlyWithActualCount()
    {
        using var env = new TestEnv();
        env.Sim.MagazineCapacity = 4;
        var (order, mag) = env.NewMagazine(capacity: 6);

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.Equal(4, mag.ActualCount);
        Assert.Equal(4, mag.ScannedCount);
        Assert.Equal(MagazineState.NeedsReview, mag.State);
        Assert.Null(mag.FirstOpenPosition());
    }

    [Fact]
    public async Task UserPause_StopsBeforeNextSlide_AndResumeContinues()
    {
        using var env = new TestEnv();
        env.Sim.SlideDelay = TimeSpan.FromMilliseconds(60);
        var (order, mag) = env.NewMagazine();

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.Scanned >= 1);
        env.Engine.RequestPause();
        await env.WaitForAsync(s => s.State == EngineState.Paused);
        Assert.Equal(PauseReason.User, env.Engine.GetStatus().PauseReason);
        int atPause = mag.ScannedCount;
        await Task.Delay(200);
        Assert.Equal(atPause, mag.ScannedCount);

        env.Engine.Resume(ResumeMode.RetryCurrent);
        await env.WaitIdleAsync();
        Assert.Equal(6, mag.ScannedCount);
    }

    [Fact]
    public async Task SettingsChangeDuringMagazine_AppliesFromNextSlide_AndRecalibrates()
    {
        using var env = new TestEnv();
        env.Sim.SlideDelay = TimeSpan.FromMilliseconds(60);
        var (order, mag) = env.NewMagazine();

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.Scanned >= 1);
        var changed = order.Settings.Clone();
        changed.Dust = DustLevel.Off;
        order.Settings = changed;
        await env.WaitIdleAsync();

        Assert.Equal(DustLevel.Normal, mag.Slide(1).Settings!.Dust);
        Assert.Equal(DustLevel.Off, mag.Slide(6).Settings!.Dust);
        Assert.True(mag.Slide(1).HasInfrared);
        Assert.False(mag.Slide(6).HasInfrared);
        Assert.Equal(2, mag.Calibrations.Count);
    }

    [Fact]
    public async Task Rescan_And_Redevelop_WorkOnOneSlot()
    {
        using var env = new TestEnv();
        var (order, mag) = env.NewMagazine(capacity: 3);
        env.Sim.MagazineCapacity = 3;
        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        var (w, h) = ImagingTests.ReadJpegSize(env.Store.JpegPath(order, mag, 2));
        await env.Engine.RedevelopAsync(order.Id, mag.Number, 2, rotation: 90);
        var (w2, h2) = ImagingTests.ReadJpegSize(env.Store.JpegPath(order, mag, 2));
        Assert.Equal(w, h2);
        Assert.Equal(h, w2);
        Assert.Equal(90, mag.Slide(2).Rotation);

        env.Engine.MarkEmpty(order.Id, mag.Number, 1);
        Assert.False(File.Exists(env.Store.JpegPath(order, mag, 1)));
        await env.Engine.RescanAsync(order.Id, mag.Number, 1, keepIfEmpty: false);
        Assert.Equal(SlideState.Scanned, mag.Slide(1).State);
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 1)));
        Assert.Equal(EngineState.Idle, env.Engine.GetStatus().State);
    }

    [Fact]
    public async Task WithoutPositionCheck_EngineCountsItself_AndStillResumesAfterJam()
    {
        using var env = new TestEnv();
        env.Options.VerifyPosition = false;
        env.Sim.JamAt.Add(3);
        var (order, mag) = env.NewMagazine();

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.State == EngineState.Paused);
        Assert.Equal(3, env.Engine.GetStatus().Position);
        env.Engine.Resume(ResumeMode.RetryCurrent);
        await env.WaitIdleAsync();

        Assert.Equal(6, mag.ScannedCount);
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 6)));
    }

    [Fact]
    public async Task SecondStartWhileRunning_IsRejected()
    {
        using var env = new TestEnv();
        env.Sim.SlideDelay = TimeSpan.FromMilliseconds(60);
        var (order, mag) = env.NewMagazine();
        env.Engine.StartMagazine(order.Id, mag.Number);
        Assert.Throws<InvalidOperationException>(() => env.Engine.StartMagazine(order.Id, mag.Number));
        env.Engine.Stop();
        await env.WaitIdleAsync();
    }

    [Fact]
    public async Task StopAfterConsecutiveEmpty_EndsMagazineEarlyWithoutLastFrame()
    {
        using var env = new TestEnv();
        env.Options.TrustLastFrame = false;
        env.Options.StopAfterConsecutiveEmpty = 2;
        env.Sim.EmptyAt.Add(3);
        env.Sim.EmptyAt.Add(4);
        var (order, mag) = env.NewMagazine(capacity: 8);

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.Equal(2, mag.ActualCount);
        Assert.Equal(2, mag.ScannedCount);
        Assert.Equal(2, mag.EmptyCount);
        Assert.Equal(MagazineState.NeedsReview, mag.State);
    }

    [Fact]
    public async Task FreshMagazineAtSlot1_SyncsCounterWithoutMoving_AndTracksLastCalibratedAt()
    {
        using var env = new TestEnv();
        Assert.Null(env.Engine.GetStatus().LastCalibratedAt);

        // Simulate leftover counter (slot 4) from a previous tray while a fresh magazine is physically at slot 1.
        await env.Engine.ConnectAsync();
        await env.Engine.DeviceCommandAsync((d, ct) => d.SetPositionCounterAsync(4, ct));
        Assert.Equal(4, env.Engine.GetStatus().ScannerPosition);
        // If StartMagazine tried to physically step to slot 1 instead of syncing 0xD1 0x80, JamAt(1) would trigger.
        env.Sim.JamAt.Add(1);
        env.Sim.MagazineCapacity = 3;
        var (order, mag) = env.NewMagazine(capacity: 3);

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.Equal(3, mag.ScannedCount);
        Assert.Equal(MagazineState.NeedsReview, mag.State);
        Assert.Contains(1, env.Sim.JamAt); // Slot 1 was scanned in place without stepping into it.
        Assert.NotNull(env.Engine.GetStatus().LastCalibratedAt);
    }

    [Fact]
    public async Task HardwareScanButton_FiresOnRisingEdge_AndDebouncesWhileHeld()
    {
        using var env = new TestEnv();
        var pressed = new List<int>();
        env.Engine.HardwareButtonPressed += code => pressed.Add(code);

        await env.Engine.ConnectAsync();

        Assert.Equal(0, await env.Engine.PollHardwareButtonOnceAsync());
        Assert.Empty(pressed);

        env.Sim.ButtonState = 1;
        Assert.Equal(1, await env.Engine.PollHardwareButtonOnceAsync());
        Assert.Single(pressed);
        Assert.Equal(1, pressed[0]);

        // Held down: must not double-fire.
        Assert.Equal(0, await env.Engine.PollHardwareButtonOnceAsync());
        Assert.Single(pressed);

        // Released, then pressed again: fires a second time.
        env.Sim.ButtonState = 0;
        Assert.Equal(0, await env.Engine.PollHardwareButtonOnceAsync());
        env.Sim.ButtonState = 1;
        Assert.Equal(1, await env.Engine.PollHardwareButtonOnceAsync());
        Assert.Equal(2, pressed.Count);
    }

    [Fact]
    public async Task LiveScannerPosition_UpdatesOnPoll_AndScanCurrentSlideDoesNotMoveMagazine()
    {
        using var env = new TestEnv();
        var (order, mag) = env.NewMagazine(capacity: 6);
        await env.Engine.ConnectAsync();

        // ConnectAsync immediately populates ScannerPosition from 0xDD[2].
        Assert.Equal(1, env.Engine.GetStatus().ScannerPosition);

        // Navigating via device command updates ScannerPosition live.
        await env.Engine.DeviceCommandAsync((d, ct) => d.NextSlideAsync(ct));
        Assert.Equal(2, env.Engine.GetStatus().ScannerPosition);

        // ScanCurrentSlideAsync scans in place without moving: JamAt(4) must NOT trigger.
        env.Sim.JamAt.Add(4);
        await env.Engine.ScanCurrentSlideAsync(order.Id, mag.Number, position: 4, keepIfEmpty: true);

        Assert.Equal(SlideState.Scanned, mag.Slide(4).State);
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 4)));
        Assert.Equal(4, env.Engine.GetStatus().LastScannedPosition);
        Assert.Contains(4, env.Sim.JamAt); // Magazine did not move.
    }

    [Fact]
    public async Task SaturatedPositionCounter_LikeDigitDia6000AtSlot100_CompletesFullMagazineWithoutFalseJam()
    {
        using var env = new TestEnv();
        // Mirrors real DigitDia 6000 FW 1.16 where 0xDD[2] saturates at 99 while physically advancing to slot 100+.
        env.Sim.MaxReportedSlideIndex = 4;
        env.Sim.MagazineCapacity = 6;
        var (order, mag) = env.NewMagazine(capacity: 6);

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.Equal(MagazineState.NeedsReview, mag.State);
        Assert.Equal(6, mag.ScannedCount);
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 5)));
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 6)));
    }

    [Fact]
    public async Task OneBasedSlot100_MapsToZeroBasedWireIndex99_AndReadsBackAs100()
    {
        using var env = new TestEnv();
        env.Sim.MagazineCapacity = 100;
        await env.Engine.ConnectAsync();

        // Fresh power-on: wire 0 -> slot 1.
        Assert.Equal(1, env.Engine.GetStatus().ScannerPosition);

        // Set slot 99 -> wire 98 -> advance 1 -> wire 99 -> reads back as slot 100!
        var st99 = await env.Engine.DeviceCommandAsync((d, ct) => d.SetPositionCounterAsync(99, ct));
        Assert.Equal(99, st99.CurrentSlide);
        var st100 = await env.Engine.DeviceCommandAsync((d, ct) => d.NextSlideAsync(ct));
        Assert.Equal(100, st100.CurrentSlide);
        Assert.Equal(100, env.Engine.GetStatus().ScannerPosition);
    }

    [Fact]
    public async Task CalibrationStatus_ReportsPendingBeforeScan_AndRunningDuringCalibration()
    {
        using var env = new TestEnv();
        bool sawCalibrating = false;
        bool sawPendingDuringStreaming = false;
        env.Engine.Changed += () =>
        {
            var st = env.Engine.GetStatus();
            if (st.IsCalibrating) sawCalibrating = true;
            else if (st.State == EngineState.Scanning && st.SlideProgress > 0 && st.PendingCalibrationReason is not null)
                sawPendingDuringStreaming = true;
        };

        await env.Engine.ConnectAsync();
        Assert.Equal("Erstkalibrierung", env.Engine.GetStatus().PendingCalibrationReason);

        env.Sim.SlideDelay = TimeSpan.FromMilliseconds(50);
        env.Sim.MagazineCapacity = 1;
        var (order, mag) = env.NewMagazine(capacity: 1);
        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.True(sawCalibrating);
        Assert.False(sawPendingDuringStreaming);
        Assert.False(env.Engine.GetStatus().IsCalibrating);
        Assert.Null(env.Engine.GetStatus().PendingCalibrationReason);

        env.Engine.RequestCalibration();
        Assert.Equal("Manuell angefordert", env.Engine.GetStatus().PendingCalibrationReason);
    }
}

public class StorageTests
{
    [Fact]
    public void Naming_IsSafeAndStable()
    {
        var mag = new Magazine { Number = 3, Name = "Urlaub: Italien/1978?" };
        Assert.Equal("03 Urlaub- Italien-1978-", Naming.MagazineFolder(mag));
        Assert.Equal("Urlaub- Italien-1978-_007.jpg", Naming.JpegFile(mag, 7));
        Assert.Equal("007.tif", Naming.RawFile(7));
        Assert.Equal("Unbenannt", Naming.Sanitize("  ...  "));
    }

    [Fact]
    public void Store_RejectsDuplicateMagazineNames_AndReloadsFromDisk()
    {
        using var env = new TestEnv();
        var order = env.Store.Create("Müller", new ScanSettings { Dpi = 5000 });
        env.Store.AddMagazine(order, "Garten", 36);
        Assert.Throws<ArgumentException>(() => env.Store.AddMagazine(order, "garten", 50));
        Assert.Throws<ArgumentException>(() => env.Store.AddMagazine(order, "Zu groß", 500));

        order.Magazines[0].State = MagazineState.Running;
        env.Store.Save(order);
        var reloaded = new OrderStore(env.Root).Find(order.Id)!;
        Assert.Equal(5000, reloaded.Settings.Dpi);
        Assert.Equal(36, reloaded.Magazines[0].Slides.Count);
        // "Running" on disk can only mean the app died mid-magazine.
        Assert.Equal(MagazineState.Interrupted, reloaded.Magazines[0].State);
    }

    [Fact]
    public void DurationStats_ReturnsMedianPerSettings()
    {
        using var env = new TestEnv();
        var stats = new DurationStats(Path.Combine(env.Root, "z.json"));
        Assert.Null(stats.Median("a"));
        foreach (double d in new[] { 100.0, 120.0, 500.0 }) stats.Add("a", d);
        Assert.Equal(120.0, stats.Median("a")!.Value);
        Assert.Equal(120.0, new DurationStats(Path.Combine(env.Root, "z.json")).Median("a")!.Value);
    }

    [Fact]
    public void BatchGroup_ReusesContainerAndAutoNumbersMagazines()
    {
        using var env = new TestEnv();
        var o1 = env.Store.GetOrCreateBatchGroup(null, new ScanSettings { Dpi = 2500 });
        Assert.Equal("Magazin 01", env.Store.SuggestNextMagazineName());
        env.Store.AddMagazine(o1, "Magazin 01", 50);

        var o2 = env.Store.GetOrCreateBatchGroup("Stapel", new ScanSettings { Dpi = 2500 });
        Assert.Equal(o1.Id, o2.Id);
        Assert.Equal("Magazin 02", env.Store.SuggestNextMagazineName());
    }

    [Fact]
    public async Task StartNewMagazine_ResetsLastScannedPosition()
    {
        using var env = new TestEnv();
        var (order, mag1) = env.NewMagazine(capacity: 2, name: "Mag 1");
        env.Engine.StartMagazine(order.Id, mag1.Number);
        await env.WaitIdleAsync();
        Assert.Equal(2, env.Engine.GetStatus().LastScannedPosition);

        // Starting a fresh magazine must clear LastScannedPosition until its own first slide finishes.
        env.Sim.SlideDelay = TimeSpan.FromMilliseconds(200);
        var mag2 = env.Store.AddMagazine(order, "Mag 2", 2);
        env.Engine.StartMagazine(order.Id, mag2.Number);
        Assert.Null(env.Engine.GetStatus().LastScannedPosition);

        env.Sim.SlideDelay = TimeSpan.Zero;
        await env.WaitIdleAsync();
        Assert.Equal(2, env.Engine.GetStatus().LastScannedPosition);
    }

    [Fact]
    public async Task TransportJam_ResumeScanInPlace_SyncsCounterAndScansWithoutSkipping()
    {
        using var env = new TestEnv();
        env.Sim.JamAt.Add(3);
        var (order, mag) = env.NewMagazine(capacity: 5, name: "JamInPlace");

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.State == EngineState.Paused && s.PauseReason == PauseReason.Transport);

        var paused = env.Engine.GetStatus();
        Assert.Equal(3, paused.Position);
        // Scanner counter stayed behind at slot 2 because NextSlide jammed before slot 3.
        Assert.Equal(2, paused.ScannerPosition);

        // User pushed slide 3 into the gate by hand and chooses ScanInPlace:
        env.Engine.Resume(ResumeMode.ScanInPlace);
        await env.WaitIdleAsync();

        Assert.Equal(MagazineState.NeedsReview, mag.State);
        Assert.Equal(5, mag.ScannedCount);
        Assert.Equal(0, mag.FailedCount);
        Assert.Equal(5, env.Engine.GetStatus().ScannerPosition);
    }

    [Fact]
    public async Task PurgeRawFiles_DeletesRawAndPreview_KeepsDeliveryJpegs()
    {
        using var env = new TestEnv();
        var (order, mag) = env.NewMagazine(capacity: 2, name: "PurgeTest");

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        Assert.True(mag.HasAnyRaw);
        Assert.True(File.Exists(env.Store.RawPath(order, mag, 1)));
        Assert.True(File.Exists(env.Store.PreviewPath(order, mag, 1)));
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 1)));

        var (files, bytes) = env.Store.MeasureRawAndPreview(order, mag, includePreviews: true);
        Assert.True(files >= 4);
        Assert.True(bytes > 0);

        var res = env.Engine.PurgeRawFiles(order.Id, mag.Number, includePreviews: true);
        Assert.Equal(files, res.FilesDeleted);
        Assert.Equal(bytes, res.BytesFreed);
        Assert.False(mag.HasAnyRaw);
        Assert.False(Directory.Exists(env.Store.RawDir(order, mag)));
        Assert.False(Directory.Exists(env.Store.PreviewDir(order, mag)));
        // Delivery JPEGs must remain completely untouched.
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 1)));
        Assert.True(File.Exists(env.Store.JpegPath(order, mag, 2)));
    }

    [Fact]
    public async Task RemoveMagazineFromList_KeepsFilesAndPreservesMonotonicNumbering()
    {
        using var env = new TestEnv();
        var (order, mag1) = env.NewMagazine(capacity: 2, name: "Magazin 01");

        env.Engine.StartMagazine(order.Id, mag1.Number);
        await env.WaitIdleAsync();
        env.Engine.SetReviewed(order.Id, mag1.Number, done: true);

        string jpeg1 = env.Store.JpegPath(order, mag1, 1);
        Assert.True(File.Exists(jpeg1));

        env.Engine.RemoveMagazineFromList(order.Id, mag1.Number);

        Assert.Empty(order.Magazines);
        Assert.True(File.Exists(jpeg1)); // JPEGs kept on disk!

        // Adding a new magazine after removing #1 must NOT reuse #1 or collide with folder '01 Magazin 01'.
        Assert.Equal("Magazin 02", env.Store.SuggestNextMagazineName(order.Customer));
        var mag2 = env.Store.AddMagazine(order, "Magazin 02", 2);
        Assert.Equal(2, mag2.Number);
    }

    [Fact]
    public async Task RenameMagazine_RenamesFolderJpegsRawPreviewAndBlocksWhitespaceDuplicates()
    {
        using var env = new TestEnv();
        var (order, mag1) = env.NewMagazine(capacity: 2, name: "Magazin 1 A");
        var mag2 = env.Store.AddMagazine(order, "Magazin 11 B", 2);

        // Whitespace-variant duplicate must be blocked on AddMagazine too.
        Assert.Throws<ArgumentException>(() => env.Store.AddMagazine(order, "Magazin 11B", 2));

        env.Engine.StartMagazine(order.Id, mag1.Number);
        await env.WaitIdleAsync();

        string oldDir = env.Store.MagazineDir(order, mag1);
        string oldRawDir = env.Store.RawDir(order, mag1);
        string oldPrevDir = env.Store.PreviewDir(order, mag1);
        Assert.True(Directory.Exists(oldDir));
        Assert.True(Directory.Exists(oldRawDir));
        Assert.True(Directory.Exists(oldPrevDir));

        // Renaming onto an existing magazine's whitespace-variant must be rejected.
        Assert.Throws<ArgumentException>(() => env.Engine.RenameMagazine(order.Id, mag1.Number, "Magazin 11B"));

        string renamed = env.Engine.RenameMagazine(order.Id, mag1.Number, "Magazin 18 A");
        Assert.Equal("Magazin 18 A", renamed);
        Assert.False(Directory.Exists(oldDir));
        Assert.False(Directory.Exists(oldRawDir));
        Assert.False(Directory.Exists(oldPrevDir));
        Assert.True(File.Exists(env.Store.JpegPath(order, mag1, 1)));
        Assert.True(File.Exists(env.Store.JpegPath(order, mag1, 2)));
        Assert.True(File.Exists(env.Store.RawPath(order, mag1, 1)));
        Assert.True(File.Exists(env.Store.PreviewPath(order, mag1, 1)));

        // Survives restart
        env.Restart();
        Assert.Equal("Magazin 18 A", env.Store.Find(order.Id)!.Magazine(mag1.Number)!.Name);
        Assert.Equal("Magazin 11 B", env.Store.Find(order.Id)!.Magazine(mag2.Number)!.Name);
    }

    [Fact]
    public async Task DeviceLost_ReconnectCounterReset_BlocksBlindGoToAndRecoversInPlace()
    {
        using var env = new TestEnv();
        env.Sim.DisconnectAt.Add(4);
        var (order, mag) = env.NewMagazine(capacity: 5, name: "DisconnectGuard");

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.State == EngineState.Paused && s.PauseReason == PauseReason.DeviceLost);
        Assert.Equal(4, env.Engine.GetStatus().Position);

        // User accidentally clicks RetryCurrent after power-cycling the scanner (counter reset to 1):
        // Engine MUST NOT blindly fast-forward from 1 -> 4; it must pause with a warning while scanner stays at 1.
        env.Engine.Resume(ResumeMode.RetryCurrent);
        await env.WaitForAsync(s => s.State == EngineState.Paused && s.PauseReason == PauseReason.Transport);

        var guarded = env.Engine.GetStatus();
        Assert.Equal(4, guarded.Position);
        Assert.Equal(1, guarded.ScannerPosition);
        Assert.Contains("Dia liegt drin", guarded.Message);

        // Now user chooses ScanInPlace: counter syncs to 4 without moving and magazine completes cleanly.
        env.Engine.Resume(ResumeMode.ScanInPlace);
        await env.WaitIdleAsync();

        Assert.Equal(MagazineState.NeedsReview, mag.State);
        Assert.Equal(5, mag.ScannedCount);
        Assert.Equal(0, mag.FailedCount);
        Assert.Equal(5, env.Engine.GetStatus().ScannerPosition);
    }

    [Fact]
    public async Task DeviceLost_ReconnectCounterReset_SecondRetryAllowsExplicitFastForward()
    {
        using var env = new TestEnv();
        env.Sim.DisconnectAt.Add(4);
        var (order, mag) = env.NewMagazine(capacity: 5, name: "DisconnectFastForward");

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitForAsync(s => s.State == EngineState.Paused && s.PauseReason == PauseReason.DeviceLost);

        // 1st RetryCurrent hits the reconnect guard without moving.
        env.Engine.Resume(ResumeMode.RetryCurrent);
        await env.WaitForAsync(s => s.State == EngineState.Paused && s.PauseReason == PauseReason.Transport);
        Assert.Equal(1, env.Engine.GetStatus().ScannerPosition);

        // 2nd RetryCurrent confirms tray is genuinely back at slot 1 and allows fast-forward to slot 4.
        env.Engine.Resume(ResumeMode.RetryCurrent);
        await env.WaitIdleAsync();

        Assert.Equal(MagazineState.NeedsReview, mag.State);
        Assert.Equal(5, mag.ScannedCount);
        Assert.Equal(5, env.Engine.GetStatus().ScannerPosition);
    }
}
