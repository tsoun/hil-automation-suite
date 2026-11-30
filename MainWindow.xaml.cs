using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HilAutomationSuite
{
    // The view: dialogs, the plot and table interactions. Everything
    // else lives in MainViewModel.
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _vm = new();

        private readonly DispatcherTimer _timer;

        private readonly ICollectionView _logView;

        // Set when log entries were added since the last tick.
        private bool _logAdded;

        // The output plottable of each run, kept between frames so a
        // long run's samples are not wrapped again on every refresh.
        private readonly ConditionalWeakTable<RunData, ScottPlot.Plottables.SignalXY> _outputPlots = new();

        public MainWindow()
        {
            InitializeComponent();

            DataContext = _vm;

            _logView = CollectionViewSource.GetDefaultView(_vm.LogEntries);

            _logView.Filter = item =>
                item is LogEntry entry &&
                (entry.Level != LogLevel.Debug || _vm.ShowProtocolDetails);

            _vm.LogEntries.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Add)
                    _logAdded = true;
            };

            _vm.PropertyChanged += Vm_PropertyChanged;

            _vm.SimulatorRestored += report =>
            {
                if (!report.Ok)
                {
                    ShowError(
                        "Simulator not restored",
                        "The simulator could not be put back as it was:\n\n" +
                        string.Join("\n", report.Problems) +
                        "\n\nCheck it and fix it by hand (see the log).");
                }
            };

            _vm.StepRowsAppended += () =>
                stepGrid.ScrollIntoView(_vm.StepRows[^1]);

            // Any manual zoom/pan stops "Follow live".
            chart.PreviewMouseDown += (_, _) => _vm.FollowLive = false;
            chart.PreviewMouseWheel += (_, _) => _vm.FollowLive = false;

            ConfigurePlot();

            _timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };

            _timer.Tick += Timer_Tick;
        }

        private void ConfigurePlot()
        {
            chart.Plot.Title("IEC-104 Setpoint vs Simulator Output");

            chart.Plot.XLabel("Time [s]");
            chart.Plot.YLabel("Power [kW]");

            chart.Plot.ShowLegend(ScottPlot.Alignment.UpperLeft);

            chart.Plot.Axes.SetLimits(0, 120, 0, 2500);

            chart.Refresh();
        }

        private void Window_Loaded(
            object sender,
            RoutedEventArgs e)
        {
            // With display scaling the designed size can be larger
            // than the screen, so shrink to fit and center.
            Rect area = SystemParameters.WorkArea;

            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);

            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;

            _timer.Start();
        }

        private void Window_Closing(
            object? sender,
            CancelEventArgs e)
        {
            _timer.Stop();

            _vm.Shutdown();
        }

        private void Vm_PropertyChanged(
            object? sender,
            PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.ShowProtocolDetails))
            {
                _logView.Refresh();

                ScrollLogToEnd();
            }
        }

        // -------------------------------------------------------------
        // Start / Stop
        // -------------------------------------------------------------

        // Set while the plan is being read or shown, so a second click
        // on Start does nothing. (Not IsEnabled: that is bound.)
        private bool _confirming;

        private async void Start_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_confirming)
                return;

            // Events change a shared simulator, so the user sees what will
            // be sent and how it is undone before anything starts.
            if (_vm.ScenarioHasEvents && !await ConfirmSimulatorEventsAsync())
                return;

            if (!_vm.TryStart(out string error))
            {
                MessageBox.Show(
                    this,
                    error,
                    "Invalid settings",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        // False when the user declined or the plan can not run.
        private async Task<bool> ConfirmSimulatorEventsAsync()
        {
            _confirming = true;

            try
            {
                string? shown = null;

                // The baseline is read again after the answer, as late as
                // possible. If the plan changed meanwhile, ask again.
                while (true)
                {
                    SimulatorPlan plan;

                    try
                    {
                        plan = await _vm.PrepareSimulatorPlanAsync();
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or SimulatorUnavailableException)
                    {
                        MessageBox.Show(
                            this,
                            ex.Message,
                            "Simulator events",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);

                        return false;
                    }

                    string text = plan.ToText();

                    if (!plan.CanRun)
                    {
                        MessageBox.Show(
                            this,
                            text,
                            "Simulator events can not run",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);

                        return false;
                    }

                    if (text == shown)
                    {
                        _vm.ConfirmSimulatorPlan();

                        return true;
                    }

                    MessageBoxResult answer = MessageBox.Show(
                        this,
                        text + "\nSend these to the simulator and start the run?",
                        "Confirm simulator events",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning,
                        MessageBoxResult.No);

                    if (answer != MessageBoxResult.Yes)
                        return false;

                    shown = text;
                }
            }
            finally
            {
                _confirming = false;
            }
        }

        private void Stop_Click(
            object sender,
            RoutedEventArgs e)
        {
            _vm.Stop();
        }

        // -------------------------------------------------------------
        // Recording
        // -------------------------------------------------------------

        private void BrowseFolder_Click(
            object sender,
            RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Folder for the recorded runs",
                InitialDirectory = _vm.Settings.AutoSaveFolder
            };

            if (dialog.ShowDialog(this) == true)
                _vm.Settings.AutoSaveFolder = dialog.FolderName;
        }

        private void OpenFolder_Click(
            object sender,
            RoutedEventArgs e)
        {
            try
            {
                string folder = _vm.Settings.AutoSaveFolder.Trim();

                Directory.CreateDirectory(folder);

                Process.Start(new ProcessStartInfo
                {
                    FileName = folder,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ShowError("Could not open folder", ex.Message);
            }
        }

        // -------------------------------------------------------------
        // Runs
        // -------------------------------------------------------------

        private async void OpenCsv_Click(
            object sender,
            RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Open runs to compare",
                Filter = "CSV files (*.csv)|*.csv",
                InitialDirectory = CsvFolder(),
                Multiselect = true
            };

            if (dialog.ShowDialog(this) != true)
                return;

            var errors = new List<string>();

            openCsvButton.IsEnabled = false;
            Cursor = System.Windows.Input.Cursors.Wait;

            try
            {
                foreach (string path in dialog.FileNames)
                {
                    try
                    {
                        // Long runs have close to a million rows.
                        RunData run = await Task.Run(() => RunCsv.Load(path));

                        RunEntry entry = _vm.AddLoadedRun(run);

                        Log.Info(
                            $"Loaded {Path.GetFileName(path)}: " +
                            $"{run.OutputTime.Count:N0} samples, " +
                            $"{entry.Steps.Count} steps.");
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
                    }
                }
            }
            finally
            {
                Cursor = null;
                openCsvButton.IsEnabled = true;
            }

            if (errors.Count > 0)
                ShowError("Could not open CSV", string.Join("\n", errors));

            // While running, the loaded runs are a reference for the
            // live one, so keep following it.
            if (!_vm.IsRunning)
            {
                _vm.FollowLive = false;

                UpdatePlot();

                chart.Plot.Axes.AutoScale();
                chart.Refresh();
            }

            bottomTabs.SelectedItem = runsTab;
        }

        private void RemoveRun_Click(
            object sender,
            RoutedEventArgs e)
        {
            _vm.RemoveRuns(runGrid.SelectedItems.Cast<RunEntry>().ToList());
        }

        private void RunGrid_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            var selected = runGrid.SelectedItems.Cast<RunEntry>().ToList();

            removeRunButton.IsEnabled = selected.Any(entry => !entry.IsLive);

            if (selected.Count > 0)
                _vm.AnalyzedRun = selected[0];
        }

        private void ExportRuns_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_vm.Runs.Count == 0)
            {
                ShowInfo(
                    "Export runs",
                    "There are no runs yet. Press Start or open a CSV first.");

                return;
            }

            SaveCsvFile(
                "Export run summary",
                $"Runs_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                writer => ReportCsv.WriteRunSummaries(
                    writer,
                    _vm.Runs,
                    _vm.Settings.ToleranceKw));
        }

        // -------------------------------------------------------------
        // Step response
        // -------------------------------------------------------------

        // Zooms the plot to the selected step.
        private void StepGrid_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            if (stepGrid.SelectedItem is not StepRow row ||
                _vm.AnalyzedRun is not RunEntry entry)
            {
                return;
            }

            StepResult step = row.Step;

            _vm.FollowLive = false;

            entry.IsVisible = true;

            UpdatePlot();

            // Some context before and after the step.
            double margin = Math.Max(2, step.Duration * 0.1);

            ZoomTo(
                entry.Run,
                step.Time - margin,
                step.Time + step.Duration + margin);

            chart.Refresh();
        }

        private void Definitions_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowInfo("Step response definitions", StepAnalysis.Definitions);
        }

        private void ExportSteps_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_vm.AnalyzedRun is not RunEntry entry || entry.Steps.Count == 0)
            {
                ShowInfo(
                    "Export steps",
                    "The selected run has no steps to export.");

                return;
            }

            SaveCsvFile(
                "Export step response",
                $"{entry.FileStem}_steps.csv",
                writer => ReportCsv.WriteSteps(
                    writer,
                    entry.Steps,
                    _vm.Settings.ToleranceKw));
        }

        // -------------------------------------------------------------
        // Event log
        // -------------------------------------------------------------

        private void ClearLog_Click(
            object sender,
            RoutedEventArgs e)
        {
            _vm.ClearLog();
        }

        private void ScrollLogToEnd()
        {
            if (logGrid.Items.Count > 0)
                logGrid.ScrollIntoView(logGrid.Items[logGrid.Items.Count - 1]);
        }

        // -------------------------------------------------------------
        // Files
        // -------------------------------------------------------------

        private void SaveCsv_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (!_vm.HasLiveData || _vm.Live is not RunEntry live)
            {
                ShowInfo(
                    "Save CSV",
                    "There is no data to save yet. Press Start first.");

                return;
            }

            string? path = SaveCsvFile(
                "Save CSV",
                $"{live.FileStem}.csv",
                writer =>
                {
                    writer.WriteLine(RunCsv.Header);

                    new RunCsvWriter().WriteNewRows(live.Run, writer);
                });

            // The simulator events of the run go next to it.
            if (path != null && live.Run.Events.Count > 0)
            {
                try
                {
                    using var events = new EventCsvWriter(EventCsv.SidecarPath(path));

                    foreach (RunEvent runEvent in live.Run.Events)
                        events.Append(runEvent);

                    Log.Info($"Simulator events saved to {events.Path}");
                }
                catch (Exception ex)
                {
                    ShowError("Could not save the events", ex.Message);
                }
            }
        }

        private void SaveImage_Click(
            object sender,
            RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Filter = "PNG image (*.png)|*.png",
                FileName = $"HilAutomationSuite_{_vm.RunStartTime:yyyyMMdd_HHmmss}.png"
            };

            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                // Saved at a fixed report-friendly size, independent
                // of the current window size.
                chart.Plot.SavePng(dialog.FileName, 1600, 900);

                Log.Info($"Image saved to {dialog.FileName}");
            }
            catch (Exception ex)
            {
                ShowError("Could not save image", ex.Message);
            }
        }

        // Asks for a file name, then writes the file. Returns the path,
        // or null when cancelled or failed.
        private string? SaveCsvFile(
            string title,
            string fileName,
            Action<TextWriter> write)
        {
            var dialog = new SaveFileDialog
            {
                Title = title,
                Filter = "CSV files (*.csv)|*.csv",
                InitialDirectory = CsvFolder(),
                FileName = fileName
            };

            if (dialog.ShowDialog(this) != true)
                return null;

            try
            {
                using (var writer = new StreamWriter(dialog.FileName))
                {
                    write(writer);
                }

                Log.Info($"CSV saved to {dialog.FileName}");

                return dialog.FileName;
            }
            catch (Exception ex)
            {
                ShowError("Could not save CSV", ex.Message);

                return null;
            }
        }

        // The CSV dialogs start in the recording folder, so saved,
        // exported and recorded runs end up together.
        private string? CsvFolder()
        {
            string folder = _vm.Settings.AutoSaveFolder.Trim();

            if (folder.Length == 0)
                folder = AppSettings.DefaultSaveFolder;

            try
            {
                Directory.CreateDirectory(folder);

                return folder;
            }
            catch
            {
                // The dialog then opens wherever Windows last left it.
                return null;
            }
        }

        private void ShowInfo(string title, string message) =>
            MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);

        private void ShowError(string title, string message) =>
            MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Error);

        // -------------------------------------------------------------
        // Plot
        // -------------------------------------------------------------

        private void FitAll_Click(
            object sender,
            RoutedEventArgs e)
        {
            _vm.FollowLive = false;

            chart.Plot.Axes.AutoScale();

            chart.Refresh();
        }

        // Window length in seconds, or null for "All".
        private double? SelectedWindowSeconds()
        {
            return windowCombo.SelectedIndex switch
            {
                0 => 60,
                1 => 120,
                2 => 300,
                3 => 600,
                _ => null
            };
        }

        private void Timer_Tick(
            object? sender,
            EventArgs e)
        {
            _vm.Tick();

            UpdatePlot();

            if (_vm.FollowLive)
                FollowLive();

            chart.Refresh();

            if (_logAdded)
            {
                _logAdded = false;

                ScrollLogToEnd();
            }
        }

        private void UpdatePlot()
        {
            chart.Plot.Clear();

            if (_vm.Settings.ShowToleranceBand &&
                _vm.AnalyzedRun is RunEntry analyzed &&
                analyzed.IsVisible)
            {
                AddToleranceBand(analyzed);
            }

            // Backwards, so the live run is drawn on top.
            for (int i = _vm.Runs.Count - 1; i >= 0; i--)
            {
                if (_vm.Runs[i].IsVisible)
                    AddRunToPlot(_vm.Runs[i]);
            }
        }

        private void AddRunToPlot(RunEntry entry)
        {
            RunData run = entry.Run;

            if (run.SetpointTime.Count > 0)
            {
                // One point per send, plus one at the end so the
                // last setpoint is drawn up to now.
                int count = run.SetpointTime.Count;

                double[] xs = new double[count + 1];
                double[] ys = new double[count + 1];

                run.SetpointTime.CopyTo(xs);
                run.SetpointValues.CopyTo(ys);

                xs[count] = Math.Max(run.EndTime, xs[count - 1]);
                ys[count] = ys[count - 1];

                var setpoint = chart.Plot.Add.Scatter(xs, ys);

                setpoint.LegendText = entry.IsLive ? "IEC-104 Setpoint" : "";
                setpoint.Color = entry.IsLive ? MainViewModel.SetpointColor : entry.Color;
                setpoint.LineWidth = entry.IsLive ? 2 : 1.5f;
                setpoint.LinePattern = entry.IsLive
                    ? ScottPlot.LinePattern.Solid
                    : ScottPlot.LinePattern.Dashed;
                setpoint.MarkerSize = 0;
                setpoint.ConnectStyle = ScottPlot.ConnectStyle.StepHorizontal;
            }

            AddEventsToPlot(entry);

            if (run.OutputTime.Count > 0)
            {
                // SignalXY only draws what fits the pixels, so long
                // runs stay fast. The live run's lists are used as
                // they grow, a loaded run's are fixed.
                var output = _outputPlots.GetValue(
                    run,
                    r => entry.IsLive
                        ? new ScottPlot.Plottables.SignalXY(
                            new ScottPlot.DataSources.SignalXYSourceGenericList<double, double>(
                                r.OutputTime,
                                r.OutputValues))
                        : new ScottPlot.Plottables.SignalXY(
                            new ScottPlot.DataSources.SignalXYSourceDoubleArray(
                                r.OutputTime.ToArray(),
                                r.OutputValues.ToArray())));

                output.LegendText = entry.IsLive
                    ? $"Measured active power (HR {_vm.Settings.ModbusRegisterAddress})"
                    : run.Name;
                output.Color = entry.Color;
                output.LineWidth = 1.5f;
                output.MarkerSize = 0;

                chart.Plot.Add.Plottable(output);
            }
        }

        // A dashed vertical line at the time each simulator action was
        // really sent; the restore at the end is drawn lighter.
        private void AddEventsToPlot(RunEntry entry)
        {
            bool first = true;

            foreach (RunEvent runEvent in entry.Run.Events)
            {
                bool restore = runEvent.Source == RunEvent.RestoreSource;

                var line = chart.Plot.Add.VerticalLine(runEvent.SentS);

                line.Color = (entry.IsLive ? ScottPlot.Colors.Gray : entry.Color)
                    .WithAlpha(restore ? 0.35 : 0.8);
                line.LineWidth = 1;
                line.LinePattern = ScottPlot.LinePattern.Dashed;
                line.LegendText = first && entry.IsLive ? "Simulator event" : "";

                first = false;
            }
        }

        // ± tolerance around each step's setpoint, drawn as steps.
        private void AddToleranceBand(RunEntry entry)
        {
            List<StepResult> steps = entry.Steps;

            if (steps.Count == 0)
                return;

            double tolerance = _vm.Settings.ToleranceKw;

            double[] xs = new double[steps.Count * 2];
            double[] lower = new double[steps.Count * 2];
            double[] upper = new double[steps.Count * 2];

            for (int i = 0; i < steps.Count; i++)
            {
                StepResult step = steps[i];

                xs[2 * i] = step.Time;
                xs[2 * i + 1] = step.Time + step.Duration;

                lower[2 * i] = lower[2 * i + 1] = step.ToKw - tolerance;
                upper[2 * i] = upper[2 * i + 1] = step.ToKw + tolerance;
            }

            var band = chart.Plot.Add.FillY(xs, lower, upper);

            band.FillColor =
                (entry.IsLive ? MainViewModel.SetpointColor : entry.Color).WithAlpha(0.15);
            band.LineWidth = 0;
            band.LegendText = $"± {tolerance:0.#} kW";
        }

        private void FollowLive()
        {
            if (_vm.Live is not RunEntry live)
                return;

            double latest = live.Run.EndTime;

            double? window = SelectedWindowSeconds();

            // Before the window is full, show it from 0 so the plot
            // fills up left to right instead of stretching.
            double xMin = window is double w ? Math.Max(0, latest - w) : 0;
            double xMax = window is double w2 ? Math.Max(latest, w2) : Math.Max(latest, 10);

            ZoomTo(live.Run, xMin, xMax);
        }

        // Shows [xMin, xMax], with the y range fitted to the run's
        // samples in it.
        private void ZoomTo(
            RunData run,
            double xMin,
            double xMax)
        {
            chart.Plot.Axes.SetLimitsX(xMin, xMax);

            double yMin = double.MaxValue;
            double yMax = double.MinValue;

            for (int i = RunData.LowerBound(run.OutputTime, xMin);
                 i < run.OutputTime.Count && run.OutputTime[i] <= xMax;
                 i++)
            {
                yMin = Math.Min(yMin, run.OutputValues[i]);
                yMax = Math.Max(yMax, run.OutputValues[i]);
            }

            // From the setpoint in effect at xMin.
            for (int i = Math.Max(0, RunData.LowerBound(run.SetpointTime, xMin) - 1);
                 i < run.SetpointTime.Count && run.SetpointTime[i] <= xMax;
                 i++)
            {
                yMin = Math.Min(yMin, run.SetpointValues[i]);
                yMax = Math.Max(yMax, run.SetpointValues[i]);
            }

            if (yMin <= yMax)
            {
                // At least 50 kW tall so a flat line isn't all noise.
                double span = Math.Max(yMax - yMin, 50);
                double mid = (yMax + yMin) / 2;

                chart.Plot.Axes.SetLimitsY(
                    mid - span * 0.55,
                    mid + span * 0.55);
            }
        }
    }
}
