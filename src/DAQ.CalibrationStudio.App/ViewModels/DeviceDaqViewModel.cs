using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAQ.CalibrationStudio.App.Controls;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Daq;
using DAQ.CalibrationStudio.Domain;

namespace DAQ.CalibrationStudio.App.ViewModels;

public sealed partial class DeviceOutputViewModel(string label, DeviceDaqViewModel daq) : ObservableObject
{
    public string Id { get; } = label;
    public string Label => $"{Id}  {(Active ? "EIN" : "AUS")}";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))] private bool active;

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private Task ToggleAsync() => daq.ToggleDigitalAsync(this);
    internal bool CanToggle() => daq.CanDriveOutputs;
}

public sealed partial class DeviceDaqViewModel(DevicesViewModel page, StudioSession session) : ObservableObject
{
    private MeasurementTick? last;
    private string? acquisitionState;
    private uint faults;
    private DateTimeOffset lastDiagnostic;
    private bool pollingDiagnostics;
    private DeviceIdentity? identity;
    private UsbDaqCalibrationStatus? calibration;
    private readonly Dictionary<(string Id, int Point), FirmwarePoint> draft = [];
    private DateTimeOffset? draftStarted;
    internal void ResetDraft()
    {
        draftStarted = null;
        draft.Clear();
    }

    public DaqConfigurationViewModel Configuration { get; } = new(page, session);

    public IReadOnlyList<ChannelRow> Channels { get; } = ChannelCatalog.All
        .Select((channel, index) => new ChannelRow(channel, index)).ToArray();
    private DeviceOutputViewModel[]? outputs;
    public IReadOnlyList<DeviceOutputViewModel> Outputs => outputs ??= new[] { "DO1", "DO2", "DO3", "DO4" }.Select(id => new DeviceOutputViewModel(id, this)).ToArray();
    public bool CanRoute => page.Can(DeviceKind.Daq, DeviceCapability.Route) && SelectedChannel?.Definition.Group == ChannelGroup.Analog;
    internal bool CanDriveOutputs => page.Can(DeviceKind.Daq, DeviceCapability.DigitalOutput);
    public bool CanAcquire => page.Can(DeviceKind.Daq, DeviceCapability.AcquisitionControl) && calibration is not { Active: true };
    internal bool IsAcquiring => acquisitionState is "RUNNING" or "CLAMP_SETTLE" or "DISCARD";
    public string AcquisitionText => IsAcquiring ? "Erfassung stoppen" : "Erfassung starten";
    public string RtdState => (session.Devices.Active.Daq as UsbDaqDevice)?.LastRtd?.State switch
    {
        "ACTIVE" => "RTD aktiv",
        "OFF" => "RTD gestoppt",
        "FAULT" => "RTD-Fehler",
        _ => "RTD-Status unbekannt"
    };
    public string RtdTemperature => SelectedChannel is { Definition.Group: ChannelGroup.Rtd } channel
        && int.TryParse(channel.Id.AsSpan(3), out int index)
        && (session.Devices.Active.Daq as UsbDaqDevice)?.LastRtd is { } rtd
        && rtd.Temperatures[index - 1] is { } temperature
            ? $"{Presentation.Number(temperature, "0.000")} °C" : "";
    public bool ShowsRtdTemperature => RtdTemperature.Length > 0;

    [ObservableProperty] private ChannelRow? selectedChannel;
    [ObservableProperty] private Fact[] statistics = [];
    [ObservableProperty] private string raw = "—";
    [ObservableProperty] private string correction = "—";
    [ObservableProperty] private string computed = "—";
    [ObservableProperty] private ChartSeries[] chart = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CapturePointOneCommand))]
    [NotifyCanExecuteChangedFor(nameof(CapturePointTwoCommand))]
    private decimal? calibrationReference;

    public bool ShowsCalibration => session.Devices.Active.Daq.Status is { Connected: true } status
        && status.Has(DeviceCapability.FirmwareCalibration);
    public string CalibrationReferenceLabel => SelectedChannel is { Definition.Group: ChannelGroup.Analog } channel
        ? $"Referenz für {channel.Id} in {channel.Definition.Unit}"
        : "Analogeingang in der Kanalübersicht wählen";
    public string CalibrationSummary => calibration switch
    {
        { Active: true, PointState: "MEASURED", MeanAdcCode: { } mean } value =>
            $"Kanal {value.Channel}, Punkt {value.Point} · {value.SampleCount} Messwerte · ADC-Mittel {mean.ToString("0.000", Presentation.German)} · Spanne {value.AdcCodeSpan}",
        { Active: true, PointState: "REJECTED" } value =>
            $"Kanal {value.Channel}, Punkt {value.Point} wurde verworfen.",
        { Active: true } => "Kalibrierentwurf geöffnet",
        { Active: false } value => $"Kein Entwurf · Kalibriergeneration {value.Generation}",
        _ => "Kalibrierstatus wird gelesen"
    };

    partial void OnSelectedChannelChanged(ChannelRow? value)
    {
        CalibrationReference = null;
        RefreshAvailability();
        if (value is null) return;
        UpdateFocus(last?.Frame);
        if (page.Can(DeviceKind.Daq, DeviceCapability.Coefficients))
            _ = ReadCoefficientAsync(value);
    }

    public void Tick()
    {
        if (page.Can(DeviceKind.Daq, DeviceCapability.Diagnostics) && !pollingDiagnostics
            && DateTimeOffset.UtcNow - lastDiagnostic > TimeSpan.FromSeconds(4))
        {
            lastDiagnostic = DateTimeOffset.UtcNow;
            _ = PollDiagnosticsAsync();
        }
        if (SelectedChannel is null)
            SelectedChannel = Channels.FirstOrDefault();
        var latest = session.Measurements.Latest;
        if (!session.Devices.Active.Daq.Status.Connected || latest?.Simulated != session.Devices.Active.Simulated)
            latest = null;
        if (last == latest) return;
        if (latest is not null && last is null && session.Devices.Active.Simulated && SelectedChannel is { } focus
            && page.Can(DeviceKind.Daq, DeviceCapability.Coefficients))
            _ = ReadCoefficientAsync(focus);
        last = latest;
        RefreshRtdReadings();
        foreach (var row in Channels)
        {
            var sample = latest?.Frame.Samples.FirstOrDefault(sample => sample.ChannelId == row.Id);
            row.Update(sample, null, sample?.StdDev, session.Tolerance(row.Definition), "% v. Messbereich");
            if (sample?.Corrected is not null)
            {
                row.Status = "Messwert";
                row.StateTone = session.Devices.Active.Simulated ? "sim" : "ok";
            }
        }
        foreach (var output in Outputs)
        {
            var matchingId = Channels.FirstOrDefault(row => row.Definition.DigitalOutput == output.Id)?.Id;
            var sample = latest?.Frame.Samples.FirstOrDefault(sample => sample.ChannelId == matchingId);
            output.Active = session.Devices.Active.Simulated && sample?.Corrected == 1;
        }
        UpdateFocus(latest?.Frame);
    }

    private void RefreshRtdReadings()
    {
        OnPropertyChanged(nameof(RtdState));
        OnPropertyChanged(nameof(RtdTemperature));
        OnPropertyChanged(nameof(ShowsRtdTemperature));
        BeginCalibrationCommand.NotifyCanExecuteChanged();
    }

    internal void RefreshAvailability()
    {
        var status = session.Devices.Active.Daq.Status;
        if (identity != status.Identity || !status.Connected)
        {
            identity = status.Identity;
            acquisitionState = null;
            faults = 0;
            calibration = null;
            ResetDraft();
            CalibrationReference = null;
            Configuration.Clear();
            if (!status.Connected) session.SetRtd(null);
            lastDiagnostic = default;
            foreach (var channel in Channels) channel.SetCoefficient(null);
        }
        OnPropertyChanged(nameof(AcquisitionText));
        OnPropertyChanged(nameof(CanAcquire));
        OnPropertyChanged(nameof(CanRoute));
        OnPropertyChanged(nameof(ShowsCalibration));
        Configuration.RefreshAvailability();
        OnPropertyChanged(nameof(CalibrationReferenceLabel));
        RefreshCalibrationCommands();
        AcquisitionCommand.NotifyCanExecuteChanged();
        DiagnosticsCommand.NotifyCanExecuteChanged();
        AcknowledgeFaultCommand.NotifyCanExecuteChanged();
        StartRtdCommand.NotifyCanExecuteChanged();
        StopRtdCommand.NotifyCanExecuteChanged();
        StartCountersCommand.NotifyCanExecuteChanged();
        RefreshRtdReadings();
        AssignCommand.NotifyCanExecuteChanged();
        foreach (var output in Outputs) output.ToggleCommand.NotifyCanExecuteChanged();
    }

    private void UpdateFocus(DaqFrame? frame)
    {
        if (SelectedChannel is not { } row) return;
        var sample = frame?.Samples.FirstOrDefault(sample => sample.ChannelId == row.Id);
        var latestTime = frame?.Time ?? DateTimeOffset.UtcNow;
        var ticks = frame is null ? [] : session.Measurements.Snapshot(latestTime.AddSeconds(-5));
        var values = ticks.SelectMany(tick => tick.Frame.Samples)
            .Where(item => item.ChannelId == row.Id && item.Corrected.HasValue)
            .Select(item => item.Corrected!.Value).ToArray();
        var count = values.Length;
        double? mean = count > 0 ? values.Average() : null;
        double? spread = count > 1 ? Math.Sqrt(values.Sum(value => Math.Pow(value - mean!.Value, 2)) / (count - 1)) : null;
        Statistics =
        [
            new("Mittelwert", Presentation.Value(mean, row.Definition)),
            new("Minimum", Presentation.Value(count > 0 ? values.Min() : null, row.Definition)),
            new("Maximum", Presentation.Value(count > 0 ? values.Max() : null, row.Definition)),
            new("Standardabweichung", Presentation.Value(spread, row.Definition, "0.000000")),
            new("Gültige Snapshots (5 s)", count.ToString(Presentation.German))
        ];
        Raw = sample?.Counter?.ToString("N0", Presentation.German) ?? sample?.Raw?.ToString("N0", Presentation.German) ?? "—";
        if (sample?.Counter is not null)
        {
            var rate = CounterRate(ticks, row.Id);
            Statistics =
            [
                new("Rohzähler", Raw),
                new("Zählrate · Hostzeit (ca.)", rate is double r ? $"{r:N2} Imp./s" : "—"),
                new("Hinweis", "Diagnosewert ohne Gerätezeit, keine Frequenzprüfung.")
            ];
        }
        Correction = row.Coefficient is { } coefficient
            ? $"Gain {Presentation.Number(coefficient.Gain, "0.000000")} · Offset {Presentation.Value(coefficient.Offset, row.Definition)}"
            : "—";
        Computed = Presentation.Value(sample?.Corrected, row.Definition);
        Chart = Presentation.HistoryChart(ticks, row.Definition, row.ColorIndex, "Soll / Ist");
    }

    internal static double? CounterRate(IReadOnlyList<MeasurementTick> ticks, string id)
    {
        if (ticks.Count < 2) return null;
        var duration = (ticks[^1].Frame.Time - ticks[0].Frame.Time).TotalSeconds;
        if (duration < 0.5) return null;
        decimal? first = null, previous = null;
        DateTimeOffset? previousTime = null;
        foreach (var tick in ticks)
        {
            if (previousTime is { } time && (tick.Frame.Time <= time || tick.Frame.Time - time > TimeSpan.FromSeconds(1)))
                return null;
            var count = tick.Frame.Samples.FirstOrDefault(sample => sample.ChannelId == id)?.Counter;
            if (count is null || (id != "ENC1" && count < previous)) return null;
            if (id == "ENC1" && Math.Abs((count - previous) ?? 0) > int.MaxValue) return null;
            first ??= count;
            previous = count;
            previousTime = tick.Frame.Time;
        }
        return (double)(previous!.Value - first!.Value) / duration;
    }

    private async Task ReadCoefficientAsync(ChannelRow row)
    {
        Coefficient? coefficient = null;
        try
        {
            await session.Devices.TryPollAsync(async (equipment, ct) =>
            {
                if (equipment.Daq.Status is { Connected: true } status && status.Has(DeviceCapability.Coefficients))
                    coefficient = await equipment.Daq.ReadCoefficientAsync(row.Id, ct);
            }, session.LifetimeToken);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            session.LogDevice("DAQ", error.Message);
            return;
        }
        if (coefficient is not null)
        {
            row.SetCoefficient(coefficient);
            if (SelectedChannel == row) UpdateFocus(last?.Frame);
        }
    }

    [RelayCommand(CanExecute = nameof(CanAcquire))]
    private async Task AcquisitionAsync()
    {
        var requestedStart = !IsAcquiring;
        bool completed = false;
        await page.PerformAsync(async (equipment, token) =>
        {
            equipment.Require(DeviceKind.Daq, DeviceCapability.AcquisitionControl);
            var device = (IDaqAcquisitionControl)equipment.Daq;
            var before = await ((UsbDaqDevice)device).ReadDiagnosticsAsync(token);
            var beforeRunning = before.AcquisitionState is "RUNNING" or "CLAMP_SETTLE" or "DISCARD";
            if (requestedStart != beforeRunning || requestedStart && before.AcquisitionState != "RUNNING")
                await device.SetAcquisitionAsync(requestedStart, token);
            completed = true;
        }, "Erfassungszustand bestätigt.");
        if (completed) await page.IdentifyDeviceAsync(DeviceKind.Daq);
    }

    private void RefreshCalibrationCommands()
    {
        OnPropertyChanged(nameof(CalibrationSummary));
        BeginCalibrationCommand.NotifyCanExecuteChanged();
        CapturePointOneCommand.NotifyCanExecuteChanged();
        CapturePointTwoCommand.NotifyCanExecuteChanged();
        AbortCalibrationCommand.NotifyCanExecuteChanged();
        StoreCalibrationCommand.NotifyCanExecuteChanged();
        AcquisitionCommand.NotifyCanExecuteChanged();
        StartRtdCommand.NotifyCanExecuteChanged();
        StartCountersCommand.NotifyCanExecuteChanged();
    }

    private bool CanAcknowledgeFault() => faults != 0 && page.Can(DeviceKind.Daq, DeviceCapability.AcquisitionControl);

    [RelayCommand(CanExecute = nameof(CanAcknowledgeFault))]
    private async Task AcknowledgeFaultAsync()
    {
        await page.PerformAsync((equipment, token) =>
        {
            equipment.Require(DeviceKind.Daq, DeviceCapability.AcquisitionControl);
            return ((UsbDaqDevice)equipment.Daq).AcknowledgeFaultAsync(token);
        });
        await PollDiagnosticsAsync();
    }

    private bool CanControlPeripherals() => page.Can(DeviceKind.Daq, DeviceCapability.AcquisitionControl | DeviceCapability.Measurements);
    private bool CanStartPeripherals() => CanControlPeripherals() && calibration is not { Active: true };

    [RelayCommand(CanExecute = nameof(CanStartPeripherals))]
    private Task StartRtdAsync() => SetRtdAsync(true);

    [RelayCommand(CanExecute = nameof(CanControlPeripherals))]
    private Task StopRtdAsync() => SetRtdAsync(false);

    private Task SetRtdAsync(bool enabled) => page.PerformAsync(async (equipment, token) =>
    {
        equipment.Require(DeviceKind.Daq, DeviceCapability.AcquisitionControl | DeviceCapability.Measurements);
        await ((UsbDaqDevice)equipment.Daq).SetRtdAsync(enabled, token);
        RefreshRtdReadings();
    });

    [RelayCommand(CanExecute = nameof(CanStartPeripherals))]
    private Task StartCountersAsync() => page.PerformAsync(async (equipment, token) =>
    {
        equipment.Require(DeviceKind.Daq, DeviceCapability.AcquisitionControl | DeviceCapability.Measurements);
        await ((UsbDaqDevice)equipment.Daq).StartCountersAsync(token);
    }, "DAQ-Zähler gestartet und bestätigt.");

    private bool CanOperateCalibration() => page.Can(DeviceKind.Daq, DeviceCapability.FirmwareCalibration);
    private bool CanBeginCalibration() => CanOperateCalibration() && !IsAcquiring
        && (session.Devices.Active.Daq as UsbDaqDevice)?.LastRtd?.State != "ACTIVE"
        && calibration is { Active: false };
    private bool CanAbortCalibration() => CanOperateCalibration() && calibration is { Active: true };
    private bool CanStoreCalibration() => CanOperateCalibration() && calibration is { CanStore: true };
    private bool CanCapturePointOne() => CanAbortCalibration()
        && calibration?.PointState != "PENDING"
        && CalibrationReference.HasValue
        && SelectedChannel?.Definition.Group == ChannelGroup.Analog;
    private bool CanCapturePointTwo() => CanCapturePointOne()
        && TryGetCalibrationChannelMask(out var mask) && ((calibration?.FirstPoints ?? 0) & mask) != 0;

    private bool TryGetCalibrationChannelMask(out uint mask)
    {
        int index = Channels.TakeWhile(channel => channel != SelectedChannel).Count();
        mask = index < 6 ? 1u << index : 0;
        return mask != 0;
    }

    [RelayCommand(CanExecute = nameof(CanBeginCalibration))]
    private Task BeginCalibrationAsync() => PerformCalibrationAsync(async (daq, token) =>
    {
        var opened = await daq.BeginCalibrationAsync(token);
        ResetDraft();
        draftStarted = DateTimeOffset.Now;
        return opened;
    });

    [RelayCommand(CanExecute = nameof(CanCapturePointOne))]
    private Task CapturePointOneAsync() => CapturePointAsync(1);

    [RelayCommand(CanExecute = nameof(CanCapturePointTwo))]
    private Task CapturePointTwoAsync() => CapturePointAsync(2);

    private Task CapturePointAsync(int point) => SelectedChannel is { } channel && CalibrationReference is { } reference
        ? PerformCalibrationAsync(async (daq, token) =>
        {
            var captured = await daq.CaptureCalibrationPointAsync(channel.Id, point, reference, token);
            if (point == 1) draft.Remove((channel.Id, 2));
            draft[(channel.Id, point)] = new(channel.Id, point, reference, captured.SampleCount!.Value,
                captured.MeanAdcCode!.Value, captured.AdcCodeSpan!.Value);
            CalibrationReference = null;
            return captured;
        })
        : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanAbortCalibration))]
    private Task AbortCalibrationAsync() => PerformCalibrationAsync(async (daq, token) =>
    {
        var result = await daq.AbortCalibrationAsync(token);
        ResetDraft();
        return result;
    });

    [RelayCommand(CanExecute = nameof(CanStoreCalibration))]
    private async Task StoreCalibrationAsync()
    {
        var tester = session.Settings.Operator.Trim();
        if (tester.Length == 0)
        {
            session.Say("Vor der Freigabe die Prüfer-Kennung in den Einstellungen speichern.");
            return;
        }
        if (calibration is not { CanStore: true } before) return;
        var points = draft.Values.OrderBy(p => p.Channel).ThenBy(p => p.Point).ToArray();
        var identity = session.Devices.Active.Daq.Status.Identity;
        if (identity is null) return;
        if (!await session.Files.ConfirmAsync("DAQ-Kalibrierung speichern",
            $"Prüfer {tester} · DAQ {identity.Serial} · Generation {before.Generation}\n" +
            string.Join("\n", points.Select(p => $"{p.Channel} P{p.Point} · {p.Reference} {ChannelCatalog.Get(p.Channel).Unit}")) +
            "\nNur in dieser Sitzung erfasste Punkte sind dokumentiert. Die Firmware aktiviert den gesamten Satz dauerhaft.",
            "Im EEPROM speichern", "Kalibriersatz geprüft und freigegeben")) return;
        await PerformCalibrationAsync(async (daq, token) =>
        {
            if (identity != daq.Status.Identity) throw new InvalidOperationException("DAQ gewechselt.");
            var run = new RunResult(Guid.NewGuid(), draftStarted ?? DateTimeOffset.Now, DateTimeOffset.Now,
                new TestProfile(Guid.NewGuid(), 1, "Firmware-Zweipunktjustierung", RunKind.Calibration, FitMethod.TwoPoint, [], true),
                new(identity.Model, identity.Serial, identity.Firmware, identity.Revision), [], tester,
                $"{session.Settings.Conditions} · Generation {before.Generation} · Geänderte Kanäle 0x{before.EditedChannels:X}. " +
                "Nur Aufnahmen dieser Sitzung. Kein Nachweis einer unabhängigen Verifikation.",
                false, RunOutcome.Released, [], []) { FirmwarePoints = points };
            await session.Store.SaveRunAsync(run, token);
            var intent = new Approval(Guid.NewGuid(), run.Id, DateTimeOffset.Now, tester,
                "EEPROM freigegeben · Rückmeldung ausstehend", [], false);
            await session.Store.AddApprovalAsync(intent, token);
            UsbDaqCalibrationStatus result;
            try
            {
                result = await daq.StoreCalibrationAsync(token, before);
            }
            catch (Exception ex)
            {
                await session.Store.AddApprovalAsync(intent with { Id = Guid.NewGuid(), Time = DateTimeOffset.Now,
                    Target = "EEPROM nicht bestätigt", Error = ex.Message }, CancellationToken.None);
                throw;
            }
            ResetDraft();
            await session.Store.AddApprovalAsync(intent with { Id = Guid.NewGuid(), Time = DateTimeOffset.Now,
                Target = $"EEPROM · Generation {result.Generation} bestätigt", Verified = true }, CancellationToken.None);
            session.Say("Firmwaregeneration bestätigt. Protokoll unter Berichte verfügbar.");
            return result;
        });
    }

    private async Task PerformCalibrationAsync(Func<UsbDaqDevice, CancellationToken, Task<UsbDaqCalibrationStatus>> operation)
    {
        await page.PerformAsync(async (equipment, token) =>
        {
            equipment.Require(DeviceKind.Daq, DeviceCapability.FirmwareCalibration);
            calibration = await operation((UsbDaqDevice)equipment.Daq, token);
            RefreshCalibrationCommands();
        });
        if (CanOperateCalibration()) await PollDiagnosticsAsync();
    }

    private async Task PollDiagnosticsAsync()
    {
        pollingDiagnostics = true;
        try
        {
            UsbDaqDiagnostics? snapshot = null;
            UsbDaqCounters? counters = null;
            var selected = session.Devices.Active;
            await session.Devices.TryPollAsync(async (equipment, token) =>
            {
                if (ReferenceEquals(selected, equipment) && equipment.Daq is UsbDaqDevice daq && daq.Status.Connected)
                {
                    snapshot = await daq.ReadDiagnosticsAsync(token);
                    counters = daq.LastCounters;
                }
            }, session.LifetimeToken);
            if (snapshot is not null && ReferenceEquals(selected, session.Devices.Active))
                page.PublishDaqDiagnostics(ApplyDiagnostics(snapshot, counters));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            session.LogDevice("DAQ", error.Message);
        }
        finally { pollingDiagnostics = false; }
    }

    private bool CanReadDiagnostics() => page.Can(DeviceKind.Daq, DeviceCapability.Diagnostics);

    [RelayCommand(CanExecute = nameof(CanReadDiagnostics))]
    private Task DiagnosticsAsync() => page.IdentifyDeviceAsync(DeviceKind.Daq);

    [RelayCommand(CanExecute = nameof(CanRoute))]
    private Task AssignAsync()
    {
        if (SelectedChannel is not { } channel)
            return Task.CompletedTask;
        return page.PerformAsync((equipment, token) =>
        {
            equipment.Require(DeviceKind.Daq, DeviceCapability.Route);
            return equipment.Daq.SetRouteAsync(channel.Id, token);
        }, $"Prüfadapter auf {channel.Id} geschaltet.");
    }

    internal Task ToggleDigitalAsync(DeviceOutputViewModel output) => page.PerformAsync(async (equipment, token) =>
    {
        equipment.Require(DeviceKind.Daq, DeviceCapability.DigitalOutput);
        var next = !output.Active;
        await equipment.Daq.SetDigitalOutputAsync(output.Id, next, token);
        output.Active = next;
    });

    internal Fact[] ApplyDiagnostics(UsbDaqDiagnostics diagnostics, UsbDaqCounters? counters)
    {
        acquisitionState = diagnostics.AcquisitionState;
        faults = diagnostics.Faults;
        calibration = diagnostics.Calibration;
        AcknowledgeFaultCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(AcquisitionText));
        RefreshCalibrationCommands();
        var values = new List<Fact>
        {
            new("Erfassung", diagnostics.AcquisitionState, diagnostics.AcquisitionState == "RUNNING" ? "ok" : ""),
            new("Start-Sperren", $"0x{diagnostics.StartBlocks:X4}", diagnostics.StartBlocks == 0 ? "" : "warn"),
            new("Fehlerflags", $"0x{diagnostics.Faults:X4}", diagnostics.Faults == 0 ? "" : "err"),
            new("Kalibriergeneration", diagnostics.CalibrationGeneration.ToString(Presentation.German)),
            new("Eingangsspannung", Presentation.Value(diagnostics.InputVolts, Quantity.Voltage)),
            new("Analoge Versorgung", Presentation.Value(diagnostics.Analog5Volts, Quantity.Voltage)),
            new("VDDA", Presentation.Value(diagnostics.VddaVolts, Quantity.Voltage)),
            new("CPU / Platine", $"{Presentation.Number(diagnostics.CpuCelsius, "0.0")} / {Presentation.Number(diagnostics.BoardCelsius, "0.0")} °C")
        };
        if (diagnostics.Calibration is { } current)
        {
            values.Add(new("Kalibrierentwurf", current.Active ? current.PointState ?? "Aktiv" : "Keine Sitzung"));
            values.Add(new("Kalibrierstatus V1–I3", $"Bereit: 0x{current.ReadyChannels:X2}"));
            if (current.Active)
                values.Add(new("Punktstatus", $"Bearbeitet: 0x{current.EditedChannels:X2} · erster Punkt: 0x{current.FirstPoints:X2}"));
        }
        if (counters is { Initialized: true })
        {
            values.Add(new("ENC / HSC4 / HSC5 / HSC6", $"{counters.Encoder} / {counters.Hsc4} / {counters.Hsc5} / {counters.Hsc6}"));
            values.Add(new("Übererfassungen", counters.Overcapture.ToString(Presentation.German), counters.Overcapture == 0 ? "" : "warn"));
        }
        return values.ToArray();
    }
}
