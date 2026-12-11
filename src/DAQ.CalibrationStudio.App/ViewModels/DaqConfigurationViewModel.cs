using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Daq;
using Daq.Service.Protocol;

namespace DAQ.CalibrationStudio.App.ViewModels;

public sealed partial class DaqConfigurationValue(string label) : ObservableObject
{
    public string Label { get; } = label;
    [ObservableProperty] private int? value;
}

public sealed partial class DaqConfigurationViewModel : ObservableObject
{
    private readonly DevicesViewModel page;
    private readonly StudioSession session;
    private UsbDaqConfiguration? snapshot;

    public DaqConfigurationViewModel(DevicesViewModel page, StudioSession session)
    {
        this.page = page;
        this.session = session;
        foreach (var setting in DigitalInputs.Concat(RtdInputs))
            setting.PropertyChanged += (_, _) => RefreshAvailability();
    }

    public IReadOnlyList<DaqConfigurationValue> DigitalInputs { get; } =
        Enumerable.Range(1, ServiceProtocol.DigitalInputCount).Select(index => new DaqConfigurationValue($"DI{index}")).ToArray();
    public IReadOnlyList<DaqConfigurationValue> RtdInputs { get; } =
        Enumerable.Range(1, ServiceProtocol.RtdCount).Select(index => new DaqConfigurationValue($"RTD{index}")).ToArray();
    public IReadOnlyList<int> RtdChoices { get; } = [100, 1000];

    public bool IsVisible => session.Devices.Active.Daq.Status is { Connected: true } status
        && status.Has(DeviceCapability.DaqConfiguration);
    public bool IsLoaded => snapshot is not null;
    public string Status => snapshot switch
    {
        { Stored: true } current => $"EEPROM-Generation {current.Generation} · {State(current)}",
        { } current => $"Kein EEPROM-Satz · {State(current)}",
        _ => "Einstellungen von der DAQ lesen."
    };

    private static string State(UsbDaqConfiguration current) =>
        current.DebounceMs.SequenceEqual(current.SavedDebounceMs) && current.RtdOhms.SequenceEqual(current.SavedRtdOhms)
            ? "Aktive und gespeicherte Werte stimmen überein" : "Aktive Werte weichen vom EEPROM-Satz ab";

    private bool CanRead() => page.Can(DeviceKind.Daq, DeviceCapability.DaqConfiguration);
    private bool CanWrite() => CanRead() && IsLoaded;
    private bool HasValidValues() => CanWrite()
        && DigitalInputs.All(input => input.Value is >= 0 and <= ServiceProtocol.MaxDebounceMs)
        && RtdInputs.All(input => input.Value is 100 or 1000);
    private bool CanStore() => HasValidValues() && snapshot is { } current
        && DigitalInputs.Select(input => input.Value.GetValueOrDefault()).SequenceEqual(current.DebounceMs)
        && RtdInputs.Select(input => input.Value.GetValueOrDefault()).SequenceEqual(current.RtdOhms);

    [RelayCommand(CanExecute = nameof(CanRead))]
    private Task ReadAsync() => PerformAsync((daq, token) => daq.ReadConfigurationAsync(token));

    [RelayCommand(CanExecute = nameof(HasValidValues))]
    private Task ApplyAsync()
    {
        var digital = DigitalInputs.Select(input => input.Value.GetValueOrDefault()).ToArray();
        var rtd = RtdInputs.Select(input => input.Value.GetValueOrDefault()).ToArray();
        return PerformAsync((daq, token) => daq.ApplyConfigurationAsync(digital, rtd, token));
    }

    [RelayCommand(CanExecute = nameof(CanStore))]
    private async Task StoreAsync()
    {
        if (!await session.Files.ConfirmAsync("DAQ-Einstellungen speichern",
            "Die aktiven DI- und RTD-Einstellungen werden im EEPROM der DAQ gespeichert.", "Im EEPROM speichern"))
            return;
        if (CanStore()) await PerformAsync((daq, token) => daq.StoreConfigurationAsync(token));
    }

    [RelayCommand(CanExecute = nameof(CanWrite))]
    private Task ReloadAsync() => PerformAsync((daq, token) => daq.ReloadConfigurationAsync(token));

    private Task PerformAsync(Func<UsbDaqDevice, CancellationToken, Task<UsbDaqConfiguration>> action) =>
        page.PerformAsync(async (equipment, token) =>
        {
            equipment.Require(DeviceKind.Daq, DeviceCapability.DaqConfiguration);
            snapshot = await action((UsbDaqDevice)equipment.Daq, token);
            session.SetRtd(snapshot.RtdOhms);
            for (int i = 0; i < DigitalInputs.Count; i++) DigitalInputs[i].Value = snapshot.DebounceMs[i];
            for (int i = 0; i < RtdInputs.Count; i++) RtdInputs[i].Value = snapshot.RtdOhms[i];
            RefreshAvailability();
        });

    internal void Clear() => snapshot = null;

    internal void RefreshAvailability()
    {
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(IsLoaded));
        OnPropertyChanged(nameof(Status));
        ReadCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();
        StoreCommand.NotifyCanExecuteChanged();
        ReloadCommand.NotifyCanExecuteChanged();
    }
}
