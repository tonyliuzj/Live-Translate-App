using System.Collections.ObjectModel;
using LiveTranslate.Core.Models;
using LiveTranslate.Core.Pipeline;

namespace LiveTranslate.Ui;

public sealed class ModelRow(ModelInfo info, ModelStore store) : Observable
{
    private bool _installed = store.IsInstalled(info);
    private bool _busy;
    private double _progress;
    private string _status = "";

    public ModelInfo Info { get; } = info;

    /// <summary>Position in the catalog, so recommended models stay at the top of their group.</summary>
    public int Order { get; init; }

    public string Name => Info.Name;

    public string Description => Info.Description;

    public string Size => Info.SizeMb <= 0 ? "" : Info.SizeMb >= 1024 ? $"{Info.SizeMb / 1024.0:0.0} GB" : $"{Info.SizeMb} MB";

    public string Group => Info.Kind switch
    {
        ModelKind.Speech => "Speech recognition",
        ModelKind.Translator => "Translation",
        ModelKind.Speaker => "Speaker identification",
        _ => "Required components",
    };

    public int GroupOrder => Info.Kind switch
    {
        ModelKind.Speech => 0,
        ModelKind.Translator => 1,
        ModelKind.Speaker => 2,
        _ => 3,
    };

    public bool Installed
    {
        get => _installed;
        set
        {
            if (Set(ref _installed, value)) NotifyButtons();
        }
    }

    public bool Busy
    {
        get => _busy;
        set
        {
            if (Set(ref _busy, value)) NotifyButtons();
        }
    }

    public double Progress { get => _progress; set => Set(ref _progress, value); }

    public string Status { get => _status; set => Set(ref _status, value); }

    public bool CanDownload => !Installed && !Busy;

    public bool CanDelete => !Busy && (Installed || Info.IsCustom);

    private void NotifyButtons()
    {
        Notify(nameof(CanDownload));
        Notify(nameof(CanDelete));
    }
}

public sealed class TranscriptRow(SubtitleLine line, int session) : Observable
{
    private SubtitleLine _line = line;

    public int Session { get; } = session;

    public long Id => _line.Id;

    public SubtitleLine Line
    {
        get => _line;
        set
        {
            _line = value;
            Notify(nameof(Header));
            Notify(nameof(Original));
            Notify(nameof(Translation));
        }
    }

    public string Header => $"{_line.Time:HH:mm:ss}" + (_line.Speaker > 0 ? $"  Speaker {_line.Speaker}" : "") + (_line.Language.Length > 0 ? $"  [{_line.Language}]" : "");

    public string Original => _line.Original;

    public string Translation => _line.Translation;
}

public sealed class Transcript : ObservableCollection<TranscriptRow>
{
    private int _session;

    /// <summary>Line numbers start over, so earlier rows must not be updated any more.</summary>
    public void NewSession() => _session++;

    public void Apply(SubtitleLine line)
    {
        var row = this.LastOrDefault(r => r.Id == line.Id && r.Session == _session);
        if (line.Original.Length == 0)
        {
            if (row is not null) Remove(row);
        }
        else if (row is not null) row.Line = line;
        else
        {
            Add(new TranscriptRow(line, _session));
            while (Count > 500) RemoveAt(0);
        }
    }
}
