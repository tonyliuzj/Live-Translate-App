using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LiveTranslate.Core;
using LiveTranslate.Core.Pipeline;

namespace LiveTranslate.Ui;

/// <summary>Click-through, always-on-top subtitles on the chosen monitor.</summary>
public partial class OverlayWindow : Window
{
    private static readonly Brush[] SpeakerColors =
    [
        Frozen("#7FD4FF"), Frozen("#FFD166"), Frozen("#9BE58F"), Frozen("#FF9EC4"),
        Frozen("#C8A8FF"), Frozen("#FF9F68"), Frozen("#6FE3D0"), Frozen("#F2F27A"),
    ];

    private readonly Settings _settings;
    private readonly List<(SubtitleLine Line, DateTime Updated)> _lines = [];
    private readonly DispatcherTimer _timer;
    private IntPtr _handle;

    public OverlayWindow(Settings settings)
    {
        _settings = settings;
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        // Clicks pass through to the game, and the window never takes focus or shows in Alt+Tab.
        var style = GetWindowLong(_handle, -20);
        SetWindowLong(_handle, -20, style | 0x20 /* TRANSPARENT */ | 0x80000 /* LAYERED */ | 0x08000000 /* NOACTIVATE */ | 0x80 /* TOOLWINDOW */);
        Place();
    }

    /// <summary>Applies monitor, position and appearance settings.</summary>
    public void Apply()
    {
        Place();
        Render();
    }

    private void Place()
    {
        if (_handle == IntPtr.Zero) return;
        var monitors = Monitors.List();
        var monitor = monitors.FirstOrDefault(m => m.Device == _settings.MonitorDevice)
            ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault();
        if (monitor is null) return;

        var width = (int)(monitor.Width * Math.Clamp(_settings.OverlayWidthPercent, 20, 100) / 100);
        var height = monitor.Height / 2;
        var margin = (int)(monitor.Height * Math.Clamp(_settings.OverlayMarginPercent, 0, 45) / 100);
        var x = monitor.Left + (monitor.Width - width) / 2;
        var y = _settings.OverlayAtTop ? monitor.Top + margin : monitor.Top + monitor.Height - height - margin;
        Lines.VerticalAlignment = _settings.OverlayAtTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;

        // Twice: moving to a monitor with another scale factor makes WPF resize the window once.
        for (var i = 0; i < 2; i++)
            SetWindowPos(_handle, new IntPtr(-1), x, y, width, height, 0x10 /* NOACTIVATE */);
    }

    public void Update(SubtitleLine line)
    {
        var index = _lines.FindIndex(l => l.Line.Id == line.Id);
        if (line.Original.Length == 0)
        {
            if (index >= 0) _lines.RemoveAt(index);
        }
        else if (index >= 0) _lines[index] = (line, DateTime.UtcNow);
        else _lines.Add((line, DateTime.UtcNow));

        while (_lines.Count > Math.Max(1, _settings.MaxLines)) _lines.RemoveAt(0);
        Render();
    }

    public void Clear()
    {
        _lines.Clear();
        Render();
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        var removed = _lines.RemoveAll(l =>
            (now - l.Updated).TotalSeconds > _settings.LineLifetimeSeconds && !l.Line.TranslationPending);
        if (removed > 0) Render();

        // Some borderless games raise themselves above other topmost windows.
        if (_handle != IntPtr.Zero && _lines.Count > 0)
            SetWindowPos(_handle, new IntPtr(-1), 0, 0, 0, 0, 0x10 | 0x1 | 0x2 /* NOACTIVATE, NOSIZE, NOMOVE */);
    }

    private void Render()
    {
        Lines.Children.Clear();
        var background = new SolidColorBrush(Color.FromArgb((byte)(Math.Clamp(_settings.BackgroundOpacity, 0, 1) * 255), 0, 0, 0));
        background.Freeze();

        foreach (var (line, _) in _lines)
        {
            var translated = _settings.ShowTranslation && line.Translation.Length > 0;
            // Without a translation (same language, translation off) the original is the subtitle.
            var needOriginal = _settings.ShowOriginal || (!translated && !line.TranslationPending);
            if (!translated && !needOriginal) continue;

            var panel = new StackPanel();
            var speaker = line.Speaker > 0 ? SpeakerColors[(line.Speaker - 1) % SpeakerColors.Length] : null;

            if (needOriginal)
            {
                var main = !translated && !line.TranslationPending;
                var text = Text(main ? _settings.FontSize : _settings.FontSize * 0.75, main ? Brushes.White : Brushes.Gainsboro);
                AddSpeaker(text, line, speaker);
                text.Inlines.Add(new Run(line.Original) { FontStyle = line.IsPartial ? FontStyles.Italic : FontStyles.Normal });
                if (line.IsPartial) text.Opacity = 0.8;
                panel.Children.Add(text);
            }
            if (translated)
            {
                var text = Text(_settings.FontSize, Brushes.White);
                text.FontWeight = FontWeights.SemiBold;
                if (!needOriginal) AddSpeaker(text, line, speaker);
                text.Inlines.Add(new Run(line.Translation));
                panel.Children.Add(text);
            }

            Lines.Children.Add(new Border
            {
                Background = background,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 6, 16, 8),
                Margin = new Thickness(0, 3, 0, 3),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = panel,
            });
        }
    }

    private static TextBlock Text(double size, Brush brush) => new()
    {
        FontSize = size,
        Foreground = brush,
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI, Yu Gothic UI, Malgun Gothic"),
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
    };

    private static void AddSpeaker(TextBlock text, SubtitleLine line, Brush? color)
    {
        if (color is not null)
            text.Inlines.Add(new Run($"Speaker {line.Speaker}:  ") { Foreground = color, FontWeight = FontWeights.Bold });
    }

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
