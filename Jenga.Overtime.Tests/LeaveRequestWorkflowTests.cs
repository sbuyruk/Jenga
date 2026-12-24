using Jenga.DataAccess.Data;
using Jenga.DataAccess.Services.Common;
using Jenga.DataAccess.Services.IKYS;
using Jenga.Models.Common;
using Jenga.Models.Enums;
using Jenga.Models.IKYS;
using Jenga.Utility.Logging;
using Jenga.Utility.Results;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;
using Status = Jenga.Models.IKYS.IzinTalep.OnayDurumuTipi;

namespace Jenga.Overtime.Tests;

public sealed class LeaveRequestWorkflowTests
{
    private static readonly DateTime Friday = new(2026, 11, 13);
    private static readonly DateTime EntitlementStart = new(2018, 3, 1);

    [Fact]
    public async Task DashboardShowsOnlyActiveUnpostedLeaveAwaitingActionIncludingLegacyRows()
    {
        await using var data = await TestData.CreateAsync();
        await using var db = data.CreateDbContext();
        IzinTalep RequestRow(Status? status, bool active, string label) => new()
        {
            PersonelId = 2, IzinTipi = (int)LeaveType.Paid, OnayDurumu = status, Aktif = active, Sure = label
        };
        db.IzinTalep_Table.AddRange(Enum.GetValues<Status>().Select(status => RequestRow(status, true, status.ToString())));
        var posted = RequestRow(null, true, "posted");
        db.IzinTalep_Table.AddRange(posted, RequestRow(null, true, "legacy"), RequestRow(Status.IslemBekliyor, false, "inactive"));
        await db.SaveChangesAsync();
        db.IzinHareket_Table.Add(new IzinHareket { IzinTalepId = posted.Id, PersonelId = 2 });
        await db.SaveChangesAsync();

        var service = new IzinTalepService(data, NullLogService.Instance);
        var rows = Success(await service.GetBekleyenTaleplerAsync());
        Assert.Equal(new[] { "legacy", "DilekceBekleniyor", "KontrolEdildi", "IslemBekliyor" }, rows.Select(row => row.Sure));
        Assert.All(rows, row => Assert.Equal("Personel employee", row.PersonelAdSoyad));
    }

    [Theory]
    [InlineData(LeaveType.Paternity)]
    [InlineData(LeaveType.Marriage)]
    [InlineData(LeaveType.Bereavement)]
    public async Task CalendarLeaveCountsBothDatesAndWeekend(LeaveType type)
    {
        await using var data = await TestData.CreateAsync();
        var service = data.Service("employee");
        var input = Request(type, Friday, Friday.AddDays(3));

        Assert.Equal("1", Success(await service.CalculateAsync(Request(type, Friday, Friday), false)).Duration);
        Assert.Equal("4", Success(await service.CalculateAsync(input, false)).Duration);
        var id = Success(await service.SaveAsync(input, false)).Id;
        var row = Success(await service.DetailAsync(id, false)).Row;
        Assert.Equal("4", row.Duration);
        Assert.Equal(Status.IslemBekliyor, row.Status);
        Assert.Equal("İzin " + (int)type, Assert.Single(Success(await service.ListAsync(false, LeaveListFilter.General, null, 0)).Items).TypeName);
    }

    [Fact]
    public async Task CompleteTableListKeepsPersonnelAndStatusScopeAcrossPages()
    {
        await using var data = await TestData.CreateAsync();
        var size = ILeaveRequestWorkflow.PageSize;
        await using (var db = data.CreateDbContext())
        {
            db.IzinTalep_Table.AddRange(Enumerable.Range(0, size + 2).Select(day => new IzinTalep
            {
                PersonelId = 2, Aktif = true, IzinTipi = (int)LeaveType.Paternity,
                BaslangicTarihi = Friday.AddDays(day), OnayDurumu = Status.IslemBekliyor
            }));
            db.IzinTalep_Table.AddRange(
                new IzinTalep { PersonelId = 3, Aktif = true, IzinTipi = (int)LeaveType.Paternity, OnayDurumu = Status.IslemBekliyor },
                new IzinTalep { PersonelId = 2, Aktif = true, IzinTipi = (int)LeaveType.Personal, OnayDurumu = Status.KontrolEdildi });
            await db.SaveChangesAsync();
        }

        var employee = data.Service("employee");
        var complete = Success(await employee.ListAsync(false, LeaveListFilter.General, Status.IslemBekliyor));
        var firstPage = Success(await employee.ListAsync(false, LeaveListFilter.General, Status.IslemBekliyor, 0));
        Assert.Equal(size + 2, complete.Total);
        Assert.Equal(size + 2, complete.Items.Count);
        Assert.Equal(complete.Items.Take(size).Select(x => x.Id), firstPage.Items.Select(x => x.Id));
        Assert.All(complete.Items, row => Assert.Equal("Personel employee", row.Person));
        Assert.True((await employee.ListAsync(true, LeaveListFilter.All, null)).IsFailure);
    }

    [Fact]
    public async Task DecisionHistoryUsesTheCurrentPeriodForTheRequestsGroup()
    {
        var today = DateTime.Today;
        await using var data = await TestData.CreateAsync();
        await using var db = data.CreateDbContext();
        IzinDonem Period(int id, LeaveType type, int start, int end, int person = 2) => new()
        {
            Id = id, PersonelId = person, IzinTipi = (int)type, BaslangicTarihi = today.AddDays(start), BitisTarihi = today.AddDays(end)
        };
        IzinHareket Movement(int id, LeaveType type, int? period, DateTime start, int person = 2) => new()
        {
            Id = id, PersonelId = person, IzinTipi = (int)type, IzinDonemId = period, BaslangicTarihi = start
        };
        db.IzinDonem_Table.AddRange(
            Period(1, LeaveType.Paid, -60, 0), Period(2, LeaveType.Paid, -3, 10),
            Period(3, LeaveType.Personal, 0, 30), Period(4, LeaveType.Paid, -100, -61),
            Period(5, LeaveType.Paid, -60, 0, person: 3));
        db.IzinTalep_Table.AddRange(
            StoredRequest(1, LeaveType.Unpaid, Status.IslemBekliyor, "1", today.AddDays(-80)),
            StoredRequest(2, LeaveType.Personal, Status.KontrolEdildi, "01:00", today),
            StoredRequest(3, LeaveType.Paid, Status.Reddedildi, "1", today));
        db.IzinHareket_Table.AddRange(Enumerable.Range(1, 12).Select(id => Movement(id, LeaveType.Paid, 1, today.AddDays(id - 12))));
        db.IzinHareket_Table.AddRange(
            Movement(13, LeaveType.Paid, 1, today.AddDays(1)), Movement(14, LeaveType.Personal, 3, today),
            Movement(15, LeaveType.Paid, 2, today), Movement(16, LeaveType.Unpaid, 1, today),
            Movement(17, LeaveType.Paid, null, today), Movement(18, LeaveType.Paid, 1, today, person: 3),
            Movement(19, LeaveType.Paid, 1, new DateTime(today.Year - 31, 12, 31)));
        await db.SaveChangesAsync();

        var office = data.Service("office", manage: true);
        var general = Success(await office.DetailAsync(1, true, includeDecisionHistory: true));
        Assert.Equal(new[] { 2, 1, 4 }, general.Periods.Select(p => p.Id));
        Assert.Equal(1, general.DecisionPeriod?.Id);
        Assert.Equal(Enumerable.Range(1, 13).Reverse(), general.Movements.Select(m => m.Id));
        Assert.Equal(13, Assert.Single(general.Movements, m => m.Start > general.DecisionPeriod!.BitisTarihi).Id);

        var personal = Success(await office.DetailAsync(2, true, includeDecisionHistory: true));
        Assert.Equal(3, Assert.Single(personal.Periods).Id);
        Assert.Equal(14, Assert.Single(personal.Movements).Id);
        Assert.Equal(3, personal.DecisionPeriod?.Id);

        var employee = data.Service("employee");
        foreach (var ordinary in new[] { Success(await employee.DetailAsync(1, false)), Success(await office.DetailAsync(1, true)),
                     Success(await office.DetailAsync(3, true, includeDecisionHistory: true)) })
        {
            Assert.Null(ordinary.DecisionPeriod);
            Assert.Equal(10, ordinary.Movements.Count);
            Assert.Equal(4, ordinary.Periods.Count);
        }

        var personalPeriod = await db.IzinDonem_Table.FindAsync(3);
        personalPeriod!.BaslangicTarihi = today.AddDays(1);
        await db.SaveChangesAsync();
        var noCurrent = Success(await office.DetailAsync(2, true, includeDecisionHistory: true));
        Assert.Single(noCurrent.Periods);
        Assert.Null(noCurrent.DecisionPeriod);
        Assert.Empty(noCurrent.Movements);

        db.IsBilgileri_Table.Remove(await db.IsBilgileri_Table.SingleAsync(job => job.PersonelId == 2));
        await db.SaveChangesAsync();
        Assert.Equal("General.NotFound", (await office.DetailAsync(1, true, includeDecisionHistory: true)).Error.Code);
    }

    [Fact]
    public async Task OfficeListDetailsAndDecisionsUseTheSameWorkingPersonnelScope()
    {
        await using var data = await TestData.CreateAsync();
        await using (var db = data.CreateDbContext())
        {
            (await db.Personel_Table.FindAsync(2))!.Tipi = PersonelTipi.KadroHarici;
            (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == 3)).CalismaDurumu = CalismaDurumu.Ayrildi;
            db.Personel_Table.Add(new Personel { Id = 4, Adi = "İş Bilgisi", Soyadi = "Yok", SicilNo = 4 });
            db.IzinTalep_Table.AddRange(
                StoredRequest(302, LeaveType.Paid, Status.IslemBekliyor, "1", Friday, owner: 2),
                StoredRequest(303, LeaveType.Paid, Status.IslemBekliyor, "1", Friday, owner: 3),
                StoredRequest(304, LeaveType.Paid, Status.IslemBekliyor, "1", Friday, owner: 4),
                StoredRequest(305, LeaveType.Personal, Status.KayitlaraIslendi, "01:00:00", Friday, owner: 2));
            await db.SaveChangesAsync();
        }

        var office = data.Service("office", manage: true);
        var all = Success(await office.ListAsync(true, LeaveListFilter.All, null));
        Assert.Equal(2, all.Total);
        Assert.Equal(new[] { 302, 305 }, all.Items.Select(request => request.Id));

        var page = Success(await office.ListAsync(true, LeaveListFilter.General, Status.IslemBekliyor, 0));
        Assert.Equal(1, page.Total);
        Assert.Equal(302, Assert.Single(page.Items).Id);
        Assert.Equal(305, Assert.Single(Success(await office.ListAsync(true, LeaveListFilter.Personal, null)).Items).Id);
        Assert.Equal(302, Success(await office.DetailAsync(302, true, includeDecisionHistory: true)).Row.Id);

        var viewer = data.Service("stranger");
        Assert.Equal("General.Forbidden", (await viewer.ListAsync(true, LeaveListFilter.General, null)).Error.Code);
        Assert.Equal("General.Forbidden", (await viewer.DetailAsync(302, true)).Error.Code);
        Assert.Equal("General.Forbidden", (await viewer.DecideAsync(302, LeaveDecision.Reject, null, false)).Error.Code);

        foreach (var id in new[] { 303, 304 })
        {
            Assert.Equal("General.NotFound", (await office.DetailAsync(id, true)).Error.Code);
            Assert.Equal("General.NotFound", (await office.DecideAsync(id, LeaveDecision.Reject, null, false)).Error.Code);
        }

        await using (var db = data.CreateDbContext())
        {
            (await db.IsBilgileri_Table.SingleAsync(job => job.PersonelId == 2)).CalismaDurumu = CalismaDurumu.Ayrildi;
            await db.SaveChangesAsync();
        }
        Assert.Empty(Success(await office.ListAsync(true, LeaveListFilter.All, null)).Items);
        Assert.Equal("General.NotFound", (await office.DetailAsync(302, true, includeDecisionHistory: true)).Error.Code);
        foreach (var decision in Enum.GetValues<LeaveDecision>())
            Assert.Equal("General.NotFound", (await office.DecideAsync(302, decision, null, true)).Error.Code);
        var own = Success(await data.Service("employee").DetailAsync(302, false));
        Assert.Equal(Status.IslemBekliyor, own.Row.Status);
        Assert.Empty(own.Movements);

        var personal = Success(await data.Service("stranger").ListAsync(false, LeaveListFilter.All, null));
        Assert.Equal(303, Assert.Single(personal.Items).Id);
    }

    [Fact]
    public async Task PendingOverviewAndPaidCalculationExcludeClosedInactiveAndAlreadyAppliedRequests()
    {
        await using var data = await TestData.CreateAsync();
        var input = Request(LeaveType.Paid, Friday, Friday.AddDays(12));
        await using (var db = data.CreateDbContext())
        {
            db.IzinTalep_Table.AddRange(
                StoredRequest(100, LeaveType.Paid, Status.IslemBekliyor, "3", Friday),
                StoredRequest(101, LeaveType.Paid, Status.KontrolEdildi, "4", Friday),
                StoredRequest(102, LeaveType.Paid, Status.DilekceBekleniyor, "5", Friday),
                StoredRequest(103, LeaveType.Paid, Status.Reddedildi, "10", Friday),
                StoredRequest(104, LeaveType.Paid, Status.IptalEdildi, "10", Friday),
                StoredRequest(105, LeaveType.Paid, Status.KayitlaraIslendi, "10", Friday),
                StoredRequest(106, LeaveType.Paid, Status.IslemBekliyor, "10", Friday, active: false),
                StoredRequest(107, LeaveType.Paid, Status.IslemBekliyor, "10", Friday, owner: 3),
                StoredRequest(108, LeaveType.Paid, Status.KontrolEdildi, "10", Friday),
                StoredRequest(109, LeaveType.Marriage, Status.IslemBekliyor, "3", Friday));
            db.IzinHareket_Table.Add(new IzinHareket { PersonelId = 2, IzinTalepId = 108 });
            await db.SaveChangesAsync();
        }

        var employee = data.Service("employee");
        var pending = Success(await employee.ListPendingForEntryAsync(input, false));
        Assert.Equal(new[] { 100, 101, 102 }, pending.Select(x => x.Id).Order());
        Assert.True((await data.Service("stranger").ListPendingForEntryAsync(input, false)).IsFailure);

        var calculation = Success(await employee.CalculateAsync(input, false));
        Assert.Equal("9", calculation.Duration);
        Assert.Equal("20", calculation.Available);
        Assert.Equal("12", calculation.PendingDuration);
        Assert.Equal("8", calculation.AvailableAfterPending);
        Assert.Equal("-1", calculation.Remaining);
        Assert.NotNull(calculation.BalanceWarning);
        Assert.Equal("General.Conflict", (await employee.SaveAsync(input, false)).Error.Code);

        var edit = Success(await employee.LoadFormAsync(100, false)).Input;
        Assert.DoesNotContain(Success(await employee.ListPendingForEntryAsync(edit, false)), row => row.Id == 100);
        var editedCalculation = Success(await employee.CalculateAsync(edit, false));
        Assert.Equal("9", editedCalculation.PendingDuration);
        Assert.Equal("10", editedCalculation.Remaining);
        Assert.Null(editedCalculation.BalanceWarning);

        await using (var db = data.CreateDbContext())
        {
            var active = await db.IzinTalep_Table.Where(x => x.Id >= 100 && x.Id <= 102).ToListAsync();
            foreach (var request in active) request.Aktif = false;
            await db.SaveChangesAsync();
        }
        Assert.Empty(Success(await employee.ListPendingForEntryAsync(input, false)));
        await using var persisted = data.CreateDbContext();
        Assert.Empty(await persisted.IzinDonem_Table.ToListAsync());
        Assert.True((await employee.SaveAsync(input, false)).IsSuccess);
    }

    [Fact]
    public async Task PaidCalculationShowsOnlyPreviousPeriodsInTheCarryoverBalance()
    {
        await using var data = await TestData.CreateAsync();
        await using (var db = data.CreateDbContext())
        {
            db.IzinDonem_Table.AddRange(
                new IzinDonem { PersonelId = 2, IzinTipi = (int)LeaveType.Paid, BitisTarihi = new DateTime(2026, 2, 28), KalanIzin = "4" },
                new IzinDonem { PersonelId = 2, IzinTipi = (int)LeaveType.Paid, BitisTarihi = new DateTime(2028, 2, 29), KalanIzin = "11" });
            await db.SaveChangesAsync();
        }
        var calculation = Success(await data.Service("employee").CalculateAsync(Request(LeaveType.Paid, Friday, Friday), false));
        Assert.Equal(4, calculation.PreviousPeriodBalance);
    }

    [Theory]
    [InlineData(LeaveType.Paid, "İzin adresinizi giriniz.")]
    [InlineData(LeaveType.Personal, "Mazeretinizi giriniz.")]
    public async Task SavingLeaveRequiresAddressOrReason(LeaveType type, string message)
    {
        await using var data = await TestData.CreateAsync();
        var input = Request(type, Friday, Friday);
        input.StartTime = new TimeOnly(9, 0);
        input.EndTime = new TimeOnly(10, 0);
        input.Address = "  ";

        var result = await data.Service("employee").SaveAsync(input, false);
        Assert.Equal(message, result.Error.Message);
        await using var persisted = data.CreateDbContext();
        Assert.Empty(await persisted.IzinTalep_Table.ToListAsync());
        Assert.Empty(await persisted.IzinDonem_Table.ToListAsync());
    }

    [Fact]
    public async Task NursingAddressUsesSelectedPersonnelContactAndRespectsEntryPermissions()
    {
        await using var data = await TestData.CreateAsync();
        await using (var db = data.CreateDbContext())
        {
            db.Il_Table.Add(new Il { Id = 6, IlAdi = "Ankara" });
            db.Ilce_Table.Add(new Ilce { Id = 12, IlId = 6, IlAdi = "Ankara", IlceId = 99, IlceAdi = "Çankaya", Aktif = true });
            db.IletisimBilgileri_Table.Add(new IletisimBilgileri { PersonelId = 2, Adres = " Atatürk Bulvarı ", Semt = "Kızılay", Ilcesi = 12 });
            await db.SaveChangesAsync();
        }

        var employee = data.Service("employee");
        var office = data.Service("office", manage: true);
        Assert.Equal("Atatürk Bulvarı Kızılay Çankaya", Success(await employee.GetNursingAddressAsync(2, false)));
        Assert.Equal("Atatürk Bulvarı Kızılay Çankaya", Success(await office.GetNursingAddressAsync(2, true)));
        Assert.Equal("", Success(await office.GetNursingAddressAsync(3, true)));
        Assert.True((await employee.GetNursingAddressAsync(3, false)).IsFailure);
        Assert.True((await employee.GetNursingAddressAsync(3, true)).IsFailure);
    }

    [Fact]
    public async Task PendingPersonalLeaveUsesTheSamePeriodAndCalendarLeaveReportsCombinedDays()
    {
        await using var data = await TestData.CreateAsync();
        var employee = data.Service("employee");
        var personal = Request(LeaveType.Personal, Friday, Friday);
        personal.StartTime = new TimeOnly(11, 30);
        personal.EndTime = new TimeOnly(13, 30);
        Assert.True((await employee.SaveAsync(personal, false)).IsSuccess);
        await using (var db = data.CreateDbContext())
        {
            db.IzinTalep_Table.AddRange(
                StoredRequest(201, LeaveType.Personal, Status.KontrolEdildi, "04:00:00", Friday.AddYears(-1)),
                StoredRequest(202, LeaveType.Personal, Status.KontrolEdildi, "02:00:00", Friday),
                StoredRequest(203, LeaveType.Marriage, Status.IslemBekliyor, "2", Friday));
            await db.SaveChangesAsync();
        }

        var personalCalculation = Success(await employee.CalculateAsync(personal, false));
        Assert.Equal("03:00", personalCalculation.PendingDuration);
        Assert.Equal("24:00", personalCalculation.AvailableAfterPending);
        Assert.Equal("23:00", personalCalculation.Remaining);

        var marriage = Success(await employee.CalculateAsync(Request(LeaveType.Marriage, Friday, Friday), false));
        Assert.Equal("2", marriage.PendingDuration);
        Assert.Equal("3", marriage.CombinedDuration);
        Assert.Null(marriage.AvailableAfterPending);
    }

    [Fact]
    public async Task PaidApprovalWritesOneMovementAndUsesTheSharedBalance()
    {
        await using var data = await TestData.CreateAsync();
        await using (var db = data.CreateDbContext())
        {
            db.ResmiTatil_Table.Add(new()
            {
                Tatil = "Test tatili", Yil = 2026, Ay = 11, Gun = 16,
                BaslamaTarihi = Friday.AddDays(3), BitisTarihi = Friday.AddDays(3).AddHours(17)
            });
            await db.SaveChangesAsync();
        }

        var employee = data.Service("employee");
        var office = data.Service("office", manage: true);
        var save = Success(await employee.SaveAsync(Request(LeaveType.Paid, Friday, Friday.AddDays(3)), false));
        var id = save.Id;
        Assert.False(save.NotificationFailed);
        await using (var queue = data.CreateDbContext())
        {
            var messages = await queue.EmailQueue.ToListAsync();
            Assert.Equal(2, messages.Count);
            Assert.All(messages, m => Assert.True(m.BatchId == id && m.Status == EmailStatus.Pending));
            Assert.Contains(messages, m => m.Topic == "Leave.Office" && m.Recipient == "izinonaymailgrubu@tskgv.local");
            Assert.Contains(messages, m => m.Topic == "Leave.IslemBekliyor" && m.Recipient == "employee@tskgv.local");
        }
        Assert.Null(Success(await employee.DetailAsync(id, false)).DocumentUrl);
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true)).IsFailure);
        Assert.True((await employee.DecideAsync(id, LeaveDecision.Check, null, false)).IsFailure);
        Assert.True((await office.DecideAsync(id, LeaveDecision.Check, null, false)).IsSuccess);
        Assert.Contains("UcretlIzinBelgesiViewer.aspx", Success(await employee.DetailAsync(id, false)).DocumentUrl);
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, false)).IsFailure);
        Assert.True((await employee.DeleteAsync(id, false)).IsFailure);

        await using (var db = data.CreateDbContext())
        {
            Assert.Empty(await db.IzinHareket_Table.ToListAsync());
            Assert.Equal("20", (await db.IzinDonem_Table.SingleAsync()).KalanIzin);
        }
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true)).IsSuccess);
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true)).IsFailure);
        await using (var db = data.CreateDbContext())
        {
            var movement = await db.IzinHareket_Table.SingleAsync();
            var period = await db.IzinDonem_Table.SingleAsync();
            Assert.Equal(id, movement.IzinTalepId);
            Assert.Equal("1", movement.Sure);
            Assert.Equal("20", movement.OncekiIzinStr);
            Assert.Equal("19", movement.KalanIzinStr);
            Assert.Equal("1", period.KullanilanIzin);
            Assert.Equal("19", period.KalanIzin);
            Assert.Equal("office", movement.Olusturan);
            period.KalanIzin = "14";
            await db.SaveChangesAsync();
        }
        var approvedDocument = Success(await employee.DetailAsync(id, false)).DocumentUrl;
        Assert.NotNull(approvedDocument);
        Assert.Contains("UcretlIzinBelgesiViewer.aspx", approvedDocument);
        Assert.Contains("SonIzin=19%20G%C3%BCn", approvedDocument);
    }

    [Fact]
    public async Task FutureOffsetPetitionUsesExistingBalanceBeforeDebitingTheSelectedPeriod()
    {
        await using var data = await TestData.CreateAsync();
        var past = new DateTime(2025, 3, 1);
        var future = past.AddYears(2);
        await using (var db = data.CreateDbContext())
        {
            db.IzinDonem_Table.AddRange(
                PaidPeriod(101, 2, past, 20), PaidPeriod(102, 2, past.AddYears(1), 19),
                PaidPeriod(103, 2, future, 2), PaidPeriod(104, 2, future.AddYears(1), 19),
                PaidPeriod(105, 3, future, 0), PaidPeriod(106, 2, future.AddYears(2), 1));
            await db.SaveChangesAsync();
        }
        var employee = data.Service("employee");
        var office = data.Service("office", manage: true);
        data.Configuration["LeaveRequests:BaseUrl"] = "https://jenga.example.test";
        var input = Request(LeaveType.Paid, Friday, Friday.AddDays(4));
        var calculated = Success(await employee.CalculateAsync(input, false));
        Assert.Equal("1", calculated.Available);
        Assert.True(calculated.CanRequestFuturePeriodOffset);
        Assert.Equal("LeaveRequest.FutureOffsetAvailable", (await employee.SaveAsync(input, false)).Error.Code);

        input.RequestFuturePeriodOffset = true;
        var id = Success(await employee.SaveAsync(input, false)).Id;
        var pending = Success(await employee.DetailAsync(id, false));
        Assert.Equal(Status.DilekceBekleniyor, pending.Row.Status);
        Assert.Equal(2, pending.FutureOffset?.OffsetDays);
        Assert.Equal(past.AddYears(1), pending.FutureOffset?.SourceStart);
        Assert.Equal(2, pending.DocumentInfo?.PersonnelNumber);
        var bodies = await data.QueuedBodiesAsync();
        Assert.Contains(bodies, message => message.Contains($"/ikys/leave-requests/print/{id}"));
        Assert.Contains(bodies, message => message.Contains("Mahsup Dilekçesini Yazdır"));
        Assert.True((await data.Service("stranger").DetailAsync(id, false)).IsFailure);
        Assert.True((await employee.LoadFormAsync(id, false)).Value.Input.RequestFuturePeriodOffset);

        Assert.True((await office.DecideAsync(id, LeaveDecision.Check, null, false)).IsSuccess);
        var last = (await data.QueuedBodiesAsync()).Last();
        Assert.Contains("İzin Belgesini Yazdır", last);
        Assert.DoesNotContain("Mahsup Dilekçesini Yazdır", last);
        var checkedDetail = Success(await office.DetailAsync(id, true));
        Assert.Equal(new[] { 103, 106 }, checkedDetail.FutureOffset?.Targets.Select(x => x.Id));
        Assert.Equal(2, checkedDetail.FutureOffset?.OffsetDays);
        Assert.Empty(Success(await employee.DetailAsync(id, false)).FutureOffset!.Targets);
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true)).IsFailure);
        var missingDocument = await office.DecideAsync(id, LeaveDecision.Approve, null, false, targetPeriodId: 103);
        Assert.Equal("İmzalı izin belgesinin teslim alındığını doğrulayınız.", missingDocument.Error.Message);
        foreach (var invalidId in new[] { 101, 102, 104, 105 })
            Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true, targetPeriodId: invalidId)).IsFailure);

        await using (var db = data.CreateDbContext())
        {
            var changed = (await db.IzinDonem_Table.FindAsync(103))!;
            changed.KalanIzin = "1";
            changed.KullanilanIzin = "19";
            await db.SaveChangesAsync();
        }
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true, targetPeriodId: 103)).IsFailure);
        await using (var db = data.CreateDbContext())
        {
            var source = (await db.IzinDonem_Table.FindAsync(102))!;
            source.KullanilanIzin = "20";
            source.KalanIzin = "0";
            await db.SaveChangesAsync();
        }
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true, targetPeriodId: 106)).IsFailure);
        await using (var db = data.CreateDbContext())
        {
            Assert.Empty(await db.IzinHareket_Table.ToListAsync());
            Assert.Empty(await db.Mahsup_Table.ToListAsync());
            var source = (await db.IzinDonem_Table.FindAsync(102))!;
            source.KullanilanIzin = "19";
            source.KalanIzin = "1";
            await db.SaveChangesAsync();
        }
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true, targetPeriodId: 106)).IsSuccess);
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true, targetPeriodId: 106)).IsFailure);

        await using var persisted = data.CreateDbContext();
        var movements = await persisted.IzinHareket_Table.OrderBy(x => x.BaslangicTarihi).ToListAsync();
        Assert.Equal(2, movements.Count);
        var current = movements[0];
        Assert.False(current.Mahsup);
        Assert.Equal(id, current.IzinTalepId);
        Assert.Equal(102, current.IzinDonemId);
        Assert.Equal("1", current.Sure);
        Assert.Equal(Friday, current.BaslangicTarihi?.Date);
        Assert.Equal(Friday, current.BitisTarihi?.Date);
        var movement = movements[1];
        var offset = await persisted.Mahsup_Table.SingleAsync();
        Assert.True(movement.Mahsup);
        Assert.Equal(id, movement.IzinTalepId);
        Assert.Equal(106, movement.IzinDonemId);
        Assert.Equal("2", movement.Sure);
        Assert.Equal(Friday.AddDays(3), movement.BaslangicTarihi?.Date);
        Assert.Equal("19", movement.OncekiIzinStr);
        Assert.Equal("17", movement.KalanIzinStr);
        Assert.Equal(movement.Id, offset.IzinHareketId);
        Assert.Equal(102, offset.KullanildigiDonemId);
        Assert.Equal(106, offset.MahsupDonemId);
        Assert.Equal("0", (await persisted.IzinDonem_Table.FindAsync(102))!.KalanIzin);
        Assert.Equal("17", (await persisted.IzinDonem_Table.FindAsync(106))!.KalanIzin);
        Assert.Equal(102, (await persisted.IzinTalep_Table.FindAsync(id))!.IzinDonemId);
        var approved = Success(await employee.DetailAsync(id, false)).FutureOffset;
        Assert.Equal(106, approved?.AppliedPeriod?.Id);
        Assert.Equal(2, approved?.OffsetDays);
    }

    [Fact]
    public async Task LegacyPaidPetitionCanOpenAndDebitTheNextPeriodAtApproval()
    {
        await using var data = await TestData.CreateAsync();
        await using (var db = data.CreateDbContext())
        {
            db.IzinDonem_Table.Add(PaidPeriod(102, 2, new DateTime(2026, 3, 1), 20));
            await db.SaveChangesAsync();
            var request = StoredRequest(305, LeaveType.Paid, Status.DilekceBekleniyor, "1", Friday);
            request.IzinDonemId = 102;
            db.IzinTalep_Table.Add(request);
            await db.SaveChangesAsync();
        }
        var office = data.Service("office", manage: true);
        Assert.True((await office.DecideAsync(305, LeaveDecision.Check, null, false)).IsSuccess);
        var next = Assert.Single(Success(await office.DetailAsync(305, true)).FutureOffset!.Targets);
        Assert.Equal(0, next.Id);
        Assert.Equal(new DateTime(2027, 3, 1), next.Start);
        Assert.True((await office.DecideAsync(305, LeaveDecision.Approve, null, true, targetPeriodId: next.Id)).IsSuccess);

        await using var persisted = data.CreateDbContext();
        var period = await persisted.IzinDonem_Table.SingleAsync(x => x.Id != 102);
        Assert.Equal(next.Start, period.BaslangicTarihi);
        Assert.Equal("1", period.KullanilanIzin);
        Assert.Equal("19", period.KalanIzin);
        Assert.Equal(period.Id, (await persisted.Mahsup_Table.SingleAsync()).MahsupDonemId);
        Assert.Equal(period.Id, (await persisted.IzinHareket_Table.SingleAsync()).IzinDonemId);
        Assert.True((await persisted.IzinTalep_Table.FindAsync(305))!.GelecekDonemMahsubu);
    }

    [Fact]
    public async Task FutureOffsetCannotBeRequestedWhenTheCurrentBalanceIsEnough()
    {
        await using var data = await TestData.CreateAsync();
        var input = Request(LeaveType.Paid, Friday, Friday);
        input.RequestFuturePeriodOffset = true;
        Assert.False(Success(await data.Service("employee").CalculateAsync(input, false)).CanRequestFuturePeriodOffset);
        Assert.True((await data.Service("employee").SaveAsync(input, false)).IsFailure);
    }

    private static IzinDonem PaidPeriod(int id, int personelId, DateTime start, int used) => new()
    {
        Id = id, PersonelId = personelId, IzinTipi = (int)LeaveType.Paid, BaslangicTarihi = start, BitisTarihi = start.AddYears(1).AddDays(-1),
        IzinHakki = "20", KullanilanIzin = used.ToString(), KalanIzin = (20 - used).ToString(), Birim = "Gün"
    };

    [Fact]
    public async Task CheckedLeaveProvidesPrintDataAndJengaEmailLinkWithoutPortalConfiguration()
    {
        await using var data = await TestData.CreateAsync();
        data.Configuration["LeaveRequests:PortalDocumentBaseUrl"] = null;
        data.Configuration["LeaveRequests:BaseUrl"] = "https://jenga.example.test";
        var employee = data.Service("employee");
        var office = data.Service("office", manage: true);
        var id = Success(await employee.SaveAsync(Request(LeaveType.Paid, Friday, Friday), false)).Id;
        await using (var db = data.CreateDbContext())
        {
            db.IzinHareket_Table.AddRange(
                new IzinHareket { PersonelId = 2, IzinTipi = (int)LeaveType.Marriage, BaslangicTarihi = Friday.AddDays(-10), Sure = "3" },
                new IzinHareket { PersonelId = 2, IzinTipi = (int)LeaveType.Paid, BaslangicTarihi = Friday.AddYears(-1), Sure = "14" });
            await db.SaveChangesAsync();
        }

        Assert.True((await office.DecideAsync(id, LeaveDecision.Check, null, false)).IsSuccess);
        var detail = Success(await employee.DetailAsync(id, false));
        Assert.Null(detail.DocumentUrl);
        Assert.Equal(new LeaveDocumentBalance("20", "19"), detail.DocumentBalance);
        Assert.NotNull(detail.DocumentInfo);
        Assert.Equal("Uzman", detail.DocumentInfo.Title);
        Assert.Equal(new DateTime(2026, 3, 1), detail.DocumentInfo.PeriodStart);
        Assert.Equal("20", detail.DocumentInfo.Entitlement);
        Assert.Equal(3, detail.DocumentInfo.UsedDays[LeaveType.Marriage]);
        Assert.DoesNotContain(LeaveType.Paid, detail.DocumentInfo.UsedDays.Keys);
        Assert.Contains($"https://jenga.example.test/ikys/leave-requests/print/{id}", (await data.QueuedBodiesAsync()).Last());
        Assert.True((await data.Service("stranger").DetailAsync(id, false)).IsFailure);
        Assert.True((await data.Service("stranger").DetailAsync(id, true)).IsFailure);
    }

    [Fact]
    public async Task NursingLeaveCanBeApprovedWithoutAPrintedDocument()
    {
        await using var data = await TestData.CreateAsync();
        data.Configuration["LeaveRequests:BaseUrl"] = "https://jenga.example.test";
        await using (var db = data.CreateDbContext())
        {
            var request = StoredRequest(303, LeaveType.Nursing, Status.IslemBekliyor, "1", Friday);
            request.EPostaGonder = true;
            db.IzinTalep_Table.Add(request);
            await db.SaveChangesAsync();
        }

        var office = data.Service("office", manage: true);
        Assert.True((await office.DecideAsync(303, LeaveDecision.Check, null, false)).IsSuccess);
        var detail = Success(await office.DetailAsync(303, true));
        Assert.Null(detail.DocumentInfo);
        Assert.Null(detail.DocumentUrl);
        Assert.DoesNotContain("Yazdır", Assert.Single(await data.QueuedBodiesAsync()));
        Assert.True((await office.DecideAsync(303, LeaveDecision.Approve, null, false)).IsSuccess);
        Assert.Equal(Status.KayitlaraIslendi, Success(await office.DetailAsync(303, true)).Row.Status);
    }

    [Fact]
    public async Task PersonalLeaveRevalidatesBalanceAndCanBeRejectedAfterControl()
    {
        await using var data = await TestData.CreateAsync();
        var employee = data.Service("employee");
        var office = data.Service("office", manage: true);
        var input = Request(LeaveType.Personal, Friday, Friday);
        input.StartTime = new TimeOnly(11, 30);
        input.EndTime = new TimeOnly(13, 30);
        Assert.Equal("01:00:00", Success(await employee.CalculateAsync(input, false)).Duration);
        Assert.Equal("27:00", Success(await employee.CalculateAsync(input, false)).Available);
        var id = Success(await employee.SaveAsync(input, false)).Id;
        Assert.True((await employee.SaveAsync(input, false)).IsFailure);
        Assert.Empty(Success(await office.ListAsync(true, LeaveListFilter.General, null, 0)).Items);
        Assert.Single(Success(await office.ListAsync(true, LeaveListFilter.Personal, null, 0)).Items);
        Assert.True((await office.DecideAsync(id, LeaveDecision.Check, null, false)).IsSuccess);
        Assert.Contains("MazeretIzinBelgesiViewer.aspx", Success(await employee.DetailAsync(id, false)).DocumentUrl);
        await using (var db = data.CreateDbContext())
        {
            var period = await db.IzinDonem_Table.SingleAsync();
            period.KullanilanIzin = "1.03:00:00";
            period.KalanIzin = "00:00:00";
            await db.SaveChangesAsync();
        }
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true)).IsFailure);
        Assert.Equal(Status.KontrolEdildi, Success(await employee.DetailAsync(id, false)).Row.Status);

        await using (var setup = data.CreateDbContext())
            await setup.Database.ExecuteSqlRawAsync("CREATE TRIGGER FailMail BEFORE INSERT ON PortalToplantiOutbox_Table BEGIN SELECT RAISE(ABORT, 'test'); END;");
        var rejected = Success(await office.DecideAsync(id, LeaveDecision.Reject, "Tarih uygun değil.", false));
        Assert.True(rejected.NotificationFailed);
        var detail = Success(await employee.DetailAsync(id, false));
        Assert.Equal(Status.Reddedildi, detail.Row.Status);
        Assert.Equal("Tarih uygun değil.", detail.Description);
        Assert.Null(detail.DocumentUrl);
        Assert.Empty(detail.Movements);
    }

    [Fact]
    public async Task OfficeCanEnterLeaveForWorkingPersonnelAcrossStaffTypes()
    {
        await using var data = await TestData.CreateAsync();
        await using (var db = data.CreateDbContext())
        {
            (await db.Personel_Table.FindAsync(2))!.Tipi = PersonelTipi.KadroHarici;
            db.Personel_Table.Add(new Personel
            {
                Id = 4, Adi = "Eski", Soyadi = "Personel", KullaniciAdi = "former", SicilNo = 4, Tipi = PersonelTipi.Kadrolu
            });
            db.IsBilgileri_Table.Add(new IsBilgileri
            {
                PersonelId = 4, BirimId = 1, UnvanId = 1, CalismaDurumu = CalismaDurumu.Ayrildi,
                BaslamaTar = EntitlementStart, IzinDonemiBasTar = EntitlementStart
            });
            await db.SaveChangesAsync();
        }

        var office = data.Service("office", manage: true);
        var employee = data.Service("employee");
        var available = Success(await office.ListPersonnelForEntryAsync());
        Assert.Equal(new[] { 1, 2, 3 }, available.Select(person => person.Id).Order());
        Assert.True((await employee.ListPersonnelForEntryAsync()).IsFailure);
        var form = Success(await office.LoadFormAsync(null, true));
        Assert.Equal(available, form.People);
        Assert.DoesNotContain(form.Signers, person => person.Id == 2);

        var input = Request(LeaveType.Paternity, Friday, Friday);
        Assert.True((await employee.SaveAsync(input, true)).IsFailure);
        var requestId = Success(await office.SaveAsync(input, true)).Id;
        Assert.Equal(requestId, Assert.Single(Success(await employee.ListAsync(false, LeaveListFilter.All, null)).Items).Id);
        Assert.Empty(Success(await office.ListAsync(false, LeaveListFilter.All, null)).Items);

        input.PersonelId = 4;
        Assert.True((await office.SaveAsync(input, true)).IsFailure);
    }

    [Fact]
    public async Task ScopedCrudAndLegacyPetitionUseTheSameWorkflow()
    {
        await using var data = await TestData.CreateAsync();
        var employee = data.Service("employee");
        var stranger = data.Service("stranger");
        var office = data.Service("office", manage: true);
        var id = Success(await employee.SaveAsync(Request(LeaveType.Marriage, Friday, Friday), false)).Id;
        Assert.True((await stranger.DetailAsync(id, false)).IsFailure);
        Assert.True((await stranger.ListAsync(true, LeaveListFilter.All, null, 0)).IsFailure);
        Assert.True((await stranger.SaveAsync(Request(LeaveType.Marriage, Friday, Friday), false)).IsFailure);
        Assert.True((await stranger.DeleteAsync(id, false)).IsFailure);

        var form = Success(await employee.LoadFormAsync(id, false));
        form.Input.EndDate = Friday.AddDays(1);
        Assert.True((await employee.SaveAsync(form.Input, false)).IsSuccess);
        Assert.Equal("2", Success(await employee.DetailAsync(id, false)).Row.Duration);
        Assert.True((await employee.DeleteAsync(id, false)).IsSuccess);

        var legacyId = Success(await employee.SaveAsync(Request(LeaveType.Paternity, Friday, Friday), false)).Id;
        await using (var db = data.CreateDbContext())
        {
            var legacy = await db.IzinTalep_Table.FindAsync(legacyId);
            legacy!.OnayDurumu = Status.DilekceBekleniyor;
            legacy.Sure = "0";
            await db.SaveChangesAsync();
        }
        Assert.True((await office.DecideAsync(legacyId, LeaveDecision.Check, null, false)).IsSuccess);
        Assert.Equal("1", Success(await employee.DetailAsync(legacyId, false)).Row.Duration);
        Assert.True((await office.DecideAsync(legacyId, LeaveDecision.Approve, null, true)).IsSuccess);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfficeSelectionControlsRequestAndDecisionQueues(bool notify)
    {
        await using var data = await TestData.CreateAsync();
        data.Configuration["LeaveRequests:NotificationGroup"] = "group@example.org;GROUP@example.org;second@example.org";
        var office = data.Service("office", manage: true);
        var input = Request(LeaveType.Unpaid, Friday, Friday.AddDays(2));
        input.Notify = notify;
        var id = Success(await office.SaveAsync(input, true)).Id;
        Success(await office.DecideAsync(id, LeaveDecision.Check, null, false));
        Success(await office.DecideAsync(id, LeaveDecision.Approve, null, true));
        await using var db = data.CreateDbContext();
        Assert.Equal(notify ? 5 : 0, await db.EmailQueue.CountAsync());
        Assert.Equal(notify ? 2 : 0, await db.EmailQueue.CountAsync(x => x.Topic == "Leave.Office"));
    }

    [Theory]
    [InlineData(AskerSivil.Sivil, 3)]
    [InlineData(AskerSivil.Asker, 0)]
    public async Task UnpaidLeaveUpdatesOnlyCivilianEntitlementStart(AskerSivil employment, int expectedDays)
    {
        await using var data = await TestData.CreateAsync();
        await using (var db = data.CreateDbContext())
        {
            (await db.Personel_Table.FindAsync(2))!.AskerSivil = employment;
            await db.SaveChangesAsync();
        }
        var office = data.Service("office", manage: true);
        var id = Success(await office.SaveAsync(Request(LeaveType.Unpaid, Friday, Friday.AddDays(2)), true)).Id;
        Assert.True((await office.DecideAsync(id, LeaveDecision.Check, null, false)).IsSuccess);
        Assert.True((await office.DecideAsync(id, LeaveDecision.Approve, null, true)).IsSuccess);
        await using var persisted = data.CreateDbContext();
        Assert.Equal(EntitlementStart.AddDays(expectedDays), (await persisted.IsBilgileri_Table.SingleAsync(x => x.PersonelId == 2)).IzinDonemiBasTar);
        Assert.Equal("3", (await persisted.IzinHareket_Table.SingleAsync()).Sure);
    }

    private static LeaveRequestInput Request(LeaveType type, DateTime start, DateTime end) => new()
    {
        Type = type, StartDate = start, EndDate = end, PersonelId = 2, ManagerId = 1, SubstituteId = 3,
        Address = "Ankara", Notify = false
    };

    private static IzinTalep StoredRequest(int id, LeaveType type, Status status, string duration, DateTime start,
        int owner = 2, bool active = true) => new()
    {
        Id = id, PersonelId = owner, IzinTipi = (int)type, Aktif = active, OnayDurumu = status, Sure = duration,
        Birim = type == LeaveType.Personal ? "Saat" : "Gün", BaslangicTarihi = start, BitisTarihi = start.AddHours(17)
    };

    private static T Success<T>(Result<T> result)
    {
        Assert.True(result.IsSuccess, $"{result.Error.Message} {result.Error.Exception}");
        return result.Value;
    }

    private sealed class Authorization(string name, bool manage) : IServiceAuthorizationContext
    {
        public Task<bool> HasPermissionAsync(ModuleName module, Operation operation, CancellationToken cancellationToken = default) =>
            Task.FromResult(module == ModuleName.IKYS && (operation != Operation.Manage || manage));
        public Task<string?> GetUserNameAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(name);
        public Task<IReadOnlyList<int>> GetAuthorizedRegionIdsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<int>>([]);
    }


    private sealed class TestData : IDbContextFactory<ApplicationDbContext>, IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        public IConfiguration Configuration { get; } = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LeaveRequests:PortalDocumentBaseUrl"] = "https://portal.example.test"
        }).Build();
        public async Task<List<string>> QueuedBodiesAsync()
        {
            await using var db = CreateDbContext();
            return await db.EmailQueue.OrderBy(x => x.Id).Select(x => x.HtmlBody).ToListAsync();
        }

        public LeaveRequestWorkflow Service(string name, bool manage = false) =>
            new(this, new Authorization(name, manage), NullLogService.Instance, Configuration);

        public ApplicationDbContext CreateDbContext() =>
            new TestContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);

        public static async Task<TestData> CreateAsync()
        {
            var data = new TestData();
            await data._connection.OpenAsync();
            await using var db = data.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.Personel_Table.AddRange(new[] { "office", "employee", "stranger" }.Select((name, i) =>
                new Personel { Id = i + 1, Adi = "Personel", Soyadi = name, SicilNo = i + 1, KullaniciAdi = name, Tipi = PersonelTipi.Kadrolu }));
            db.BirimTanim_Table.Add(new() { Id = 1, Adi = "Birim", KisaAdi = "B", ParentId = 0, AmirId = 1, Aktif = true, Sira = 1, BolgeId = 1 });
            db.UnvanTanim_Table.Add(new() { Id = 1, Adi = "Uzman", GorTipId = 1 });
            db.IzinTanim_Table.AddRange(Enum.GetValues<LeaveType>().Select(type => new IzinTanim { Id = (int)type, Adi = "İzin " + (int)type }));
            await db.SaveChangesAsync();
            db.IsBilgileri_Table.AddRange(Enumerable.Range(1, 3).Select(id => new IsBilgileri
            {
                PersonelId = id, BirimId = 1, UnvanId = 1, CalismaDurumu = CalismaDurumu.Calisiyor,
                BaslamaTar = EntitlementStart, IzinDonemiBasTar = EntitlementStart
            }));
            await db.SaveChangesAsync();
            return data;
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();

        private sealed class TestContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
        {
            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                var keep = new HashSet<Type>
                {
                    typeof(Personel), typeof(IsBilgileri), typeof(BirimTanim), typeof(UnvanTanim), typeof(GorevTanim),
                    typeof(IletisimBilgileri), typeof(IzinTalep), typeof(IzinTanim), typeof(IzinDonem), typeof(IzinHareket),
                    typeof(QueuedEmail), typeof(ResmiTatil), typeof(Aile), typeof(Il), typeof(Ilce), typeof(Mahsup)
                };
                foreach (var type in modelBuilder.Model.GetEntityTypes().Select(x => x.ClrType).Where(x => !keep.Contains(x)).ToList())
                    modelBuilder.Ignore(type);
            }
        }
    }
}
