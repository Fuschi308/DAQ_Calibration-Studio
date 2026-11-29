using System.IO.Ports;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Domain;
using Fnirsi.SG004A;

namespace DAQ.CalibrationStudio.Instruments;

public sealed record FnirsiPanelReading(FnirsiInputReading Input, ushort OutputModeRaw, ushort OutputSwitchRaw, SourceReading? Output)
{
    public float? RawOutputValue { get; init; }
    public OutputState ReportedOutput { get; init; }
}

/// <summary>Reports firmware status and setpoint separately from input or reference measurements.</summary>
public sealed class FnirsiDevice(Func<string, IByteTransport> open)
    : InstrumentSession(DeviceKind.Fnirsi, "FNIRSI SG-004A", "USB / COM", "Identifikation per Firmware-Register"),
        IManualSetpointSource
{
    public FnirsiDevice() : this(endpoint => new SerialByteTransport(endpoint)) { }

    private FnirsiClient? _client;
    private Quantity? _lastQuantity;
    private double _lastRequested;
    private bool _mayBeEnabled;

    protected override bool IsOpen => _client?.IsConnected == true;
    protected override DeviceCapability ConnectedCapabilities => DeviceCapability.Diagnostics | DeviceCapability.SetpointOnly
        | (Client.CanControlOutput ? DeviceCapability.AnalogSource : DeviceCapability.None);

    public override Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // These are candidate ports. Only an explicit connection performs the register probe.
        return Task.FromResult<IReadOnlyList<string>>(SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    protected override async Task OpenAsync(string endpoint, CancellationToken ct)
    {
        _client = new FnirsiClient(open(endpoint), allowSetpointWrites: true);
        await _client.ConnectAsync(ct);
    }

    protected override async Task<DeviceIdentity> IdentifyCoreAsync(CancellationToken ct)
    {
        var info = await Client.GetDeviceInfoAsync(ct);
        return new DeviceIdentity("SG-004A (konfiguriert)", Firmware: $"Register 40001 = 0x{info.FirmwareRegisterRaw:X4}");
    }

    public bool Supports(Quantity quantity, double value) => Status.Has(DeviceCapability.AnalogSource)
        && quantity is Quantity.Voltage or Quantity.Current && double.IsFinite(value) && value is >= 0 and <= 24;

    public Task<SourceReading> ApplyAsync(Quantity quantity, double setpoint, bool enabled, CancellationToken ct) =>
        ExecuteAsync(async token =>
        {
            if (!Client.CanControlOutput)
                throw new NotSupportedException("Automatische FNIRSI-Ausgangssteuerung erfordert die geprüfte Firmware.");
            if (!Supports(quantity, setpoint))
                throw new ArgumentOutOfRangeException(nameof(setpoint), "FNIRSI unterstützt 0 bis 24 V bzw. mA.");
            var status = await Client.GetStatusAsync(token);
            if (status.OutputState == FnirsiOutputState.Unknown)
                throw new InvalidOperationException("FNIRSI meldet einen ungeklärten Ausgangsschaltzustand.");
            var mode = ModeFor(quantity);
            if (!enabled || status.OutputMode != mode)
                await DisableCoreAsync(token);
            else if (status.OutputState == FnirsiOutputState.On)
                _mayBeEnabled = true;
            if (status.OutputMode != mode)
                await Client.SetOutputModeAsync(mode, token);

            var reading = await WriteSetpointCoreAsync(quantity, setpoint, token);
            if (enabled && reading.Output != OutputState.On)
            {
                await EnableCoreAsync(token);
                reading = reading with { Output = OutputState.On };
            }
            if (!enabled && reading.Output != OutputState.Off)
                throw new InvalidOperationException("FNIRSI meldet nach der Sollwertänderung keinen ausgeschalteten Ausgang.");
            return reading;
        }, ct);

    public Task<SourceReading> ReadAsync(CancellationToken ct) => ExecuteAsync(async token =>
    {
        var status = await Client.GetStatusAsync(token);
        return await ReadOutputAsync(status, token)
            ?? throw new InvalidOperationException($"Der am Gerät eingestellte Modus (0x{status.OutputModeRaw:X4}) ist weder Spannung noch Aktivstrom.");
    }, ct);

    public Task<FnirsiPanelReading> ReadPanelAsync(CancellationToken ct) => ExecuteAsync(async token =>
    {
        var input = await Client.GetInputReadingAsync(token);
        var status = await Client.GetStatusAsync(token);
        var output = await ReadOutputAsync(status, token);
        return new FnirsiPanelReading(input, status.OutputModeRaw, status.OutputSwitchRaw, output)
        {
            RawOutputValue = output?.Confirmed is null ? await Client.GetOutputSetpointAsync(token) : null,
            ReportedOutput = MapState(status.OutputState)
        };
    }, ct);

    private async Task<SourceReading?> ReadOutputAsync(FnirsiStatus status, CancellationToken ct)
    {
        Quantity? quantity = status.OutputMode switch
        {
            FnirsiOutputMode.Voltage => Quantity.Voltage,
            FnirsiOutputMode.Current => Quantity.Current,
            _ => null
        };
        if (quantity is not { } supported)
            return null;

        var value = await ReadTypedAsync(supported, ct);
        return new SourceReading(supported, _lastQuantity == supported ? _lastRequested : null,
            value is >= 0 and <= 24 ? value : null, MapState(status.OutputState));
    }

    public Task<SourceReading> WriteSetpointAsync(Quantity quantity, double setpoint, CancellationToken ct) =>
        ExecuteAsync(token => WriteSetpointCoreAsync(quantity, setpoint, token), ct);

    private async Task<SourceReading> WriteSetpointCoreAsync(Quantity quantity, double setpoint, CancellationToken ct)
    {
        switch (ModeFor(quantity))
        {
            case FnirsiOutputMode.Voltage:
                await Client.SetVoltageAsync(setpoint, ct);
                break;
            case FnirsiOutputMode.Current:
                await Client.SetCurrentAsync(setpoint, ct);
                break;
        }
        var confirmed = await ReadTypedAsync(quantity, ct);
        var status = await Client.GetStatusAsync(ct);
        if (status.OutputMode != ModeFor(quantity) || Math.Abs(confirmed - (float)setpoint) > 0.000002)
            throw new InvalidDataException("FNIRSI-Ausgangseinstellungen haben sich während der Rücklesung geändert.");
        _lastRequested = setpoint;
        _lastQuantity = quantity;
        return new SourceReading(quantity, setpoint, confirmed, MapState(status.OutputState));
    }

    public Task SetOutputModeAsync(Quantity quantity, CancellationToken ct) => ExecuteAsync(async token =>
    {
        await Client.SetOutputModeAsync(ModeFor(quantity), token);
        _lastQuantity = null;
    }, ct);

    public Task EnableAsync(CancellationToken ct) => ExecuteAsync(EnableCoreAsync, ct);

    private async Task EnableCoreAsync(CancellationToken ct)
    {
        _mayBeEnabled = true;
        try
        {
            await Client.EnableOutputAsync(ct);
        }
        catch
        {
            await TryDisableAsync();
            throw;
        }
    }

    public Task<OutputState> DisableAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return _client?.CanControlOutput == true
            ? ExecuteAsync(DisableCoreAsync, ct)
            : Task.FromResult(OutputState.Unknown);
    }

    private async Task<OutputState> DisableCoreAsync(CancellationToken ct)
    {
        await Client.DisableOutputAsync(ct);
        _mayBeEnabled = false;
        return OutputState.Off;
    }

    private async Task TryDisableAsync()
    {
        if (_client?.CanControlOutput != true) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await DisableCoreAsync(timeout.Token); }
        catch (Exception) { /* Keep the uncertain state for disconnect. */ }
    }

    public Task<(ushort OutputSwitchRegister, float MeasuredInput)> ReadRawDiagnosticsAsync(CancellationToken ct) =>
        ExecuteAsync(async token =>
        {
            var status = await Client.GetStatusAsync(token);
            return (status.OutputSwitchRaw, await Client.GetMeasuredInputAsync(token));
        }, ct);

    private Task<float> ReadTypedAsync(Quantity quantity, CancellationToken ct) => quantity == Quantity.Voltage
        ? Client.GetVoltageSetpointAsync(ct)
        : Client.GetCurrentSetpointAsync(ct);

    private static FnirsiOutputMode ModeFor(Quantity quantity) => quantity switch
    {
        Quantity.Voltage => FnirsiOutputMode.Voltage,
        Quantity.Current => FnirsiOutputMode.Current,
        _ => throw new NotSupportedException("FNIRSI unterstützt Spannungs- und Aktivstromsollwerte.")
    };

    private static OutputState MapState(FnirsiOutputState state) => state switch
    {
        FnirsiOutputState.Off => OutputState.Off,
        FnirsiOutputState.On => OutputState.On,
        _ => OutputState.Unknown
    };

    private FnirsiClient Client => _client ?? throw new InvalidOperationException("FNIRSI ist getrennt.");

    protected override async Task CloseAsync()
    {
        var client = _client;
        _lastQuantity = null;
        if (client is null) return;
        try
        {
            if (_mayBeEnabled) await TryDisableAsync();
            if (_mayBeEnabled)
                throw new IOException("Der FNIRSI-Ausgangszustand konnte beim Trennen nicht bestätigt werden.");
        }
        finally
        {
            _client = null;
            _mayBeEnabled = false;
            await client.DisposeAsync();
        }
    }
}
