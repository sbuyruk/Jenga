using Jenga.DataAccess.Services.Common;
using Jenga.Models.Common;
using Microsoft.AspNetCore.Components;

namespace Jenga.BlazorUI.Components.Pages.Admin;

public partial class EmailQueuePanel
{
    private static readonly (MailFilter Filter, string Title, string Icon, string Color)[] Filters =
    [
        (MailFilter.All, "Tümü", "envelope", "primary"),
        (MailFilter.Waiting, "Bekleyen", "clock", "warning"),
        (MailFilter.Sent, "Gönderilen", "check-circle", "success"),
        (MailFilter.Failed, "Başarısız", "exclamation-circle", "danger"),
        (MailFilter.Cancelled, "İptal edilen", "slash-circle", "secondary")
    ];
    private MailList? _list;
    private MailFilter _filter;
    private readonly HashSet<int> _selected = [];
    private List<MailRow> _confirm = [];
    private string _input = "", _search = "";
    private string? _error, _message;
    private bool _busy, _warning, _focusCancel;
    private ElementReference _cancel;
    private DateTime _loaded;
    private int Page => _list?.Page ?? 1;

    protected override Task OnInitializedAsync() => LoadAsync(1);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_focusCancel) return;
        _focusCancel = false;
        await _cancel.FocusAsync();
    }

    private static string Time(DateTime utc, string format = "dd.MM.yyyy HH:mm")
        => utc.AddHours(3).ToString(format);

    private static (string, string) Status(EmailStatus status) => status switch
    {
        EmailStatus.Pending => ("Bekliyor", "warning"),
        EmailStatus.Waiting => ("İlk gönderim bekleniyor", "secondary"),
        EmailStatus.Processing => ("Gönderiliyor", "primary"),
        EmailStatus.Sent => ("Gönderildi", "success"),
        EmailStatus.Failed => ("Başarısız", "danger"),
        _ => ("İptal edildi", "secondary")
    };

    private static string Source(string topic) => topic switch
    {
        "Overtime.Collection" => "Fazla mesai çağrısı",
        "Overtime.Cancellation" => "Çağrı iptali",
        "Overtime.Entry" => "Fazla mesai",
        "Task.Created.Person" or "Task.Created.Office" => "Görev girişi",
        "Task.Approved" or "Task.Rejected" => "Görev onayı",
        "General" => "Genel",
        _ when topic.StartsWith("Leave.", StringComparison.Ordinal) => "İzin talebi",
        _ => topic
    };

    private Task SelectFilter(MailFilter filter)
    {
        _filter = filter;
        return LoadAsync(1);
    }

    private Task SearchAsync()
    {
        _search = _input.Trim();
        return LoadAsync(1);
    }

    private Task ClearSearch()
    {
        _input = "";
        return SearchAsync();
    }

    private bool CanRefresh => !_busy && _selected.Count == 0 && _confirm.Count == 0 && _input.Trim() == _search;

    private async Task RefreshAsync(CancellationToken ct)
    {
        if (!CanRefresh) return;
        var previous = _list;
        var result = await Queue.ListAsync(_filter, _search, Page, ct);
        // User input or a manual load during the query takes precedence over the timer.
        if (ct.IsCancellationRequested || !CanRefresh || !ReferenceEquals(previous, _list)) return;
        Apply(result);
        StateHasChanged();
    }

    private async Task LoadAsync(int page)
    {
        if (_busy) return;
        _busy = true;
        _selected.Clear();
        _message = null;
        try { Apply(await Queue.ListAsync(_filter, _search, page)); }
        finally { _busy = false; }
    }

    private void Apply(Jenga.Utility.Results.Result<MailList> result)
    {
        _error = result.IsFailure ? result.Error.Message : null;
        _list = result.IsSuccess ? result.Value : null;
        _loaded = DateTime.UtcNow;
    }

    private void Toggle(int id, bool selected)
    {
        if (selected) _selected.Add(id);
        else _selected.Remove(id);
    }

    private void TogglePage(ChangeEventArgs e)
    {
        if (_list is null) return;
        foreach (var row in _list.Rows.Where(x => x.CanRetry))
            Toggle(row.Id, e.Value is true);
    }

    private void ShowConfirmation(IEnumerable<MailRow> rows)
    {
        if (_busy || _list?.CanManage != true) return;
        _confirm = rows.Where(x => x.CanRetry).ToList();
        _focusCancel = _confirm.Count > 0;
    }

    private void CloseConfirmation()
    {
        if (!_busy) _confirm.Clear();
    }

    private async Task RetryAsync()
    {
        if (_busy || _list?.CanManage != true || _confirm.Count == 0) return;
        _busy = true;
        try
        {
            var selection = _confirm.Select(x => new MailRetry(x.Id, x.UpdatedUtc)).ToArray();
            var result = await Queue.RetryAsync(selection);
            _warning = result.IsFailure;
            _message = result.IsSuccess ? $"{selection.Length} e-posta yeniden kuyruğa alındı." : result.Error.Message;
            _confirm.Clear();
            _selected.Clear();
            Apply(await Queue.ListAsync(_filter, _search, Page));
        }
        finally { _busy = false; }
    }
}
