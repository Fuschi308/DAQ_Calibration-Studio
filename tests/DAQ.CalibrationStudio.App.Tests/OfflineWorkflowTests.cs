using Avalonia.Headless.XUnit;
using DAQ.CalibrationStudio.App;
using DAQ.CalibrationStudio.App.Services;
using DAQ.CalibrationStudio.App.ViewModels;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Daq;
using DAQ.CalibrationStudio.Domain;
using DAQ.CalibrationStudio.Simulation;
using Daq.Service.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DAQ.CalibrationStudio.App.Tests;

public sealed class OfflineWorkflowTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"studio-offline-{Guid.NewGuid():N}");

    [AvaloniaFact]
    public async Task SimulationStartsConnectedAndChecksAllFourDevices()
    {
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", root, "--simulation"]));
        var shell = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<StudioSession>();
        try
        {
            await shell.InitializeAsync(false);
            Assert.Equal("SIMULATION", shell.Mode);
            Assert.All(session.Devices.Active.Sessions, d => Assert.True(d.Status.Connected));
            var page = services.GetRequiredService<DevicesViewModel>();
            await page.CheckDevicesCommand.ExecuteAsync(null);
            Assert.Equal(4, page.CheckResult.Split("Antwort von").Length - 1);
            Assert.True(shell.CanTopAction);
        }
        finally { await shell.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task FrozenExportUsesDisplayedSelectionAndFrames()
    {
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", root]));
        var live = services.GetRequiredService<LiveViewModel>();
        var history = services.GetRequiredService<MeasurementHistory>();
        history.Publish(Frame(1), false);
        live.Tick();
        live.HoldCommand.Execute(null);
        live.Channels[0].IsChecked = false;
        history.Publish(Frame(2), false);
        live.Tick();
        var (frames, ids) = live.ExportSnapshot();
        Assert.Equal(1, Assert.Single(frames).Frame.Sequence);
        Assert.Contains("AI-V1", ids);
        live.HoldCommand.Execute(null);
        Assert.Equal(2, live.ExportSnapshot().Frames.Length);
        Assert.DoesNotContain("AI-V1", live.ExportSnapshot().Ids);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordingEndsBeforeReconnectOrSequenceGap(bool disconnect)
    {
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", root]));
        var recording = services.GetRequiredService<LiveRecording>();
        var history = services.GetRequiredService<MeasurementHistory>();
        var path = Path.Combine(root, "record.csv");
        recording.Start(path, false);
        history.Publish(Frame(1), false);
        if (disconnect) history.Clear();
        history.Publish(Frame(3), false);
        Assert.False(recording.Active);
        Assert.NotNull(recording.Interruption);
        await recording.StopAsync();
        Assert.Equal(3, File.ReadAllLines(path).Length);
        Assert.DoesNotContain("\"3\";", File.ReadAllText(path));
    }

    [Fact]
    public void CountRatePreservesLargeValuesAndRejectsResetsOrGaps()
    {
        var time = DateTimeOffset.UtcNow;
        MeasurementTick Tick(int ms, decimal count) => new(new DaqFrame(ms, time.AddMilliseconds(ms),
            [new ChannelSample("HSC5", null, null, null, null, null, null, Counter: count)]), false);
        var first = Tick(0, 10000000000000000000m);
        Assert.Equal(20d, DeviceDaqViewModel.CounterRate([first, Tick(500, 10000000000000000010m)], "HSC5"));
        Assert.Null(DeviceDaqViewModel.CounterRate([first, Tick(500, 1)], "HSC5"));
        Assert.Null(DeviceDaqViewModel.CounterRate([first, Tick(2000, ulong.MaxValue)], "HSC5"));
    }

    private static DaqFrame Frame(int i) => new(i, DateTimeOffset.UtcNow,
        [new ChannelSample("AI-V1", i, null, i, null, null, null)]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GuidedUsbVerificationConfirmsOncePerChannelAndStopsOnDecline(bool accept)
    {
        var bench = new SimulatedDesk();
        var usb = new UsbDaqDevice(_ => new SnapshotTransport());
        var equipment = new Equipment(false, [usb, bench.Source, bench.Generator, bench.Scope]);
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", root]), () => equipment);
        await usb.ConnectAsync("test", TestContext.Current.CancellationToken);
        await bench.Source.ConnectAsync("test", TestContext.Current.CancellationToken);
        var engine = services.GetRequiredService<CalibrationEngine>();
        var called = new List<string>();
        var step = new TestStep(StepKind.AnalogPoint, "AI-V1", 5, 0.1, 0.01, 0.001, 0.2);
        var profile = new TestProfile(Guid.NewGuid(), 1, "USB", RunKind.Verification,
            FitMethod.SinglePoint, [step, step, step with { ChannelId = "AI-V2" }], true);
        var request = new RunRequest(profile, "QA", "", [], (channel, _) =>
        {
            Assert.False(bench.Source.Enabled);
            called.Add(channel.Id);
            return Task.FromResult(accept || channel.Id == "AI-V1");
        });
        await Assert.ThrowsAsync<NotSupportedException>(() => engine.RunAsync(request with { ConfirmChannel = null }, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.RunAsync(request with
            { Profile = profile with { Kind = RunKind.Calibration } }, TestContext.Current.CancellationToken));
        var result = await engine.RunAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(["AI-V1", "AI-V2"], called);
        Assert.False(bench.Source.Enabled);
        Assert.Equal(accept ? RunOutcome.Passed : RunOutcome.Aborted, result.Outcome);
        Assert.Equal(accept ? 3 : 2, result.Points.Count);
        Assert.All(result.Points, p => Assert.Null(p.Uncorrected));
        Assert.Empty(result.Adjustments);
        Assert.Equal(result.Id, Assert.Single(await services.GetRequiredService<IStudioStore>().ListRunsAsync(TestContext.Current.CancellationToken)).Id);
    }

    private sealed class SnapshotTransport : ILineTransport
    {
        private string? query;
        public void WriteLine(string line, CancellationToken cancellationToken) => query = line;
        public string ReadLine(TimeSpan timeout, CancellationToken cancellationToken) => query switch
        {
            "*IDN?" => "OK model=DAQ hw=B serial=TEST fw=1 proto=1 readings=1",
            "MEAS:ANALOG?" => "OK valid=1 flags=0x01 values=5,5,0,0,0,0 codes=1,1,0,0,0,0",
            "MEAS:RTD?" => "OK state=OFF valid=0x0 ohm=0,0,0,0 temp=0,0,0,0",
            "MEAS:IO?" => "OK di=0x00 di_valid=1 counters=0 enc=0x0 hsc4=0 hsc5=0 hsc6=0 overcapture=0 received=0 produced=0",
            _ => throw new InvalidOperationException(query)
        };
        public void Dispose() { }
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
