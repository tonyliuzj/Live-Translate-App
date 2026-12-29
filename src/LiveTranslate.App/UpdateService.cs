using System.Reflection;
using LiveTranslate.Core;
using Velopack;
using Velopack.Sources;

namespace LiveTranslate.Ui;

/// <summary>Self-update from the GitHub releases published by the build workflow.</summary>
public sealed class UpdateService
{
    private readonly UpdateManager? _manager;
    private VelopackAsset? _ready;
    private bool _busy;

    public UpdateService()
    {
        var url = typeof(UpdateService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdateRepoUrl")?.Value;
        if (!string.IsNullOrWhiteSpace(url))
            _manager = new UpdateManager(new GithubSource(url, null, false));
    }

    public string CurrentVersion =>
        _manager is { IsInstalled: true, CurrentVersion: { } v } ? v.ToString()
        : typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "?";

    public bool UpdateReady => _ready is not null;

    /// <summary>Checks and downloads. Returns a message describing the outcome.</summary>
    public async Task<string> CheckAsync()
    {
        if (_manager is null || !_manager.IsInstalled)
            return "Updates work in the installed app, built by the GitHub workflow.";
        if (_busy) return "Already checking…";
        _busy = true;
        try
        {
            var update = await _manager.CheckForUpdatesAsync();
            if (update is not null)
            {
                await _manager.DownloadUpdatesAsync(update);
                _ready = update.TargetFullRelease;
            }
            else
            {
                _ready = _manager.UpdatePendingRestart;
            }
            return _ready is null ? "You have the latest version." : $"Version {_ready.Version} is ready. It installs when you restart or close the app.";
        }
        catch (Exception ex)
        {
            Log.Write($"Update check failed: {ex}");
            return "Could not check for updates: " + ex.Message;
        }
        finally { _busy = false; }
    }

    public void RestartNow()
    {
        if (_ready is not null) _manager!.ApplyUpdatesAndRestart(_ready);
    }

    /// <summary>Call while exiting so a downloaded update is installed after the process ends.</summary>
    public void ApplyOnExit()
    {
        if (_ready is null) return;
        try { _manager!.WaitExitThenApplyUpdates(_ready, silent: true, restart: false); }
        catch (Exception ex) { Log.Write($"Could not schedule update: {ex.Message}"); }
    }
}
