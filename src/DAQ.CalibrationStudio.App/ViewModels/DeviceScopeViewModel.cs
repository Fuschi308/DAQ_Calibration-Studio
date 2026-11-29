using System.Diagnostics;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAQ.CalibrationStudio.App.Controls;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Instruments;

namespace DAQ.CalibrationStudio.App.ViewModels;

public sealed record ScopeMetric(string Label, string Ch1, string Ch2);

public sealed partial class DeviceScopeViewModel(DevicesViewModel page, StudioSession session) : ObservableObject
{
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(107);
    private readonly Queue<LiveFrame> pendingFrames = new();
    private IScopeDevice? observed;
    private ScopeCapture? capture;
    private bool capturedInSimulation;
    private bool? running;
    private bool polling;
    private bool settingsLoaded;
    private bool waitingForSingle;
    private long? pollErrorAt;
    private long? stoppedCheckAt;
    private long? displayedAt;
    private bool scopeVisible;
    private bool displayingFrames;

    private sealed record LiveFrame(ScopeCapture Capture, ScopeMetric[] Rows, bool Running, ScopeSettings? Settings);

    public IReadOnlyList<string> Couplings { get; } = ["DC", "AC", "GND"];
    public IReadOnlyList<string> TriggerChannels { get; } = ["CH1", "CH2"];
    public IReadOnlyList<string> TriggerEdges { get; } = ["Steigend", "Fallend"];
    public IReadOnlyList<string> ProbeFactors { get; } = ["1X", "10X"];
    public IReadOnlyList<string> AcquisitionModes { get; } = ["Sample", "Peak", "Average"];
    public bool IsHardwareScope => !page.ScopeSimulation;
    public bool CanShow1 => page.ScopeSimulation && CanScope();
    public string RunText => running is true ? "Stop" : "Run";
    public string ScopeNotice => page.ScopeSimulation ? "Simuliertes Oszilloskop · Cursorzeit in s" :
        capture?.Kind == ScopeCaptureKind.Memory ? "Reales Oszilloskop über USB · Tiefenspeicher" :
        "Reales Oszilloskop über USB · SCREEN-Min/Max";


    [ObservableProperty] private bool show1 = true;
    [ObservableProperty] private bool show2 = true;
    [ObservableProperty] private decimal? timeDiv = 0.5m;
    [ObservableProperty] private decimal? voltsDiv1 = 1;
    [ObservableProperty] private decimal? voltsDiv2 = 1;
    [ObservableProperty] private string coupling1 = "DC";
    [ObservableProperty] private string coupling2 = "DC";
    [ObservableProperty] private string? probe1;
    [ObservableProperty] private string? probe2;
    [ObservableProperty] private string? acquisitionMode;
    [ObservableProperty] private string triggerChannel = "CH1";
    [ObservableProperty] private string triggerEdge = "Steigend";
    [ObservableProperty] private decimal? triggerLevel = 0;
    [ObservableProperty] private ChartSeries[] chart = [];
    [ObservableProperty] private ScopeMetric[] metrics = [];

    internal void RefreshAvailability()
    {
        var selected = session.Devices.Active.Scope;
        var state = selected.Status;
        if (!state.Connected || !ReferenceEquals(observed, selected))
        {
            capture = null;
            Chart = [];
            Metrics = [];
            pendingFrames.Clear();
            settingsLoaded = false;
            waitingForSingle = false;
            pollErrorAt = null;
            stoppedCheckAt = null;
            running = state.Connected && page.ScopeSimulation ? true : null;
        }
        observed = state.Connected ? selected : null;
        OnPropertyChanged(nameof(RunText));
        OnPropertyChanged(nameof(IsHardwareScope));
        OnPropertyChanged(nameof(CanShow1));
        OnPropertyChanged(nameof(ScopeNotice));
        RunCommand.NotifyCanExecuteChanged();
        SingleCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
        ReadMemoryCommand.NotifyCanExecuteChanged();
        SaveScreenshotCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
    }

    private bool CanScope() => page.Can(DeviceKind.PeakTech, DeviceCapability.Scope);
    private bool CanReadMemory() => page.Can(DeviceKind.PeakTech, DeviceCapability.ScopeMemory);
    private bool CanSaveScreenshot() => IsHardwareScope && CanScope();
    private bool CanConfigure() => CanScope() && settingsLoaded;
    private bool CanExport() => capture is { Traces.Count: > 0 } && !session.Busy;
    private bool CanDisplayLive => scopeVisible && page.ShowScope && CanScope();

    internal void SetScopeVisible(bool visible)
    {
        scopeVisible = visible;
        if (!CanDisplayLive)
        {
            pendingFrames.Clear();
            displayedAt = null;
        }
    }

    public void Tick()
    {
        var checkStopped = running == false && observed is PeakTechDevice;
        if (!CanScope() || polling
            || running == false && !checkStopped && settingsLoaded
            || checkStopped && stoppedCheckAt is long checkedAt && Stopwatch.GetElapsedTime(checkedAt) < TimeSpan.FromSeconds(1)
            || pollErrorAt is long failed && Stopwatch.GetElapsedTime(failed) < TimeSpan.FromSeconds(2))
            return;
        if (checkStopped) stoppedCheckAt = Stopwatch.GetTimestamp();
        _ = PollAsync(checkStopped);
    }

    private async Task PollAsync(bool checkStopped)
    {
        var selected = session.Devices.Active;
        var readSettings = !settingsLoaded || waitingForSingle;
        polling = true;
        try
        {
            if (selected.Scope is PeakTechDevice peakTech)
            {
                bool polled;
                do
                {
                    polled = await PollPeakTechAsync(selected, peakTech, checkStopped);
                }
                while (polled && !checkStopped && running != false && CanDisplayLive
                    && peakTech.Status.Identity?.Firmware == "V1.2.1"
                    && !session.LifetimeToken.IsCancellationRequested);
                pollErrorAt = null;
                return;
            }

            ScopeSettings? actual = null;
            ScopeCapture? measured = null;
            var rows = await Task.Run(async () =>
            {
                await session.Devices.TryPollAsync(async (equipment, token) =>
                {
                    if (!ReferenceEquals(selected, equipment) || !equipment.Scope.Status.Connected) return;
                    measured = await equipment.Scope.CaptureAsync(token);
                    if (readSettings)
                    {
                        try { actual = await equipment.Scope.ReadScopeAsync(token); }
                        catch (InvalidOperationException error) { session.LogDevice("PeakTech", error.Message); }
                    }
                }, session.LifetimeToken).ConfigureAwait(false);
                return measured is null ? null : MeasureCapture(measured, selected.ScopeIsSimulated);
            }, session.LifetimeToken);
            if (!ReferenceEquals(selected, session.Devices.Active) || !selected.Scope.Status.Connected) return;
            pollErrorAt = null;
            if (actual is not null) UpdateSettings(actual);
            if (measured is not null) UpdateCapture(measured, rows);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            pollErrorAt = Stopwatch.GetTimestamp();
            session.LogDevice("PeakTech", error.Message);
        }
        finally { polling = false; }
    }

    private async Task<bool> PollPeakTechAsync(Equipment selected, PeakTechDevice peakTech, bool checkStopped)
    {
        var polled = false;
        await Task.Run(() => session.Devices.TryPollAsync(async (equipment, token) =>
        {
            if (!ReferenceEquals(selected, equipment) || !peakTech.Status.Connected) return;
            await peakTech.CaptureLiveAsync(checkStopped, async (measured, isRunning, actual) =>
            {
                var rows = MeasureCapture(measured);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !CanDisplayLive || !ReferenceEquals(selected, session.Devices.Active)) return;
                    QueueLiveFrame(new LiveFrame(measured, rows, isRunning, actual));
                }, DispatcherPriority.Background);
            }, token);
            polled = true;
        }, session.LifetimeToken), session.LifetimeToken);
        return polled;
    }

    private void QueueLiveFrame(LiveFrame frame)
    {
        if (!frame.Running)
        {
            pendingFrames.Clear();
            DisplayLiveFrame(frame);
            return;
        }

        if (pendingFrames.Count >= 12) pendingFrames.Dequeue();
        pendingFrames.Enqueue(frame);
        if (!displayingFrames) _ = DisplayLiveFramesAsync();
    }

    private async Task DisplayLiveFramesAsync()
    {
        displayingFrames = true;
        try
        {
            while (CanDisplayLive && pendingFrames.Count > 0)
            {
                if (displayedAt is long lastFrame)
                {
                    var wait = FrameInterval - Stopwatch.GetElapsedTime(lastFrame);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, session.LifetimeToken);
                }
                if (!CanDisplayLive || !pendingFrames.TryDequeue(out var frame)) return;
                DisplayLiveFrame(frame);
            }
        }
        catch (OperationCanceledException) when (session.LifetimeToken.IsCancellationRequested) { }
        finally { displayingFrames = false; }
    }

    private void DisplayLiveFrame(LiveFrame frame)
    {
        displayedAt = Stopwatch.GetTimestamp();
        var alreadyStopped = running == false && !frame.Running;
        if (frame.Settings is not null && (!settingsLoaded || waitingForSingle))
            UpdateSettings(frame.Settings);
        else
            UpdateRunning(frame.Running);
        if (frame.Capture.Traces.Count > 0 && (!alreadyStopped || capture is null))
            UpdateCapture(frame.Capture, frame.Rows);
    }

    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private async Task ApplyAsync()
    {
        ScopeSettings? actual = null;
        ScopeCapture? measured = null;
        await page.PerformAsync(async (equipment, token) =>
        {
            if (TimeDiv is not decimal time || VoltsDiv1 is not decimal scale1 ||
                VoltsDiv2 is not decimal scale2 || TriggerLevel is not decimal trigger)
                throw new ArgumentException("Zeitbasis, beide Vertikalskalen und den Triggerpegel eingeben.");
            equipment.Require(DeviceKind.PeakTech, DeviceCapability.Scope);
            var next = new ScopeSettings((double)(time / 1000), (double)scale1, (double)scale2, TriggerChannel == "CH2" ? 2 : 1,
                (double)trigger, TriggerEdge == "Steigend", Coupling1, Coupling2, Show1, Show2)
            {
                Probe1 = Probe1,
                Probe2 = Probe2,
                AcquisitionMode = AcquisitionMode
            };
            await equipment.Scope.ConfigureScopeAsync(next, token);
            actual = await equipment.Scope.ReadScopeAsync(token);
            measured = await equipment.Scope.CaptureAsync(token);
        });
        if (actual is not null) UpdateSettings(actual);
        if (measured is not null) UpdateCapture(measured);
    }

    [RelayCommand(CanExecute = nameof(CanScope))]
    private Task RunAsync() => ControlAsync(running is true ? ScopeAction.Stop : ScopeAction.Run);

    [RelayCommand(CanExecute = nameof(CanScope))]
    private Task SingleAsync() => ControlAsync(ScopeAction.Single);

    [RelayCommand(CanExecute = nameof(CanScope))]
    private Task RefreshAsync() => ReadAsync();

    [RelayCommand(CanExecute = nameof(CanReadMemory))]
    private async Task ReadMemoryAsync()
    {
        ScopeCapture? measured = null;
        await page.PerformAsync(async (equipment, token) =>
        {
            equipment.Require(DeviceKind.PeakTech, DeviceCapability.ScopeMemory);
            if (equipment.Scope is IMemoryScopeDevice memory)
                measured = await memory.CaptureMemoryAsync(token);
        });
        if (measured is null) return;
        UpdateRunning(false);
        UpdateCapture(measured);
    }

    [RelayCommand(CanExecute = nameof(CanSaveScreenshot))]
    private Task SaveScreenshotAsync() => session.PerformAsync(async () =>
    {
        var file = await session.Files.SaveAsync("PeakTech-Bildschirm als BMP speichern",
            $"peaktech-{DateTime.Now:yyyyMMdd-HHmmss}", "bmp");
        if (file is null) return;
        await session.Devices.UseAsync(async (equipment, ct) =>
        {
            equipment.Require(DeviceKind.PeakTech, DeviceCapability.Scope);
            if (equipment.Scope is not PeakTechDevice scope)
                throw new NotSupportedException("Ein verbundener P 1400 ist für den Bildschirmabzug erforderlich.");
            var bitmap = await scope.CaptureScreenshotAsync(ct);
            await File.WriteAllBytesAsync(file, bitmap, ct);
        }, session.LifetimeToken);
        session.Say("PeakTech-Bildschirmabzug gespeichert.");
    }, exclusive: true);

    private async Task ControlAsync(ScopeAction action)
    {
        ScopeCapture? result = null;
        ScopeSettings? actual = null;
        var simulated = page.ScopeSimulation;
        await page.PerformAsync(async (equipment, token) =>
        {
            equipment.Require(DeviceKind.PeakTech, DeviceCapability.Scope);
            await equipment.Scope.ControlScopeAsync(action, token);
            actual = await equipment.Scope.ReadScopeAsync(token);
            if (action != ScopeAction.Single || actual.Running == false || simulated)
                result = await equipment.Scope.CaptureAsync(token);
        });
        if (actual is not null)
        {
            waitingForSingle = !simulated && action == ScopeAction.Single && actual.Running != false;
            UpdateSettings(actual);
            if (simulated) UpdateRunning(action == ScopeAction.Run);
            if (waitingForSingle)
                session.Say("Einzeltrigger wartet auf eine passende Flanke.");
        }
        if (result is not null) UpdateCapture(result);
    }

    private async Task ReadAsync()
    {
        ScopeSettings? actual = null;
        ScopeCapture? measured = null;
        await page.PerformAsync(async (equipment, token) =>
        {
            equipment.Require(DeviceKind.PeakTech, DeviceCapability.Scope);
            measured = await equipment.Scope.CaptureAsync(token);
            actual = await equipment.Scope.ReadScopeAsync(token);
        });
        if (actual is not null) UpdateSettings(actual);
        if (measured is not null) UpdateCapture(measured);
    }

    private void UpdateSettings(ScopeSettings actual)
    {
        TimeDiv = (decimal)(actual.TimePerDiv * 1000);
        VoltsDiv1 = (decimal)actual.VoltsPerDiv1;
        VoltsDiv2 = (decimal)actual.VoltsPerDiv2;
        TriggerChannel = $"CH{actual.TriggerChannel}";
        TriggerLevel = (decimal)actual.TriggerLevel;
        TriggerEdge = actual.Rising ? "Steigend" : "Fallend";
        Show1 = actual.Show1;
        Show2 = actual.Show2;
        Coupling1 = actual.Coupling1;
        Coupling2 = actual.Coupling2;
        Probe1 = actual.Probe1;
        Probe2 = actual.Probe2;
        AcquisitionMode = actual.AcquisitionMode;
        if (actual.Running is bool state) UpdateRunning(state);
        settingsLoaded = true;
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private void UpdateRunning(bool state)
    {
        if (!state)
        {
            waitingForSingle = false;
            if (running != false) stoppedCheckAt = Stopwatch.GetTimestamp();
        }
        if (running == state) return;
        running = state;
        OnPropertyChanged(nameof(RunText));
    }

    private void UpdateCapture(ScopeCapture measured, ScopeMetric[]? rows = null)
    {
        var simulated = page.ScopeSimulation;
        if (capture == measured && capturedInSimulation == simulated) return;
        capture = measured;
        capturedInSimulation = simulated;
        OnPropertyChanged(nameof(ScopeNotice));
        Chart = measured.Traces.Select(trace => new ChartSeries($"CH{trace.Channel}", "V", trace.Seconds, trace.Volts, trace.Channel - 1)
        {
            Minimum = trace.MinimumVolts,
            Maximum = trace.MaximumVolts
        }).ToArray();
        rows ??= MeasureCapture(measured, simulated);
        if (!rows.SequenceEqual(Metrics))
            Metrics = rows;
        ExportCommand.NotifyCanExecuteChanged();
    }

    private static ScopeMetric[] MeasureCapture(ScopeCapture measured, bool simulated = false)
    {
        Stats? a = Stats.From(measured.Traces.FirstOrDefault(trace => trace.Channel == 1));
        Stats? b = Stats.From(measured.Traces.FirstOrDefault(trace => trace.Channel == 2));
        var approximate = !simulated;
        ScopeMetric[] rows =
        [
            new("Frequenz", Measure(1 / a?.Period, "Hz", approximate), Measure(1 / b?.Period, "Hz", approximate)),
            new("Periode", Measure(a?.Period * 1000, "ms", approximate), Measure(b?.Period * 1000, "ms", approximate)),
            new("Spitze–Spitze", Measure(a?.Range, "V"), Measure(b?.Range, "V")),
            new("Minimum", Measure(a?.Min, "V"), Measure(b?.Min, "V")),
            new("Maximum", Measure(a?.Max, "V"), Measure(b?.Max, "V")),
            new("Mittelwert", Measure(a?.Mean, "V", approximate), Measure(b?.Mean, "V", approximate)),
            new("RMS", Measure(a?.Rms, "V", approximate), Measure(b?.Rms, "V", approximate)),
            new("Tastverhältnis", Measure(a?.Duty, "%", approximate), Measure(b?.Duty, "%", approximate)),
        ];
        if (!simulated) return rows;
        double? phase = null;
        if (a is { Period: > 0, FirstRise: { } first } &&
            b is { Period: > 0, FirstRise: { } second } && Math.Abs(a.Period.Value - b.Period.Value) <= a.Period * 0.02)
            phase = Math.IEEERemainder((first - second) / a.Period.Value * 360, 360);
        return [.. rows, new("Phase A → B", "—", Measure(phase, "°"))];
    }

    private static string Measure(double? value, string unit, bool approximate = false) => value is null ? "—" :
        $"{(approximate ? "≈ " : "")}{Presentation.Number(value, "0.####")} {unit}";

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportAsync()
    {
        if (capture is not { Traces.Count: > 0 } measured) return Task.CompletedTask;
        var mode = capturedInSimulation ? "SIMULATION" : "HARDWARE";
        var captureKind = measured.Kind == ScopeCaptureKind.Memory ? "DEPMEM" : "SCREEN";
        return session.PerformAsync(async () =>
        {
            var file = await session.Files.SaveAsync("Oszilloskop-Aufnahme als CSV", $"scope-{mode.ToLowerInvariant()}-{measured.Time:yyyyMMdd-HHmmss}", "csv");
            if (file is null) return;
            await using var writer = new StreamWriter(file, false, new UTF8Encoding(true));
            await writer.WriteLineAsync("mode;received_at;channel;time_s;voltage_v;minimum_v;maximum_v;capture");
            foreach (var trace in measured.Traces)
                for (var index = 0; index < trace.Seconds.Length; index++)
                {
                    session.LifetimeToken.ThrowIfCancellationRequested();
                    await writer.WriteLineAsync(FormattableString.Invariant($"{mode};{measured.Time:O};CH{trace.Channel};{trace.Seconds[index]:R};{trace.Volts[index]:R};{trace.MinimumVolts?[index]:R};{trace.MaximumVolts?[index]:R};{captureKind}"));
                }
            session.Say("Oszilloskop-Aufnahme als CSV exportiert.");
        }, exclusive: true);
    }

    private sealed record Stats(double Min, double Max, double Mean, double Rms, double? Period, double? Duty, double? FirstRise)
    {
        public double Range => Max - Min;

        public static Stats? From(ScopeTrace? trace)
        {
            if (trace is null || trace.Volts.Length == 0) return null;
            var values = trace.Volts;
            var minimum = trace.MinimumVolts?.Min() ?? values.Min();
            var maximum = trace.MaximumVolts?.Max() ?? values.Max();
            var mean = values.Average();
            var rms = Math.Sqrt(values.Average(value => value * value));
            var rising = new List<(double Time, int Index)>();
            var falling = new List<(double Time, int Index)>();
            if (maximum - minimum > 1e-9)
            {
                // Small hysteresis around mid-level prevents one noisy edge from becoming several periods.
                var middle = (minimum + maximum) / 2;
                var band = (maximum - minimum) * 0.1;
                var state = 0;
                for (var index = 0; index < values.Length; index++)
                {
                    var nextState = values[index] <= middle - band ? -1 : values[index] >= middle + band ? 1 : state;
                    if (state != 0 && state != nextState)
                        (nextState == 1 ? rising : falling).Add((trace.Seconds[index], index));
                    state = nextState;
                }
            }
            double? period = null, duty = null;
            if (rising.Count >= 2 && rising[^1].Index - rising[0].Index >= (rising.Count - 1) * 8)
            {
                period = (rising[^1].Time - rising[0].Time) / (rising.Count - 1);
                if (period <= 0) period = null;
                var fall = falling.FindIndex(edge => edge.Index > rising[0].Index && edge.Index < rising[1].Index);
                if (fall >= 0 && period > 0) duty = 100 * (falling[fall].Time - rising[0].Time) / period;
            }
            return new Stats(minimum, maximum, mean, rms, period, duty, rising.Count > 0 ? rising[0].Time : null);
        }
    }
}
