using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Domain;

namespace DAQ.CalibrationStudio.App.ViewModels;

public sealed partial class LimitSetting(ChannelDefinition channel, double initial) : ObservableObject
{
    public string Id => channel.Id;
    public string Key => StudioSession.LimitKey(channel);
    public string Label => $"{channel.Id} · {channel.Name}";
    public string Unit => channel.Quantity == Quantity.Frequency ? "ppm" : channel.Unit;
    [ObservableProperty] private double value = initial;
}

public sealed partial class ReferenceSetting(ReferenceInfo reference) : ObservableObject
{
    public string Model { get; } = reference.Model;
    [ObservableProperty] private string serial = reference.Serial ?? "";
    [ObservableProperty] private string accuracy = reference.Accuracy ?? "";
    [ObservableProperty] private string calibrationDate = reference.CalibratedOn?.ToString("dd.MM.yyyy") ?? "";
    [ObservableProperty] private string certificate = reference.Certificate ?? "";
    [ObservableProperty] private double uncertainty = reference.Uncertainty ?? 0;
    [ObservableProperty] private bool traceable = reference.Traceable;

    public ReferenceInfo Read()
    {
        DateOnly? date = null;
        if (!string.IsNullOrWhiteSpace(CalibrationDate))
        {
            if (!DateOnly.TryParseExact(CalibrationDate, "dd.MM.yyyy", Presentation.German,
                System.Globalization.DateTimeStyles.None, out var parsed))
                throw new ArgumentException($"{Model}: Verwenden Sie für das Kalibrierdatum TT.MM.JJJJ.");
            date = parsed;
        }
        if (!double.IsFinite(Uncertainty) || Uncertainty < 0)
            throw new ArgumentException($"{Model}: Messunsicherheit ungültig.");
        if (Traceable && (string.IsNullOrWhiteSpace(Serial) || string.IsNullOrWhiteSpace(Certificate) || date is null || Uncertainty <= 0))
            throw new ArgumentException($"{Model}: Für die Rückführungsangabe bitte Seriennummer, Kalibrierdatum, Zertifikat und Messunsicherheit eintragen.");
        return new ReferenceInfo(Model, Serial.Trim(), Accuracy.Trim(), date, Certificate.Trim(),
            Uncertainty > 0 ? Uncertainty : null, Traceable);
    }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly StudioSession session;
    private bool loaded;

    [ObservableProperty] private string section = "Allgemein";
    [ObservableProperty] private string @operator = "";
    [ObservableProperty] private string conditions = "";
    [ObservableProperty] private bool lightTheme;
    [ObservableProperty] private IReadOnlyList<LimitSetting> limits = [];
    [ObservableProperty] private IReadOnlyList<ReferenceSetting> references = [];

    public SettingsViewModel(StudioSession session)
    {
        this.session = session;
        session.RtdChanged += () => Limits = Limits.Select(limit =>
        {
            var definition = session.Resolve(ChannelCatalog.Get(limit.Id));
            return limit.Key == StudioSession.LimitKey(definition) ? limit : new LimitSetting(definition, session.Tolerance(definition));
        }).ToArray();
        session.SettingsChanged += () =>
        {
            if (!loaded) Reload();
            LightTheme = session.Settings.LightTheme;
        };
        Reload();
        loaded = false;
    }

    public IReadOnlyList<string> Sections { get; } =
        ["Allgemein", "Kalibrierung", "Grenzwerte", "Referenzgeräte", "Datenspeicherung", "Architektur"];
    public string[] DeviceNames { get; } = ["STM32H7-DAQ", "FNIRSI SG-004A", "OWON DGE2035", "PeakTech P 1400"];
    public string DataDirectory => session.Paths.Root;
    public bool ShowGeneral => Section == "Allgemein";
    public bool ShowCalibration => Section == "Kalibrierung";
    public bool ShowLimits => Section == "Grenzwerte";
    public bool ShowReferences => Section == "Referenzgeräte";
    public bool ShowStorage => Section == "Datenspeicherung";
    public bool ShowArchitecture => Section == "Architektur";

    [RelayCommand]
    private Task SaveAsync() => session.PerformAsync(async () =>
    {
        var saved = session.Settings.Tolerances?.ToDictionary() ?? new Dictionary<string, double>();
        foreach (var limit in Limits) saved[limit.Key] =
            double.IsFinite(limit.Value) && limit.Value >= 0 ? limit.Value : throw new ArgumentException($"{limit.Id}: Ungültige Toleranz.");
        await session.SaveSettingsAsync(new StudioSettings(Operator.Trim(), Conditions.Trim(), LightTheme, References.Select(reference => reference.Read()).ToArray(),
            saved));
    }, "Einstellungen gespeichert.");

    public bool CanLaunchSimulation => !session.Devices.Active.Simulated;

    [RelayCommand]
    private Task LaunchSimulationAsync() => session.PerformAsync(() =>
    {
        if (!CanLaunchSimulation) return Task.CompletedTask;
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        start.ArgumentList.Add("--simulation");
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(Path.Combine(session.Paths.Root, "Simulation"));
        using var process = Process.Start(start);
        return Task.CompletedTask;
    });

    [RelayCommand]
    private Task OpenDataAsync() => session.PerformAsync(() =>
    {
        Directory.CreateDirectory(DataDirectory);
        using var opened = Process.Start(new ProcessStartInfo(DataDirectory) { UseShellExecute = true });
        return Task.CompletedTask;
    });

    partial void OnSectionChanged(string value)
    {
        foreach (var name in new[] { nameof(ShowGeneral), nameof(ShowCalibration), nameof(ShowLimits),
            nameof(ShowReferences), nameof(ShowStorage), nameof(ShowArchitecture) })
            OnPropertyChanged(name);
    }

    private void Reload()
    {
        Operator = session.Settings.Operator;
        Conditions = session.Settings.Conditions;
        LightTheme = session.Settings.LightTheme;
        Limits = ChannelCatalog.All.Where(channel => !channel.Unwired && channel.Quantity != Quantity.Digital)
            .Select(session.Resolve).Select(channel => new LimitSetting(channel, session.Tolerance(channel))).ToArray();
        References = DeviceNames.Skip(1).Select(model => new ReferenceSetting(session.Settings.References?.FirstOrDefault(reference => reference.Model == model)
            ?? new ReferenceInfo(model))).ToArray();
        loaded = true;
    }
}
