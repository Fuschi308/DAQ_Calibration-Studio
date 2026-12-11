using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAQ.CalibrationStudio.App.Controls;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Domain;
using DAQ.CalibrationStudio.Instruments;
using Fnirsi.SG004A;

namespace DAQ.CalibrationStudio.App.ViewModels;

public sealed record SourceQuickPoint(string Label, decimal Value);

public sealed partial class DeviceSourceViewModel(DevicesViewModel page, StudioSession session) : ObservableObject
{
    private DateTimeOffset lastPoll;
    private long lastSequence = -1;
    private bool reading;
    private SourceReading? readback;
    private ushort? outputModeRaw;
    private OutputState reportedOutput;

    public Quantity SelectedQuantity => Mode == "Strom" ? Quantity.Current : Quantity.Voltage;
    public bool CanProgram => page.Can(DeviceKind.Fnirsi, DeviceCapability.SetpointOnly) && readback is not null;
    public bool HasOutputControl => session.Devices.Active.Source.Status.Has(DeviceCapability.AnalogSource);
    public bool CanSelectOutputMode => page.Can(DeviceKind.Fnirsi, DeviceCapability.AnalogSource)
        && reportedOutput == OutputState.Off;
    private bool CanToggleOutput() => page.Can(DeviceKind.Fnirsi, DeviceCapability.AnalogSource)
        && (reportedOutput == OutputState.On || reportedOutput == OutputState.Off && readback?.Confirmed is not null);
    public string OperatingMode => readback is not null ? Mode
        : outputModeRaw is ushort raw ? $"Ausgangsmodus 0x{raw:X4} · Spannung oder Aktivstrom für Sollwerte wählen."
        : "Warte auf Betriebsart.";
    public string OutputText => reportedOutput switch
    {
        OutputState.On => "Gerät meldet Ausgang EIN",
        OutputState.Off => "Gerät meldet Ausgang AUS",
        _ => "Ausgangsschaltzustand unbekannt"
    };
    public string ToggleOutputText => reportedOutput == OutputState.On ? "Ausschalten" : "Einschalten";
    public IReadOnlyList<string> OutputModes { get; } = ["Spannung", "Strom"];
    public string RequestedText => Present(readback?.Requested);
    public string ConfirmedText => Present(readback?.Confirmed);
    public string IndependentText => Present(readback?.IndependentReference);
    private string Present(double? value) => Presentation.Value(value, readback?.Quantity ?? SelectedQuantity, "0.000");
    public string[] ChannelIds => ChannelCatalog.All.Where(item => item.Group == ChannelGroup.Analog && item.Quantity == SelectedQuantity)
        .Select(item => item.Id).ToArray();
    public SourceQuickPoint[] QuickPoints => (SelectedQuantity == Quantity.Current
            ? new decimal[] { 0, 4, 8, 12, 16, 20 } : new decimal[] { 0, 2, 4, 6, 8, 10 })
        .Select(value => new SourceQuickPoint(Presentation.Value((double)value, SelectedQuantity, "0"), value)).ToArray();

    [ObservableProperty] private string mode = "Spannung";
    [ObservableProperty] private string selectedOutputMode = "Spannung";
    [ObservableProperty] private string? channelId = "AI-V1";
    [ObservableProperty] private decimal? setpoint = 5;
    [ObservableProperty] private string measuredInputText = "-";
    [ObservableProperty] private string inputModeText = "Warte auf Gerätedaten.";
    [ObservableProperty] private string outputRegisters = "-";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRawOutput))]
    private string rawOutputText = "";
    [ObservableProperty] private Fact[] channelReadings = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDaqChart))] private ChartSeries[] chart = [];

    public bool HasRawOutput => RawOutputText.Length > 0;
    public bool HasDaqChart => Chart.Length > 0;

    partial void OnModeChanged(string value)
    {
        var ids = ChannelIds;
        OnPropertyChanged(nameof(ChannelIds));
        OnPropertyChanged(nameof(QuickPoints));
        ChannelId = ids[0];
    }

    partial void OnChannelIdChanged(string? value) => RefreshChannel();

    internal void RefreshAvailability()
    {
        if (!session.Devices.Active.Source.Status.Connected)
            ClearReadings();
        RaiseAvailability();
    }

    private void RaiseAvailability()
    {
        OnPropertyChanged(nameof(CanProgram));
        OnPropertyChanged(nameof(HasOutputControl));
        OnPropertyChanged(nameof(CanSelectOutputMode));
        ApplyCommand.NotifyCanExecuteChanged();
        QuickPointCommand.NotifyCanExecuteChanged();
        ChangeOutputModeCommand.NotifyCanExecuteChanged();
        ToggleOutputCommand.NotifyCanExecuteChanged();
    }

    private void SetReading(SourceReading? value, ushort? reportedMode = null)
    {
        if (readback == value && outputModeRaw == reportedMode) return;
        var previousQuantity = readback?.Quantity;
        readback = value;
        outputModeRaw = reportedMode;
        if (value is not null)
            Mode = value.Quantity == Quantity.Current ? "Strom" : "Spannung";
        if (value is not null && readback?.Quantity != previousQuantity)
            SelectedOutputMode = Mode;
        OnPropertyChanged(nameof(OperatingMode));
        OnPropertyChanged(nameof(RequestedText));
        OnPropertyChanged(nameof(ConfirmedText));
        OnPropertyChanged(nameof(IndependentText));
        RaiseAvailability();
    }

    private void SetInput(FnirsiInputReading? reading)
    {
        if (reading is not { } input)
        {
            MeasuredInputText = "-";
            InputModeText = "Warte auf Gerätedaten.";
            return;
        }

        // The upper byte identifies the input signal type in register 40002.
        var (mode, unit) = (input.ModeRaw >> 8) switch
        {
            1 => ("Strom", "mA"),
            2 => ("Spannung", "V"),
            // Frequency variants and thermocouple units depend on the selected submode.
            3 when (input.ModeRaw & 0xFF) == 0 => ("Frequenz", "Hz"),
            4 when (input.ModeRaw & 0xF) == 1 => ("Millivolt", "mV"),
            5 when (input.ModeRaw & 0xFF) == 0 => ("Widerstand", "Ω"),
            _ => ("Gerätewert", "")
        };
        if (input.ShowRawValue) unit = "";
        MeasuredInputText = input.Value.HasValue && unit.Length > 0
            ? $"{Presentation.Number(input.Value)} {unit}"
            : Presentation.Number(input.Value);
        InputModeText = input.Value is null ? "Eingangsmodus hat gewechselt."
            : $"{mode} · 0x{input.ModeRaw:X4}{(unit.Length == 0 ? " · Registerwert" : "")}";
    }

    private void ClearReadings()
    {
        SetInput(null);
        SetReading(null);
        SetReportedOutput(OutputState.Unknown);
        OutputRegisters = "-";
        RawOutputText = "";
        lastPoll = default;
    }

    public void Tick()
    {
        if (!session.Devices.Active.Source.Status.Connected)
            ClearReadings();
        else if (!session.Busy && !reading && DateTimeOffset.UtcNow - lastPoll > TimeSpan.FromSeconds(3))
        {
            lastPoll = DateTimeOffset.UtcNow;
            _ = PollAsync();
        }

        var sequence = session.Measurements.Latest?.Frame.Sequence ?? -1;
        if (lastSequence != sequence)
        {
            lastSequence = sequence;
            RefreshChannel();
        }
    }

    private async Task PollAsync()
    {
        reading = true;
        try
        {
            SourceReading? current = null;
            FnirsiPanelReading? panel = null;
            await session.Devices.TryPollAsync(async (equipment, ct) =>
            {
                if (!equipment.Source.Status.Connected)
                    return;
                if (equipment.Source is FnirsiDevice device)
                    panel = await device.ReadPanelAsync(ct);
                else
                    current = await equipment.Source.ReadAsync(ct);
            }, session.LifetimeToken);
            if (panel is not null)
            {
                SetPanel(panel);
            }
            else if (current is not null)
            {
                SetReading(current);
                SetReportedOutput(current.Output);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            ClearReadings();
            session.LogDevice("FNIRSI", error.Message);
        }
        finally { reading = false; }
    }

    private void SetPanel(FnirsiPanelReading panel)
    {
        SetInput(panel.Input);
        SetReading(panel.Output, panel.OutputModeRaw);
        SetReportedOutput(panel.ReportedOutput);
        RawOutputText = panel.RawOutputValue is float raw
            ? $"Register 40006 · {Presentation.Number(raw, "0.####")} · Rohwert" : "";
        OutputRegisters = $"40003: 0x{panel.OutputModeRaw:X4} · 40008: 0x{panel.OutputSwitchRaw:X4}";
    }

    private void SetReportedOutput(OutputState value)
    {
        if (value == reportedOutput) return;
        reportedOutput = value;
        OnPropertyChanged(nameof(OutputText));
        OnPropertyChanged(nameof(ToggleOutputText));
        RaiseAvailability();
    }

    private void RefreshChannel()
    {
        var id = ChannelId;
        var latest = session.Measurements.Latest;
        if (id is null || latest is not MeasurementTick tick || tick.Simulated != session.Devices.Active.Simulated
            || !session.Devices.Active.Daq.Status.Connected || !ChannelIds.Contains(id))
        {
            ChannelReadings = [];
            Chart = [];
            return;
        }
        var channel = ChannelCatalog.Get(id);
        var sample = tick.Frame.Samples.FirstOrDefault(item => item.ChannelId == id);
        ChannelReadings =
        [
            new("DAQ-Istwert", Presentation.Value(sample?.Corrected, channel)),
            new("DAQ-Sollwert", Presentation.Value(sample?.Setpoint, channel)),
            new("Abweichung", Presentation.Value(sample?.Corrected - sample?.Setpoint, channel))
        ];
        Chart = Presentation.HistoryChart(session.Measurements.Snapshot(tick.Frame.Time.AddSeconds(-12)), channel, 0, "Soll / Ist");
    }

    [RelayCommand(CanExecute = nameof(CanProgram))]
    private Task ApplyAsync() => Setpoint is decimal value ? ProgramAsync((double)value) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanProgram))]
    private Task QuickPointAsync(decimal value)
    {
        Setpoint = value;
        return ProgramAsync((double)value);
    }

    private async Task ProgramAsync(double value)
    {
        var quantity = SelectedQuantity;
        SourceReading? result = null;
        await session.PerformAsync(async () =>
        {
            if (!await session.Files.ConfirmAsync("FNIRSI-Sollwert programmieren",
                $"{Presentation.Value(value, quantity, "0.000")}. {OutputText}. " +
                "Wenn der Ausgang am Gerät aktiv ist, ändert sich das Signal sofort. Anschluss, Messbereich und aktiven Modus am Gerät prüfen.",
                "Sollwert senden"))
                return;
            await session.Devices.UseAsync(async (equipment, ct) =>
            {
                equipment.Require(DeviceKind.Fnirsi, DeviceCapability.SetpointOnly);
                var actual = await equipment.Source.ReadAsync(ct);
                if (actual.Quantity != quantity)
                    throw new InvalidOperationException("Der Modus am Gerät hat sich geändert. Sollwert erneut prüfen.");
                result = await ((IManualSetpointSource)equipment.Source).WriteSetpointAsync(quantity, value, ct);
            }, session.LifetimeToken);
            session.LogDevice("FNIRSI", "Sollwert programmiert und aus dem Register zurückgelesen.");
            session.Say("Geräte-Sollwert zurückgelesen.");
        }, exclusive: true);
        if (result is not null)
        {
            SetReading(result);
            SetReportedOutput(result.Output);
            RawOutputText = "";
        }
        RefreshAvailability();
    }

    [RelayCommand(CanExecute = nameof(CanSelectOutputMode))]
    private async Task ChangeOutputModeAsync()
    {
        var quantity = SelectedOutputMode == "Strom" ? Quantity.Current : Quantity.Voltage;
        FnirsiPanelReading? panel = null;
        await page.PerformAsync(async (equipment, ct) =>
        {
            equipment.Require(DeviceKind.Fnirsi, DeviceCapability.AnalogSource);
            if (equipment.Simulated)
            {
                SetReading(await equipment.Source.ApplyAsync(quantity, 0, false, ct));
                SetReportedOutput(OutputState.Off);
                return;
            }
            var device = (FnirsiDevice)equipment.Source;
            await device.SetOutputModeAsync(quantity, ct);
            panel = await device.ReadPanelAsync(ct);
        });
        if (panel is not null) SetPanel(panel);
    }

    [RelayCommand(CanExecute = nameof(CanToggleOutput))]
    private async Task ToggleOutputAsync()
    {
        var enable = reportedOutput == OutputState.Off;
        var displayed = readback;
        FnirsiPanelReading? panel = null;
        await session.PerformAsync(async () =>
        {
            if (enable && !await session.Files.ConfirmAsync("FNIRSI-Ausgang einschalten",
                $"{ConfirmedText}. Anschluss und Messbereich am Prüfaufbau prüfen.", "Ausgang einschalten"))
                return;
            await session.Devices.UseAsync(async (equipment, ct) =>
            {
                equipment.Require(DeviceKind.Fnirsi, DeviceCapability.AnalogSource);
                if (equipment.Simulated)
                {
                    var current = await equipment.Source.ReadAsync(ct);
                    var result = await equipment.Source.ApplyAsync(current.Quantity, current.Confirmed ?? 0, enable, ct);
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        SetReading(result);
                        SetReportedOutput(result.Output);
                    });
                    return;
                }
                var device = (FnirsiDevice)equipment.Source;
                if (enable)
                {
                    var actual = await device.ReadAsync(ct);
                    if (displayed is null || actual.Confirmed is null || actual.Quantity != displayed.Quantity
                        || actual.Confirmed != displayed.Confirmed || actual.Output != OutputState.Off)
                        throw new InvalidOperationException("FNIRSI-Einstellungen haben sich geändert. Ausgangswerte erneut prüfen.");
                    await device.EnableAsync(ct);
                }
                else
                    await device.DisableAsync(ct);
                panel = await device.ReadPanelAsync(ct);
            }, session.LifetimeToken);
        }, exclusive: true);
        if (panel is not null) SetPanel(panel);
    }
}
