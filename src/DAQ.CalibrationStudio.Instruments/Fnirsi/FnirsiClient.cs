using System.Buffers.Binary;

namespace Fnirsi.SG004A;

public enum FnirsiOutputMode { Unknown, Current, Voltage, Other }
public enum FnirsiOutputState { Unknown, Off, On }
public sealed record FnirsiDeviceInfo(string ConfiguredModel, ushort FirmwareRegisterRaw);
public readonly record struct FnirsiInputReading(ushort ModeRaw, float? Value)
{
    public bool ShowRawValue { get; init; }
}
public sealed record FnirsiStatus(ushort OutputModeRaw, FnirsiOutputMode OutputMode,
    ushort OutputSwitchRaw, FnirsiOutputState OutputState, bool CommunicationUncertain);

/// <summary>Thrown when a command may have reached the device but acknowledgement was not trustworthy.</summary>
public sealed class AmbiguousDeviceWriteException(string message, Exception inner) : IOException(message, inner);

/// <summary>SG-004A serial client with readback after each output write.</summary>
public sealed class FnirsiClient : IAsyncDisposable
{
    private const ushort VerifiedFirmware = 0x0030;
    private const ushort SwitchOff = 0x0101;
    private const ushort SwitchOn = 0x0102;
    private readonly IByteTransport _transport;
    private readonly byte _address;
    private readonly TimeSpan _timeout;
    private readonly Action<string>? _log;
    private readonly bool _allowSetpointWrites;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _communicationUncertain = true;
    private ushort? _firmware;

    public FnirsiClient(IByteTransport transport, byte slaveAddress = 1, TimeSpan? timeout = null,
        bool allowSetpointWrites = false, Action<string>? log = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (slaveAddress is < 1 or > 247) throw new ArgumentOutOfRangeException(nameof(slaveAddress));
        _address = slaveAddress;
        _timeout = timeout ?? TimeSpan.FromSeconds(1);
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        _allowSetpointWrites = allowSetpointWrites;
        _log = log;
    }

    public bool IsConnected => _transport.IsConnected;
    public bool CommunicationUncertain => _communicationUncertain;
    public bool CanControlOutput => IsConnected && _firmware == VerifiedFirmware;
    // Firmware 0x0030 transfers output setpoints in mV and µA.
    private float OutputUnitsScale => CanControlOutput ? 1000f : 1f;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (IsConnected) return;
            using var timeout = Linked(cancellationToken);
            await _transport.ConnectAsync(timeout.Token);
            _firmware = null;
            _communicationUncertain = true;
            _log?.Invoke("Serial transport opened. Output state remains unknown.");
        }
        finally { _gate.Release(); }
    }

    public async Task DisconnectAsync()
    {
        await _gate.WaitAsync();
        try { await _transport.DisconnectAsync(); _communicationUncertain = true; }
        finally { _gate.Release(); }
    }

    public async Task<FnirsiDeviceInfo> GetDeviceInfoAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ushort firmware = await ReadWordCoreAsync(SgProtocol.Firmware, cancellationToken);
            _firmware = firmware;
            return new("SG-004A (configured, not authenticated)", firmware);
        }
        finally { _gate.Release(); }
    }

    public async Task<FnirsiStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ushort mode = await ReadWordCoreAsync(SgProtocol.OutputMode, cancellationToken);
            ushort rawSwitch = await ReadWordCoreAsync(SgProtocol.OutputSwitch, cancellationToken);
            _communicationUncertain = false;
            return new(mode, DecodeMode(mode), rawSwitch, DecodeSwitch(rawSwitch), false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Read register 40004. This is measured input, not independent output feedback.</summary>
    public Task<float> GetMeasuredInputAsync(CancellationToken cancellationToken = default)
        => ReadFloatAsync(SgProtocol.InputValue, cancellationToken);

    /// <summary>Read the input value with the mode that was active throughout the read.</summary>
    public async Task<FnirsiInputReading> GetInputReadingAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ushort before = await ReadWordCoreAsync(SgProtocol.InputMode, cancellationToken);
            float value = await ReadFloatCoreAsync(SgProtocol.InputValue, cancellationToken);
            ushort after = await ReadWordCoreAsync(SgProtocol.InputMode, cancellationToken);
            return new(after, before == after ? value : null) { ShowRawValue = CanControlOutput };
        }
        finally { _gate.Release(); }
    }

    /// <summary>Read register 40006. Unit depends on currently selected output mode.</summary>
    public Task<float> GetOutputSetpointAsync(CancellationToken cancellationToken = default)
        => ReadFloatAsync(SgProtocol.OutputValue, cancellationToken);

    /// <summary>Read register 40006 as volts only while the output mode remains exactly voltage.</summary>
    public Task<float> GetVoltageSetpointAsync(CancellationToken cancellationToken = default)
        => ReadTypedSetpointAsync(FnirsiOutputMode.Voltage, cancellationToken);

    /// <summary>Read register 40006 as milliamps only while the output mode remains exactly active current.</summary>
    public Task<float> GetCurrentSetpointAsync(CancellationToken cancellationToken = default)
        => ReadTypedSetpointAsync(FnirsiOutputMode.Current, cancellationToken);

    public Task SetVoltageAsync(double voltageV, CancellationToken cancellationToken = default)
        => SetpointAsync(voltageV, FnirsiOutputMode.Voltage, cancellationToken);

    public Task SetCurrentAsync(double currentMilliAmps, CancellationToken cancellationToken = default)
        => SetpointAsync(currentMilliAmps, FnirsiOutputMode.Current, cancellationToken);

    public async Task SetOutputModeAsync(FnirsiOutputMode mode, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            RequireOutputControl();
            ushort request = mode switch
            {
                FnirsiOutputMode.Current => 0x0100,
                FnirsiOutputMode.Voltage => 0x0200,
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
            if (await ReadWordCoreAsync(SgProtocol.OutputSwitch, cancellationToken) != SwitchOff)
                throw new InvalidOperationException("FNIRSI meldet den Ausgang vor dem Moduswechsel nicht als AUS.");
            if (DecodeMode(await ReadWordCoreAsync(SgProtocol.OutputMode, cancellationToken)) == mode)
                return;
            await WriteWordCoreAsync(SgProtocol.OutputMode, request, cancellationToken);
            var actual = await ReadWordCoreAsync(SgProtocol.OutputMode, cancellationToken);
            if (DecodeMode(actual) != mode || await ReadWordCoreAsync(SgProtocol.OutputSwitch, cancellationToken) != SwitchOff)
                throw new InvalidDataException($"FNIRSI-Moduswechsel wurde nicht bestätigt (0x{actual:X4}).");
        }
        finally { _gate.Release(); }
    }

    public Task EnableOutputAsync(CancellationToken cancellationToken = default)
        => SetOutputAsync(true, cancellationToken);

    public Task DisableOutputAsync(CancellationToken cancellationToken = default)
        => SetOutputAsync(false, cancellationToken);

    private async Task SetOutputAsync(bool enabled, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            RequireOutputControl();
            if (enabled)
            {
                var mode = await ReadWordCoreAsync(SgProtocol.OutputMode, ct);
                var rawSwitch = await ReadWordCoreAsync(SgProtocol.OutputSwitch, ct);
                if (DecodeMode(mode) is not (FnirsiOutputMode.Current or FnirsiOutputMode.Voltage)
                    || DecodeSwitch(rawSwitch) == FnirsiOutputState.Unknown)
                    throw new InvalidOperationException("Vor dem Einschalten muss FNIRSI einen bekannten Ausgangsmodus und Schaltzustand melden.");
                var value = await ReadFloatCoreAsync(SgProtocol.OutputValue, ct) / OutputUnitsScale;
                if (value is < 0 or > 24 || await ReadWordCoreAsync(SgProtocol.OutputMode, ct) != mode)
                    throw new InvalidOperationException("Vor dem Einschalten einen gültigen Sollwert im aktiven Modus setzen.");
            }

            ushort requested = enabled ? SwitchOn : SwitchOff;
            await WriteWordCoreAsync(SgProtocol.OutputSwitch, requested, ct);
            if (await ReadWordCoreAsync(SgProtocol.OutputSwitch, ct) != requested)
                throw new InvalidOperationException("FNIRSI hat den Ausgangsschaltzustand nicht bestätigt.");
        }
        finally { _gate.Release(); }
    }

    private void RequireOutputControl()
    {
        if (!CanControlOutput)
            throw new NotSupportedException("Fernsteuerung des FNIRSI-Ausgangs erfordert die geprüfte Firmware 0x0030.");
        if (!_allowSetpointWrites)
            throw new InvalidOperationException("FNIRSI-Ausgangsbefehle erfordern Schreibfreigabe.");
    }

    private FnirsiOutputMode DecodeMode(ushort raw) => raw switch
    {
        0x0100 => FnirsiOutputMode.Current,
        0x0200 => FnirsiOutputMode.Voltage,
        0x0101 when CanControlOutput => FnirsiOutputMode.Current,
        0x0201 when CanControlOutput => FnirsiOutputMode.Voltage,
        0 => FnirsiOutputMode.Unknown,
        _ => FnirsiOutputMode.Other
    };

    private FnirsiOutputState DecodeSwitch(ushort raw) => raw switch
    {
        SwitchOff when CanControlOutput => FnirsiOutputState.Off,
        SwitchOn when CanControlOutput => FnirsiOutputState.On,
        _ => FnirsiOutputState.Unknown
    };

    private async Task SetpointAsync(double value, FnirsiOutputMode requiredMode, CancellationToken cancellationToken)
    {
        if (!_allowSetpointWrites) throw new InvalidOperationException("Setpoint writes require explicit opt-in.");
        if (!double.IsFinite(value) || value < 0 || value > 24)
            throw new ArgumentOutOfRangeException(nameof(value), "SG-004A voltage and active-current ranges are 0 to 24 V/mA.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ushort rawMode = await ReadWordCoreAsync(SgProtocol.OutputMode, cancellationToken);
            if (DecodeMode(rawMode) != requiredMode)
                throw new InvalidOperationException($"Output mode 0x{rawMode:X4} does not exactly match the required mode. No setpoint was written.");
            float encoded = (float)(value * OutputUnitsScale);
            byte[] request = SgProtocol.WriteFloatRequest(_address, SgProtocol.OutputValue, encoded);
            await ExchangeAsync(request, 0, cancellationToken);
            try
            {
                if (CanControlOutput) await WaitForWriteAsync(cancellationToken);
                float readback = SgProtocol.ParseFloat(await ExchangeAsync(
                    SgProtocol.ReadRequest(_address, SgProtocol.ReadFloat, SgProtocol.OutputValue, 2), 4, cancellationToken));
                if (BitConverter.SingleToInt32Bits(readback) != BitConverter.SingleToInt32Bits(encoded))
                    throw new InvalidDataException("Setpoint register readback did not match the acknowledged write.");
                ushort modeAfter = await ReadWordCoreAsync(SgProtocol.OutputMode, cancellationToken);
                if (modeAfter != rawMode)
                    throw new InvalidDataException("Output mode changed during setpoint write.");
            }
            catch (Exception ex)
            {
                _communicationUncertain = true;
                try { await _transport.DisconnectAsync(); } catch { /* preserve readback failure */ }
                throw new AmbiguousDeviceWriteException("Setpoint acknowledgement was received, but register readback failed. Physical output is unknown.", ex);
            }
            _communicationUncertain = false;
        }
        finally { _gate.Release(); }
    }

    private async Task<float> ReadFloatAsync(ushort register, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return await ReadFloatCoreAsync(register, cancellationToken); }
        finally { _gate.Release(); }
    }

    private async Task<float> ReadFloatCoreAsync(ushort register, CancellationToken cancellationToken)
    {
        var request = SgProtocol.ReadRequest(_address, SgProtocol.ReadFloat, register, 2);
        float value = SgProtocol.ParseFloat(await ExchangeAsync(request, 4, cancellationToken));
        if (!float.IsFinite(value))
        {
            _communicationUncertain = true;
            await _transport.DisconnectAsync();
            throw new InvalidDataException("Device returned non-finite float.");
        }
        return value;
    }

    private async Task<float> ReadTypedSetpointAsync(FnirsiOutputMode requiredMode, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ushort before = await ReadWordCoreAsync(SgProtocol.OutputMode, cancellationToken);
            if (DecodeMode(before) != requiredMode)
                throw new InvalidOperationException($"FNIRSI meldet 0x{before:X4}. Erwartet wird der Modus {requiredMode}.");
            float value = SgProtocol.ParseFloat(await ExchangeAsync(
                SgProtocol.ReadRequest(_address, SgProtocol.ReadFloat, SgProtocol.OutputValue, 2), 4, cancellationToken));
            ushort after = await ReadWordCoreAsync(SgProtocol.OutputMode, cancellationToken);
            if (after != before || !float.IsFinite(value))
            {
                _communicationUncertain = true;
                await _transport.DisconnectAsync();
                throw new InvalidDataException("Output mode changed during setpoint read or value was non-finite.");
            }
            return value / OutputUnitsScale;
        }
        finally { _gate.Release(); }
    }

    private async Task<ushort> ReadWordCoreAsync(ushort register, CancellationToken cancellationToken)
        => SgProtocol.ParseWord(await ExchangeAsync(SgProtocol.ReadRequest(_address, SgProtocol.ReadWord, register, 1), 2, cancellationToken));

    private async Task WriteWordCoreAsync(ushort register, ushort value, CancellationToken ct)
    {
        await ExchangeAsync(SgProtocol.WriteWordRequest(_address, register, value), 0, ct);
        await WaitForWriteAsync(ct);
    }

    private static Task WaitForWriteAsync(CancellationToken ct) => Task.Delay(TimeSpan.FromMilliseconds(200), ct);

    private async Task<byte[]> ExchangeAsync(byte[] request, int expectedDataLength, CancellationToken cancellationToken)
    {
        if (!_transport.IsConnected) throw new IOException("Transport is not connected.");
        using var timeout = Linked(cancellationToken);
        bool writeAttempted = false;
        try
        {
            _log?.Invoke($"TX {Convert.ToHexString(request)}");
            timeout.Token.ThrowIfCancellationRequested();
            writeAttempted = true;
            await _transport.WriteAsync(request, timeout.Token);
            byte[] header = new byte[3];
            await ReadExactlyAsync(header, timeout.Token);
            if (header[0] != _address) throw new InvalidDataException("Wrong slave address.");
            if (header[1] == (byte)(request[1] | 0x80))
            {
                byte[] crc = new byte[2];
                await ReadExactlyAsync(crc, timeout.Token);
                byte[] errorFrame = [.. header, .. crc];
                if (!SgProtocol.HasValidCrc(errorFrame)) throw new InvalidDataException("Error frame CRC mismatch.");
                throw new InvalidDataException($"Device error code 0x{header[2]:X2} (meaning undocumented).");
            }
            if (header[1] != request[1]) throw new InvalidDataException("Wrong function code.");
            bool isRead = request[1] is SgProtocol.ReadWord or SgProtocol.ReadFloat;
            if (isRead && header[2] != expectedDataLength) throw new InvalidDataException("Wrong response byte count.");
            byte[] tail = new byte[isRead ? expectedDataLength + 2 : 5];
            await ReadExactlyAsync(tail, timeout.Token);
            byte[] response = [.. header, .. tail];
            _log?.Invoke($"RX {Convert.ToHexString(response)}");
            if (!SgProtocol.HasValidCrc(response)) throw new InvalidDataException("Response CRC mismatch.");
            if (isRead) return response.AsSpan(2, expectedDataLength + 1).ToArray();
            if (!response.AsSpan(2, 4).SequenceEqual(request.AsSpan(2, 4)))
                throw new InvalidDataException("Write acknowledgement does not match the requested register and value or count.");
            return response.AsSpan(2, 4).ToArray();
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            _communicationUncertain = true;
            try { await _transport.DisconnectAsync(); } catch { /* preserve original failure */ }
            if (writeAttempted && request[1] is SgProtocol.WriteWord or SgProtocol.WriteFloat)
                throw new AmbiguousDeviceWriteException("Write acknowledgement failed. Physical output may have changed.", ex);
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException("SG-004A reply timed out. Transport was closed.", ex);
            throw;
        }
    }

    private async Task ReadExactlyAsync(Memory<byte> buffer, CancellationToken token)
    {
        while (!buffer.IsEmpty)
        {
            int count = await _transport.ReadAsync(buffer, token);
            if (count <= 0) throw new EndOfStreamException("Serial reply ended early.");
            buffer = buffer[count..];
        }
    }

    private CancellationTokenSource Linked(CancellationToken token)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(_timeout);
        return source;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        await _transport.DisposeAsync();
        _gate.Dispose();
    }
}
