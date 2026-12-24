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
    private MailSource _source;
    private readonly HashSet<int> _selected = [];
    private List<MailRow> _confirm = [];
    private string _input = "", _search = "";
    private string? _error, _message;
    private string? _testRecipient, _testError;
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

    private static string NotificationType(MailRow row) => row.MessageKind switch
    {
        QueuedEmail.MeetingKind => "Toplantı bildirimi",
        QueuedEmail.CalendarKind => "Faaliyet takvimi",
        _ when row.Topic.Length == 0 => "E-posta",
        _ => TopicName(row.Topic)
    };

    private static string TopicName(string topic) => topic switch
    {
        EmailQueue.Test => "Test e-postası",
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

    private Task SelectSource(MailSource source)
    {
        _source = source;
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

    private bool DialogOpen => _confirm.Count > 0 || _testRecipient is not null;
    private bool CanRefresh => !_busy && _selected.Count == 0 && !DialogOpen && _input.Trim() == _search;

    private async Task RefreshAsync(CancellationToken ct)
    {
        if (!CanRefresh) return;
        var previous = _list;
        var result = await Queue.ListAsync(_filter, _search, Page, _source, ct);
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
        try { Apply(await Queue.ListAsync(_filter, _search, page, _source)); }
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
        if (_busy || DialogOpen || _list?.CanManage != true) return;
        _confirm = rows.Where(x => x.CanRetry).ToList();
        _focusCancel = _confirm.Count > 0;
    }

    private void CloseConfirmation()
    {
        if (_busy) return;
        _confirm.Clear();
        _testRecipient = _testError = null;
    }

    private void ShowTest()
    {
        if (_busy || DialogOpen || _list?.TestProfile is not { } profile) return;
        _testRecipient = profile.Address;
        _focusCancel = true;
    }

    private void ChangeTestRecipient(ChangeEventArgs args)
    {
        if (_busy || _testRecipient is null) return;
        _testRecipient = args.Value?.ToString() ?? "";
        _testError = null;
    }

    private async Task ConfirmTestAsync()
    {
        if (_busy || _list?.TestProfile is null || string.IsNullOrWhiteSpace(_testRecipient)) return;
        _busy = true;
        try
        {
            var recipient = _testRecipient;
            var result = await Queue.EnqueueTestAsync(recipient);
            if (result.IsFailure)
            {
                _testError = result.Error.Message;
                return;
            }
            _testRecipient = _testError = null;
            _selected.Clear();
            _filter = MailFilter.All;
            _source = MailSource.All;
            _input = _search = "";
            _warning = false;
            _message = $"Test e-postası {recipient.Trim()} adresi için kuyruğa alındı. Kayıt #{result.Value}.";
            Apply(await Queue.ListAsync(_filter, _search, 1, _source));
        }
        finally { _busy = false; }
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
            Apply(await Queue.ListAsync(_filter, _search, Page, _source));
        }
        finally { _busy = false; }
    }
}
