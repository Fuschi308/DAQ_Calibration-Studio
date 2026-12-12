using Avalonia.Styling;
using DAQ.CalibrationStudio.App.Services;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Domain;
using DAQ.CalibrationStudio.Infrastructure.Reporting;
using Microsoft.Extensions.Logging;

namespace DAQ.CalibrationStudio.App.ViewModels;

public sealed class StudioSession(DeviceManager devices, CalibrationEngine engine,
    MeasurementHistory measurements, MeasurementMonitor monitor, IStudioStore store, AdjustmentService adjustment,
    LiveRecording recording, ReportExporter export, DesktopFiles files, StudioPaths paths, StudioLog log,
    ILogger<StudioSession> logger)
{
    private readonly CancellationTokenSource lifetime = new();
    private Task? monitoring;
    private Task<RunResult>? running;
    private int operations;

    internal CancellationToken LifetimeToken => lifetime.Token;
    public DeviceManager Devices { get; } = devices;
    public CalibrationEngine Engine { get; } = engine;
    public MeasurementHistory Measurements { get; } = measurements;
    public IStudioStore Store { get; } = store;
    public AdjustmentService Adjustment { get; } = adjustment;
    public LiveRecording Recording { get; } = recording;
    public ReportExporter Export { get; } = export;
    public DesktopFiles Files { get; } = files;
    public StudioPaths Paths { get; } = paths;
    public StudioLog Log { get; } = log;
    public StudioSettings Settings { get; private set; } = new();
    public IReadOnlyList<TestProfile> Profiles { get; private set; } = StudioProfiles.Defaults;
    public RunResult? LastRun { get; private set; }
    public TestProfile? ActiveRunProfile { get; private set; }
    public bool LastRunApproved { get; set; }
    public bool Busy => operations > 0 || Engine.IsRunning;
    public event Action<string>? Notice;
    public event Action? SettingsChanged;
    public event Action? ProfilesChanged;
    public event Action<RunResult>? RunCompleted;
    public event Action<RunResult?>? ReportRequested;
    public event Action<RunResult>? ApprovalRequested;

    public async Task InitializeAsync()
    {
        logger.LogInformation("DAQ Calibration Studio gestartet. Datenordner {Root}", Paths.Root);
        await PerformAsync(async () =>
        {
            Settings = await Store.LoadSettingsAsync(lifetime.Token);
            if (Devices.Active.Simulated)
                foreach (var device in Devices.Active.Sessions.Where(device => !device.Status.Connected))
                    await device.ConnectAsync("Simulation", lifetime.Token);
            ApplyTheme(Settings.LightTheme);
            SettingsChanged?.Invoke();
            await ReloadProfilesAsync();
        });
        monitoring = Task.Run(() => monitor.RunAsync(lifetime.Token));
    }

    public async Task StopAsync()
    {
        lifetime.Cancel();
        Engine.Cancel();
        try
        {
            if (running is not null)
                await running;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Prüflauf beim Schließen");
        }
        if (monitoring is not null)
        {
            try { await monitoring; }
            catch (OperationCanceledException) { }
        }
        await Recording.DisposeAsync();
    }

    public bool Guided => !Devices.Active.Simulated && Devices.Active.Daq is DAQ.CalibrationStudio.Daq.UsbDaqDevice;

    public string? StartBlock(IEnumerable<StepKind> kinds)
    {
        var eq = Devices.Active;
        var steps = kinds.ToHashSet();
        if (Busy) return "Geräte belegt.";
        if (!steps.Any(kind => kind != StepKind.Wait)) return "Mindestens einen Messpunkt wählen.";
        if (steps.Contains(StepKind.FrequencyPoint) && !eq.Simulated)
            return "Synchroner A/B-Test nur in der Simulation verfügbar.";
        if (!eq.Daq.Status.Connected) return "DAQ unter Geräte verbinden.";
        if (!eq.Daq.Status.Has(DeviceCapability.Measurements)) return "DAQ-Firmware liefert keine Messwerte.";
        if (steps.Contains(StepKind.DigitalPoint) && !eq.Daq.Status.Has(DeviceCapability.DigitalOutput))
            return "Die DAQ unterstützt keine digitalen Ausgangsbefehle.";
        if (steps.Contains(StepKind.FrequencyPoint) &&
            (!eq.Generator.Status.Connected || !eq.Generator.Status.Has(DeviceCapability.Quadrature)))
            return "Generator mit Quadraturfunktion verbinden.";
        if (steps.Contains(StepKind.AnalogPoint))
        {
            if (!eq.Source.Status.Connected) return "FNIRSI verbinden.";
            if (!eq.Source.Status.Has(DeviceCapability.AnalogSource)) return "FNIRSI-Firmware unterstützt keine Ausgangssteuerung.";
            if (Guided && steps.Contains(StepKind.DigitalPoint)) return "Nur analoge Prüfpunkte auswählen.";
        }
        return null;
    }

    public async Task RunAsync(TestProfile profile, bool showCompletionNotice = true)
    {
        if (running is not null)
        {
            Say("Ein Prüfablauf läuft bereits.");
            return;
        }
        bool guided = Guided && profile.Steps.Any(step => step.Kind == StepKind.AnalogPoint);
        if (guided)
        {
            profile = profile with
            {
                Id = Guid.NewGuid(), Version = 1, SnapshotOnly = true, Kind = RunKind.Verification,
                Method = FitMethod.SinglePoint, Name = $"Geführte Verifikation · {profile.Name}"
            };
        }
        var request = new RunRequest(profile, Settings.Operator, Settings.Conditions, Settings.References ?? [],
            guided ? Files.ConfirmChannelAsync : null);
        ActiveRunProfile = profile;
        running = Engine.RunAsync(request, lifetime.Token);
        try
        {
            var result = await running;
            LastRun = result;
            LastRunApproved = false;
            RunCompleted?.Invoke(result);
            if (showCompletionNotice)
                Say(result.Outcome == RunOutcome.Passed ? "Prüfergebnis gespeichert." : result.Error ?? "Prüfergebnis gespeichert.");
        }
        catch (Exception ex)
        {
            Say(ex.Message);
        }
        finally
        {
            running = null;
        }
    }

    public async Task ReloadProfilesAsync()
    {
        var custom = await Store.ListProfilesAsync(lifetime.Token);
        Profiles = StudioProfiles.Defaults.Concat(custom.Where(profile => !profile.SnapshotOnly)).GroupBy(profile => profile.Id)
            .Select(group => group.Reverse().MaxBy(profile => profile.Version)!)
            .ToArray();
        ProfilesChanged?.Invoke();
    }

    public async Task SaveSettingsAsync(StudioSettings newSettings)
    {
        await Store.SaveSettingsAsync(newSettings, lifetime.Token);
        Settings = newSettings;
        ApplyTheme(newSettings.LightTheme);
        SettingsChanged?.Invoke();
    }

    private IReadOnlyList<int>? rtd;
    internal event Action? RtdChanged;
    internal ChannelDefinition Resolve(ChannelDefinition channel) => ChannelCatalog.WithRtd(ChannelCatalog.Get(channel.Id), rtd);
    internal void SetRtd(IReadOnlyList<int>? values)
    {
        if (rtd is null && values is null || rtd is not null && values is not null && rtd.SequenceEqual(values)) return;
        rtd = values?.ToArray();
        RtdChanged?.Invoke();
    }

    internal static string LimitKey(ChannelDefinition channel) =>
        channel.Group == ChannelGroup.Rtd && channel.Maximum != ChannelCatalog.Get(channel.Id).Maximum
            ? $"{channel.Id}-{channel.Range.Split(' ')[0]}" : channel.Id;

    public double Tolerance(ChannelDefinition channel) =>
        Settings.Tolerances?.GetValueOrDefault(LimitKey(channel), channel.Tolerance) ?? channel.Tolerance;

    public void OpenReport(RunResult? result) => ReportRequested?.Invoke(result);

    public void OpenApproval(RunResult result) => ApprovalRequested?.Invoke(result);

    public void Say(string message) => Notice?.Invoke(message);

    public void LogDevice(string device, string action) => logger.LogInformation("{Device}: {Action}", device, action);


    public async Task PerformAsync(Func<Task> operation, string? success = null, bool exclusive = false)
    {
        if (exclusive && Busy)
        {
            Say("Ein Prüflauf oder eine Geräteaktion ist aktiv.");
            return;
        }
        if (exclusive) operations++;
        try
        {
            await operation();
            if (success is not null)
                Say(success);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bedienvorgang fehlgeschlagen");
            Say(ex.Message);
        }
        finally
        {
            if (exclusive) operations--;
        }
    }

    private static void ApplyTheme(bool light)
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
    }
}
