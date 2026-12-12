using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Domain;

namespace DAQ.CalibrationStudio.App.ViewModels;

public sealed record MeasurementStage(int Number, string Name, bool Current, bool Done);

public sealed partial class InputChoice(ChannelDefinition channel) : ObservableObject
{
    public ChannelDefinition Channel { get; } = channel;
    public string Name => Channel.Id;
    [ObservableProperty] private bool included;
}

public sealed partial class RangeChoice : ObservableObject
{
    public RangeChoice(IEnumerable<ChannelDefinition> channels)
    {
        Inputs = channels.Select(channel => new InputChoice(channel)).ToArray();
        Inputs[0].Included = true;
    }

    public InputChoice[] Inputs { get; }
    public string Range => Inputs[0].Channel.Range;
    public string Label => Inputs[0].Channel.Quantity == Quantity.Voltage ? "Spannung" : "Strom";
    [ObservableProperty] private bool selected;
}

public sealed partial class MeasurementDevice(StudioSession session, DevicesViewModel devices, DeviceKind kind) : ObservableObject
{
    public string Name => kind == DeviceKind.Daq ? "STM32H7-DAQ" : "FNIRSI SG-004A";
    public string Role => kind == DeviceKind.Daq ? "Messgerät" : "Signalquelle";
    [ObservableProperty] private bool connected;
    [ObservableProperty] private string status = "Getrennt";
    [ObservableProperty] private string[] ports = [];
    [ObservableProperty] private string? port;
    [ObservableProperty] private bool available;
    [ObservableProperty] private bool canConnect;

    public void Refresh()
    {
        var device = session.Devices.Active[kind].Status;
        Connected = device.Connected;
        Available = !session.Busy;
        CanConnect = Available && (Connected || !string.IsNullOrWhiteSpace(Port));
        Status = Connected ? $"Verbunden · {device.Identity?.Serial ?? device.Interface}"
            : device.Error ?? Presentation.Connection(device, session.Devices.Active.Simulated).Label;
    }

    partial void OnPortChanged(string? value) => Refresh();

    [RelayCommand]
    private async Task FindAsync()
    {
        if (session.Busy || Connected) return;
        await session.PerformAsync(() => session.Devices.UseAsync(async (equipment, ct) =>
        {
            var ports = await equipment[kind].DiscoverAsync(ct);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                Ports = ports.ToArray();
                Port = ports.Count == 1 ? ports[0] : null;
                if (ports.Count == 0) session.Say($"Keine Schnittstelle für {Name} gefunden.");
            });
        }, session.LifetimeToken), exclusive: true);
        Refresh();
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (session.Busy || Connected != session.Devices.Active[kind].Status.Connected) return;
        if (!Connected && string.IsNullOrWhiteSpace(Port)) return;
        await devices.ChangeConnectionAsync(kind, Port ?? "");
        Refresh();
    }
}

public sealed partial class MeasurementViewModel : ObservableObject
{
    private readonly StudioSession session;
    private readonly DevicesViewModel devices;
    private RunResult? result;
    private bool starting;

    public MeasurementViewModel(StudioSession session, DevicesViewModel devices, SettingsViewModel settings)
    {
        this.session = session;
        this.devices = devices;
        Settings = settings;
        Ranges = ChannelCatalog.All.Where(c => c.Group == ChannelGroup.Analog)
            .GroupBy(c => c.Range).Select(group => new RangeChoice(group)).ToArray();
        foreach (var input in Ranges.SelectMany(r => r.Inputs))
            input.PropertyChanged += (_, _) => UpdateSelection();
        Instruments = [new(session, devices, DeviceKind.Daq), new(session, devices, DeviceKind.Fnirsi)];
        selectedRange = Ranges[0];
        selectedRange.Selected = true;
        session.SettingsChanged += UpdateSelection;
        UpdateSelection();
    }

    public SettingsViewModel Settings { get; }
    public RangeChoice[] Ranges { get; }
    public MeasurementDevice[] Instruments { get; }
    public bool Simulated => session.Devices.Active.Simulated;
    public string ModeHint => Simulated
        ? "Simulation · Alle Messwerte stammen vom virtuellen Prüfstand."
        : "Geführte Verifikation · Die Kalibrierung der DAQ bleibt unverändert.";
    public string Preparation => Simulated
        ? "Die virtuellen Geräte sind für die Simulation vorgesehen."
        : "Schnittstellen suchen und dem richtigen Gerät zuordnen. Danach die Erfassung der DAQ prüfen.";
    public string StartNotice => Simulated
        ? "Studio simuliert die Signalquelle und die gewählten Eingänge. Das Ergebnis wird als Simulation gespeichert."
        : "Studio fragt jeden Anschluss einzeln ab. Erst nach Ihrer Bestätigung wird der FNIRSI-Ausgang eingeschaltet. Vergleich mit dem rückgelesenen Sollwert, ohne unabhängige Referenz.";
    public string ReportTitle => result is null ? "" : Presentation.Outcome(result.Outcome).Label;
    public string ReportDetail => result is null ? "" : $"{result.DisplayId} · {result.Points.Count(p => p.Passed)} von {result.Profile.Steps.Count} Punkten innerhalb der Toleranz";
    public string ReportMessage => result?.Outcome == RunOutcome.Failed
        ? "Die markierten Messpunkte liegen außerhalb der Toleranz. Prüfen Sie die Abweichungen im Bericht."
        : result?.Error ?? "Ergebnis gespeichert. Im Bericht können Sie die Messwerte als CSV oder PDF exportieren.";
    public HistoryPoint[] ResultRows { get; private set; } = [];

    [ObservableProperty] private RangeChoice selectedRange;
    [ObservableProperty] private string points = "";
    [ObservableProperty] private string selection = "";
    [ObservableProperty] private string summary = "";
    [ObservableProperty] private string tolerances = "";
    [ObservableProperty] private string hint = "";
    [ObservableProperty] private string liveValue = "";
    [ObservableProperty] private string target = "";
    [ObservableProperty] private string activity = "";
    [ObservableProperty] private string pointLabel = "";
    [ObservableProperty] private double progress;
    [ObservableProperty] private bool canContinue;
    [ObservableProperty] private bool needsAcquisition;
    [ObservableProperty] private bool running;
    [ObservableProperty] private bool canPause;
    [ObservableProperty] private bool paused;
    [ObservableProperty] private bool advanced;
    [ObservableProperty] private int step = 1;
    public MeasurementStage[] Stages => new[] { "Eingänge wählen", "Geräte verbinden", "Messen", "Ergebnis" }
        .Select((name, i) => new MeasurementStage(i + 1, name, i + 1 == Step, i + 1 < Step)).ToArray();
    public bool Choosing => Step == 1;
    public bool Connecting => Step == 2;
    public bool Measuring => Step == 3;
    public bool Finished => Step == 4;
    public bool CanGoBack => Step is 2 or 3 && !Running;
    public bool CanLeave => !Running;
    public string NextLabel => Step switch
    {
        1 => "Weiter zu den Geräten", 2 => "Weiter zur Messung",
        3 => Simulated ? "Simulation starten" : "Messung starten", _ => "Bericht öffnen"
    };
    public string Heading => Step switch
    {
        1 => "Was möchten Sie messen?", 2 => "Geräte verbinden",
        3 => Running ? (Paused ? "Messung pausiert" : "Messung läuft") : "Messung prüfen und starten", _ => ReportTitle
    };

    partial void OnStepChanged(int value)
    {
        foreach (var name in new[] { nameof(Stages), nameof(Choosing), nameof(Connecting), nameof(Measuring), nameof(Finished),
            nameof(CanGoBack), nameof(NextLabel), nameof(Heading) }) OnPropertyChanged(name);
        Refresh();
    }

    partial void OnPausedChanged(bool value) => OnPropertyChanged(nameof(Heading));

    partial void OnRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanLeave));
        OnPropertyChanged(nameof(Heading));
    }

    private InputChoice[] Chosen => SelectedRange.Inputs.Where(input => input.Included).ToArray();

    [RelayCommand]
    private void SelectRange(RangeChoice choice)
    {
        if (!Choosing || choice == SelectedRange) return;
        SelectedRange.Selected = false;
        SelectedRange = choice;
        choice.Selected = true;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var chosen = Chosen;
        Tolerances = string.Join("   ·   ", chosen.Select(input =>
            $"{input.Name} ±{Presentation.Value(session.Tolerance(input.Channel), input.Channel)}"));
        Selection = string.Join(", ", chosen.Select(input => input.Name));
        var channel = SelectedRange.Inputs[0].Channel;
        var points = StudioProfiles.SuggestedPoints(channel);
        Points = string.Join("   ·   ", points.Select(value => Presentation.Number(value, "0.###"))) + " " + channel.Unit;
        Summary = $"{SelectedRange.Label} {SelectedRange.Range}   ·   {chosen.Length * points.Length} Messpunkte";
        Refresh();
    }

    public void Refresh()
    {
        if (Connecting)
            foreach (var device in Instruments) device.Refresh();
        var eq = session.Devices.Active;
        var latest = session.Measurements.Latest;
        var reason = session.StartBlock([StepKind.AnalogPoint]);
        if (reason is null && !Simulated && !Chosen.All(input =>
            latest?.Frame.Samples.Any(s => s.ChannelId == input.Name && s.Corrected.HasValue) == true))
            reason = "Gültige DAQ-Messwerte fehlen. Erfassung starten oder die Eingänge unter Geräte prüfen.";
        NeedsAcquisition = Connecting && !Simulated && devices.Daq.CanAcquire && !devices.Daq.IsAcquiring
            && latest?.Frame.Samples.Any(s => s.Corrected.HasValue && s.ChannelId.StartsWith("AI-")) != true;
        Hint = Step switch
        {
            1 when Chosen.Length == 0 => "Mindestens einen Eingang auswählen.",
            2 when !eq.Daq.Status.Connected => "Zuerst die DAQ verbinden.",
            2 when !eq.Source.Status.Connected => "Jetzt den FNIRSI verbinden.",
            2 when NeedsAcquisition => "DAQ-Erfassung starten und auf gültige Messwerte warten.",
            2 or 3 when !Running => reason ?? "",
            _ => ""
        };
        CanContinue = !Running && Hint.Length == 0 && (Finished || !session.Busy);
        if (!Running) return;
        var current = session.Engine.Progress;
        var steps = session.ActiveRunProfile?.Steps;
        if (steps is null || steps.Count == 0) return;
        int index = Math.Clamp(current.Step, 0, steps.Count - 1);
        var point = steps[index];
        var definition = ChannelCatalog.Get(point.ChannelId);
        PointLabel = $"{point.ChannelId}   ·   Messpunkt {index + 1} von {steps.Count}";
        Progress = current.Percent;
        Activity = current.Message;
        Target = Presentation.Value(point.Value, definition, "0.###");
        LiveValue = current.State is EngineState.Acquiring or EngineState.Settling
            ? Presentation.Value(latest?.Frame.Samples.FirstOrDefault(s => s.ChannelId == point.ChannelId)?.Corrected, definition)
            : "—";
        Paused = current.State == EngineState.Paused;
        CanPause = current.State is EngineState.ConfiguringInstrument or EngineState.Settling or EngineState.Acquiring;
    }

    [RelayCommand]
    private void Back()
    {
        if (CanGoBack) Step--;
    }

    [RelayCommand]
    private void NewMeasurement()
    {
        if (!Running) Step = 1;
    }

    [RelayCommand]
    private void ToggleAdvanced()
    {
        if (!Running) Advanced = !Advanced;
    }

    [RelayCommand]
    private async Task AcquireAsync()
    {
        if (!NeedsAcquisition || devices.Daq.IsAcquiring) return;
        await devices.Daq.AcquisitionCommand.ExecuteAsync(null);
        Refresh();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task NextAsync()
    {
        Refresh();
        if (!CanContinue || starting) return;
        if (Finished) { session.OpenReport(result); return; }
        if (!Measuring) { Step++; return; }

        var steps = Chosen.SelectMany(input => StudioProfiles.AnalogPoints(input.Channel,
            StudioProfiles.SuggestedPoints(input.Channel), tolerance: session.Tolerance(input.Channel))).ToArray();
        var profile = new TestProfile(Guid.NewGuid(), 1, $"{SelectedRange.Label} {SelectedRange.Range} · {Selection}",
            RunKind.Verification, FitMethod.SinglePoint, steps, SnapshotOnly: true);
        starting = true;
        Running = true;
        var previous = session.LastRun;
        try
        {
            var pending = session.RunAsync(profile, showCompletionNotice: false);
            Refresh();
            await pending;
            if (session.LastRun is { } saved && saved != previous)
            {
                result = saved;
                ResultRows = saved.Points.Select(HistoryViewModel.ToHistoryPoint).ToArray();
                foreach (var name in new[] { nameof(ReportTitle), nameof(ReportDetail), nameof(ReportMessage), nameof(ResultRows) })
                    OnPropertyChanged(name);
                Step = 4;
            }
        }
        finally
        {
            starting = false;
            Running = false;
            Refresh();
        }
    }

    [RelayCommand]
    private void Pause() => session.Engine.Pause();
    [RelayCommand]
    private void Resume() => session.Engine.Resume();
    [RelayCommand]
    private void Cancel() => session.Engine.Cancel();
}
