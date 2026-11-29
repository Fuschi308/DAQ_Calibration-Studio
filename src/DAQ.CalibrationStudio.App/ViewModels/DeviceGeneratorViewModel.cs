using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Domain;
using DAQ.CalibrationStudio.Instruments;

namespace DAQ.CalibrationStudio.App.ViewModels;

public sealed partial class GeneratorChannelViewModel(int channel, DeviceGeneratorViewModel generator) : ObservableObject
{
    internal int Channel { get; } = channel;
    public string Name => $"CH{Channel}";
    public string OutputText => ActualOutput switch { true => "Ausgang ausschalten", false => "Ausgang einschalten", _ => "AUS anfordern" };
    public IReadOnlyList<string> Waveforms => generator.Waveforms;
    public IReadOnlyList<string> Loads { get; } = ["High-Z", "50 Ω"];
    internal WaveformSettings? LastRead { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(OutputText))] private bool? actualOutput;
    [ObservableProperty] private string waveform = "Sinus";
    [ObservableProperty] private decimal? frequency = 1000;
    [ObservableProperty] private decimal? amplitude = 5;
    [ObservableProperty] private decimal? offset = 0;
    [ObservableProperty] private decimal? phase = channel == 1 ? 0 : 90;
    [ObservableProperty] private decimal? duty = 50;
    [ObservableProperty] private string load = "High-Z";

    internal void Accept(WaveformSettings? value, bool loadFields = false)
    {
        LastRead = value;
        ActualOutput = value?.Enabled;
        if (!loadFields || value is null) return;
        Waveform = DeviceGeneratorViewModel.ShapeName(value.Shape);
        Frequency = (decimal)value.Frequency;
        Amplitude = (decimal)value.Amplitude;
        Offset = (decimal)value.Offset;
        Phase = (decimal)value.Phase;
        Duty = (decimal)value.Duty;
        Load = value.LoadOhms is null ? "High-Z" : "50 Ω";
    }

    internal void NotifyOptions()
    {
        OnPropertyChanged(nameof(Waveforms));
        ApplyCommand.NotifyCanExecuteChanged();
        ToggleOutputCommand.NotifyCanExecuteChanged();
    }

    internal WaveformSettings Settings(bool enabled)
    {
        if (Frequency is not decimal hz || Amplitude is not decimal amp || Offset is not decimal dc
            || Phase is not decimal degrees || Duty is not decimal percent)
            throw new ArgumentException("Frequenz, Amplitude, Offset, Phase und Tastgrad eingeben.");
        return new(Channel, DeviceGeneratorViewModel.ParseShape(Waveform), (double)hz, (double)amp, (double)dc, (double)degrees,
            (double)percent, Load == "50 Ω" ? 50 : null, enabled);
    }

    private bool CanOperate() => generator.CanWaveform;
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task ApplyAsync() => generator.ConfigureAsync(this, false);
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task ToggleOutputAsync() => generator.ToggleChannelAsync(this);
}

public sealed partial class DeviceGeneratorViewModel : ObservableObject
{
    private readonly DevicesViewModel page;
    private readonly StudioSession session;
    private DeviceStatus? observed;
    private DateTimeOffset lastTick;
    private DateTimeOffset lastPoll;
    private bool polling;

    public DeviceGeneratorViewModel(DevicesViewModel page, StudioSession session)
    {
        this.page = page;
        this.session = session;
        Channels = [new(1, this), new(2, this)];
    }

    public GeneratorChannelViewModel[] Channels { get; }
    public IReadOnlyList<string> Waveforms { get; } = ["Sinus", "Rechteck", "Puls", "Rampe"];
    public IReadOnlyList<string> SweepChannels => ChannelCount == 1 ? ["CH1"] : ["CH1", "CH2"];
    public int ChannelCount => session.Devices.Active.Generator.ChannelCount;
    public IEnumerable<GeneratorChannelViewModel> VisibleChannels => Channels.Take(ChannelCount);
    public IReadOnlyList<string> SweepModes { get; } = ["Linear", "Logarithmisch"];
    public bool CanWaveform => page.Can(DeviceKind.Owon, DeviceCapability.Waveform);
    public bool CanSweep => page.Can(DeviceKind.Owon, DeviceCapability.Sweep);

    [ObservableProperty] private string sweepChannel = "CH1";
    [ObservableProperty] private decimal? sweepStart = 100;
    [ObservableProperty] private decimal? sweepStop = 1000;
    [ObservableProperty] private decimal? sweepDuration = 1;
    [ObservableProperty] private string sweepMode = "Linear";
    [ObservableProperty] private string sweepStatus = "—";

    internal void RefreshAvailability()
    {
        var next = session.Devices.Active.Generator.Status;
        if (!next.Connected || observed?.Identity != next.Identity)
        {
            foreach (var channel in Channels) channel.Accept(null);
            SweepStatus = "—";
            lastPoll = default;
        }
        observed = next;
        if (ChannelCount == 1 && SweepChannel != "CH1")
            SweepChannel = "CH1";
        OnPropertyChanged(nameof(ChannelCount));
        OnPropertyChanged(nameof(SweepChannels));
        OnPropertyChanged(nameof(VisibleChannels));
        OnPropertyChanged(nameof(CanWaveform));
        OnPropertyChanged(nameof(CanSweep));
        SweepCommand.NotifyCanExecuteChanged();
        StopSweepCommand.NotifyCanExecuteChanged();
        IdentifyCommand.NotifyCanExecuteChanged();
        foreach (var channel in Channels) channel.NotifyOptions();
    }

    public void Tick()
    {
        if (DateTimeOffset.UtcNow - lastTick < TimeSpan.FromMilliseconds(280)) return;
        lastTick = DateTimeOffset.UtcNow;
        if (!session.Devices.Active.Generator.Status.Connected) return;
        if (!session.Busy && !polling && (lastPoll == default || lastTick - lastPoll > TimeSpan.FromSeconds(4)))
        {
            lastPoll = lastTick;
            _ = PollAsync(loadFields: Channels.All(channel => channel.LastRead is null));
        }
    }

    internal async Task ConfigureAsync(GeneratorChannelViewModel channel, bool enabled)
    {
        WaveformSettings? actual = null;
        await session.PerformAsync(async () =>
        {
            var requested = channel.Settings(enabled);
            if (enabled && !await session.Files.ConfirmAsync($"OWON {channel.Name} einschalten",
                $"Angeschlossene Last, Massebezug und zulässigen Pegel am Prüfaufbau prüfen. " +
                $"{Presentation.Number(requested.Frequency, "0.###")} Hz · {Presentation.Number(requested.Amplitude, "0.###")} Vpp " +
                $"· Offset {Presentation.Number(requested.Offset, "0.###")} V.", "Ausgang einschalten"))
                return;
            await session.Devices.UseAsync(async (equipment, ct) =>
            {
                equipment.Require(DeviceKind.Owon, DeviceCapability.Waveform);
                actual = await equipment.Generator.ApplyWaveformAsync(requested, ct);
            }, session.LifetimeToken);
            session.LogDevice("OWON", $"{channel.Name}: Einstellungen und Ausgangszustand zurückgelesen.");
            session.Say(enabled ? $"{channel.Name} meldet Ausgang EIN." : $"{channel.Name} konfiguriert, Ausgang AUS.");
        }, exclusive: true);
        if (actual is not null)
        {
            channel.Accept(actual, loadFields: true);
        }
        RefreshAvailability();
    }

    internal async Task ToggleChannelAsync(GeneratorChannelViewModel channel)
    {
        if (channel.ActualOutput == false)
        {
            await ConfigureAsync(channel, enabled: true);
            return;
        }
        await page.PerformAsync(async (equipment, ct) =>
        {
            equipment.Require(DeviceKind.Owon, DeviceCapability.Waveform);
            if (equipment.Generator is OwonDevice physical)
                await physical.DisableChannelAsync(channel.Channel, ct);
            else
            {
                var current = await equipment.Generator.ReadWaveformAsync(channel.Channel, ct);
                var result = await equipment.Generator.ApplyWaveformAsync(current with { Enabled = false }, ct);
                if (result.Enabled) throw new IOException($"{channel.Name} meldet den Ausgang weiterhin EIN.");
            }
        }, $"{channel.Name} meldet Ausgang AUS.");
        await PollAsync(loadFields: false);
    }

    private bool CanIdentify() => page.Can(DeviceKind.Owon, DeviceCapability.Diagnostics);

    [RelayCommand(CanExecute = nameof(CanIdentify))]
    private async Task IdentifyAsync()
    {
        await page.IdentifyDeviceAsync(DeviceKind.Owon);
        await PollAsync(loadFields: true);
    }

    partial void OnSweepChannelChanged(string value)
    {
        SweepStatus = "—";
        lastPoll = default;
    }

    [RelayCommand(CanExecute = nameof(CanSweep))]
    private Task SweepAsync() => SetSweepAsync(true);

    [RelayCommand(CanExecute = nameof(CanSweep))]
    private Task StopSweepAsync() => SetSweepAsync(false);

    private async Task SetSweepAsync(bool enabled)
    {
        var channel = SweepChannel == "CH2" ? 2 : 1;
        SweepReading? reading = null;
        await session.PerformAsync(async () =>
        {
            if (enabled && (SweepStart is null || SweepStop is null || SweepDuration is null))
                throw new ArgumentException("Start, Ende und Dauer des Sweeps eingeben.");
            var request = new SweepSettings(channel, (double)(SweepStart ?? 0), (double)(SweepStop ?? 0),
                (double)(SweepDuration ?? 0), SweepMode == "Logarithmisch");
            if (enabled && !await session.Files.ConfirmAsync($"OWON CH{channel} Sweep starten",
                $"Der Ausgang wird aktiviert. Last, Massebezug, Signalpegel und Frequenzbereich " +
                $"{Presentation.Number(request.StartHz, "0.###")}–{Presentation.Number(request.StopHz, "0.###")} Hz am Aufbau prüfen.", "Sweep einschalten"))
                return;
            await session.Devices.UseAsync(async (eq, ct) =>
            {
                eq.Require(DeviceKind.Owon, DeviceCapability.Sweep);
                await eq.Generator.SetSweepAsync(request, enabled, ct);
                reading = await eq.Generator.ReadSweepAsync(channel, ct);
            }, session.LifetimeToken);
            session.LogDevice("OWON", $"CH{channel}: Sweep-Status zurückgelesen.");
        }, exclusive: true);
        if (reading is not null) SetSweepStatus(reading);
        RefreshAvailability();
        await PollAsync(loadFields: false);
    }

    private void SetSweepStatus(SweepReading reading)
    {
        var state = reading.Active switch { true => "Sweep aktiv", false => "Sweep aus", _ => "Unbekannt" };
        SweepStatus = reading.Settings is { } settings
            ? $"{state} · {Presentation.Number(settings.StartHz, "0.###")}–{Presentation.Number(settings.StopHz, "0.###")} Hz"
                + $" · {Presentation.Number(settings.Seconds, "0.###")} s · {(settings.Logarithmic ? "logarithmisch" : "linear")}"
            : state;
    }

    private async Task PollAsync(bool loadFields)
    {
        if (polling || session.Busy || !session.Devices.Active.Generator.Status.Connected) return;
        polling = true;
        try
        {
            var selected = session.Devices.Active;
            WaveformSettings? channel1 = null, channel2 = null;
            SweepReading? sweep = null;
            var index = SweepChannel == "CH2" ? 2 : 1;
            await session.Devices.TryPollAsync(async (equipment, ct) =>
            {
                if (!ReferenceEquals(selected, equipment)) return;
                channel1 = await equipment.Generator.ReadWaveformAsync(1, ct);
                if (ChannelCount > 1)
                    channel2 = await equipment.Generator.ReadWaveformAsync(2, ct);
                if (equipment.Generator.Status.Has(DeviceCapability.Sweep))
                    sweep = await equipment.Generator.ReadSweepAsync(index, ct);
            }, session.LifetimeToken);
            if (!ReferenceEquals(selected, session.Devices.Active)) return;
            if (channel1 is not null) Channels[0].Accept(channel1, loadFields);
            if (channel2 is not null) Channels[1].Accept(channel2, loadFields);
            if (sweep is not null && index == (SweepChannel == "CH2" ? 2 : 1)) SetSweepStatus(sweep);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            session.LogDevice("OWON", error.Message);
            SweepStatus = "Nicht verfügbar";
        }
        finally { polling = false; }
    }

    internal static string ShapeName(SignalShape shape) => shape switch
    {
        SignalShape.Square => "Rechteck", SignalShape.Pulse => "Puls", SignalShape.Ramp => "Rampe",
        SignalShape.Triangle => "Dreieck", SignalShape.Dc => "DC", SignalShape.Noise => "Rauschen", _ => "Sinus"
    };

    internal static SignalShape ParseShape(string value) => value switch
    {
        "Rechteck" => SignalShape.Square, "Puls" => SignalShape.Pulse, "Rampe" => SignalShape.Ramp,
        "Dreieck" => SignalShape.Triangle, "DC" => SignalShape.Dc, "Rauschen" => SignalShape.Noise, _ => SignalShape.Sine
    };
}
