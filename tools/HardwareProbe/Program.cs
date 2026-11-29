using System.IO.Ports;
using System.Text;
using DAQ.CalibrationStudio.Daq;
using DAQ.CalibrationStudio.Instruments;
using Fnirsi.SG004A;
using Owon.DGE;

Console.OutputEncoding = Encoding.UTF8;
var reportPath = Path.Combine(AppContext.BaseDirectory, "hardware-probe.log");
using var report = new StreamWriter(reportPath, false, new UTF8Encoding(false)) { AutoFlush = true };
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
var ct = deadline.Token;

void Print(string line)
{
    Console.WriteLine(line);
    report.WriteLine(line);
}

async Task CheckAsync(string name, Func<Task> probe)
{
    Print($"\n{name}");
    try { await probe(); }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { Print("Zeitlimit des Hardwaretests erreicht."); }
    catch (Exception ex) { Print($"{ex.GetType().Name}: {ex.Message}"); }
}

string? PortArgument(string option)
{
    int index = Array.IndexOf(args, option);
    if (index < 0)
        return null;
    if (index + 1 >= args.Length || !SerialPort.GetPortNames().Contains(args[index + 1], StringComparer.OrdinalIgnoreCase))
        throw new ArgumentException($"{option} muss einen vorhandenen COM-Port nennen.");
    return args[index + 1];
}

Print($"DAQ Calibration Studio · Hardwaretest · {DateTimeOffset.Now:O}");
Print("Der Test liest Geräteinformationen und Messwerte. Ausgangseinstellungen und DAQ-Erfassung werden nicht verändert.");

var ports = SerialPort.GetPortNames();
var daqPort = PortArgument("--daq");
var fnirsiPort = PortArgument("--fnirsi") ?? (ports.Length == 1 && daqPort is null && ports[0] == "COM3" ? ports[0] : null);
Print($"COM-Ports: {string.Join(", ", ports)}");

await CheckAsync("FNIRSI SG-004A", async () =>
{
    if (fnirsiPort is null)
    {
        Print("Port mit --fnirsi COMx angeben.");
        return;
    }

    await using var client = new FnirsiClient(new SerialByteTransport(fnirsiPort));
    await client.ConnectAsync(ct);
    var info = await client.GetDeviceInfoAsync(ct);
    var status = await client.GetStatusAsync(ct);
    var input = await client.GetInputReadingAsync(ct);
    Print($"{fnirsiPort} · Firmware 40001=0x{info.FirmwareRegisterRaw:X4} · IN 40002=0x{input.ModeRaw:X4} · IN 40004={input.Value:R}");
    Print($"OUT 40003=0x{status.OutputModeRaw:X4} · OUT 40008=0x{status.OutputSwitchRaw:X4}");
    Print($"OUT 40006={await client.GetOutputSetpointAsync(ct):R} (Registerwert)");
});

await CheckAsync("OWON DGE", async () =>
{
    var resources = await VisaUsbTmcTransport.DiscoverAsync(ct);
    Print($"VISA-Ressourcen: {string.Join(", ", resources)}");
    foreach (var resource in resources.Where(name =>
                 name.Contains("::0x5345::0x1235::", StringComparison.OrdinalIgnoreCase)))
    {
        await using var visa = new VisaUsbTmcTransport(resource);
        await visa.OpenAsync(ct);
        var identity = await visa.QueryAsync("*IDN?", ct);
        Print($"*IDN? = {identity}");
        var parts = identity.Split(',');
        if (parts.Length < 2 || !parts[0].Trim().Equals("OWON", StringComparison.OrdinalIgnoreCase))
            continue;
        var channelCount = parts[1].Trim().StartsWith("DGE10", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
        for (int channel = 1; channel <= channelCount; channel++)
        {
            string[] queries =
            [
                $"OUTPut{channel}:STATe?", $"OUTPut{channel}:IMPedance?",
                $"SOURce{channel}:FUNCtion:SHAPe?", $"SOURce{channel}:FREQuency:FIXed?",
                $"SOURce{channel}:VOLTage:LEVel:IMMediate:AMPLitude?", $"SOURce{channel}:VOLTage:LEVel:IMMediate:OFFSet?",
                $"SOURce{channel}:PHASe:ADJust?", $"SOURce{channel}:SWEep:STATe?",
                $"SOURce{channel}:BURSt:STATe?", $"SOURce{channel}:MODE:STATe?",
                $"SOURce{channel}:AM:STATe?", $"SOURce{channel}:FM:STATe?", $"SOURce{channel}:PM:STATe?",
                $"SOURce{channel}:FSK:STATe?", $"SOUR{channel}:MODE:STAT?", $"SOURce{channel}:MODE?"
            ];
            foreach (var query in queries)
            {
                try { Print($"{query} = [{await visa.QueryAsync(query, ct)}]"); }
                catch (IOException ex) { Print($"{query}: {ex.Message}"); break; }
            }
        }
    }
});

await CheckAsync("PeakTech P 1400", async () =>
{
    await using var scope = new PeakTechDevice();
    var scopes = await scope.DiscoverAsync(ct);
    Print($"USB-Seriennummern: {string.Join(", ", scopes)}");
    if (scopes.Count != 1)
        return;
    await scope.ConnectAsync(scopes[0], ct);
    Print($"Kennung: {scope.Status.Identity}");
    var settings = await scope.ReadScopeAsync(ct);
    Print($"Einstellungen: {settings}");
    Print($"Erfassung: {(settings.Running is true ? "RUN" : settings.Running is false ? "STOP" : "unbekannt")}");
    var capture = await scope.CaptureAsync(ct);
    foreach (var trace in capture.Traces)
        Print($"CH{trace.Channel}: {trace.Seconds.Length} Punkte · {trace.Volts.Min():G6} bis {trace.Volts.Max():G6} V (Mittellinie)");
});

await CheckAsync("STM32H7-DAQ", async () =>
{
    if (daqPort is null)
    {
        Print("DAQ-Port mit --daq COMx angeben.");
        return;
    }
    await using var daq = new UsbDaqDevice();
    await daq.ConnectAsync(daqPort, ct);
    Print($"Kennung: {daq.Status.Identity}");
    Print($"Diagnose: {await daq.ReadDiagnosticsAsync(ct)}");
});

Print($"\nProtokoll: {reportPath}");
