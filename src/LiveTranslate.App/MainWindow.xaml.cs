using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using LiveTranslate.Core;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Engines;
using LiveTranslate.Core.Models;
using LiveTranslate.Core.Network;
using LiveTranslate.Core.Pipeline;

namespace LiveTranslate.Ui;

public partial class MainWindow : Window
{
    private sealed record RemoteFile(string Label, string Url);

    private readonly Settings _settings = Settings.Load();
    private readonly ModelStore _store = new();
    private readonly UpdateService _updates = new();
    private readonly ObservableCollection<ModelRow> _models = [];
    private readonly Transcript _transcript = [];
    private readonly Dictionary<string, (Task Task, CancellationTokenSource Cancel)> _downloads = [];
    private readonly OverlayWindow _overlay;
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(4) };
    /// <summary>Moves the sound meter and counts the seconds of loading.</summary>
    private readonly DispatcherTimer _activityTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Stopwatch _loadClock = new();
    private readonly Stopwatch _quietClock = new();

    private ISubtitleSession? _pipeline;
    private Settings? _running;
    private CancellationTokenSource? _starting;
    private bool _loading = true;
    private bool _closing;
    private long _testId = -1;
    private string _loadStatus = "";
    private float _peak;
    private RemoteServer? _server;

    public MainWindow()
    {
        InitializeComponent();
        _overlay = new OverlayWindow(_settings);

        AddRows();
        var view = CollectionViewSource.GetDefaultView(_models);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ModelRow.Group)));
        view.SortDescriptions.Add(new SortDescription(nameof(ModelRow.GroupOrder), ListSortDirection.Ascending));
        view.SortDescriptions.Add(new SortDescription(nameof(ModelRow.Order), ListSortDirection.Ascending));
        ModelList.ItemsSource = view;
        TranscriptList.ItemsSource = _transcript;

        LoadControls();
        _loading = false;
        _activityTimer.Tick += (_, _) => ShowActivity();

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ShowOverlayIfEnabled();
        VersionText.Text = $"Live Translate {_updates.CurrentVersion}";
        var gpu = await Task.Run(() => Gpu.Current);
        GpuText.Text = gpu is null
            ? "No NVIDIA GPU found. The Whisper and translation engines need one; a client does not."
            : $"{gpu.Name}, {gpu.MemoryMb / 1024.0:0} GB, driver {gpu.Driver}";
        if (gpu is null && _settings.Mode != RunMode.Client) SetStatus(GpuText.Text);

        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync();
        _updateTimer.Start();
        if (_settings.AutoCheckUpdates) await CheckForUpdatesAsync();
    }

    // ---- Settings <-> controls ----

    private void LoadControls()
    {
        RefreshSources();

        var monitors = Monitors.List();
        MonitorBox.ItemsSource = monitors;
        MonitorBox.SelectedItem = monitors.FirstOrDefault(m => m.Device == _settings.MonitorDevice)
            ?? monitors.FirstOrDefault(m => m.Primary);

        SourceLanguageBox.ItemsSource = Languages.Sources;
        SourceLanguageBox.SelectedValue = _settings.SourceLanguage;
        TargetLanguageBox.ItemsSource = Languages.All;
        TargetLanguageBox.SelectedValue = _settings.TargetLanguage;
        ModeBox.SelectedValue = _settings.Translation.ToString();
        RoleBox.SelectedValue = _settings.Mode.ToString();
        PeerBox.Text = _settings.PeerAddress;
        ShowRole();

        Bind(SpeakersCheck, _settings.SpeakerLabels, v => _settings.SpeakerLabels = v);
        Bind(OverlayCheck, _settings.ShowOverlay, v => _settings.ShowOverlay = v);
        Bind(OriginalCheck, _settings.ShowOriginal, v => _settings.ShowOriginal = v);
        Bind(TranslationCheck, _settings.ShowTranslation, v => _settings.ShowTranslation = v);
        Bind(TopCheck, _settings.OverlayAtTop, v => _settings.OverlayAtTop = v);
        Bind(PartialsCheck, _settings.LivePartials, v => _settings.LivePartials = v);
        Bind(CpuTranslateCheck, _settings.TranslatorOnCpu, v => _settings.TranslatorOnCpu = v);
        Bind(AutoUpdateCheck, _settings.AutoCheckUpdates, v => _settings.AutoCheckUpdates = v);

        Bind(FontSlider, FontLabel, "Text size: {0:0}", _settings.FontSize, v => _settings.FontSize = v);
        Bind(WidthSlider, WidthLabel, "Width: {0:0}% of the screen", _settings.OverlayWidthPercent, v => _settings.OverlayWidthPercent = v);
        Bind(MarginSlider, MarginLabel, "Distance from the edge: {0:0}%", _settings.OverlayMarginPercent, v => _settings.OverlayMarginPercent = v);
        Bind(OpacitySlider, OpacityLabel, "Background opacity: {0:P0}", _settings.BackgroundOpacity, v => _settings.BackgroundOpacity = v);
        Bind(LinesSlider, LinesLabel, "Lines on screen: {0:0}", _settings.MaxLines, v => _settings.MaxLines = (int)v);
        Bind(LifetimeSlider, LifetimeLabel, "Each line stays for {0:0} seconds", _settings.LineLifetimeSeconds, v => _settings.LineLifetimeSeconds = v);
        Bind(PartialSlider, PartialLabel, "Update live text every {0:0.0} s", _settings.LiveUpdateSeconds, v => _settings.LiveUpdateSeconds = v);
        Bind(PauseSlider, PauseLabel, "Pause that ends a sentence: {0:0.00} s", _settings.PauseSeconds, v => _settings.PauseSeconds = v);
        Bind(VadSlider, VadLabel, "Voice detection threshold: {0:0.00}", _settings.VadThreshold, v => _settings.VadThreshold = v);
        Bind(ThresholdSlider, ThresholdLabel, "Speaker matching threshold: {0:0.00}", _settings.SpeakerThreshold, v => _settings.SpeakerThreshold = v);
        Bind(SpeakersSlider, SpeakersLabel, "Maximum speakers: {0:0}", _settings.MaxSpeakers, v => _settings.MaxSpeakers = (int)v);

        SourceBox.SelectionChanged += (_, _) =>
        {
            if (!_loading && SourceBox.SelectedItem is AudioApp app) Change(() => _settings.SourceProcessName = app.ProcessName);
        };
        RoleBox.SelectionChanged += (_, _) => Pick(RoleBox, v =>
        {
            _settings.Mode = Enum.Parse<RunMode>(v);
            ShowRole();
        });
        PeerBox.TextChanged += (_, _) =>
        {
            if (!_loading) Change(() => _settings.PeerAddress = PeerBox.Text.Trim());
        };
        SourceLanguageBox.SelectionChanged += (_, _) => Pick(SourceLanguageBox, v => _settings.SourceLanguage = v);
        TargetLanguageBox.SelectionChanged += (_, _) => Pick(TargetLanguageBox, v => _settings.TargetLanguage = v);
        ModeBox.SelectionChanged += (_, _) => Pick(ModeBox, v => _settings.Translation = Enum.Parse<TranslationMode>(v));
        SpeechBox.SelectionChanged += (_, _) => Pick(SpeechBox, v => _settings.AsrModelId = v);
        TranslatorBox.SelectionChanged += (_, _) => Pick(TranslatorBox, v => _settings.TranslatorModelId = v);
        SpeakerBox.SelectionChanged += (_, _) => Pick(SpeakerBox, v => _settings.SpeakerModelId = v);
    }

    /// <summary>Shows the choices that matter for what this PC does.</summary>
    private void ShowRole()
    {
        var mode = _settings.Mode;
        PeerPanel.Visibility = mode == RunMode.Local ? Visibility.Collapsed : Visibility.Visible;
        CaptureGrid.Visibility = mode == RunMode.Server ? Visibility.Collapsed : Visibility.Visible;
        AiGrid.Visibility = mode == RunMode.Client ? Visibility.Collapsed : Visibility.Visible;

        var addresses = Remote.LocalAddresses();
        var mine = addresses.Count > 0 ? string.Join(", ", addresses) : "not connected to a network";
        PeerLabel.Text = mode == RunMode.Server ? "Client's IP address" : "Server's IP address";
        RoleHint.Text = mode == RunMode.Server
            ? $"This PC's IP address, to enter on the client: {mine}. Allow Live Translate if Windows Firewall asks."
            : $"This PC's IP address, to enter on the server: {mine}. Languages, models and the Performance tab are set on the server.";

        RefreshModelBoxes();
    }

    /// <summary>The role cannot change under a running session.</summary>
    private void LockRole() => RoleBox.IsEnabled = PeerBox.IsEnabled = _pipeline is null && _starting is null;

    private void Pick(ComboBox box, Action<string> apply)
    {
        if (!_loading && box.SelectedValue is string value) Change(() => apply(value));
    }

    private void Bind(ToggleButton box, bool value, Action<bool> apply)
    {
        box.IsChecked = value;
        box.Click += (_, _) => Change(() => apply(box.IsChecked == true));
    }

    private void Bind(Slider slider, TextBlock label, string format, double value, Action<double> apply)
    {
        slider.Value = value;
        label.Text = string.Format(format, slider.Value);
        slider.ValueChanged += (_, _) =>
        {
            label.Text = string.Format(format, slider.Value);
            Change(() => apply(slider.Value));
        };
    }

    private void Change(Action apply)
    {
        apply();
        _settings.Save();
        ShowOverlayIfEnabled();
    }

    private void ShowOverlayIfEnabled()
    {
        if (!IsLoaded) return;
        // A server only does the work; its client shows the subtitles.
        if (_settings.ShowOverlay && _settings.Mode != RunMode.Server)
        {
            _overlay.Show();
            _overlay.Apply();
        }
        else _overlay.Hide();
    }

    private void Monitor_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && MonitorBox.SelectedItem is MonitorInfo monitor) Change(() => _settings.MonitorDevice = monitor.Device);
    }

    private void RefreshSources_Click(object sender, RoutedEventArgs e) => RefreshSources();

    private void RefreshSources()
    {
        var apps = AudioApps.List().ToList();
        var selected = apps.FirstOrDefault(a => a.ProcessName.Equals(_settings.SourceProcessName, StringComparison.OrdinalIgnoreCase));
        if (selected is null)
        {
            // Keep the saved choice visible even while that app is closed.
            selected = new AudioApp(_settings.SourceProcessName, -1, "not running", false);
            apps.Add(selected);
        }
        var wasLoading = _loading;
        _loading = true;
        SourceBox.ItemsSource = apps;
        SourceBox.SelectedItem = selected;
        _loading = wasLoading;
    }

    /// <summary>The model pickers offer only what has been downloaded.</summary>
    private void RefreshModelBoxes()
    {
        var wasLoading = _loading;
        _loading = true;
        Fill(SpeechBox, ModelKind.Speech, _settings.AsrModelId, v => _settings.AsrModelId = v);
        Fill(TranslatorBox, ModelKind.Translator, _settings.TranslatorModelId, v => _settings.TranslatorModelId = v);
        Fill(SpeakerBox, ModelKind.Speaker, _settings.SpeakerModelId, v => _settings.SpeakerModelId = v);
        _loading = wasLoading;

        var installed = _models.Where(m => m.Installed).Select(m => m.Info).ToList();
        SetupBanner.Visibility = _settings.Mode == RunMode.Client || installed.Any(m => m.Kind == ModelKind.Speech)
            ? Visibility.Collapsed : Visibility.Visible;
        DiskText.Text = $"Downloaded: {installed.Sum(m => m.SizeMb) / 1024.0:0.0} GB";
    }

    private void Fill(ComboBox box, ModelKind kind, string current, Action<string> apply)
    {
        var installed = _models.Where(m => m.Info.Kind == kind && m.Installed).Select(m => m.Info).ToList();
        box.ItemsSource = installed;
        if (installed.Count > 0 && installed.All(m => m.Id != current))
        {
            current = installed[0].Id;
            apply(current);
            _settings.Save();
        }
        box.SelectedValue = current;
    }

    // ---- Start / stop ----

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_starting is not null)
        {
            _starting.Cancel();
            return;
        }
        if (_pipeline is not null)
        {
            await StopAsync("Stopped.");
            return;
        }
        await StartAsync();
    }

    private async Task StartAsync()
    {
        var mode = _settings.Mode;
        var peer = _settings.PeerAddress;
        IPAddress? clientAddress = null;
        if (mode == RunMode.Client && peer.Length == 0)
        {
            SetStatus("Enter the server's IP address.");
            return;
        }
        if (mode == RunMode.Server && !(IPAddress.TryParse(peer, out clientAddress)
            && clientAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
        {
            SetStatus("Enter the client's IP address, for example 192.168.1.20.");
            return;
        }

        var source = SourceBox.SelectedItem as AudioApp;
        var processId = 0;
        if (mode != RunMode.Server && source is { ProcessName.Length: > 0 })
        {
            var current = AudioApps.List().FirstOrDefault(a => a.ProcessName.Equals(source.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (current is null)
            {
                SetStatus($"{source.ProcessName} is not running. Open it, then press Refresh.");
                return;
            }
            processId = current.ProcessId;
        }

        if (mode != RunMode.Client && (_store.Find(_settings.AsrModelId) is not { } speech || !_store.IsInstalled(speech)))
        {
            SetStatus("Download a speech model first.");
            Tabs.SelectedItem = ModelsTab;
            return;
        }

        _starting = new CancellationTokenSource();
        _loadStatus = "Starting…";
        StartButton.Content = "Cancel";
        LockRole();
        try
        {
            if (mode != RunMode.Client)
            {
                var missing = TranslationPipeline.RequiredModels(_store, _settings).Where(m => !_store.IsInstalled(m)).ToList();
                if (missing.Count > 0)
                {
                    if (!await ConfirmAndDownloadAsync("These are needed to start:", missing))
                    {
                        SetStatus("Not started.");
                        return;
                    }
                    Tabs.SelectedIndex = 0; // Back from the download progress.
                }
            }
            _starting.Token.ThrowIfCancellationRequested();

            _loadClock.Restart();
            ShowActivity();
            LoadPanel.Visibility = Visibility.Visible;
            _activityTimer.Start();

            var server = mode == RunMode.Server ? new RemoteServer(clientAddress!) : null;
            ISubtitleSession pipeline = mode == RunMode.Client ? new RemoteClient(peer) : new TranslationPipeline(_store, _settings);
            pipeline.LineChanged += line => Dispatcher.BeginInvoke(() =>
            {
                if (_pipeline != pipeline) return;
                _overlay.Update(line);
                var atEnd = TranscriptList.Items.Count == 0 || TranscriptList.SelectedItem is null;
                _transcript.Apply(line);
                if (atEnd && _transcript.Count > 0) TranscriptList.ScrollIntoView(_transcript[^1]);
            });
            pipeline.Status += status => Dispatcher.BeginInvoke(() =>
            {
                _loadStatus = status;
                SetStatus(status);
            });
            pipeline.Faulted += message => Dispatcher.BeginInvoke(async () =>
            {
                if (_pipeline == pipeline) await StopAsync(message);
            });
            if (server is not null)
            {
                pipeline.LineChanged += server.Send;
                pipeline.Status += server.SendStatus;
                server.Status += status => Dispatcher.BeginInvoke(() =>
                {
                    if (_pipeline == pipeline) SetStatus(status);
                });
            }

            _pipeline = pipeline;
            _running = _settings.Clone();
            _overlay.Clear();
            _transcript.NewSession();
            var audio = server ?? (IAudioSource)new ProcessAudioCapture(processId);
            audio.SamplesAvailable += MeasurePeak;
            await pipeline.StartAsync(audio, _starting.Token);
            ShowSoundMeter(mode, server);
            StartButton.Content = "Stop";
            if (server is not null) SetStatus($"Waiting for the client at {peer}…");
        }
        catch (OperationCanceledException)
        {
            await StopAsync("Cancelled.");
        }
        catch (Exception ex)
        {
            Log.Write($"Start failed: {ex}");
            await StopAsync("Could not start: " + ex.Message.Split('\n')[0]);
            if (!_closing) MessageBox.Show(this, ex.Message, "Could not start");
        }
        finally
        {
            _starting.Dispose();
            _starting = null;
            LoadPanel.Visibility = Visibility.Collapsed;
            if (_pipeline is null)
            {
                _activityTimer.Stop();
                StartButton.Content = "Start";
            }
            LockRole();
        }
    }

    private async Task StopAsync(string status)
    {
        var pipeline = _pipeline;
        _pipeline = null;
        _running = null;
        _server = null;
        _activityTimer.Stop();
        SoundPanel.Visibility = Visibility.Collapsed;
        if (pipeline is not null)
        {
            StartButton.IsEnabled = false;
            try { await pipeline.DisposeAsync(); }
            catch (Exception ex) { Log.Write($"Stop failed: {ex}"); }
            StartButton.IsEnabled = true;
        }
        _overlay.Clear();
        StartButton.Content = "Start";
        LockRole();
        SetStatus(status);
    }

    // ---- Loading bar and sound meter ----

    /// <summary>Runs on the audio thread; the timer collects the loudest sample since its last tick.</summary>
    private void MeasurePeak(float[] samples)
    {
        var peak = _peak;
        foreach (var sample in samples) peak = Math.Max(peak, Math.Abs(sample));
        _peak = peak;
    }

    private void ShowSoundMeter(RunMode mode, RemoteServer? server)
    {
        _server = server;
        _peak = 0;
        _quietClock.Reset();
        SoundBar.Value = 0;
        SoundLabel.Text = mode switch
        {
            RunMode.Server => "Sound from client",
            RunMode.Client => "Sound to server",
            _ => "Captured sound",
        };
        SoundPanel.Visibility = Visibility.Visible;
        ShowActivity();
    }

    private void ShowActivity()
    {
        if (_starting is not null) LoadText.Text = $"{_loadStatus}  {_loadClock.Elapsed.TotalSeconds:0} s";

        // 0 at -60 dB or quieter, 1 at full scale.
        var peak = Interlocked.Exchange(ref _peak, 0);
        var level = peak > 0 ? Math.Clamp(1 + 20 * Math.Log10(peak) / 60, 0, 1) : 0;
        if (level > 0) _quietClock.Restart();
        SoundBar.Value = Math.Max(level, SoundBar.Value - 0.05); // Falls slowly enough to be seen.

        SoundState.Text = _server is { IsConnected: false } ? "Client not connected"
            : _quietClock.IsRunning && _quietClock.Elapsed.TotalSeconds < 1 ? "Sound detected"
            : "No sound";
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void ClearTranscript_Click(object sender, RoutedEventArgs e) => _transcript.Clear();

    private void TestSubtitle_Click(object sender, RoutedEventArgs e)
    {
        if (!_settings.ShowOverlay)
        {
            SetStatus("The overlay is turned off in the Subtitles tab.");
            return;
        }
        _overlay.Update(new SubtitleLine(_testId--, 1, "ja", "こんにちは、字幕はここに表示されます。", "Hello, subtitles will appear here.", false, false, DateTime.Now));
    }

    // ---- Models ----

    private void ChooseModels_Click(object sender, RoutedEventArgs e) => Tabs.SelectedItem = ModelsTab;

    private async void Recommended_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new Settings();
        var wanted = TranslationPipeline.RequiredModels(_store, defaults).Where(m => !_store.IsInstalled(m)).ToList();
        RecommendedButton.IsEnabled = false;
        try
        {
            if (await ConfirmAndDownloadAsync("The recommended set is:", wanted))
            {
                Change(() =>
                {
                    _settings.AsrModelId = defaults.AsrModelId;
                    _settings.TranslatorModelId = defaults.TranslatorModelId;
                    _settings.SpeakerModelId = defaults.SpeakerModelId;
                    _settings.Translation = defaults.Translation;
                });
                _loading = true;
                ModeBox.SelectedValue = _settings.Translation.ToString();
                _loading = false;
                RefreshModelBoxes();
                SetStatus("Ready. Pick the app to capture and press Start.");
            }
        }
        finally { RecommendedButton.IsEnabled = true; }
    }

    private async Task<bool> ConfirmAndDownloadAsync(string intro, IReadOnlyList<ModelInfo> models)
    {
        if (models.Count == 0) return true;
        var list = string.Join("\n", models.Select(m => $"  •  {m.Name}  ({m.SizeMb} MB)"));
        var total = models.Sum(m => m.SizeMb) / 1024.0;
        if (MessageBox.Show(this, $"{intro}\n\n{list}\n\nDownload {total:0.0} GB now?", "Download", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return false;

        var tasks = models.Select(DownloadAsync).ToList();
        SetStatus("Downloading… progress is on the Models tab.");
        Tabs.SelectedItem = ModelsTab;
        await Task.WhenAll(tasks);
        return models.All(_store.IsInstalled);
    }

    private ModelRow RowOf(ModelInfo model) => _models.First(r => r.Info.Id == model.Id);

    /// <summary>Starts a download, or joins the one already running for this model.</summary>
    private Task DownloadAsync(ModelInfo model)
    {
        if (_downloads.TryGetValue(model.Id, out var running)) return running.Task;
        var cancel = new CancellationTokenSource();
        var task = RunDownloadAsync(model, cancel);
        // A download that finished at once has already removed itself.
        if (!task.IsCompleted) _downloads[model.Id] = (task, cancel);
        return task;
    }

    private async Task RunDownloadAsync(ModelInfo model, CancellationTokenSource cancel)
    {
        var row = RowOf(model);
        row.Busy = true;
        row.Status = "Starting…";
        var progress = new Progress<(double Fraction, string Status)>(p =>
        {
            if (!row.Busy) return;
            row.Progress = p.Fraction;
            row.Status = p.Status;
        });
        try
        {
            await Task.Run(() => _store.InstallAsync(model, progress, cancel.Token), cancel.Token);
            row.Installed = true;
            row.Status = "";
        }
        catch (OperationCanceledException)
        {
            row.Status = "Cancelled. Download resumes where it stopped.";
        }
        catch (Exception ex)
        {
            Log.Write($"Download of {model.Id} failed: {ex}");
            row.Status = "Failed";
            SetStatus($"{model.Name}: {ex.Message}");
        }
        finally
        {
            row.Busy = false;
            row.Progress = 0;
            _downloads.Remove(model.Id);
            cancel.Dispose();
            RefreshModelBoxes();
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ModelRow row) return;

        // Engines and the voice detector a model cannot run without.
        List<ModelInfo> needed = [];
        if (row.Info.Kind == ModelKind.Speech)
        {
            needed.Add(_store.Get(Catalog.VadId));
            if (row.Info.Backend == SpeechBackend.WhisperCpp) needed.Add(_store.Get(Catalog.WhisperEngineId));
        }
        else if (row.Info.Kind == ModelKind.Translator)
        {
            needed.Add(_store.Get(Gpu.LlamaEngineId));
        }
        needed.RemoveAll(_store.IsInstalled);

        if (needed.Count == 0) await DownloadAsync(row.Info);
        else await ConfirmAndDownloadAsync($"{row.Name} also needs some components:", [row.Info, .. needed]);
    }

    private void CancelDownload_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ModelRow row && _downloads.TryGetValue(row.Info.Id, out var running))
            running.Cancel.Cancel();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ModelRow row) return;

        if (_running is { Mode: not RunMode.Client } && TranslationPipeline.RequiredModels(_store, _running).Any(m => m.Id == row.Info.Id))
        {
            SetStatus($"{row.Name} is in use. Stop translating first.");
            return;
        }
        var question = row.Info.IsCustom ? $"Remove {row.Name} from the list and delete its files?" : $"Delete {row.Name} from this computer?";
        if (MessageBox.Show(this, question, "Delete model", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;

        try
        {
            if (row.Info.IsCustom)
            {
                _store.RemoveCustom(row.Info);
                _models.Remove(row);
            }
            else
            {
                _store.Delete(row.Info);
                row.Installed = false;
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            SetStatus("Could not delete: " + ex.Message);
        }
        RefreshModelBoxes();
    }

    private void InstalledOnly_Click(object sender, RoutedEventArgs e)
    {
        var view = CollectionViewSource.GetDefaultView(_models);
        view.Filter = InstalledOnlyCheck.IsChecked == true ? o => ((ModelRow)o).Installed : null;
    }

    private void OpenModelFolder_Click(object sender, RoutedEventArgs e) => Open(AppPaths.Models);

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Open(AppPaths.Logs);

    private static void Open(string folder) => Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });

    private void AddRows()
    {
        foreach (var model in _store.All)
            if (_models.All(r => r.Info.Id != model.Id))
                _models.Add(new ModelRow(model, _store) { Order = _models.Count });
    }

    private async void RefreshWhisper_Click(object sender, RoutedEventArgs e) => await Online(async ct =>
    {
        var added = await _store.RefreshWhisperListAsync(ct);
        AddRows();
        SetStatus(added == 0 ? "No new Whisper models." : $"Added {added} Whisper models.");
    });

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SearchAsync();
    }

    private Task SearchAsync() => Online(async ct =>
    {
        var repos = await HuggingFace.SearchGgufAsync(SearchBox.Text, ct);
        FileList.ItemsSource = null;
        RepoList.ItemsSource = repos;
        SetStatus($"{repos.Count} repositories found.");
    });

    private async void Repo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RepoList.SelectedItem is not string repo) return;
        await Online(async ct =>
        {
            var files = await HuggingFace.FilesAsync(repo, ct);
            if (!Equals(RepoList.SelectedItem, repo)) return;
            // Split multi-part files and vision/audio projectors cannot be used on their own.
            FileList.ItemsSource = files
                .Where(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                    && !f.Path.Contains("mmproj", StringComparison.OrdinalIgnoreCase) && !f.Path.Contains("-of-"))
                .Select(f => new RemoteFile($"{f.Path}  ({f.Size / 1_048_576} MB)", HuggingFace.DownloadUrl(repo, f.Path)))
                .ToList();
        });
    }

    private void File_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is RemoteFile file) UrlBox.Text = file.Url;
    }

    private void AddTranslator_Click(object sender, RoutedEventArgs e) => AddCustom(ModelKind.Translator);

    private void AddWhisper_Click(object sender, RoutedEventArgs e) => AddCustom(ModelKind.Speech);

    private void AddCustom(ModelKind kind)
    {
        try
        {
            var model = _store.AddCustom(kind, UrlBox.Text);
            AddRows();
            ModelList.ScrollIntoView(RowOf(model));
            SetStatus($"Added {model.Name}. Press Download next to it.");
        }
        catch (ArgumentException ex) { SetStatus(ex.Message); }
    }

    private async Task Online(Func<CancellationToken, Task> action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await action(timeout.Token); }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            SetStatus("Hugging Face could not be reached: " + ex.Message);
        }
    }

    // ---- Updates and exit ----

    private async Task CheckForUpdatesAsync()
    {
        if (!_settings.AutoCheckUpdates) return;
        ShowUpdateResult(await _updates.CheckAsync());
    }

    private void ShowUpdateResult(string message)
    {
        UpdateText.Text = message;
        RestartButton.Visibility = _updates.UpdateReady ? Visibility.Visible : Visibility.Collapsed;
        // Never restart on our own: the user may be mid-game.
        if (_updates.UpdateReady && _pipeline is null) SetStatus(message);
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        UpdateText.Text = "Checking…";
        ShowUpdateResult(await _updates.CheckAsync());
    }

    private async void RestartUpdate_Click(object sender, RoutedEventArgs e)
    {
        await StopAsync("Updating…");
        _settings.Save();
        _updates.RestartNow();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        _starting?.Cancel();
        foreach (var download in _downloads.Values.ToList()) download.Cancel.Cancel();
        _updateTimer.Stop();
        _settings.Save();
        await StopAsync("Closing…");
        _updates.ApplyOnExit();
        _overlay.Close();
        // Close() is not allowed while still inside the Closing event.
        _ = Dispatcher.BeginInvoke(Close);
    }
}
