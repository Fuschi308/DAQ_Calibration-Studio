using System.Diagnostics;
using System.Globalization;
using Daq.Service.Protocol;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Domain;

namespace DAQ.CalibrationStudio.Daq;

public sealed record UsbDaqDiagnostics(
    string AcquisitionState, uint StartBlocks, uint Faults, bool Warning, uint CalibrationGeneration,
    double? InputVolts, double? Analog5Volts, double? VddaVolts, double? CpuCelsius, double? BoardCelsius)
{
    public UsbDaqCalibrationStatus? Calibration { get; init; }
}

public sealed record UsbDaqCalibrationStatus(bool Active, uint ReadyChannels, uint Generation,
    uint? EditedChannels, uint? FirstPoints, string? PointState)
{
    public int? Channel { get; init; }
    public int? Point { get; init; }
    public uint? SampleCount { get; init; }
    public double? MeanAdcCode { get; init; }
    public uint? AdcCodeSpan { get; init; }
    public bool CanStore => Active && ReadyChannels == 0x3F && EditedChannels is > 0
        && FirstPoints == 0 && PointState is "IDLE" or "MEASURED";
}

public sealed record UsbDaqConfiguration(uint Generation, bool Stored, bool Writable,
    IReadOnlyList<int> DebounceMs, IReadOnlyList<int> RtdOhms,
    IReadOnlyList<int> SavedDebounceMs, IReadOnlyList<int> SavedRtdOhms);

public sealed record UsbDaqRtdStatus(string State, IReadOnlyList<double?> Temperatures);

public sealed record UsbDaqCounters(
    bool Initialized, int Encoder, ulong Hsc4, ulong Hsc5, uint Hsc6, uint Overcapture, ulong Received, ulong Produced);

/// <summary>Service-protocol snapshots and explicit acquisition control over a selected RevB CDC port.</summary>
public sealed class UsbDaqDevice : IDaqAcquisitionControl
{
    private static readonly string[] AnalogChannels = ["AI-V1", "AI-V2", "AI-V3", "AI-I1", "AI-I2", "AI-I3"];
    private readonly Func<string, ILineTransport> _open;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ServiceClient? _client;
    private long _lastSequence;
    private bool _disposed;

    public UsbDaqDevice() : this(port => new SerialLineTransport(port)) { }

    public UsbDaqDevice(Func<string, ILineTransport> open) => _open = open;

    public DeviceStatus Status { get; private set; } = new(DeviceKind.Daq, "STM32H7-DAQ RevB", "USB CDC / COM",
        DeviceState.Disconnected, DeviceCapability.None, "Firmware- und Hosttests · am Board offen");

    public UsbDaqCounters? LastCounters { get; private set; }
    public UsbDaqRtdStatus? LastRtd { get; private set; }

    public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>(SerialLineTransport.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public Task ConnectAsync(string endpoint, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        return RunAsync(() =>
        {
            if (_client is not null) throw new InvalidOperationException("DAQ zuerst trennen.");
            Status = Status with { State = DeviceState.Connecting, Identity = null, Error = null };
            _client = new ServiceClient(_open(endpoint.Trim()));
            return IdentifyCore(ct);
        }, ct, requireConnection: false);
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Close();
            Status = Status with { State = DeviceState.Disconnected, Identity = null, Error = null, Capabilities = DeviceCapability.None };
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<DeviceIdentity> IdentifyAsync(CancellationToken ct) => RunAsync(() => IdentifyCore(ct), ct);

    private DeviceIdentity IdentifyCore(CancellationToken ct)
    {
        var reply = Client.Query(ServiceProtocol.Identify, ct);
        var model = reply.Text("model");
        var revision = reply.Text("hw");
        var version = reply.UInt32("proto");
        if (model != "DAQ" || revision != "B" || version != ServiceProtocol.Version)
            throw new InvalidDataException($"DAQ RevB mit USB-Serviceprotokoll 1 erwartet. Antwort: {model}, Rev {revision}, Protokoll {version}.");
        var serial = reply.Text("serial");
        var identity = new DeviceIdentity("STM32H7-DAQ", serial == "-" ? null : serial, reply.Text("fw"), revision);
        if (Status.Identity is { Serial: { } original } && original != identity.Serial)
            throw new InvalidDataException("DAQ-Seriennummer hat sich während der Verbindung geändert.");
        var capabilities = DeviceCapability.Diagnostics;
        if (reply.OptionalFlag("readings")) capabilities |= DeviceCapability.Measurements;
        if (reply.OptionalFlag("control")) capabilities |= DeviceCapability.AcquisitionControl;
        if (reply.OptionalFlag("cal")) capabilities |= DeviceCapability.FirmwareCalibration;
        if (reply.OptionalFlag("cfg")) capabilities |= DeviceCapability.DaqConfiguration;
        Status = Status with { State = DeviceState.Connected, Identity = identity, Capabilities = capabilities, Error = null };
        return identity;
    }

    public Task SetAcquisitionAsync(bool enabled, CancellationToken ct) => RunAsync(() =>
    {
        if (!Status.Has(DeviceCapability.AcquisitionControl))
            throw new NotSupportedException("Diese Firmware bietet keine Erfassungssteuerung an.");
        Client.Query(enabled ? ServiceProtocol.Start : ServiceProtocol.Stop, ct);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var fields = Client.Query(ServiceProtocol.State, ct);
            string state = fields.Text("state");
            bool reading = state is "RUNNING" or "CLAMP_SETTLE" or "DISCARD";
            if (enabled && state == "RUNNING" || !enabled && !reading)
                return true;
            if (state == "FAULT" || Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(3))
                throw new InvalidOperationException($"Erfassung meldet {state}. Start-Sperren: 0x{fields.HexMask("blocked"):X4}.");
            if (ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(100)))
                ct.ThrowIfCancellationRequested();
        }
    }, ct);

    public Task AcknowledgeFaultAsync(CancellationToken ct) => RunAsync(() =>
    {
        if (!Status.Has(DeviceCapability.AcquisitionControl))
            throw new NotSupportedException("Diese Firmware bietet keine Fehlerquittierung an.");
        Client.Query(ServiceProtocol.Acknowledge, ct);
        uint remaining = Client.Query(ServiceProtocol.Fault, ct).HexMask("faults");
        if (remaining != 0)
            throw new InvalidOperationException($"Nach der Quittierung meldet die DAQ weiterhin Fehlerflags 0x{remaining:X4}.");
        return true;
    }, ct);

    public Task<UsbDaqRtdStatus> SetRtdAsync(bool enabled, CancellationToken ct) => RunAsync(() =>
    {
        RequirePeripheralControl();
        Client.Query(enabled ? ServiceProtocol.StartRtd : ServiceProtocol.StopRtd, ct);
        var fields = Client.Query(ServiceProtocol.Rtd, ct);
        var status = ReadRtdStatus(fields);
        if (status.State != (enabled ? "ACTIVE" : "OFF"))
            throw new InvalidOperationException($"RTD meldet {status.State}.");
        return LastRtd = status;
    }, ct);

    public Task StartCountersAsync(CancellationToken ct) => RunAsync(() =>
    {
        RequirePeripheralControl();
        Client.Query(ServiceProtocol.StartCounters, ct);
        AddInputs([], Client.Query(ServiceProtocol.InputsAndCounters, ct));
        if (LastCounters?.Initialized != true)
            throw new InvalidOperationException("DAQ-Zähler wurden nicht als initialisiert bestätigt.");
        return true;
    }, ct);

    private void RequirePeripheralControl()
    {
        if (!Status.Has(DeviceCapability.AcquisitionControl | DeviceCapability.Measurements))
            throw new NotSupportedException("Diese Firmware bietet keine RTD- und Zählersteuerung an.");
    }

    public Task<DaqFrame> ReadFrameAsync(CancellationToken ct) => RunAsync(() =>
    {
        if (!Status.Has(DeviceCapability.Measurements))
            throw new NotSupportedException("Diese Firmware meldet keine Live-Messwerte.");
        var samples = new List<ChannelSample>(22);
        AddAnalog(samples, Client.Query(ServiceProtocol.Analog, ct));
        AddRtd(samples, Client.Query(ServiceProtocol.Rtd, ct));
        AddInputs(samples, Client.Query(ServiceProtocol.InputsAndCounters, ct));
        return new DaqFrame(++_lastSequence, DateTimeOffset.UtcNow, samples, DeviceTimed: false);
    }, ct);

    private static void AddAnalog(List<ChannelSample> samples, ProtocolFields fields)
    {
        if (!fields.Flag("valid"))
        {
            foreach (var channel in AnalogChannels)
                samples.Add(new ChannelSample(channel, null, null, null, null, null, null, Count: 0));
            return;
        }
        var flags = fields.HexMask("flags");
        var codes = ReadList(fields, "codes", AnalogChannels.Length, ParseAdcCode);
        var scaled = ReadList(fields, "values", AnalogChannels.Length, ProtocolFields.ParseMeasurement);
        for (int index = 0; index < AnalogChannels.Length; index++)
        {
            // Firmware values already include the current DAQ calibration. Suppress settling/gap/overrange frames.
            var value = (flags & 1u) != 0 && (flags & (4u | 8u | 16u)) == 0 ? scaled[index] : null;
            samples.Add(new ChannelSample(AnalogChannels[index], codes[index], null, value,
                null, null, null, Count: value.HasValue ? 1 : 0));
        }
    }

    private static int ParseAdcCode(string text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code)
            && code is >= -8388608 and <= 8388607 ? code : throw new InvalidDataException("Ungültiger 24-Bit-ADC-Code.");

    private void AddRtd(List<ChannelSample> samples, ProtocolFields fields)
    {
        var resistance = ReadList(fields, "ohm", ServiceProtocol.RtdCount, ProtocolFields.ParseMeasurement);
        var status = ReadRtdStatus(fields);
        for (int index = 0; index < resistance.Length; index++)
        {
            var value = status.Temperatures[index] is not null ? resistance[index] : null;
            samples.Add(new ChannelSample($"RTD{index + 1}", null, null, value, null, null, null, Count: value.HasValue ? 1 : 0));
        }
        LastRtd = status;
    }

    private static UsbDaqRtdStatus ReadRtdStatus(ProtocolFields fields)
    {
        var state = fields.Text("state");
        var temperatures = ReadList(fields, "temp", ServiceProtocol.RtdCount, ProtocolFields.ParseMeasurement);
        var mask = fields.HexMask("valid");
        for (int index = 0; index < temperatures.Length; index++)
        {
            if ((mask & (1u << index)) == 0) temperatures[index] = null;
        }
        return new UsbDaqRtdStatus(state, Array.AsReadOnly(temperatures));
    }

    private void AddInputs(List<ChannelSample> samples, ProtocolFields fields)
    {
        var inputs = fields.HexMask("di");
        if (inputs > byte.MaxValue) throw new InvalidDataException("Ungültige Maske für Digitaleingänge.");
        bool valid = fields.Flag("di_valid");
        for (int index = 0; index < ServiceProtocol.DigitalInputCount; index++)
        {
            int? value = valid ? (int)((inputs >> index) & 1u) : null;
            samples.Add(new ChannelSample($"DI{index + 1}", value, null, value, null, null, null, Count: valid ? 1 : 0));
        }

        var counters = new UsbDaqCounters(fields.Flag("counters"), unchecked((int)fields.HexMask("enc")),
            fields.UInt64("hsc4"), fields.UInt64("hsc5"), fields.UInt32("hsc6"), fields.UInt32("overcapture"),
            fields.UInt64("received"), fields.UInt64("produced"));
        LastCounters = counters;
        AddCounterSample(samples, "ENC1", counters.Initialized ? counters.Encoder : null);
        AddCounterSample(samples, "HSC4", counters.Initialized ? counters.Hsc4 : null);
        AddCounterSample(samples, "HSC5", counters.Initialized ? counters.Hsc5 : null);
        AddCounterSample(samples, "HSC6", counters.Initialized ? counters.Hsc6 : null);
    }

    private static void AddCounterSample(List<ChannelSample> samples, string channel, decimal? count) =>
        samples.Add(new ChannelSample(channel, count is >= int.MinValue and <= int.MaxValue ? (int)count : null,
            null, null, null, null, null, Count: count.HasValue ? 1 : 0, Counter: count));

    private static T[] ReadList<T>(ProtocolFields fields, string key, int length, Func<string, T> parse)
    {
        var values = fields.Text(key).Split(',');
        if (values.Length != length)
            throw new InvalidDataException($"Antwortfeld {key} enthält {values.Length} statt {length} Werte.");
        return Array.ConvertAll(values, new Converter<string, T>(parse));
    }

    public Task<UsbDaqDiagnostics> ReadDiagnosticsAsync(CancellationToken ct) => RunAsync(() =>
    {
        var state = Client.Query(ServiceProtocol.State, ct);
        var fault = Client.Query(ServiceProtocol.Fault, ct);
        var monitor = Client.Query(ServiceProtocol.Monitor, ct);
        bool powerValid = monitor.Flag("mon_valid");
        return new UsbDaqDiagnostics(state.Text("state"), state.HexMask("blocked"), fault.HexMask("faults"),
            fault.Flag("warning"), state.UInt32("cal_gen"), powerValid ? monitor.Measurement("vin") : null,
            powerValid ? monitor.Measurement("v5a") : null, powerValid ? monitor.Measurement("vdda") : null,
            monitor.Flag("cpu_valid") ? monitor.Measurement("cpu") : null,
            monitor.Flag("board_valid") ? monitor.Measurement("board") : null)
        {
            Calibration = Status.Has(DeviceCapability.FirmwareCalibration) ? ReadCalibrationCore(ct) : null
        };
    }, ct);

    public Task<UsbDaqConfiguration> ReadConfigurationAsync(CancellationToken ct) =>
        RunAsync(() => ReadConfigurationCore(ct), ct);

    public Task<UsbDaqConfiguration> ApplyConfigurationAsync(
        IReadOnlyList<int> debounceMs, IReadOnlyList<int> rtdOhms, CancellationToken ct)
    {
        var debounce = debounceMs.ToArray();
        var rtd = rtdOhms.ToArray();
        if (debounce.Length != ServiceProtocol.DigitalInputCount || !debounce.All(ValidDebounce))
            throw new ArgumentException("Für DI1 bis DI8 je eine Entprellzeit von 0 bis 1000 ms eingeben.", nameof(debounceMs));
        if (rtd.Length != ServiceProtocol.RtdCount || !rtd.All(ValidRtd))
            throw new ArgumentException("Für RTD1 bis RTD4 PT100 oder PT1000 auswählen.", nameof(rtdOhms));

        return RunAsync(() =>
        {
            RequireWritableConfiguration(ct);
            string diValues = string.Join(",", debounce.Select(value => value.ToString(CultureInfo.InvariantCulture)));
            string rtdValues = string.Join(",", rtd.Select(value => value.ToString(CultureInfo.InvariantCulture)));
            Client.Query($"{ServiceProtocol.SetConfiguration} {diValues} {rtdValues}", ct);
            var after = ReadConfigurationCore(ct);
            if (!after.DebounceMs.SequenceEqual(debounce) || !after.RtdOhms.SequenceEqual(rtd))
                throw new InvalidDataException("Die DAQ hat die übernommenen Einstellungen nicht bestätigt.");
            return after;
        }, ct);
    }

    public Task<UsbDaqConfiguration> StoreConfigurationAsync(CancellationToken ct) => RunAsync(() =>
    {
        var before = RequireWritableConfiguration(ct);
        try
        {
            Client.Query(ServiceProtocol.StoreConfiguration, ct);
            var after = ReadConfigurationCore(ct);
            if (!after.Stored || !after.SavedDebounceMs.SequenceEqual(before.DebounceMs)
                || !after.SavedRtdOhms.SequenceEqual(before.RtdOhms))
                throw new InvalidDataException("Die DAQ hat die gespeicherten Einstellungen nicht bestätigt.");
            return after;
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or InvalidDataException
            || error is IOException and not ServiceCommandException)
        {
            throw new IOException($"Speicherergebnis unbekannt. Nach Wiederverbindung Generation und Werte prüfen (vorher {before.Generation}).", error);
        }
    }, ct);

    public Task<UsbDaqConfiguration> ReloadConfigurationAsync(CancellationToken ct) => RunAsync(() =>
    {
        RequireWritableConfiguration(ct);
        Client.Query(ServiceProtocol.ReloadConfiguration, ct);
        var after = ReadConfigurationCore(ct);
        if (!after.DebounceMs.SequenceEqual(after.SavedDebounceMs) || !after.RtdOhms.SequenceEqual(after.SavedRtdOhms))
            throw new InvalidDataException("Die DAQ hat das Neuladen der Einstellungen nicht bestätigt.");
        return after;
    }, ct);

    private UsbDaqConfiguration RequireWritableConfiguration(CancellationToken ct)
    {
        var current = ReadConfigurationCore(ct);
        if (!current.Writable)
            throw new InvalidOperationException("DAQ-Konfiguration gesperrt. Erfassung und RTD stoppen, Kalibrierentwurf schließen und Fehler prüfen.");
        return current;
    }

    private UsbDaqConfiguration ReadConfigurationCore(CancellationToken ct)
    {
        if (!Status.Has(DeviceCapability.DaqConfiguration))
            throw new NotSupportedException("Diese Firmware bietet keine DAQ-Gerätekonfiguration an.");
        var fields = Client.Query(ServiceProtocol.Configuration, ct);
        return new UsbDaqConfiguration(fields.UInt32("gen"), fields.Flag("stored"), fields.Flag("writable"),
            ReadConfigurationList(fields, "di", ServiceProtocol.DigitalInputCount, ValidDebounce),
            ReadConfigurationList(fields, "rtd", ServiceProtocol.RtdCount, ValidRtd),
            ReadConfigurationList(fields, "saved_di", ServiceProtocol.DigitalInputCount, ValidDebounce),
            ReadConfigurationList(fields, "saved_rtd", ServiceProtocol.RtdCount, ValidRtd));
    }

    private static IReadOnlyList<int> ReadConfigurationList(ProtocolFields fields, string key, int count, Func<int, bool> valid) =>
        Array.AsReadOnly(ReadList(fields, key, count, text =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && valid(value)
                ? value : throw new InvalidDataException($"Ungültiger Konfigurationswert für {key}.")));

    private static bool ValidDebounce(int value) => value is >= 0 and <= ServiceProtocol.MaxDebounceMs;
    private static bool ValidRtd(int value) => value is 100 or 1000;

    public Task<UsbDaqCalibrationStatus> BeginCalibrationAsync(CancellationToken ct) => RunAsync(() =>
    {
        var before = ReadCalibrationCore(ct);
        if (before.Active) throw new InvalidOperationException("Ein Kalibrierentwurf ist bereits geöffnet.");
        Client.Query(ServiceProtocol.BeginCalibration, ct);
        var after = ReadCalibrationCore(ct);
        if (!after.Active) throw new InvalidOperationException("Die DAQ meldet keinen aktiven Kalibrierentwurf.");
        return after;
    }, ct);

    public Task<UsbDaqCalibrationStatus> CaptureCalibrationPointAsync(
        string channelId, int point, decimal reference, CancellationToken ct) => RunAsync(() =>
    {
        int index = Array.IndexOf(AnalogChannels, channelId);
        if (index < 0) throw new ArgumentException("Ein analoger DAQ-Eingang ist erforderlich.", nameof(channelId));
        if (point is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(point));
        var channel = ChannelCatalog.Get(channelId);
        if (reference < (decimal)channel.Minimum || reference > (decimal)channel.Maximum)
            throw new ArgumentOutOfRangeException(nameof(reference),
                $"Referenzwert muss im Bereich {channel.Range} liegen.");
        var scaled = reference * 1000m;
        if (scaled != decimal.Truncate(scaled))
            throw new ArgumentOutOfRangeException(nameof(reference), "Referenzwert in Schritten von 1 mV bzw. 1 µA eingeben.");

        var before = ReadCalibrationCore(ct);
        if (!before.Active || before.PointState is "PENDING")
            throw new InvalidOperationException("Ein aktiver Entwurf ohne laufende Aufnahme ist erforderlich.");
        if (point == 2 && ((before.FirstPoints ?? 0) & (1u << index)) == 0)
            throw new InvalidOperationException($"Zuerst Punkt 1 für {channelId} erfassen.");

        Client.Query(FormattableString.Invariant($"{ServiceProtocol.CalibrationPoint} {index + 1} {point} {(int)scaled}"), ct);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var status = ReadCalibrationCore(ct);
            if (!status.Active)
                throw new InvalidOperationException("Die DAQ hat den Kalibrierentwurf beendet.");
            if (status.Channel != index + 1 || status.Point != point)
                throw new InvalidDataException("Die DAQ meldet einen anderen als den angeforderten Kalibrierpunkt.");
            if (status.PointState is "MEASURED" or "REJECTED")
            {
                if (status.PointState == "REJECTED")
                    throw new InvalidOperationException($"Die DAQ hat Punkt {point} für {channelId} verworfen. Referenz und Signalstabilität prüfen.");
                return status;
            }
            if (status.PointState != "PENDING")
                throw new InvalidDataException($"Unerwarteter Kalibrierstatus {status.PointState}.");
            if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(2))
                throw new TimeoutException($"Die DAQ hat Punkt {point} für {channelId} nicht rechtzeitig abgeschlossen.");
            if (ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(50)))
                ct.ThrowIfCancellationRequested();
        }
    }, ct);

    public Task<UsbDaqCalibrationStatus> AbortCalibrationAsync(CancellationToken ct) => RunAsync(() =>
    {
        var before = ReadCalibrationCore(ct);
        if (!before.Active) return before;
        Client.Query(ServiceProtocol.AbortCalibration, ct);
        var after = ReadCalibrationCore(ct);
        if (after.Active) throw new InvalidOperationException("Die DAQ meldet den Kalibrierentwurf weiterhin als aktiv.");
        return after;
    }, ct);

    public Task<UsbDaqCalibrationStatus> StoreCalibrationAsync(CancellationToken ct, UsbDaqCalibrationStatus? expected = null) => RunAsync(() =>
    {
        var before = ReadCalibrationCore(ct);
        if (expected is not null && before != expected)
            throw new InvalidOperationException("Kalibrierentwurf seit der Freigabe geändert. Status erneut prüfen.");
        if (!before.CanStore)
            throw new InvalidOperationException("Zum Speichern müssen alle sechs Kanäle bereit und die geänderten Punkte vollständig sein.");
        try
        {
            Client.Query(ServiceProtocol.StoreCalibration, ct);
            var after = ReadCalibrationCore(ct);
            if (after.Active || after.Generation == before.Generation || after.ReadyChannels != 0x3F)
                throw new InvalidDataException("Die Aktivierung der gespeicherten Kalibrierung wurde nicht bestätigt.");
            return after;
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or InvalidDataException
            || error is IOException and not ServiceCommandException)
        {
            throw new IOException($"Speicherergebnis unbekannt. Nach Wiederverbindung die Kalibriergeneration prüfen (vorher {before.Generation}).", error);
        }
    }, ct);

    private UsbDaqCalibrationStatus ReadCalibrationCore(CancellationToken ct)
    {
        if (!Status.Has(DeviceCapability.FirmwareCalibration))
            throw new NotSupportedException("Diese Firmware bietet keine Zweipunktkalibrierung an.");
        var fields = Client.Query(ServiceProtocol.Calibration, ct);
        bool active = fields.Flag("active");
        string? state = active ? fields.Text("state") : null;
        var status = new UsbDaqCalibrationStatus(active, fields.HexMask("ready"), fields.UInt32("gen"),
            active ? fields.HexMask("edited") : null, active ? fields.HexMask("first") : null, state);
        if (state is not ("PENDING" or "MEASURED" or "REJECTED")) return status;
        return status with
        {
            Channel = checked((int)fields.UInt32("ch")),
            Point = checked((int)fields.UInt32("point")),
            SampleCount = fields.UInt32("n"),
            MeanAdcCode = long.TryParse(fields.Text("mean"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long mean)
                ? mean / 1000.0 : throw new InvalidDataException("Ungültiger mittlerer ADC-Code in der Kalibrierantwort."),
            AdcCodeSpan = fields.UInt32("span")
        };
    }

    public Task SetRouteAsync(string channelId, CancellationToken ct) =>
        Task.FromException(new NotSupportedException("Die Verbindung zur Referenzquelle muss am Prüfling hergestellt werden. USB CDC bietet kein Routing."));

    public Task SetDigitalOutputAsync(string outputId, bool value, CancellationToken ct) =>
        Task.FromException(new NotSupportedException("Der USB-Service bietet keine digitalen Ausgangsbefehle an."));

    public Task<Coefficient> ReadCoefficientAsync(string channelId, CancellationToken ct) =>
        Task.FromException<Coefficient>(new NotSupportedException("USB CDC meldet die aktive Kalibriergeneration, nicht den geladenen Koeffizientensatz."));

    public Task WriteCoefficientsAsync(IReadOnlyDictionary<string, Coefficient> coefficients, bool persistent, CancellationToken ct) =>
        Task.FromException(new NotSupportedException("Die Firmware kann nur intern erfasste Zweipunktentwürfe speichern. Eine Übernahme von Studio-Koeffizienten wird nicht angeboten."));

    private ServiceClient Client => _client ?? throw new InvalidOperationException("DAQ ist getrennt.");

    private async Task<T> RunAsync<T>(Func<T> operation, CancellationToken ct, bool requireConnection = true)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (requireConnection && _client is null)
                throw new InvalidOperationException("DAQ ist getrennt.");
            try
            {
                var result = await Task.Run(operation, ct);
                return result;
            }
            catch (Exception error) when (Status.State == DeviceState.Connecting ||
                error is OperationCanceledException or TimeoutException or InvalidDataException || (error is IOException and not ServiceCommandException))
            {
                string message = error.Message;
                try { Close(); }
                catch (IOException closeError) { message += $" Trennen fehlgeschlagen. {closeError.Message}"; }
                Status = Status with
                {
                    State = DeviceState.Faulted, Identity = null, Capabilities = DeviceCapability.None, Error = message
                };
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Close()
    {
        var client = _client;
        _client = null;
        LastCounters = null;
        LastRtd = null;
        client?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            Close();
            Status = Status with { State = DeviceState.Disconnected, Identity = null, Capabilities = DeviceCapability.None };
        }
        finally
        {
            _gate.Release();
        }
    }
}
