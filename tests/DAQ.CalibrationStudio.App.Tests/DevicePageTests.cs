using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using DAQ.CalibrationStudio.App;
using DAQ.CalibrationStudio.App.Controls;
using DAQ.CalibrationStudio.App.Services;
using DAQ.CalibrationStudio.App.ViewModels;
using DAQ.CalibrationStudio.Application;
using DAQ.CalibrationStudio.Domain;
using DAQ.CalibrationStudio.Instruments;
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
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", path]));
        var shell = services.GetRequiredService<ShellViewModel>();
        var page = services.GetRequiredService<DevicesViewModel>();
        await shell.InitializeAsync(startTimer: false);
        try
        {
            page.Open(DeviceKind.PeakTech);
            var first = await NextFrameAsync();
            var next = await NextFrameAsync();
            Assert.Equal(2, first.Length);
            Assert.Equal(2, next.Length);
            Assert.NotSame(first, next);
            Assert.Contains(page.Scope.Metrics, row => row.Label == "Phase A → B");
        }
        finally { await shell.StopAsync(); }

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
    public async Task DeviceCommandsUseTheSameSimulatedBench()
    {
        var path = Path.Combine(Path.GetTempPath(), "daq-device-test-" + Guid.NewGuid().ToString("N"));
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", path]));
        var shell = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<StudioSession>();
        var page = services.GetRequiredService<DevicesViewModel>();
        await shell.InitializeAsync(startTimer: false);
        try
        {
            session.Simulator.Speed = 10;
            page.Open(DeviceKind.Daq);
            await page.DiscoverCommand.ExecuteAsync(null);
            Assert.Equal(["Simulation"], page.Endpoints);
            page.Daq.SelectedChannel = page.Daq.Channels.Single(row => row.Id == "AI-V2");
            page.Daq.Input = 6;
            Assert.True(page.Daq.ApplyInputCommand.CanExecute(null));
            await page.Daq.ApplyInputCommand.ExecuteAsync(null);
            await page.Daq.Outputs[0].ToggleCommand.ExecuteAsync(null);
            var afterInput = await session.Devices.Active.Daq.ReadFrameAsync(default);
            Assert.InRange(afterInput.Samples.Single(item => item.ChannelId == "AI-V2").Corrected!.Value, 5.9, 6.1);
            Assert.Equal(1, afterInput.Samples.Single(item => item.ChannelId == "DI1").Corrected);

            page.Open(DeviceKind.Fnirsi);
            page.Fnirsi.Mode = "Strom";
            await page.Fnirsi.QuickPointCommand.ExecuteAsync(12m);
            var programmed = await session.Devices.Active.Source.ReadAsync(default);
            Assert.Equal(Quantity.Current, programmed.Quantity);
            Assert.Equal(12, programmed.Confirmed);
            Assert.Equal(OutputState.Off, programmed.Output);
            Assert.Null(programmed.IndependentReference);
            await page.Fnirsi.ToggleOutputCommand.ExecuteAsync(null);
            Assert.Equal(OutputState.On, (await session.Devices.Active.Source.ReadAsync(default)).Output);
            page.Fnirsi.AutoDwell = 0.1m;
            await page.Fnirsi.AutoCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(OutputState.Off, (await session.Devices.Active.Source.ReadAsync(default)).Output);
            Assert.Equal("AI-I1", session.Simulator.Daq.SelectedRoute);

            page.Open(DeviceKind.Owon);
            var channel = page.Owon.Channels[0];
            channel.Frequency = 1000;
            channel.Amplitude = 2;
            await channel.ApplyCommand.ExecuteAsync(null);
            Assert.False((await session.Devices.Active.Generator.ReadWaveformAsync(1, default)).Enabled);
            await channel.ToggleOutputCommand.ExecuteAsync(null);
            Assert.True((await session.Devices.Active.Generator.ReadWaveformAsync(1, default)).Enabled);

            page.Open(DeviceKind.PeakTech);
            await page.Scope.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(2, page.Scope.Chart.Length);
            Assert.Contains(page.Scope.Chart[0].Y, voltage => Math.Abs(voltage) > 0.5);
            Assert.True(page.Scope.ExportCommand.CanExecute(null));

            page.Open(DeviceKind.Owon);
            page.Owon.SweepStart = 1000;
            page.Owon.SweepStop = 3000;
            await page.Owon.SweepCommand.ExecuteAsync(null);
            Assert.True((await session.Devices.Active.Generator.ReadSweepAsync(1, default)).Active);
            await page.Owon.StopSweepCommand.ExecuteAsync(null);
            Assert.False((await session.Devices.Active.Generator.ReadSweepAsync(1, default)).Active);
            await page.Owon.EncoderCommand.ExecuteAsync(null);
            Assert.Equal(2, page.Owon.EncoderChart.Length);
            Assert.False(page.Owon.CanWaveform);
            Assert.False(page.Owon.CanSweep);
            await page.Owon.EncoderCommand.ExecuteAsync(null);
            Assert.All(new[] { 1, 2 }, index => Assert.False(session.Simulator.Generator.Current(index).Enabled));
        }
        finally { await shell.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task SimulationCanSelectOnlyTheRealScopeAndKeepCaptureSourcesSeparate()
    {
        var path = Path.Combine(Path.GetTempPath(), "daq-scope-mode-test-" + Guid.NewGuid().ToString("N"));
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", path]));
        var shell = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<StudioSession>();
        var page = services.GetRequiredService<DevicesViewModel>();
        await shell.InitializeAsync(startTimer: false);
        try
        {
            page.Open(DeviceKind.PeakTech);
            await page.Scope.RefreshCommand.ExecuteAsync(null);
            var pureSimulation = session.Devices.Active;
            Assert.NotEmpty(page.Scope.Chart);
            Assert.True(page.Scope.ExportCommand.CanExecute(null));
            Assert.True(page.CanChooseScopeMode);

            await page.ToggleScopeModeCommand.ExecuteAsync(null);
            shell.Refresh();
            var mixed = session.Devices.Active;
            Assert.True(mixed.Simulated);
            Assert.False(mixed.ScopeIsSimulated);
            Assert.IsType<PeakTechDevice>(mixed.Scope);
            Assert.False(mixed.Scope.Status.Connected);
            foreach (var kind in new[] { DeviceKind.Daq, DeviceKind.Fnirsi, DeviceKind.Owon })
            {
                Assert.Same(pureSimulation[kind], mixed[kind]);
                Assert.True(mixed[kind].Status.Connected);
                Assert.True(mixed.IsDeviceSimulated(kind));
            }
            Assert.Empty(page.Endpoints);
            Assert.Empty(page.Endpoint);
            Assert.Empty(page.Scope.Chart);
            Assert.False(page.Scope.ExportCommand.CanExecute(null));
            Assert.False(page.ConnectCommand.CanExecute(null));
            Assert.Contains("Reales Oszilloskop", page.Scope.ScopeNotice);
            Assert.Contains("Oszilloskop über USB", shell.ModeLabel);

            page.Open(DeviceKind.Fnirsi);
            Assert.False(page.CanChooseScopeMode);
            Assert.True(page.Fnirsi.ToggleOutputCommand.CanExecute(null));
            page.Open(DeviceKind.PeakTech);
            await page.ToggleScopeModeCommand.ExecuteAsync(null);
            Assert.Same(pureSimulation, session.Devices.Active);
            Assert.Equal("Simulation", page.Endpoint);
            Assert.True(pureSimulation.Scope.Status.Connected);
            await page.Scope.RefreshCommand.ExecuteAsync(null);
            Assert.NotEmpty(page.Scope.Chart);
            Assert.True(page.Scope.ExportCommand.CanExecute(null));
        }
        finally { await shell.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task HardwareStartupRequiresExplicitConnectionAndDisablesOutputCommands()
    {
        var path = Path.Combine(Path.GetTempPath(), "daq-device-test-" + Guid.NewGuid().ToString("N"));
        await using var services = App.CreateServices(new StudioPaths(["--data-dir", path, "--hardware"]));
        var shell = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<StudioSession>();
        var page = services.GetRequiredService<DevicesViewModel>();
        await shell.InitializeAsync(startTimer: false);
        try
        {
            Assert.False(session.Devices.Active.Simulated);
            Assert.All(session.Devices.Active.Sessions, device => Assert.Equal(DeviceState.Disconnected, device.Status.State));
            page.Open(DeviceKind.Fnirsi);
            Assert.False(page.Fnirsi.ToggleOutputCommand.CanExecute(null));
            Assert.False(page.Fnirsi.ApplyCommand.CanExecute(null));
            page.Open(DeviceKind.Owon);
            Assert.False(page.Owon.Channels[0].ToggleOutputCommand.CanExecute(null));
            Assert.False(page.Owon.SweepCommand.CanExecute(null));
            Assert.False(page.Owon.EncoderCommand.CanExecute(null));
            Assert.False(page.ConnectCommand.CanExecute(null));
        }
        finally { await shell.StopAsync(); }
    }
}
