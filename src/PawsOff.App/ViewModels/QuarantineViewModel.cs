using System.Collections.ObjectModel;
using PawsOff.App.Backend;
using PawsOff.App.Views;
using PawsOff.Core;

namespace PawsOff.App.ViewModels;

public sealed record QuarantineRow(QuarantinedFile File, string When, string Name, string Folder, string Size, string State)
{
    public override string ToString() => $"{When}, {Name}, {Folder}, {Size}, {State}";
}

/// <summary>Что вернуть и куда.</summary>
/// <param name="Folder">null: туда, где лежал.</param>
/// <param name="Place">Та же папка словами, для окна.</param>
/// <param name="Told">Чем кончилось. Не зовётся, если человек передумал.</param>
public sealed record ReturnRequest(string Id, string Name, string? Folder, string Place, bool Calm, Action<QuarantineOutcome> Told);

/// <summary>Журнал, вкладка «Карантин».</summary>
/// <param name="why">Из-за чего файл убрали: запись журнала, если она ещё цела.</param>
public sealed class QuarantineViewModel(IQuarantineClient? client = null, Func<QuarantinedFile, DenialEvent?>? why = null, EventText? text = null) : ViewModelBase
{
    private bool _linked, _calm, _sure, _busy, _filling;
    private long _pressed;
    private QuarantineRow? _selected;
    private string _message = "";
    // Туда, где лежал, уже не вышло: дальше спрашиваем место.
    private string? _elsewhere;
    // Что было выбрано, когда пропала связь со стражем.
    private (string Id, bool Calm)? _kept;

    /// <summary>Нужен PIN.</summary>
    public event Action<ReturnRequest>? Asked;

    /// <summary>Спросить у человека папку; null, если передумал.</summary>
    public Func<string?>? PickFolder { get; set; }
    public Func<string, bool> FolderExists { get; init; } = System.IO.Directory.Exists;

    /// <summary>Столько после вопроса «точно?» нажатия не слушаем: это ещё двойной щелчок.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(800);
    public Func<long> Clock { get; init; } = () => Environment.TickCount64;

    public ObservableCollection<QuarantineRow> Rows { get; } = [];

    public void Set(IReadOnlyList<QuarantinedFile>? files)
    {
        _linked = files is not null;
        if (!_linked && _selected is { } lost)
            _kept = (lost.File.Id, _calm);
        var back = _selected is null && _linked ? _kept : null;
        var chosen = _selected?.File.Id ?? back?.Id;
        var rows = (files ?? []).Select(Row).ToArray();
        if (!rows.SequenceEqual(Rows))
        {
            // Список на экране при этом сбрасывает выбор, а с ним пропала бы и галочка.
            _filling = true;
            Rows.Clear();
            foreach (var row in rows)
                Rows.Add(row);
            _filling = false;
            var again = Rows.FirstOrDefault(r => r.File.Id == chosen);
            if (again is null)
                (_calm, _sure) = (false, false);
            else if (back is { } before)
                _calm = before.Calm;
            _selected = again;
        }

        if (_linked)
            _kept = null;
        Raise();
    }

    private static QuarantineRow Row(QuarantinedFile file) => new(file, EventText.Minute(file.Time), EventText.Visible(EventText.FileName(file.Path)),
        EventText.Visible(System.IO.Path.GetDirectoryName(file.Path) ?? ""), SafeMoveWindow.SizeText(file.Size), Loc.T(file.Returned ? "Quarantine_Back" : "Quarantine_Here"));

    /// <summary>В журнале появилась или сменилась запись: в ней может быть причина.</summary>
    public void JournalChanged()
    {
        if (_selected is not null)
            Raise(nameof(Fields));
    }

    public QuarantineRow? Selected
    {
        get => _selected;
        set
        {
            if (_filling || _selected == value)
                return;
            _selected = value;
            (_calm, _sure, _message) = (false, false, "");
            Raise();
        }
    }

    public bool HasSelection => _selected is not null;
    public bool IsEmpty => Rows.Count == 0;
    public string EmptyText => Loc.T(_linked ? "Quarantine_Empty" : "Quarantine_NoLink");
    public bool CanReturn => _selected is { File.Returned: false };
    public bool IsReturned => _selected is { File.Returned: true };
    public string Title => _selected is not { } row ? "" : Loc.F(row.File.Returned ? "Quarantine_BackTitle" : "Quarantine_Title", row.Name);
    public string DeleteText => Loc.T(IsReturned ? "Quarantine_Forget" : _sure ? "Quarantine_Sure" : "Quarantine_Delete");

    public string SureNote => _sure ? Loc.T("Quarantine_SureNote") : "";

    /// <summary>Больше не замораживать.</summary>
    public bool Calm
    {
        get => _calm;
        set => Set(ref _calm, value);
    }

    public string Message
    {
        get => _message;
        private set => Set(ref _message, value);
    }

    public IReadOnlyList<AlertRow> Fields
    {
        get
        {
            if (_selected?.File is not { } file)
                return [];
            List<AlertRow> rows = [Field(file.Returned ? "Quarantine_Lies" : "Quarantine_To", EventText.Visible(file.Path), code: true)];
            var cause = why?.Invoke(file);
            if (cause is not null && text is not null)
            {
                rows.Add(Field("Quarantine_Why", Loc.F("Quarantine_WhyInto", text.Programs(cause))
                    + (EventText.SignWords(TheftSignsReader.Read(cause)) is { Length: > 0 } signs ? ". " + signs : "")));
                rows.Add(Field("Col_Signature", cause.Process.Publisher is { } publisher ? EventText.Visible(publisher) : Loc.T("Alert_NoSignature")));
            }
            else if (!file.Returned)
            {
                rows.Add(Field("Quarantine_Why", Loc.T("Quarantine_WhyLost")));
            }

            rows.Add(Field("Quarantine_Hash", file.Sha256, code: true));
            return rows;
        }
    }

    private static AlertRow Field(string name, string value, bool code = false) => new(Loc.T(name), code, [new([new(value)])]);

    public void Return()
    {
        if (_selected is not { File: { Returned: false } file } row)
            return;
        Message = "";
        string? folder = null;
        if (_elsewhere == file.Id || System.IO.Path.GetDirectoryName(file.Path) is not { } old || !FolderExists(old))
        {
            folder = PickFolder?.Invoke();
            if (folder is null)
                return;
        }

        Asked?.Invoke(new(file.Id, row.Name, folder, folder is null ? row.Folder : EventText.Visible(folder), Calm, outcome =>
        {
            _elsewhere = outcome.Problem == QuarantineProblem.Place ? file.Id : null;
            Message = outcome.Problem is { } problem ? Problem(problem) : Loc.F(outcome.Forgot ? "Quarantine_DoneForgot" : "Quarantine_Done", EventText.Visible(outcome.Path ?? file.Path));
        }));
    }

    public async Task DeleteAsync()
    {
        if (_selected is not { File: var file } || _busy)
            return;
        // У вернувшегося стираем только просьбу: переспрашивать не о чем.
        if (!file.Returned && !_sure)
        {
            (_sure, _pressed) = (true, Clock());
            Message = "";
            Raise(nameof(DeleteText));
            Raise(nameof(SureNote));
            return;
        }

        if (!file.Returned && Clock() - _pressed < Settle.TotalMilliseconds)
        {
            // Удерживают Enter: отсчёт сначала.
            _pressed = Clock();
            return;
        }

        if (client is null)
            return;

        _busy = true;
        try
        {
            var result = await client.DeleteFileAsync(file.Id);
            Message = result.Outcome is not { } outcome ? Loc.T("Pin_Unavailable")
                : outcome.Problem is { } problem ? Problem(problem)
                : Loc.T(file.Returned ? "Quarantine_Forgotten" : "Quarantine_Deleted");
        }
        finally
        {
            _busy = false;
        }
    }

    private static string Problem(string problem) => problem switch
    {
        QuarantineProblem.Gone or QuarantineProblem.Damaged or QuarantineProblem.Place or QuarantineProblem.Virus => Loc.T("Problem_" + problem),
        _ => Loc.T("Problem_" + QuarantineProblem.Failed),
    };
}
