using Daq.Service.Protocol;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Daq;
using DAQ.CalibrationStudio.Domain;
using DAQ.CalibrationStudio.Instruments;
using Fnirsi.SG004A;
using Fnirsi.SG004A.Simulator;
using Owon.DGE.Simulator;

namespace DAQ.CalibrationStudio.Protocol.Tests;

public sealed class AdapterTests
{
    [Fact]
    public async Task ChangedDraftCannotBeStoredAfterOperatorConfirmation()
    {
        var transport = new ScriptedService(
            ("*IDN?", "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 proto=1 cal=1"),
            ("CAL?", "OK active=1 ready=0x3F gen=9 edited=0x01 first=0x00 state=IDLE"));
        await using var device = new UsbDaqDevice(_ => transport);
        var ct = CancellationToken.None;
        await device.ConnectAsync("synthetic", ct);
        var expected = new UsbDaqCalibrationStatus(true, 63, 8, 1, 0, "IDLE");
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StoreCalibrationAsync(ct, expected));
        Assert.Equal(0, transport.Remaining);
    }

    [Fact]
    public async Task FnirsiVerifiedFirmwareChangesModeBeforeEnablingAndDisablesOnDisconnect()
    {
        var transport = new SimulatedByteTransport { FirmwareRaw = 0x0030, OutputModeRaw = 0x0202 };
        await using var device = new FnirsiDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);

        Assert.True(device.Supports(Quantity.Current, 4));
        Assert.Null((await device.ReadPanelAsync(default)).Output);
        var reading = await device.ApplyAsync(Quantity.Current, 4, true, default);
        Assert.Equal(0x0101, transport.OutputModeRaw);
        Assert.Equal(4000f, transport.OutputSetpoint);
        Assert.Equal(4, reading.Confirmed);
        Assert.Equal(OutputState.On, reading.Output);
        Assert.Null(reading.IndependentReference);
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.SetOutputModeAsync(Quantity.Voltage, default));

        await device.DisconnectAsync(default);
        Assert.Equal(0x0101, transport.OutputSwitchRaw);
    }

    [Fact]
    public async Task FnirsiDoesNotConfuseReadbackAndReference()
    {
        var transport = new SimulatedByteTransport { OutputModeRaw = 0x0100, MeasuredInput = 19.98f };
        await using var device = new FnirsiDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);
        Assert.True(device.Status.Has(DeviceCapability.SetpointOnly));
        Assert.False(device.Status.Has(DeviceCapability.AnalogSource));
        var initial = await device.ReadAsync(default);
        Assert.Null(initial.Requested);
        Assert.Equal(0, initial.Confirmed);
        Assert.Null(initial.IndependentReference);
        Assert.Equal(OutputState.Unknown, initial.Output);
        await Assert.ThrowsAsync<NotSupportedException>(() => device.ApplyAsync(Quantity.Current, 20, true, default));

        var programmed = await device.WriteSetpointAsync(Quantity.Current, 20, default);
        Assert.Equal(20, programmed.Requested);
        Assert.Equal(20, programmed.Confirmed);
        Assert.Null(programmed.IndependentReference);
        Assert.Equal(OutputState.Unknown, programmed.Output);
        Assert.Equal(OutputState.Unknown, await device.DisableAsync(default));
        Assert.Single(transport.Requests, frame => frame[1] == SgProtocol.WriteFloat);
        Assert.DoesNotContain(transport.Requests, frame => frame[1] == SgProtocol.WriteWord);
    }

    [Fact]
    public async Task FnirsiPanelReadsInputDuringAnUnsupportedOutputMode()
    {
        var transport = new SimulatedByteTransport
        {
            OutputModeRaw = 0x0101,
            InputModeRaw = 0x0200,
            MeasuredInput = 1.125f
        };
        await using var device = new FnirsiDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);

        var panel = await device.ReadPanelAsync(default);

        Assert.Equal(new FnirsiInputReading(0x0200, 1.125f), panel.Input);
        Assert.Equal(0x0101, panel.OutputModeRaw);
        Assert.Equal(0x0101, panel.OutputSwitchRaw);
        Assert.Null(panel.Output);
        Assert.Equal(0f, panel.RawOutputValue);
        Assert.All(transport.Requests, frame => Assert.True(frame[1] is SgProtocol.ReadWord or SgProtocol.ReadFloat));

        // The reply for 40004 has already been queued as the input mode changes.
        transport.AfterResponseQueued = request =>
        {
            if (transport.Requests[request - 1][1] == SgProtocol.ReadFloat)
                transport.InputModeRaw = 0x0100;
        };
        var changed = await device.ReadPanelAsync(default);
        Assert.Equal(new FnirsiInputReading(0x0100, null), changed.Input);
        Assert.True(device.Status.Connected);
    }

    [Fact]
    public async Task OwonConfiguresWhileOffAndReadsBackSweepAndShutdown()
    {
        var transport = new OwonSimulatorTransport("DGE2070");
        await using var device = new OwonDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);
        Assert.Equal("DGE2070", device.Status.Identity!.Model);
        Assert.False(device.Status.Has(DeviceCapability.Quadrature));
        Assert.All(transport.Commands, command => Assert.EndsWith("?", command, StringComparison.Ordinal));

        var configure = new WaveformSettings(1, SignalShape.Square, 5000, 2.2, 0.7, 90, 50, null, true);
        var actual = await device.ApplyWaveformAsync(configure, default);
        Assert.Equal(configure, actual);
        var commands = transport.Commands.ToList();
        Assert.True(commands.FindIndex(command => command == "OUTPut1:STATe OFF") < commands.FindIndex(command => command == "OUTPut1:STATe ON"));
        Assert.True(commands.FindIndex(command => command == "SOURce1:FREQuency:FIXed?") < commands.FindIndex(command => command == "OUTPut1:STATe ON"));

        var requestedSweep = new SweepSettings(1, 2000, 7000, 5, true);
        await device.SetSweepAsync(requestedSweep, true, default);
        Assert.Equal(new SweepReading(requestedSweep, true), await device.ReadSweepAsync(1, default));
        await device.SetSweepAsync(requestedSweep, false, default);
        Assert.False((await device.ReadSweepAsync(1, default)).Active);
        Assert.Equal(OutputState.Off, await device.DisableAsync(default));
    }

    [Fact]
    public async Task DaqKeepsFirmwareCorrectedMeasurementsAndCountersDistinct()
    {
        var transport = new ScriptedService(
            ("*IDN?", "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 build=test proto=1 readings=1 control=1"),
            ("MEAS:ANALOG?", "OK valid=1 flags=0x00000001 cal_gen=5 values=5.0000,-0.0120,10.0000,12.0000,4.0000,0.0000 codes=3000000,-7200,6000000,3600000,1200000,0"),
            ("MEAS:RTD?", "OK state=ACTIVE valid=0x7 ohm=1097.300,1124.900,1082.100,nan temp=25.000,32.100,21.100,nan timeouts=0"),
            ("MEAS:IO?", "OK di=0x81 di_valid=1 counters=1 enc=0xFFFFCF88 hsc4=100 hsc5=4294967296 hsc6=48210 overcapture=0 received=16001 produced=16000"));
        await using var device = new UsbDaqDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);
        Assert.True(device.Status.Has(DeviceCapability.Measurements));
        Assert.True(device.Status.Has(DeviceCapability.AcquisitionControl));
        Assert.False(device.Status.Has(DeviceCapability.Coefficients));
        var frame = await device.ReadFrameAsync(default);
        Assert.False(frame.DeviceTimed);
        var channels = frame.Samples.ToDictionary(sample => sample.ChannelId);
        Assert.Equal(3_600_000, channels["AI-I1"].Raw);
        Assert.Null(channels["AI-I1"].Uncorrected);
        Assert.Equal(12, channels["AI-I1"].Corrected);
        Assert.Equal(1, channels["DI8"].Corrected);
        Assert.Null(channels["RTD4"].Corrected);
        Assert.Null(channels["ENC1"].Corrected);
        Assert.Equal(4_294_967_296UL, device.LastCounters!.Hsc5);
        Assert.Null(channels["HSC5"].Raw);
        Assert.Equal(4294967296m, channels["HSC5"].Counter);
        Assert.Null(channels["HSC5"].Corrected);
        Assert.Equal("HSC5", ChannelCatalog.Get("HSC5").Id);
        Assert.Equal(0, transport.Remaining);
    }

    [Fact]
    public async Task DaqReadsCalibrationStatusWhenAdvertised()
    {
        var transport = new ScriptedService(
            ("*IDN?", "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 proto=1 control=1 cal=1"),
            ("SYS:STATE?", "OK state=STOPPED blocked=0x0000 cal_gen=8"),
            ("SYS:FAULT?", "OK faults=0x0000 warning=0"),
            ("MON?", "OK mon_valid=0 cpu_valid=0 board_valid=0"),
            ("CAL?", "OK active=1 ready=0x05 gen=8 edited=0x04 first=0x01 state=IDLE"));
        await using var device = new UsbDaqDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);
        var diagnostics = await device.ReadDiagnosticsAsync(default);
        Assert.Equal(new UsbDaqCalibrationStatus(true, 5, 8, 4, 1, "IDLE"), diagnostics.Calibration);
        Assert.Equal(0, transport.Remaining);
    }

    [Fact]
    public async Task DaqCapturesBothPointsAndVerifiesNewGeneration()
    {
        const string idle = "OK active=1 ready=0x3F gen=8 edited=0x00 first=0x00 state=IDLE";
        const string first = "OK active=1 ready=0x3F gen=8 edited=0x00 first=0x10 state=MEASURED ch=5 point=1 n=256 mean=-1234 span=8";
        const string second = "OK active=1 ready=0x3F gen=8 edited=0x10 first=0x00 state=MEASURED ch=5 point=2 n=256 mean=250000 span=7";
        var transport = new ScriptedService(
            ("*IDN?", "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 proto=1 cal=1"),
            ("CAL?", "OK active=0 ready=0x3F gen=8"),
            ("CAL:BEGIN", "OK"),
            ("CAL?", idle),
            ("CAL?", idle),
            ("CAL:POINT 5 1 4125", "OK"),
            ("CAL?", "OK active=1 ready=0x3F gen=8 edited=0x00 first=0x00 state=PENDING ch=5 point=1 n=0 mean=0 span=0"),
            ("CAL?", first),
            ("CAL?", first),
            ("CAL:POINT 5 2 18125", "OK"),
            ("CAL?", second),
            ("CAL?", second),
            ("CAL:STORE", "OK"),
            ("CAL?", "OK active=0 ready=0x3F gen=9"));
        await using var device = new UsbDaqDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);

        Assert.True((await device.BeginCalibrationAsync(default)).Active);
        var pointOne = await device.CaptureCalibrationPointAsync("AI-I2", 1, 4.125m, default);
        Assert.Equal(-1.234, pointOne.MeanAdcCode);
        Assert.Equal(256u, pointOne.SampleCount);
        Assert.True((await device.CaptureCalibrationPointAsync("AI-I2", 2, 18.125m, default)).CanStore);
        var persisted = await device.StoreCalibrationAsync(default);
        Assert.Equal(9u, persisted.Generation);
        Assert.False(persisted.Active);
        Assert.Equal(0, transport.Remaining);
    }

    [Fact]
    public async Task DaqBlocksIncompleteStoreAndCanAbortDraft()
    {
        const string incomplete = "OK active=1 ready=0x01 gen=0 edited=0x01 first=0x02 state=IDLE";
        var transport = new ScriptedService(
            ("*IDN?", "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 proto=1 cal=1"),
            ("CAL?", incomplete),
            ("CAL?", incomplete),
            ("CAL:ABORT", "OK"),
            ("CAL?", "OK active=0 ready=0x00 gen=0"));
        await using var device = new UsbDaqDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            device.CaptureCalibrationPointAsync("AI-V1", 1, 0.0001m, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StoreCalibrationAsync(default));
        Assert.False((await device.AbortCalibrationAsync(default)).Active);
        Assert.Equal(0, transport.Remaining);
    }

    [Fact]
    public async Task DaqReadsBackRtdAndCounterState()
    {
        var transport = new ScriptedService(
            ("*IDN?", "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 proto=1 control=1 readings=1"),
            ("START_RTD", "OK"),
            ("MEAS:RTD?", "OK state=ACTIVE valid=0x1 temp=25.000,nan,nan,nan"),
            ("START_COUNTERS", "OK"),
            ("MEAS:IO?", "OK di=0x00 di_valid=0 counters=1 enc=0x00000000 hsc4=0 hsc5=0 hsc6=0 overcapture=0 received=0 produced=0"),
            ("STOP_RTD", "OK"),
            ("MEAS:RTD?", "OK state=OFF valid=0x0 temp=nan,nan,nan,nan"),
            ("SYS:FAULT:CLEAR", "OK"),
            ("SYS:FAULT?", "OK faults=0x0 warning=0"));
        await using var device = new UsbDaqDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);
        Assert.Equal(25, (await device.SetRtdAsync(true, default)).Temperatures[0]);
        await device.StartCountersAsync(default);
        Assert.True(device.LastCounters?.Initialized);
        Assert.Equal("OFF", (await device.SetRtdAsync(false, default)).State);
        await device.AcknowledgeFaultAsync(default);
        Assert.Equal(0, transport.Remaining);
    }

    [Fact]
    public async Task DaqWritesVolatileConfigurationAndVerifiesEepromCopy()
    {
        const string original = "OK gen=6 stored=1 writable=1 di=2,2,2,2,2,2,2,2 rtd=1000,1000,1000,1000 saved_di=2,2,2,2,2,2,2,2 saved_rtd=1000,1000,1000,1000";
        const string active = "OK gen=6 stored=1 writable=1 di=20,2,2,2,2,2,2,2 rtd=100,1000,1000,1000 saved_di=2,2,2,2,2,2,2,2 saved_rtd=1000,1000,1000,1000";
        const string saved = "OK gen=7 stored=1 writable=1 di=20,2,2,2,2,2,2,2 rtd=100,1000,1000,1000 saved_di=20,2,2,2,2,2,2,2 saved_rtd=100,1000,1000,1000";
        var transport = new ScriptedService(
            ("*IDN?", "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 proto=1 cfg=1"),
            ("CFG?", original),
            ("CFG:SET 20,2,2,2,2,2,2,2 100,1000,1000,1000", "OK"),
            ("CFG?", active),
            ("CFG?", active),
            ("CFG:STORE", "OK"),
            ("CFG?", saved));
        await using var device = new UsbDaqDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);

        var settings = await device.ApplyConfigurationAsync([20, 2, 2, 2, 2, 2, 2, 2], [100, 1000, 1000, 1000], default);
        Assert.Equal(20, settings.DebounceMs[0]);
        Assert.Equal(2, settings.SavedDebounceMs[0]);
        settings = await device.StoreConfigurationAsync(default);
        Assert.Equal(7u, settings.Generation);
        Assert.Equal(20, settings.SavedDebounceMs[0]);
        Assert.Equal(100, settings.SavedRtdOhms[0]);
        Assert.Equal(0, transport.Remaining);
    }

    [Fact]
    public async Task DaqDoesNotReuseMalformedSession()
    {
        var transport = new ScriptedService(
            ("*IDN?", "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 build=test proto=1 readings=1"),
            ("MEAS:ANALOG?", "OK valid=1 flags=0x1 values=1,2,3,4,5,6 codes=0,1,2,3,4,8388608"));
        await using var device = new UsbDaqDevice(_ => transport);
        await device.ConnectAsync("synthetic", default);
        await Assert.ThrowsAsync<InvalidDataException>(() => device.ReadFrameAsync(default));
        Assert.Equal(DeviceState.Faulted, device.Status.State);
        Assert.True(transport.Disposed);
    }

    private sealed class ScriptedService(params (string Command, string Reply)[] exchanges) : ILineTransport
    {
        private readonly Queue<(string Command, string Reply)> _exchanges = new(exchanges);
        private string? _pending;
        public bool Disposed { get; private set; }
        public int Remaining => _exchanges.Count;

        public void WriteLine(string line, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Null(_pending);
            var (command, reply) = _exchanges.Dequeue();
            Assert.Equal(command, line);
            _pending = reply;
        }

        public string ReadLine(TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.NotNull(_pending);
            var reply = _pending;
            _pending = null;
            return reply;
        }

        public void Dispose() => Disposed = true;
    }
}
