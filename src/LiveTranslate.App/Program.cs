using LiveTranslate.Core;
using Velopack;

namespace LiveTranslate.Ui;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Must run first: handles install, update and uninstall hooks, then returns for a normal start.
        VelopackApp.Build().Run();

        using var single = new Mutex(true, "LiveTranslate.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            System.Windows.MessageBox.Show("Live Translate is already running.", "Live Translate");
            return;
        }

        var app = new App();
        app.InitializeComponent();
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Write($"Unhandled: {e.Exception}");
            System.Windows.MessageBox.Show(e.Exception.Message, "Live Translate");
            e.Handled = true;
        };
        app.Run();
    }
}
