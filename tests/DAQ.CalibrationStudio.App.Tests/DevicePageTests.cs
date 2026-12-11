using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using DAQ.CalibrationStudio.App;
using DAQ.CalibrationStudio.App.Controls;
using DAQ.CalibrationStudio.App.Services;
using DAQ.CalibrationStudio.App.ViewModels;
using DAQ.CalibrationStudio.App.Views;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Instruments;
using DAQ.CalibrationStudio.Daq;
using Daq.Service.Protocol;
using DAQ.CalibrationStudio.Simulation;
using Microsoft.Extensions.DependencyInjection;
using ScottPlot.Avalonia;
using ScottPlot.Plottables;
using Xunit;

namespace DAQ.CalibrationStudio.App.Tests;

public sealed class DevicePageTests
{
    [AvaloniaFact]
    public async Task ScopeReadsAnotherFrameOnTheNextTickAfterACompletedCapture()
    {
        var path = Path.Combine(Path.GetTempPath(), "daq-device-test-" + Guid.NewGuid().ToString("N"));
        var bench = new SimulatedDesk();
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", path]), () => bench.Equipment);
        var page = services.GetRequiredService<DevicesViewModel>();
        var device = bench.Equipment.Scope;
        await device.ConnectAsync(Assert.Single(await device.DiscoverAsync(default)), default);
        page.Open(DeviceKind.PeakTech);

        var first = await NextFrameAsync();
        var next = await NextFrameAsync();

        Assert.Equal(2, first.Length);
        Assert.Equal(2, next.Length);
        Assert.NotSame(first, next);
        Assert.Equal(8, page.Scope.Metrics.Length);

        async Task<ChartSeries[]> NextFrameAsync()
        {
            var frame = new TaskCompletionSource<ChartSeries[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(DeviceScopeViewModel.Chart))
                    frame.TrySetResult(page.Scope.Chart);
            }
            page.Scope.PropertyChanged += OnChanged;
            try
            {
                page.Tick();
                return await frame.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally { page.Scope.PropertyChanged -= OnChanged; }
        }
    }

    [AvaloniaFact]
    public void ScopeFrameUpdatesRetainPlotObjectsAndReplaceTraceAndEnvelopeValues()
    {
        var first = new ChartSeries("CH1", "V", [0, 0.001, 0.002], [0, 1, 0], 0)
        {
            Minimum = [-1, 0, -1],
            Maximum = [1, 2, 1]
        };
        var chart = new StudioChart { IsScope = true, ShowCursor = true, Series = [first] };
        var window = new Window { Content = chart, Width = 800, Height = 400 };
        try
        {
            window.Show();
            var plot = Assert.Single(chart.GetVisualDescendants().OfType<AvaPlot>()).Plot;
            var line = Assert.Single(plot.PlottableList.OfType<SignalXY>());
            var band = Assert.Single(plot.PlottableList.OfType<Polygon>());
            var cursor = plot.PlottableList.OfType<VerticalLine>().First();

            chart.Series = [first with { Y = [1, 3, 1], Minimum = [0, 2, 0], Maximum = [2, 4, 2] }];

            Assert.Same(line, Assert.Single(plot.PlottableList.OfType<SignalXY>()));
            Assert.Same(band, Assert.Single(plot.PlottableList.OfType<Polygon>()));
            Assert.Same(cursor, plot.PlottableList.OfType<VerticalLine>().First());
            Assert.Equal(3, line.GetAxisLimits().Top);
            Assert.Equal(4, band.GetAxisLimits().Top);
            Assert.Equal(1, first.Y[1]);
            Assert.Equal(2, first.Maximum![1]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HardwareStartupRequiresExplicitConnectionAndDisablesOutputCommands()
    {
        var path = Path.Combine(Path.GetTempPath(), "daq-device-test-" + Guid.NewGuid().ToString("N"));
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", path]));
        var shell = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<StudioSession>();
        var page = services.GetRequiredService<DevicesViewModel>();
        await shell.InitializeAsync(startTimer: false);
        try
        {
            var equipment = session.Devices.Active;
            Assert.False(equipment.Simulated);
            Assert.IsType<PeakTechDevice>(equipment.Scope);
            Assert.IsType<FnirsiDevice>(equipment.Source);
            Assert.IsType<OwonDevice>(equipment.Generator);
            Assert.All(session.Devices.Active.Sessions, device => Assert.Equal(DeviceState.Disconnected, device.Status.State));
            page.Open(DeviceKind.Fnirsi);
            Assert.False(page.Fnirsi.ApplyCommand.CanExecute(null));
            page.Open(DeviceKind.Owon);
            Assert.False(page.Owon.Channels[0].ToggleOutputCommand.CanExecute(null));
            Assert.False(page.Owon.SweepCommand.CanExecute(null));
            Assert.False(page.ConnectCommand.CanExecute(null));
        }
        finally { await shell.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task DaqConfigurationShowsAllInputsAndBindsDeviceValues()
    {
        var path = Path.Combine(Path.GetTempPath(), "daq-device-test-" + Guid.NewGuid().ToString("N"));
        var bench = new SimulatedDesk();
        var daq = new UsbDaqDevice(_ => new ConfigurationTransport());
        var equipment = new Equipment(false, bench.Equipment.Sessions.Where(device => device.Status.Kind != DeviceKind.Daq).Append(daq));
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", path]), () => equipment);
        await daq.ConnectAsync("synthetic", default);
        var page = services.GetRequiredService<DevicesViewModel>();
        page.Open(DeviceKind.Daq);
        var view = new DevicesView { DataContext = page };
        var window = new Window { Content = view, Width = 1200, Height = 1600 };
        try
        {
            window.Show();
            var configuration = page.Daq.Configuration;
            await configuration.ReadCommand.ExecuteAsync(null);
            window.UpdateLayout();

            Assert.True(configuration.IsLoaded);
            var rtd = page.Daq.Channels.Single(row => row.Id == "RTD2");
            Assert.StartsWith("PT1000", rtd.Range);
            Assert.Equal(3900, rtd.Definition.Maximum);
            Assert.Equal(0.8, rtd.Definition.Tolerance);
            Assert.Equal(8, configuration.DigitalInputs.Count);
            Assert.Equal(4, configuration.RtdInputs.Count);
            var input = view.GetVisualDescendants().OfType<NumericUpDown>()
                .Single(control => ReferenceEquals(control.DataContext, configuration.DigitalInputs[0]));
            var sensor = view.GetVisualDescendants().OfType<ComboBox>()
                .Single(control => ReferenceEquals(control.DataContext, configuration.RtdInputs[0]));
            Assert.Equal(20m, input.Value);
            Assert.Equal(100, sensor.SelectedItem);
            Assert.True(configuration.StoreCommand.CanExecute(null));
            sensor.SelectedItem = 1000;
            Assert.Equal(1000, configuration.RtdInputs[0].Value);
            Assert.False(configuration.StoreCommand.CanExecute(null));
        }
        finally { window.Close(); }
    }

    private sealed class ConfigurationTransport : ILineTransport
    {
        private string? command;

        public void WriteLine(string line, CancellationToken cancellationToken) => command = line;

        public string ReadLine(TimeSpan timeout, CancellationToken cancellationToken) => command switch
        {
            "*IDN?" => "OK model=DAQ hw=B serial=LABTEST fw=0.1.0 proto=1 cfg=1",
            "CFG?" => "OK gen=1 stored=1 writable=1 di=20,2,2,2,2,2,2,2 rtd=100,1000,1000,1000 saved_di=20,2,2,2,2,2,2,2 saved_rtd=100,1000,1000,1000",
            _ => throw new InvalidOperationException($"Unexpected test command {command}.")
        };

        public void Dispose() { }
    }

    [AvaloniaFact]
    public async Task SingleDiscoveredEndpointEnablesConnectImmediately()
    {
        var path = Path.Combine(Path.GetTempPath(), "daq-device-test-" + Guid.NewGuid().ToString("N"));
        var bench = new SimulatedDesk();
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", path]), () => bench.Equipment);
        var page = services.GetRequiredService<DevicesViewModel>();
        page.Open(DeviceKind.Fnirsi);
        var view = new DevicesView { DataContext = page };
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            var connect = view.GetVisualDescendants().OfType<Button>().Single(button => ReferenceEquals(button.Command, page.ConnectCommand));
            Assert.False(connect.IsEffectivelyEnabled);

            await page.DiscoverCommand.ExecuteAsync(null);

            Assert.Equal(Assert.Single(page.Endpoints), page.Endpoint);
            Assert.True(page.ConnectCommand.CanExecute(null));
            Assert.True(connect.IsEffectivelyEnabled);
        }
        finally
        {
            window.Close();
        }
    }
}
