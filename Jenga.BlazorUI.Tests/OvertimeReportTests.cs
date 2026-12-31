using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Jenga.BlazorUI.Components.IKYS;
using Jenga.BlazorUI.Components.Pages.IKYS;
using Jenga.BlazorUI.Services.Common;
using Jenga.BlazorUI.Services.Common.Toast;
using Jenga.DataAccess.Services.IKYS;
using Jenga.Models.Enums;
using Jenga.Models.IKYS;
using Jenga.Utility.Results;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace Jenga.BlazorUI.Tests;

public sealed class OvertimeReportTests
{
    [Fact]
    public async Task DelegationPageOffersSignerChoiceOnlyForTargetsWithMultipleDelegates()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IJSRuntime, TestJs>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = new OvertimeDelegationsPage();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var service = DispatchProxy.Create<IOvertimeService, SignerService>();
            typeof(OvertimeDelegationsPage).GetProperty("Overtime", flags)!.SetValue(page, service);
            await (Task)typeof(OvertimeDelegationsPage).GetMethod("LoadAsync", flags)!.Invoke(page, null)!;
            var root = renderer.BeginRenderingComponent(page, ParameterView.Empty);
            await root.QuiescenceTask;
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            var select = Regex.Match(html, """<select id="ot-signer-1".*?</select>""", RegexOptions.Singleline).Value;
            Assert.Contains("Ali Yetkili", select);
            Assert.Matches("<option[^>]*selected[^>]*>Zeynep Yetkili", select);
            Assert.DoesNotContain("ot-signer-2", html);
            Assert.Matches("<button[^>]*disabled[^>]*>İmza Yetkilisini Kaydet</button>", html);
        });
    }

    public class SignerService : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IOvertimeService.GetDelegationsAsync)) throw new InvalidOperationException();
            return Task.FromResult(Result.Success(new OvertimeDelegationAdminData
            {
                People = [new(1, "Birinci Personel", "", 1), new(2, "İkinci Personel", "", 2),
                    new(3, "Ali Yetkili", "ali", 3), new(4, "Zeynep Yetkili", "zeynep", 4)],
                Assignments = [new(3, 1, false), new(4, 1, true), new(3, 2, true)]
            }));
        }
    }

    [Fact]
    public async Task EditAssignmentOpensPrefilledDialogAndCancelReturnsToNewAssignment()
    {
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = new OvertimeAssignmentsPage();
            var assignment = new AlternativeUnit { Id = 10, PersonelId = 7, UnitId = 3, IsActive = true,
                StartDate = new(2026, 12, 20), EndDate = new(2026, 12, 25), Aciklama = "Makam şoförü" };
            var row = new AssignmentRow(assignment, "Ali Test", 42, "İdari İşler", "Özel Kalem");
            var data = new AssignmentAdminData([new(7, row.Person, 42, 1, row.HomeUnit)],
                [new(3, row.Unit, 8, "Amir Test")], [row]);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(OvertimeAssignmentsPage);
            type.GetField("_data", flags)!.SetValue(page, data);
            type.GetField("_busy", flags)!.SetValue(page, false);
            type.GetField("_history", flags)!.SetValue(page, true);
            var root = renderer.BeginRenderingComponent(page, ParameterView.Empty);
            await root.QuiescenceTask;
            string Html() => WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("Düzenle", Html());
            Assert.DoesNotContain("<dialog", Html());
            type.GetMethod("Edit", flags)!.Invoke(page, [row]);
            await page.SetParametersAsync(ParameterView.Empty);
            var dialog = Regex.Match(Html(), "<dialog.*?</dialog>", RegexOptions.Singleline).Value;
            Assert.Contains("Tanımı düzenle", dialog);
            Assert.Contains("Ali Test · 42", dialog);
            Assert.Matches("<option[^>]*selected[^>]*>Özel Kalem · Amir Test", dialog);
            Assert.Contains("value=\"2026-12-20\"", dialog);
            Assert.Contains("value=\"2026-12-25\"", dialog);
            Assert.Contains("Makam şoförü", dialog);
            Assert.DoesNotMatch("<button[^>]*disabled[^>]*>\\s*Değişiklikleri Kaydet", dialog);
            type.GetMethod("ResetForm", flags)!.Invoke(page, null);
            await page.SetParametersAsync(ParameterView.Empty);
            Assert.DoesNotContain("<dialog", Html());
            Assert.Contains("Yeni tanım", Html());
        });
    }

    [Fact]
    public async Task ManagerTableOffersApprovalForPendingAlternativeUnitEntryOnly()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(DispatchProxy.Create<IOvertimeService, UnusedService>());
        services.AddSingleton<IToastService, ToastService>();
        services.AddSingleton<IJSRuntime, TestJs>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var entries = new List<OvertimeEntry>
            {
                new() { Id = 1, UnitId = 1, ApprovalUnitId = 3, ApprovalUnitName = "Özel Kalem", Status = OvertimeEntryStatus.Pending },
                new() { Id = 2, UnitId = 1, ApprovalUnitId = 3, Status = OvertimeEntryStatus.Approved },
                new() { Id = 3, UnitId = 1, ApprovalUnitId = 3, Status = OvertimeEntryStatus.Pending, PeriodId = 5 }
            };
            var root = renderer.BeginRenderingComponent(new OvertimeManagerTable(), ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(OvertimeManagerTable.Entries)] = entries }));
            await root.QuiescenceTask;
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("Onay birimi: Özel Kalem", html);
            Assert.Single(Regex.Matches(html, ">Onayla</button>"));
        });
    }

    [Theory]
    [InlineData(true, "6 saat")]
    [InlineData(false, "4 saat")]
    public async Task EarlierEndTimeShowsTheNextDayAndCountsOnlyWorkedHours(bool extraRange, string expectedDuration)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IToastService, ToastService>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var model = new OvertimeEntryInput { WorkDate = new(2026, 12, 29), Reason = "Gece görevi" };
            if (extraRange) model.Intervals.Add(new());
            var modal = new OvertimeEntryEditModal();
            typeof(OvertimeEntryEditModal).GetProperty("ToastService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(modal, provider.GetRequiredService<IToastService>());
            var root = renderer.BeginRenderingComponent(modal, ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(modal.Model)] = model, [nameof(modal.IsOpen)] = true
            }));
            await root.QuiescenceTask;
            var setTime = typeof(OvertimeEntryEditModal).GetMethod("SetTime", BindingFlags.Instance | BindingFlags.NonPublic)!;
            setTime.Invoke(modal, [model.Intervals.Last(), true, new ChangeEventArgs { Value = "22:00" }]);
            setTime.Invoke(modal, [model.Intervals.Last(), false, new ChangeEventArgs { Value = "02:00" }]);
            await modal.SetParametersAsync(ParameterView.Empty);
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains($">{expectedDuration}</strong>", html);
            Assert.Equal(model.WorkDate.AddDays(extraRange ? 0 : 1), model.EndWorkDate);
            Assert.Single(Regex.Matches(html, "Ertesi güne sarkıyor"));
            Assert.Contains("bg-info-subtle text-info-emphasis", html);
            Assert.Contains("30.12.2026 02:00", html);
            Assert.Equal(model.WorkDate.AddDays(1), model.LastWorkDate);

            setTime.Invoke(modal, [model.Intervals.Last(), false, new ChangeEventArgs { Value = "00:00" }]);
            await modal.SetParametersAsync(ParameterView.Empty);
            html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.DoesNotContain("Ertesi güne sarkıyor", html);
            Assert.Contains("Gece yarısında bitiyor", html);

            setTime.Invoke(modal, [model.Intervals.Last(), false, new ChangeEventArgs { Value = "23:00" }]);
            await modal.SetParametersAsync(ParameterView.Empty);
            html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.DoesNotContain("Ertesi güne sarkıyor", html);
            Assert.DoesNotContain("Gece yarısında bitiyor", html);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegatedEntryCanContinueAfterDraftAndSubmissionThenCloseWithoutKeepingTheSelection(bool extraRange)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IJSRuntime, TestJs>();
        services.AddSingleton<IToastService, ToastService>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = new OvertimePage();
            var service = DispatchProxy.Create<IOvertimeService, EntryService>();
            var stub = (EntryService)service;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(OvertimePage);
            type.GetProperty("Overtime", flags)!.SetValue(page, service);
            type.GetProperty("ToastService", flags)!.SetValue(page, provider.GetRequiredService<IToastService>());
            type.GetField("_workspace", flags)!.SetValue(page, stub.Workspace);
            type.GetField("_scope", flags)!.SetValue(page, "delegated");
            type.GetField("_busy", flags)!.SetValue(page, false);
            type.GetMethod("NewEntry", flags)!.Invoke(page, null);
            OvertimeEntryInput Edit() => (OvertimeEntryInput)type.GetField("_edit", flags)!.GetValue(page)!;
            var root = renderer.BeginRenderingComponent(page, ParameterView.Empty);
            await root.QuiescenceTask;
            string Html() => WebUtility.HtmlDecode(root.ToHtmlString());
            async Task Save(bool submit, bool keep)
            {
                await (Task)type.GetMethod("SaveEntry", flags)!.Invoke(page, [(submit, keep)])!;
                await page.SetParametersAsync(ParameterView.Empty);
            }

            Assert.Contains("Aynı personelle devam et", Html());
            Assert.DoesNotMatch("""id="ot-entry-continue"[^>]*checked""", Html());
            var first = Edit();
            first.PersonelIds.Add(7);
            first.WorkDate = new(2026, 12, 10);
            first.EndWorkDate = first.WorkDate;
            first.Reason = "İlk görev";
            first.NotifyByEmail = false;
            first.Intervals[0].Start = new(18, 0);
            await Save(false, true);
            Assert.NotSame(first, Edit());
            Assert.Equal([7], Edit().PersonelIds);
            Assert.Equal(first.WorkDate.AddDays(1), Edit().WorkDate);
            Assert.Equal(Edit().WorkDate, Edit().EndWorkDate);
            Assert.Equal("", Edit().Reason);
            Assert.False(Edit().NotifyByEmail);
            Assert.Equal(new TimeOnly(17, 0), Assert.Single(Edit().Intervals).Start);
            Assert.Contains("Ali Test", Html());
            Assert.Contains("Seçimi temizle", Html());
            Assert.Matches("""id="ot-entry-continue"[^>]*checked""", Html());

            Edit().Reason = "İkinci görev";
            if (extraRange) Edit().Intervals.Add(new() { Start = new(22, 0) });
            else Edit().EndWorkDate = Edit().WorkDate.AddDays(1);
            Edit().Intervals.Last().End = new(1, 0);
            await Save(true, true);
            Assert.Equal(first.WorkDate.AddDays(3), Edit().WorkDate);
            Assert.Equal([7], Edit().PersonelIds);
            Edit().Reason = "Üçüncü görev";
            await Save(true, false);
            Assert.DoesNotContain("ot-entry-continue", Html());
            Assert.Equal([false, true, true], stub.Submissions);
            type.GetMethod("NewEntry", flags)!.Invoke(page, null);
            Assert.Empty(Edit().PersonelIds);
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ContinueEntryRequiresSuccessfulSaveAndAuthorizationForTheWholeSelection(bool failed, bool revoked)
    {
        var page = new OvertimePage();
        var service = DispatchProxy.Create<IOvertimeService, EntryService>();
        var stub = (EntryService)service;
        stub.FailSave = failed;
        if (!revoked) stub.Workspace.DelegatedPeople.Add(new(8, "Ayşe Test", "", 2));
        var original = new OvertimeEntryInput
        {
            PersonelIds = [7, 8], Reason = "Gece görevi", WorkDate = new(2026, 12, 10), EndWorkDate = new(2026, 12, 11),
            Intervals = [new() { Start = new(20, 0), End = TimeOnly.MinValue }]
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(OvertimePage);
        type.GetProperty("Overtime", flags)!.SetValue(page, service);
        type.GetProperty("ToastService", flags)!.SetValue(page, new ToastService());
        type.GetField("_scope", flags)!.SetValue(page, "delegated");
        type.GetField("_busy", flags)!.SetValue(page, false);
        type.GetField("_editing", flags)!.SetValue(page, true);
        type.GetField("_edit", flags)!.SetValue(page, original);
        await (Task)type.GetMethod("SaveEntry", flags)!.Invoke(page, [(false, true)])!;
        var current = (OvertimeEntryInput)type.GetField("_edit", flags)!.GetValue(page)!;
        Assert.Equal(!revoked, (bool)type.GetField("_editing", flags)!.GetValue(page)!);
        if (failed || revoked)
            Assert.Same(original, current);
        else
        {
            Assert.Equal(original.EndWorkDate, current.WorkDate);
            Assert.Equal([7, 8], current.PersonelIds);
            Assert.Empty(current.Reason);
        }
    }

    public class EntryService : DispatchProxy
    {
        public bool FailSave { get; set; }
        public OvertimeWorkspace Workspace { get; } = new() { DelegatedPeople = [new(7, "Ali Test", "", 1)] };
        public List<bool> Submissions { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IOvertimeService.LoadAsync)) return Task.FromResult(Result.Success(Workspace));
            if (targetMethod?.Name != nameof(IOvertimeService.SaveEntriesAsync)) throw new InvalidOperationException(targetMethod?.Name);
            if (FailSave) return Task.FromResult(Result.Failure<List<int>>(Error.Validation("Kayıt oluşturulamadı.")));
            var input = (OvertimeEntryInput)args![0]!;
            Submissions.Add(input.Submit);
            return Task.FromResult(Result.Success(input.PersonelIds.ToList()));
        }
    }

    [Fact]
    public async Task DelegatedDeleteIsOnlyOfferedForUnissuedDraftsAndConfirmsPersonAndDate()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IJSRuntime, TestJs>();
        services.AddSingleton<IToastService, ToastService>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = new OvertimePage();
            var draft = new OvertimeEntry { Id = 1, PersonelId = 7, FullName = "Ali Test", WorkDate = new(2026, 12, 15) };
            var workspace = new OvertimeWorkspace
            {
                DelegatedPeople = [new(7, draft.FullName, "", 1)],
                Entries = [draft, new() { Id = 2, Status = OvertimeEntryStatus.Pending }, new() { Id = 3, PeriodId = 1 }]
            };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(OvertimePage).GetField("_workspace", flags)!.SetValue(page, workspace);
            typeof(OvertimePage).GetField("_scope", flags)!.SetValue(page, "delegated");
            typeof(OvertimePage).GetField("_busy", flags)!.SetValue(page, false);
            var modal = new ModalService();
            ModalRequest? confirmation = null;
            modal.OnShow += request => { confirmation = request; return Task.CompletedTask; };
            typeof(OvertimePage).GetProperty("ModalService", flags)!.SetValue(page, modal);
            var root = renderer.BeginRenderingComponent(page, ParameterView.Empty);
            await root.QuiescenceTask;
            Assert.Single(Regex.Matches(root.ToHtmlString(), ">Sil</button>"));
            await (Task)typeof(OvertimePage).GetMethod("DeleteDraft", flags)!.Invoke(page, [draft])!;
            Assert.NotNull(confirmation);
            Assert.Contains(draft.FullName, confirmation.Message);
            Assert.Contains("15.12.2026", confirmation.Message);
            Assert.True(confirmation.OnDeleteConfirmed.HasDelegate);
        });
    }

    [Fact]
    public async Task DelegatedPickerClearsASelectionWhenThePersonNoLongerHasEntries()
    {
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var picker = new OvertimeDelegatedReportPicker();
            var period = new OvertimePeriod { Id = 42, DelegatedReportPeople = [new(7, "Ali Test", "", 1)] };
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(OvertimeDelegatedReportPicker.Period)] = period
            });
            var root = renderer.BeginRenderingComponent(picker, parameters);
            await root.QuiescenceTask;
            string Html() => WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("id=\"ot-report-person-42\"", Html());
            Assert.Contains("Ali Test", Html());
            Assert.Matches("<button[^>]*disabled", Html());

            typeof(OvertimeDelegatedReportPicker).GetField("_personelId", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(picker, 7);
            await picker.SetParametersAsync(parameters);
            Assert.DoesNotMatch("<button[^>]*disabled", Html());
            period.DelegatedReportPeople = [new(8, "Ayşe Test", "", 2)];
            await picker.SetParametersAsync(parameters);
            Assert.DoesNotContain("Ali Test", Html());
            Assert.Contains("Ayşe Test", Html());
            Assert.Matches("<button[^>]*disabled", Html());

            period.DelegatedReportPeople.Clear();
            await picker.SetParametersAsync(parameters);
            Assert.DoesNotContain("<select", Html());
            Assert.DoesNotContain("<button", Html());
            Assert.Contains("mesai kaydı bulunmuyor", Html());
        });
    }

    [Fact]
    public async Task HrCollectionPreviewShowsActualCountsAndCancellationGuards()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IJSRuntime, TestJs>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = new OvertimeHrPage();
            void Set(string field, object? value) => typeof(OvertimeHrPage)
                .GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page, value);
            var start = new DateTime(2026, 11, 2);
            var period = new OvertimePeriod { Id = 1, Name = "Test", StartDate = start, EndDate = start.AddDays(6), AcceptedCount = 10, RecipientCount = 12 };
            var workspace = new OvertimeWorkspace { Periods = [period], Deliveries = [new() { PeriodId = 1, Status = OvertimeDeliveryStatus.Received }] };
            workspace.CancelledCalls.Add(new(2, "Eski dönem", start, start.AddDays(6), "Hatalı tarih", "ik", start, 10, 9));
            Set("_workspace", workspace);
            Set("_busy", false);
            var root = renderer.BeginRenderingComponent(page, ParameterView.Empty);
            await root.QuiescenceTask;
            string Html() => WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Matches("<input[^>]*role=\"switch\"[^>]*id=\"ot-collection-email\"[^>]*checked", Html());
            Assert.Contains("E-Posta Gönder", Html());
            Assert.DoesNotContain("Çağrıyı Aç ve Gönder", Html());
            Assert.Matches("<button[^>]*disabled[^>]*>Toplama Çağrısını Geri Çek", Html());
            Assert.Contains("Çizelgeyi Geri Al", Html());
            Assert.Contains("Hatalı tarih", Html());
            Assert.Contains("İptal Edildi", Html());
            workspace.Deliveries.Clear();
            var preview = new OvertimeCollectionPreview("Yeni dönem", start, start.AddDays(6), start.AddDays(8), 123, 3, 2, "private-token");
            Set("_preview", preview);
            await page.SetParametersAsync(ParameterView.Empty);
            var html = Html();
            Assert.DoesNotMatch("<button[^>]*disabled[^>]*>Toplama Çağrısını Geri Çek", html);
            Assert.Contains("123 kişiye", html);
            Assert.Contains("3 çalışanın", html);
            Assert.Contains("2 mükerrer", html);
            Assert.Contains("Çağrıyı Aç ve Gönder", html);
            Assert.DoesNotContain("private-token", html);
            Set("_preview", preview with { RecipientCount = 0 });
            await page.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("E-posta Göndermeden Aç", Html());
            Set("_sendCollectionEmail", false);
            Set("_preview", preview with { SendEmail = false, RecipientCount = 0, MissingCount = 0, DuplicateCount = 0 });
            await page.SetParametersAsync(ParameterView.Empty);
            Assert.DoesNotMatch("<input[^>]*id=\"ot-collection-email\"[^>]*checked", Html());
            Assert.Contains("Kimseye e-posta gönderilmeyecek.", Html());
            Assert.DoesNotContain("Geçerli alıcı bulunamadı", Html());
            Assert.Contains("E-posta Göndermeden Aç", Html());
            Set("_preview", null);
            Set("_reopenPeriod", period);
            Set("_undoAction", Enum.Parse(typeof(OvertimeHrPage).GetNestedType("UndoAction", BindingFlags.NonPublic)!, "CancelCall"));
            await page.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("İptal e-postası gönderilmeyecek.", Html());
            Assert.DoesNotContain("10 adrese iptal e-postası", Html());
            Set("_sendCollectionEmail", true);
            await page.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("10 adrese iptal e-postası", Html());
            period.QueuedCount = 2;
            await page.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("Kuyrukta 2", Html());
            Assert.Contains("Kuyrukta bekleyen çağrı e-postaları durdurulacak.", Html());
            Assert.Contains("Mesai kayıtları ve onayları korunacak", Html());
            Assert.Matches("<button[^>]*disabled[^>]*>\\s*Toplama Çağrısını Geri Çek", Html());
        });
    }

    [Fact]
    public async Task HrCollectionShowsOnlyNonzeroStatusCountsForUnitsWithoutApprovals()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IJSRuntime, TestJs>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = new OvertimeHrPage();
            var workspace = new OvertimeWorkspace
            {
                Periods = [new() { Id = 1, Status = OvertimePeriodStatus.Collecting }],
                Deliveries =
                [
                    new() { PeriodId = 1, PendingEntryCount = 2, DraftEntryCount = 1, CorrectionEntryCount = 3 },
                    new() { PeriodId = 1, RejectedEntryCount = 4 },
                    new() { PeriodId = 1 },
                    new() { PeriodId = 1, ApprovedEntryCount = 1, RejectedEntryCount = 5 }
                ]
            };
            typeof(OvertimeHrPage).GetField("_workspace", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page, workspace);
            var root = renderer.BeginRenderingComponent(page, ParameterView.Empty);
            await root.QuiescenceTask;
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("2 kayıt yönetici onayında · 1 kayıt taslak · 3 kayıt düzeltme bekliyor", html);
            Assert.Contains("4 kayıt reddedildi", html);
            Assert.DoesNotContain("0 kayıt", html);
            Assert.DoesNotContain("5 kayıt reddedildi", html);
            Assert.DoesNotContain("Onaylı mesai kaydı yok", html);
            Assert.Contains("Mesai kaydı yok", html);
            Assert.Single(Regex.Matches(html, "Çizelgeyi Sabitle ve Aç"));
        });
    }

    [Fact]
    public async Task HrPeriodTablesAndCollectionCardsRenderWhenDateFilterChanges()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IJSRuntime, TestJs>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = new OvertimeHrPage();
            var workspace = new OvertimeWorkspace();
            typeof(OvertimeHrPage).GetField("_workspace", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page, workspace);
            var root = renderer.BeginRenderingComponent(page, ParameterView.Empty);
            await root.QuiescenceTask;
            var today = DateTime.Today;
            var monthEnd = new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));
            Assert.Matches($"id=\"ot-end\"[^>]*value=\"{monthEnd:yyyy-MM-dd}\"", root.ToHtmlString());

            var start = new DateTime(2026, 11, 2);
            workspace.Periods.Add(new() { Id = 1, Name = "First period", StartDate = start, EndDate = start.AddDays(6),
                Status = OvertimePeriodStatus.Finalized, SignedFileName = "imza.pdf" });
            workspace.Periods.Add(new() { Id = 2, Name = "Second period", StartDate = start.AddDays(7), EndDate = start.AddDays(13),
                Status = OvertimePeriodStatus.Finalized });
            workspace.Periods.Add(new() { Id = 3, Name = "Collecting period", StartDate = start.AddDays(21), EndDate = start.AddDays(27),
                Status = OvertimePeriodStatus.Collecting });
            workspace.Periods.Add(new() { Id = 4, Name = "Signature period", StartDate = start.AddDays(14), EndDate = start.AddDays(20),
                Status = OvertimePeriodStatus.AwaitingSignature });
            await page.SetParametersAsync(ParameterView.Empty);
            var html = root.ToHtmlString();
            var panels = Regex.Matches(html, @"<details\b(?<attrs>[^>]*)>\s*<summary\b[^>]*>\s*<strong\b[^>]*>(?<name>[^<]+)")
                .Select(match => (match.Groups["name"].Value.Trim(), Regex.IsMatch(match.Groups["attrs"].Value, @"\sopen\b")));
            var expected = new[] { ("Collecting period", true), ("Signature period", true), ("Second period", false), ("First period", false) };
            Assert.Equal(expected.Concat(expected), panels);
            Assert.Contains("İmzalı Belgeyi Değiştir", WebUtility.HtmlDecode(html));
            Assert.Contains("İmzalı Belge Yükle", WebUtility.HtmlDecode(html));

            workspace.Periods.RemoveAt(0);
            await page.SetParametersAsync(ParameterView.Empty);
            html = root.ToHtmlString();
            Assert.DoesNotContain("First period", html);
            Assert.DoesNotContain("İmzalı Belgeyi Değiştir", WebUtility.HtmlDecode(html));
            Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "Second period").Count);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("imza.pdf")]
    public async Task FinalizedReportOffersDownloadOnlyWithAnArchivedFile(string? fileName)
    {
        var report = new OvertimeReport { CanSeeSummary = true,
            Period = new() { Status = OvertimePeriodStatus.Finalized, SignedFileName = fileName } };
        var html = await RenderAsync(report, 1);
        Assert.Equal(fileName is not null, html.Contains("İmzalı Belgeyi İndir"));
        Assert.Equal(fileName is null, html.Contains("Henüz imzalı belge yüklenmedi."));
    }

    [Theory]
    [InlineData(1, "Kadrolu Test", "1:30")]
    [InlineData(2, "Harici Test", "3:30")]
    [InlineData(0, "Tipsiz Test", "1:00")]
    public async Task PrintableChartContainsOnlySelectedPersonnelGroupAndItsTotal(int group, string expectedName, string total)
    {
        var report = new OvertimeReport { CanSeeSummary = true, Period = new() { Id = 1, StartDate = new(2026, 10, 26), EndDate = new(2026, 11, 1) } };
        foreach (var (id, name, type, minutes) in new (int, string, PersonelTipi?, int)[]
        {
            (1, "Kadrolu Test", PersonelTipi.Kadrolu, 90), (2, "Harici Test", PersonelTipi.KadroHarici, 210), (3, "Tipsiz Test", null, 60)
        })
        {
            report.Results.Add(new() { PersonelId = id, FullName = name, PersonnelType = type, KadroHariciKurum = type == PersonelTipi.KadroHarici ? "Kurum A" : null, RoundedMinutes = minutes, WeeksJson = "[]" });
            report.Entries.Add(new() { PersonelId = id, FullName = name, PersonnelType = type, Title = "Uzman", NormalWeeklyMinutes = 2400, Reason = "Görev" });
        }
        var html = await RenderAsync(report, group);
        Assert.Contains(expectedName, html);
        foreach (var other in new[] { "Kadrolu Test", "Harici Test", "Tipsiz Test" }.Where(x => x != expectedName))
            Assert.DoesNotContain(other, html);
        Assert.Matches($"<th[^>]*>{System.Text.RegularExpressions.Regex.Escape(total)}</th>", html);
        Assert.Equal(group == 1, html.Contains("/images/tskgv-amblem.png"));
        Assert.Equal(group == 1, html.Contains("S02.FR22/R0/09.09.2024"));
        Assert.DoesNotContain("S02.FR21/R0/09.09.2024", html);
        if (group == 1)
            Assert.Contains("FAZLA ÇALIŞMA ONAY BELGESİ", html);
        if (group == 2)
        {
            Assert.Contains("KADRO HARİCİ PERSONEL FAZLA ÇALIŞMA ÇİZELGESİ", html);
            Assert.Contains("Kurum A kurumuna iletilmek üzere", html);
            Assert.DoesNotContain("ücretlerinin ödenmesini arz ederim", html);
        }
    }

    [Theory]
    [InlineData("kurum a", "Harici A", "Harici B", "1:30")]
    [InlineData("Kurum B", "Harici B", "Harici A", "3:30")]
    public async Task ExternalChartPrintsOnlySelectedInstitution(string institution, string included, string excluded, string total)
    {
        var report = new OvertimeReport { CanSeeSummary = true };
        report.Results.Add(new() { PersonelId = 1, FullName = "Harici A", PersonnelType = PersonelTipi.KadroHarici, KadroHariciKurum = "Kurum A", RoundedMinutes = 90 });
        report.Results.Add(new() { PersonelId = 2, FullName = "Harici B", PersonnelType = PersonelTipi.KadroHarici, KadroHariciKurum = "Kurum B", RoundedMinutes = 210 });
        var html = await RenderAsync(report, 2, institution);
        Assert.Contains(included, html);
        Assert.DoesNotContain(excluded, html);
        Assert.Matches($"<th[^>]*>{total}</th>", html);
    }

    [Fact]
    public async Task InstitutionIsRequiredForExternalPrintout()
    {
        var report = new OvertimeReport { CanSeeSummary = true };
        report.Results.Add(new() { PersonelId = 1, FullName = "Eksik Kurum", PersonnelType = PersonelTipi.KadroHarici, RoundedMinutes = 90 });
        var html = await RenderAsync(report, 2);
        Assert.Contains("Kurum bilgisi eksik", html);
        Assert.Matches("<button[^>]*disabled[^>]*>Yazdır</button>", html);
    }

    [Fact]
    public async Task DelegatedReportShowsStatusCountsInsteadOfAnEmptyUnitSheet()
    {
        var report = new OvertimeReport
        {
            Period = new() { Name = "Aralık", StartDate = new(2026, 11, 23), EndDate = new(2026, 12, 27) },
            PersonelName = "Örnek Personel", DelegateName = "Yetkili Test",
            EntryStatusCounts = { [OvertimeEntryStatus.Pending] = 8, [OvertimeEntryStatus.Correction] = 2 }
        };
        var html = await RenderAsync(report, 1);
        Assert.Contains("Aralık — Fazla Mesai Çizelgesi", html);
        Assert.Contains("Örnek Personel", html);
        Assert.Contains("23.11.2026 – 27.12.2026", html);
        Assert.Contains("Henüz onaylanmış fazla mesai kaydı bulunmamaktadır.", html);
        Assert.Matches("Yönetici onayında — <strong[^>]*>8 kayıt", html);
        Assert.Matches("Düzeltme bekliyor — <strong[^>]*>2 kayıt", html);
        Assert.Contains("Yönetici onayından sonra", html);
        Assert.DoesNotContain("Taslak", html);
        Assert.DoesNotContain("Birim Çizelgesi", html);
        Assert.DoesNotContain("ot-signatures", html);
        Assert.Matches("<button[^>]*disabled[^>]*>Yazdır</button>", html);
    }

    [Fact]
    public async Task PersonalReportDistinguishesNoEntriesFromRejectedEntries()
    {
        var report = new OvertimeReport();
        var html = await RenderAsync(report, 1);
        Assert.Contains("Bu dönemde fazla mesai kaydı bulunmamaktadır.", html);
        Assert.DoesNotContain("Birim Çizelgesi", html);
        report.EntryStatusCounts[OvertimeEntryStatus.Rejected] = 1;
        html = await RenderAsync(report, 1);
        Assert.Matches("Reddedildi — <strong[^>]*>1 kayıt", html);
        Assert.DoesNotContain("Yönetici onayından sonra", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalChartShowsDeputySignatureOnlyWhenHierarchyHasDeputy(bool hasDeputy)
    {
        var date = new DateTime(2026, 11, 23);
        var report = new OvertimeReport { IsPreview = true, Period = new() { StartDate = date, EndDate = date.AddDays(6) } };
        report.Entries.Add(new() { PersonelId = 127, UnitId = 1, FullName = "Personel Test", WorkDate = date });
        report.UnitSignatures[1] = new() { ManagerName = "Direktör Test", ManagerDuty = "Direktör", DeputyGeneralManagerName = hasDeputy ? "GMY Test" : null };
        var html = await RenderAsync(report, 1);
        Assert.Contains("Direktör Test", html);
        Assert.DoesNotMatch("<button[^>]*disabled[^>]*>Yazdır</button>", html);
        Assert.DoesNotContain("Henüz onaylanmış", html);
        Assert.DoesNotContain("Bağlı GMY tanımlanmamış", html);
        Assert.DoesNotContain("ÖNİZLEME", html);
        if (hasDeputy)
        {
            Assert.Contains("GMY Test", html);
            Assert.Contains("Genel Müdür Yardımcısı", html);
        }
        else Assert.DoesNotContain("Genel Müdür Yardımcısı", html);
    }

    [Theory]
    [InlineData(8, 8, 1)]
    [InlineData(8, 9, 2)]
    [InlineData(null, null, 1)]
    public async Task DelegatedChartPrintsOneSignatureForSameManagerAndKeepsDistinctPeopleWithSameName(
        int? delegateId, int? managerId, int expectedCount)
    {
        var date = new DateTime(2026, 12, 17);
        var report = new OvertimeReport
        {
            Period = new() { StartDate = date, EndDate = date },
            DelegatePersonelId = delegateId, DelegateName = "Amir Test", DelegateDuty = "Özel Kalem Müdürü",
            EntrySigners = { [93] = new(delegateId, "Amir Test", "Özel Kalem Müdürü") },
            Entries = [new() { PersonelId = 93, UnitId = 1, ApprovalUnitId = 2, WorkDate = date }],
            UnitSignatures = { [2] = new() { ManagerId = managerId, ManagerName = "Amir Test",
                ManagerDuty = "Özel Kalem Müdürü", HomeUnitDeputies = { [1] = new(12, "Üst Test", "Genel Müdür Yardımcısı") } } }
        };
        var html = await RenderAsync(report, 1);
        Assert.Equal(expectedCount, Regex.Matches(html, "Amir Test").Count);
        Assert.Equal(expectedCount, Regex.Matches(html, "Özel Kalem Müdürü").Count);
        Assert.Single(Regex.Matches(html, "Üst Test"));
    }

    [Fact]
    public async Task PersonalChartSeparatesApprovalUnitsAndRetainsHomeUnit()
    {
        var date = new DateTime(2026, 11, 23);
        var report = new OvertimeReport { Period = new() { StartDate = date, EndDate = date.AddDays(6) } };
        report.Entries.Add(new() { PersonelId = 93, UnitId = 1, UnitName = "İdari İşler", WorkDate = date, Reason = "İlk görev" });
        report.Entries.Add(new() { PersonelId = 93, UnitId = 1, UnitName = "İdari İşler", ApprovalUnitId = 2,
            ApprovalUnitName = "Özel Kalem", WorkDate = date.AddDays(1), Reason = "İkinci görev" });
        report.UnitSignatures[1] = new() { ManagerName = "İlk amir" };
        report.UnitSignatures[2] = new() { ManagerName = "İkinci amir", DeputyGeneralManagerName = "Alternatif birimin GMY'si",
            HomeUnitDeputies = { [1] = new(12, "Üst amir", "Genel Müdür Yardımcısı") } };
        var sheets = (await RenderAsync(report, 1)).Split("AYLIK FAZLA ÇALIŞMA ÇİZELGESİ");
        Assert.Equal(3, sheets.Length);
        Assert.Contains("İlk görev", sheets[1]);
        Assert.Contains("İlk amir", sheets[1]);
        Assert.DoesNotContain("İkinci", sheets[1]);
        Assert.Contains("Birimi: İdari İşler", sheets[2]);
        Assert.Contains("Onay birimi: Özel Kalem", sheets[2]);
        Assert.Contains("İkinci görev", sheets[2]);
        Assert.Contains("İkinci amir", sheets[2]);
        Assert.Contains("Üst amir", sheets[2]);
        Assert.DoesNotContain("Alternatif birimin GMY'si", sheets[2]);
        Assert.DoesNotContain("İlk", sheets[2]);
    }

    [Fact]
    public async Task AlternativeSheetsUseEachWorkersDelegateAndHomeDeputyInOrder()
    {
        var report = new OvertimeReport
        {
            Entries = [
                new() { PersonelId = 1, FullName = "Ali", UnitId = 10, ApprovalUnitId = 30 },
                new() { PersonelId = 2, FullName = "Burcu", UnitId = 20, ApprovalUnitId = 30 }
            ],
            EntrySigners = { [1] = new(3, "Giriş yetkilisi", "Uzman") },
            UnitSignatures = { [30] = new() {
                ManagerId = 4, ManagerName = "Alternatif amir", DeputyGeneralManagerName = "Yanlış GMY",
                HomeUnitDeputies = { [10] = new(5, "Asıl GMY", "Genel Müdür Yardımcısı"), [20] = null }
            } }
        };
        var html = await RenderAsync(report, 1);
        var sheets = html.Split("AYLIK FAZLA ÇALIŞMA ÇİZELGESİ");
        Assert.DoesNotContain("Yanlış GMY", html);
        Assert.Matches("(?s)Giriş yetkilisi.*Alternatif amir.*Asıl GMY", sheets[1]);
        Assert.Contains("Alternatif amir", sheets[2]);
        Assert.DoesNotContain("Giriş yetkilisi", sheets[2]);
        Assert.DoesNotContain("Genel Müdür Yardımcısı", sheets[2]);
    }

    [Fact]
    public async Task AlternativeSheetUsesSelectedSignerRegardlessOfViewerAndAvoidsDuplicateDeputy()
    {
        var report = new OvertimeReport
        {
            Entries = [new() { PersonelId = 1, UnitId = 10, ApprovalUnitId = 30 }],
            DelegatePersonelId = 3, DelegateName = "Birinci Yetkili",
            EntrySigners = { [1] = new(4, "İkinci Yetkili", "Uzman") },
            UnitSignatures = { [30] = new() { HomeUnitDeputies = { [10] = new(5, "Üst Amir", "Genel Müdür Yardımcısı") } } }
        };
        var html = await RenderAsync(report, 1);
        Assert.DoesNotContain("Birim yöneticisi tanımlanmamış", html);
        Assert.Single(Regex.Matches(html, "Üst Amir"));
        Assert.DoesNotContain("Birinci Yetkili", html);
        Assert.Single(Regex.Matches(html, "İkinci Yetkili"));

        report.EntrySigners[1] = new(5, "Üst Amir", "Genel Müdür Yardımcısı");
        html = await RenderAsync(report, 1);
        Assert.Single(Regex.Matches(html, "Üst Amir"));
        Assert.DoesNotContain("Yetkili", html);
    }

    [Fact]
    public async Task MonthlySheetsShowEachPersonsNameAndDocumentNumber()
    {
        var report = new OvertimeReport
        {
            DelegatePersonelId = 8, DelegateName = "Yetkili Test",
            Entries = [
                new() { PersonelId = 76, FullName = "Ali Yılmaz", UnitId = 1 },
                new() { PersonelId = 93, FullName = "Deniz Aydın", UnitId = 1 }
            ]
        };

        var html = await RenderAsync(report, 1);
        var names = Regex.Matches(html, "data-person=\"([^\"]+)\"");
        Assert.Equal(["Ali Yılmaz", "Deniz Aydın"], names.Select(x => x.Groups[1].Value));
        Assert.Equal(2, Regex.Matches(html, @"<footer[^>]*>S02\.FR21/R0/09\.09\.2024</footer>").Count);
        Assert.DoesNotContain("S02.FR22/R0/09.09.2024", html);
    }

    [Fact]
    public async Task DelegatedChartOnlyListsRecordedDaysInDateOrderAndKeepsPeriodAndTotals()
    {
        var monday = new DateTime(2026, 11, 23);
        var report = new OvertimeReport
        {
            Period = new() { StartDate = monday, EndDate = monday.AddDays(6) },
            DelegatePersonelId = 8, DelegateName = "Yetkili Test",
            Entries = [
                new() { PersonelId = 76, UnitId = 1, WorkDate = monday.AddDays(5),
                    Intervals = [new() { StartMinute = 600, EndMinute = 780 }] },
                new() { PersonelId = 76, UnitId = 1, WorkDate = monday.AddDays(1),
                    Intervals = [new() { StartMinute = 1020, EndMinute = 1080 }] }
            ]
        };

        var html = await RenderAsync(report, 1);
        Assert.Contains("23.11.2026 – 29.11.2026", html);
        var days = Regex.Matches(html, @"<td[^>]*>(\d{2}\.\d{2}\.\d{4})</td>");
        Assert.Equal(["24.11.2026", "28.11.2026"], days.Select(x => x.Groups[1].Value));
        Assert.Matches(@"GENEL TOPLAM</th>\s*<td[^>]*>4:00</td>\s*<td[^>]*>3:45</td>", html);
    }

    [Theory]
    [InlineData(0, false, "3:00", false)]
    [InlineData(5, false, "2:45", true)]
    [InlineData(6, false, "2:45", true)]
    [InlineData(0, true, "2:45", true)]
    public async Task DailyChartShowsGrossAndNetAndShadesWeekendsAndPublicHolidays(int dayOffset, bool holiday, string net, bool shaded)
    {
        var monday = new DateTime(2026, 11, 23);
        var day = monday.AddDays(dayOffset);
        var report = new OvertimeReport { Period = new() { StartDate = monday, EndDate = monday.AddDays(6) } };
        if (holiday) report.PublicHolidays.Add(day);
        report.Entries.Add(new() { PersonelId = 127, UnitId = 1, WorkDate = day, FullName = "Personel Test",
            Intervals = [new() { StartMinute = 1020, EndMinute = 1200 }] });
        var html = await RenderAsync(report, 1);
        Assert.Contains("Brüt Süre", html);
        Assert.Contains("Net Süre", html);
        Assert.Equal(shaded, html.Contains("ot-weekend-or-holiday"));
        Assert.Matches($"<td[^>]*>3:00</td>\\s*<td[^>]*>{net}</td>", html);
    }

    [Fact]
    public async Task HrCalculationViewShowsAllPersonnelAcrossGroupsAndInstitutions()
    {
        var report = new OvertimeReport { CanSeeSummary = true };
        report.Results.AddRange([
            new() { FullName = "Kadrolu Örnek", PersonnelType = PersonelTipi.Kadrolu },
            new() { FullName = "Birinci Kurum Örnek", PersonnelType = PersonelTipi.KadroHarici, KadroHariciKurum = "Kurum A" },
            new() { FullName = "İkinci Kurum Örnek", PersonnelType = PersonelTipi.KadroHarici, KadroHariciKurum = "Kurum B" }
        ]);

        var html = await RenderAsync(report, 2, "Kurum A", calculationsOnly: true);
        var heading = html.IndexOf("Tüm Personelin Hesaplama Ayrıntıları", StringComparison.Ordinal);
        Assert.True(heading >= 0);
        Assert.Contains("Kadrolu Örnek", html[heading..]);
        Assert.Contains("Birinci Kurum Örnek", html[heading..]);
        Assert.Contains("İkinci Kurum Örnek", html[heading..]);
        Assert.DoesNotContain(">Yazdır</button>", html);
    }

    [Fact]
    public async Task ApprovalListShowsEachReasonOncePerPersonInWorkDateOrder()
    {
        var date = new DateTime(2026, 12, 1);
        var report = new OvertimeReport { CanSeeSummary = true };
        report.Results.AddRange([
            new() { PersonelId = 1, FullName = "Ali", PersonnelType = PersonelTipi.Kadrolu, RoundedMinutes = 180 },
            new() { PersonelId = 2, FullName = "Ayşe", PersonnelType = PersonelTipi.Kadrolu, RoundedMinutes = 60 }
        ]);
        report.Entries.AddRange([
            new() { PersonelId = 1, WorkDate = date.AddDays(2), Reason = "İZİN  KAYITLARI." },
            new() { PersonelId = 1, WorkDate = date, Reason = " İzin\tkayıtları " },
            new() { PersonelId = 1, WorkDate = date.AddDays(1), Reason = "Bordro kontrolü" },
            new() { PersonelId = 1, WorkDate = date.AddDays(3), Reason = "  " },
            new() { PersonelId = 2, WorkDate = date, Reason = "İzin kayıtları" }
        ]);

        var html = await RenderAsync(report, 1);
        var reasons = Regex.Matches(html, """<td class="ot-reason"[^>]*>(.*?)</td>""", RegexOptions.Singleline);
        Assert.Equal(["İzin kayıtları; Bordro kontrolü", "İzin kayıtları"], reasons.Select(x => x.Groups[1].Value));
    }

    [Fact]
    public async Task ApprovalListSortsByDisplayedDurationInDescendingNumericOrder()
    {
        var report = new OvertimeReport { CanSeeSummary = true };
        report.Results.AddRange([
            new() { FullName = "Dokuz Saat", PersonnelType = PersonelTipi.Kadrolu, RoundedMinutes = 540 },
            new() { FullName = "On Saat", PersonnelType = PersonelTipi.Kadrolu, RoundedMinutes = 600 },
            new() { FullName = "Dokuz Buçuk Saat", PersonnelType = PersonelTipi.Kadrolu, RoundedMinutes = 570 }
        ]);

        var html = await RenderAsync(report, 1);
        Assert.Matches(@"(?s)<tbody[^>]*>.*On Saat.*Dokuz Buçuk Saat.*Dokuz Saat.*</tbody>", html);
    }

    private static async Task<string> RenderAsync(OvertimeReport report, int group, string? institution = null, bool calculationsOnly = false)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IComponentActivator>(new ReportActivator(report, group, institution, calculationsOnly));
        services.AddSingleton(DispatchProxy.Create<IOvertimeService, UnusedService>());
        services.AddSingleton<IToastService, ToastService>();
        services.AddSingleton<IJSRuntime, TestJs>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(OvertimeReportPage), ParameterView.Empty);
            await root.QuiescenceTask;
            return WebUtility.HtmlDecode(root.ToHtmlString());
        });
    }

    private sealed class ReportActivator(OvertimeReport report, int group, string? institution, bool calculationsOnly) : IComponentActivator
    {
        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)Activator.CreateInstance(componentType)!;
            if (component is OvertimeReportPage page)
            {
                page.PersonnelGroup = group;
                page.Institution = institution;
                page.CalculationsOnly = calculationsOnly;
                typeof(OvertimeReportPage).GetField("_report", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page, report);
            }
            return component;
        }
    }

#pragma warning disable BL0006 // Render the interactive page without a browser or JS lifecycle.
    private sealed class TestRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : StaticHtmlRenderer(services, loggerFactory)
    {
        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId,
            IComponentActivator componentActivator, IComponentRenderMode renderMode) => componentActivator.CreateInstance(componentType);
    }
#pragma warning restore BL0006

    public class UnusedService : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new InvalidOperationException(targetMethod?.Name);
    }
    private sealed class TestJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<T>(identifier, args);
    }
}
