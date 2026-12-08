using Jenga.DataAccess.Data;
using Jenga.DataAccess.Services.Common;
using Jenga.DataAccess.Services.IKYS;
using Jenga.Models.Enums;
using Jenga.Models.IKYS;
using Jenga.Utility.Logging;
using Jenga.Utility.Results;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jenga.Overtime.Tests;

public sealed class OvertimeDatabase : IAsyncLifetime, IDbContextFactory<ApplicationDbContext>
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    public ApplicationDbContext CreateDbContext() => new TestContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);

    private sealed class TestContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var keep = new HashSet<Type>
            {
                typeof(Personel), typeof(IletisimBilgileri), typeof(IsBilgileri), typeof(BirimTanim), typeof(UnvanTanim), typeof(GorevTanim), typeof(ResmiTatil),
                typeof(OvertimeEntry), typeof(OvertimeInterval), typeof(OvertimePeriod), typeof(OvertimeDelivery),
                typeof(OvertimeSchedule), typeof(OvertimePersonResult), typeof(OvertimeEvent), typeof(OvertimeDelegation)
            };
            foreach (var type in modelBuilder.Model.GetEntityTypes().Select(x => x.ClrType).Where(x => !keep.Contains(x)).ToList())
                modelBuilder.Ignore(type);
            // SQLite has no SQL Server rowversion; retain optimistic concurrency with generated tokens.
            modelBuilder.Entity<OvertimeEntry>().Property(x => x.Version).ValueGeneratedNever();
            modelBuilder.Entity<OvertimePeriod>().Property(x => x.Version).ValueGeneratedNever();
            modelBuilder.Entity<OvertimeDelivery>().Property(x => x.Version).ValueGeneratedNever();
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            foreach (var entry in ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified))
            {
                if (entry.Entity is OvertimeEntry record) record.Version = Guid.NewGuid().ToByteArray();
                if (entry.Entity is OvertimePeriod period) period.Version = Guid.NewGuid().ToByteArray();
                if (entry.Entity is OvertimeDelivery delivery) delivery.Version = Guid.NewGuid().ToByteArray();
            }
            return base.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        await using var db = CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        // Legacy SQL Server data permits a null title name despite the model's Required annotation.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE OrtakParametre_Table (Anahtar TEXT, Deger TEXT, Sira INTEGER);
            PRAGMA foreign_keys = OFF;
            DROP TABLE UnvanTanim_Table;
            CREATE TABLE UnvanTanim_Table (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                GorTipId INTEGER NOT NULL, Adi TEXT NULL, KisaAdi TEXT NULL,
                Aciklama TEXT NULL, Olusturan TEXT NULL, OlusturmaTarihi TEXT NULL,
                Degistiren TEXT NULL, DegistirmeTarihi TEXT NULL
            );
            PRAGMA foreign_keys = ON;
            """);
    }

    public async Task DisposeAsync()
    {
        await _connection.DisposeAsync();
    }
}

public sealed class OvertimeWorkflowTests(OvertimeDatabase database) : IClassFixture<OvertimeDatabase>
{
    private static readonly DateTime Monday = new(2026, 10, 26);
    private sealed class TestAuthorization(string login, bool hr) : IServiceAuthorizationContext
    {
        public Task<string?> GetUserNameAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(login);
        public Task<IReadOnlyList<int>> GetAuthorizedRegionIdsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<int>>([]);
        public Task<bool> HasPermissionAsync(ModuleName module, Operation operation, CancellationToken cancellationToken = default)
            => Task.FromResult(hr && module == ModuleName.IKYS && operation == Operation.Manage);
    }
    private sealed class RecordingEmail : ISmtpEmailSender
    {
        public List<(string Host, string To, string Subject, string Body)> Messages { get; } = [];
        public bool FailDelivery { get; set; }
        public Task<bool> TrySendViaAsync(string smtpHost, IEnumerable<string> recipients, string subject, string htmlBody,
            CancellationToken cancellationToken = default)
        {
            Messages.Add((smtpHost, Assert.Single(recipients), subject, htmlBody));
            return Task.FromResult(!FailDelivery);
        }
    }
    private readonly RecordingEmail _email = new();
    private sealed class RecordingLogWriter : ILogWriter
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public void Write(LogLevel level, string message) => Entries.Add((level, message));
    }
    private readonly RecordingLogWriter _log = new();
    private IOvertimeService Service(string user, bool hr = false) => new OvertimeService(database, new TestAuthorization(user, hr), new LogService([_log]), _email);
    private static T Success<T>(Result<T> result) { Assert.True(result.IsSuccess, $"{result.Error.Message} {result.Error.Exception}"); return result.Value; }
    private static OvertimeEntryInput Input(DateTime? date = null) => new()
    {
        WorkDate = date ?? Monday.AddDays(5), Reason = "Havalimanı görevi", Submit = true,
        Intervals = date.HasValue && date.Value.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            ? [new() { Start = new(17, 0), End = new(23, 0) }]
            : [new() { Start = new(8, 0), End = new(16, 0) }]
    };

    private async Task<(int Worker, int Unit, int Title)> Reset(int normal = 40)
    {
        await using var db = database.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM OvertimeDelegation_Table; DELETE FROM OvertimeEvent_Table; DELETE FROM OvertimeInterval_Table;
            DELETE FROM OvertimeResult_Table; DELETE FROM OvertimeEntry_Table; DELETE FROM OvertimeDelivery_Table;
            DELETE FROM OvertimePeriod_Table; DELETE FROM OvertimeSchedule_Table;
            DELETE FROM ResmiTatil_Table;
            DELETE FROM OrtakParametre_Table;
            DELETE FROM IletisimBilgileri_Table;
            DELETE FROM IsBilgileri_Table; DELETE FROM GorevTanim_Table; DELETE FROM Personel_Table; DELETE FROM BirimTanim_Table; DELETE FROM UnvanTanim_Table;
            """);
        var people = new[] { "worker", "manager", "other", "hr" }.Select((x, i) => new Personel { Adi = x, Soyadi = "Test", SicilNo = i + 1, KullaniciAdi = x, Tipi = PersonelTipi.Kadrolu }).ToList();
        db.Personel_Table.AddRange(people);
        var title = new UnvanTanim { Adi = "Uzman", GorTipId = 1 };
        db.UnvanTanim_Table.Add(title);
        await db.SaveChangesAsync();
        var unit = new BirimTanim { Adi = "Test Birimi", KisaAdi = "TEST", ParentId = 0, AmirId = people[1].Id, Aktif = true, Sira = 1, BolgeId = 1 };
        db.BirimTanim_Table.Add(unit);
        await db.SaveChangesAsync();
        db.IsBilgileri_Table.AddRange(people.Select(person => new IsBilgileri { PersonelId = person.Id, BirimId = unit.Id, UnvanId = title.Id, CalismaDurumu = CalismaDurumu.Calisiyor }));
        db.IletisimBilgileri_Table.AddRange(people.Select(person => new IletisimBilgileri { PersonelId = person.Id, InternetEPosta = $"{person.KullaniciAdi}@example.org" }));
        db.OvertimeSchedules.Add(new() { TitleId = title.Id, WeeklyHours = normal });
        await db.SaveChangesAsync();
        return (people[0].Id, unit.Id, title.Id);
    }

    private async Task<OvertimeEntry> Entry(string user = "worker")
        => Assert.Single(Success(await Service(user).LoadAsync("mine", Monday, Monday.AddDays(13))).Entries);

    [Fact]
    public async Task NextPeriodStartsAfterTheLatestFinalizedPeriodEnd()
    {
        await Reset();
        var hr = Service("hr", true);
        Assert.Null(Success(await hr.GetNextPeriodStartAsync()));

        await using var db = database.CreateDbContext();
        OvertimePeriod Period(DateTime start, OvertimePeriodStatus status) => new()
        {
            Name = "Test", StartDate = start, EndDate = start.AddDays(6), DueDate = start.AddDays(10), Status = status
        };
        db.OvertimePeriods.AddRange(
            Period(Monday, OvertimePeriodStatus.Finalized),
            Period(Monday.AddDays(-7), OvertimePeriodStatus.Finalized),
            Period(Monday.AddDays(7), OvertimePeriodStatus.AwaitingSignature),
            Period(Monday.AddDays(14), OvertimePeriodStatus.Collecting));
        await db.SaveChangesAsync();

        Assert.Equal(Monday.AddDays(7), Success(await hr.GetNextPeriodStartAsync()));
    }

    [Theory]
    [InlineData(" relay.example.org ", "relay.example.org")]
    [InlineData("", "10.150.8.15")]
    [InlineData("  ", "10.150.8.15")]
    [InlineData(null, "10.150.8.15")]
    public async Task NotificationsUseTheCurrentSharedSmtpParameter(string? value, string expectedHost)
    {
        await Reset();
        await using var db = database.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO OrtakParametre_Table VALUES ('Diğer', 'other.example.org', 0)");
        Success(await Service("worker").SaveEntryAsync(Input()));
        Assert.Equal("10.150.8.15", Assert.Single(_email.Messages).Host);

        await db.Database.ExecuteSqlRawAsync("INSERT INTO OrtakParametre_Table VALUES ('SMTP Adresi', 'later.example.org', 2)");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO OrtakParametre_Table VALUES ('SMTP Adresi', {value}, 1)");
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        Assert.Equal(2, _email.Messages.Count);
        Assert.Equal(expectedHost, _email.Messages[1].Host);
    }

    [Fact]
    public async Task AcceptedNotificationsLogEntryAndRecipientForSubmissionAndReview()
    {
        await Reset();
        var id = Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(id, entry.Version, OvertimeEntryStatus.Approved, ""));

        var accepted = _log.Entries.Where(x => x.Level == LogLevel.Information &&
            x.Message.Contains("SMTP sunucusu tarafından kabul edildi")).ToList();
        Assert.Collection(accepted,
            x => Assert.Contains($"Kayıt {id}, alıcı manager@example.org", x.Message),
            x => Assert.Contains($"Kayıt {id}, alıcı worker@example.org", x.Message));
    }

    [Theory]
    [InlineData(OvertimeEntryStatus.Approved)]
    [InlineData(OvertimeEntryStatus.Rejected)]
    public async Task SubmissionResubmissionAndReviewNotifyTheApproverOrEntryOwner(OvertimeEntryStatus finalDecision)
    {
        var seed = await Reset();
        Success(await Service("hr", true).SetDelegationsAsync(await PersonId("other"), [seed.Worker], []));
        var submitter = Service("other");
        var manager = Service("manager");
        var input = Input();
        input.PersonelId = seed.Worker;
        input.Submit = false;
        input.Id = Success(await submitter.SaveEntryAsync(input));
        Assert.Empty(_email.Messages);

        input.Submit = true;
        input.Version = (await Entry()).Version;
        Success(await submitter.SaveEntryAsync(input));
        var pending = await Entry();
        Success(await manager.ReviewAsync(pending.Id, pending.Version, OvertimeEntryStatus.Correction, "Saati <kontrol> edin"));
        Assert.False((await manager.ReviewAsync(pending.Id, pending.Version, finalDecision, "Tekrar")).IsSuccess);
        input.Version = (await Entry()).Version;
        Success(await submitter.SaveEntryAsync(input));
        Success(await manager.ReviewAsync(input.Id, (await Entry()).Version, finalDecision, "Son karar"));

        Assert.Equal(new[] { "manager@example.org", "worker@example.org", "manager@example.org", "worker@example.org" },
            _email.Messages.Select(x => x.To));
        Assert.Contains("worker Test", _email.Messages[0].Body);
        Assert.Contains("Saati &lt;kontrol&gt; edin", _email.Messages[1].Body);
        Assert.Contains(finalDecision.Label(), _email.Messages[3].Subject);
    }

    [Theory]
    [InlineData(OvertimeEntryStatus.Approved)]
    [InlineData(OvertimeEntryStatus.Rejected)]
    [InlineData(OvertimeEntryStatus.Correction)]
    public async Task OptOutSuppressesSubmissionAndDecisionEmails(OvertimeEntryStatus decision)
    {
        await Reset();
        var worker = Service("worker");
        var input = Input();
        input.NotifyByEmail = false;
        input.Submit = false;
        input.Id = Success(await worker.SaveEntryAsync(input));
        var draft = await Entry();
        Assert.False(draft.NotifyByEmail);

        input.Submit = true;
        input.Version = draft.Version;
        Success(await worker.SaveEntryAsync(input));
        var pending = await Entry();
        Assert.Equal(OvertimeEntryStatus.Pending, pending.Status);
        Success(await Service("manager").ReviewAsync(pending.Id, pending.Version, decision, "Yönetici kararı"));
        var reviewed = await Entry();
        Assert.Equal(decision, reviewed.Status);
        Assert.Empty(_email.Messages);

        if (decision == OvertimeEntryStatus.Correction)
        {
            input.NotifyByEmail = true;
            input.Version = reviewed.Version;
            Success(await worker.SaveEntryAsync(input));
            Assert.Equal("manager@example.org", Assert.Single(_email.Messages).To);
        }
    }

    [Fact]
    public async Task DelegatedOvernightEntriesKeepNotificationPreferenceForEachPersonAndDay()
    {
        var seed = await Reset();
        var targets = new List<int> { seed.Worker, await PersonId("hr") };
        Success(await Service("hr", true).SetDelegationsAsync(await PersonId("other"), targets, []));
        var input = Input();
        input.NotifyByEmail = false;
        input.PersonelIds = targets;
        input.EndWorkDate = input.WorkDate.AddDays(1);
        input.Intervals = [new() { Start = new(22, 0), End = new(2, 0) }];
        Success(await Service("other").SaveEntriesAsync(input));
        await using var db = database.CreateDbContext();
        var entries = await db.OvertimeEntries.ToListAsync();
        Assert.Equal(4, entries.Count);
        Assert.All(entries, entry => Assert.False(entry.NotifyByEmail));
        Assert.Empty(_email.Messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerCanDeleteDraftOrWithdrawnEntryAndReuseDate(bool withdraw)
    {
        var seed = await Reset();
        var worker = Service("worker");
        var input = Input();
        input.Submit = withdraw;
        var id = Success(await worker.SaveEntryAsync(input));
        var entry = await Entry();
        if (withdraw)
        {
            Assert.False((await worker.DeleteDraftAsync(id, entry.Version)).IsSuccess);
            Success(await worker.WithdrawAsync(id, entry.Version));
            Assert.False((await worker.DeleteDraftAsync(id, entry.Version)).IsSuccess);
            entry = await Entry();
        }
        Success(await Service("hr", true).SetDelegationsAsync(await PersonId("other"), [seed.Worker], []));
        Assert.False((await Service("other").DeleteDraftAsync(id, entry.Version)).IsSuccess);
        Assert.False((await Service("manager").DeleteDraftAsync(id, entry.Version)).IsSuccess);

        var messageCount = _email.Messages.Count;
        Success(await worker.DeleteDraftAsync(id, entry.Version));
        Assert.False((await worker.DeleteDraftAsync(id, entry.Version)).IsSuccess);
        Assert.Equal(messageCount, _email.Messages.Count);
        await using var db = database.CreateDbContext();
        Assert.False(await db.OvertimeEntries.AnyAsync(x => x.Id == id));
        Assert.False(await db.OvertimeIntervals.AnyAsync(x => x.EntryId == id));
        Assert.Equal("worker", (await db.OvertimeEvents.SingleAsync(x => x.EntryId == id && x.Action == "Taslak silindi")).Olusturan);
        Success(await worker.SaveEntryAsync(input));
    }

    [Theory]
    [InlineData(OvertimeEntryStatus.Approved)]
    [InlineData(OvertimeEntryStatus.Rejected)]
    [InlineData(OvertimeEntryStatus.Correction)]
    public async Task OwnerCannotDeleteReviewedEntry(OvertimeEntryStatus decision)
    {
        await Reset();
        var worker = Service("worker");
        var id = Success(await worker.SaveEntryAsync(Input()));
        Success(await Service("manager").ReviewAsync(id, (await Entry()).Version, decision, "Yönetici kararı"));
        Assert.False((await worker.DeleteDraftAsync(id, (await Entry()).Version)).IsSuccess);
        Assert.Equal(decision, (await Entry()).Status);
    }

    [Fact]
    public async Task MissingManagerAddressAndDeliveryFailurePreserveOvertimeTransitions()
    {
        await Reset();
        var managerId = await PersonId("manager");
        await using (var db = database.CreateDbContext())
        {
            await db.IletisimBilgileri_Table.Where(x => x.PersonelId == managerId).ExecuteDeleteAsync();
        }
        Success(await Service("worker").SaveEntryAsync(Input()));
        Assert.Empty(_email.Messages);
        var entry = await Entry();
        _email.FailDelivery = true;
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        Assert.Equal("worker@example.org", Assert.Single(_email.Messages).To);
        Assert.Equal(OvertimeEntryStatus.Approved, (await Entry()).Status);
        Assert.DoesNotContain(_log.Entries, x => x.Message.Contains("SMTP sunucusu tarafından kabul edildi"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportSignaturesUseUnitManagerDutyAndCorrectDeputyInAncestorChain(bool hasDeputy)
    {
        var seed = await Reset();
        var managerId = await PersonId("manager");
        var otherId = await PersonId("other");
        var deputyId = await PersonId("hr");
        await using (var db = database.CreateDbContext())
        {
            var duty = new GorevTanim { Adi = "İdari İşler Müdürü", BirimId = seed.Unit, Aktif = true };
            var deputyUnit = new BirimTanim { Adi = hasDeputy ? "Genel Müdür Yardımcılığı" : "Genel Müdürlük", KisaAdi = "UST", ParentId = 0, AmirId = deputyId, Aktif = true, Sira = 1, BolgeId = 1 };
            db.GorevTanim_Table.Add(duty);
            db.BirimTanim_Table.Add(deputyUnit);
            await db.SaveChangesAsync();
            var intermediate = new BirimTanim { Adi = "Ara Birim", KisaAdi = "ARA", ParentId = deputyUnit.Id, AmirId = otherId, Aktif = true, Sira = 1, BolgeId = 1 };
            db.BirimTanim_Table.Add(intermediate);
            await db.SaveChangesAsync();
            (await db.BirimTanim_Table.SingleAsync(x => x.Id == seed.Unit)).ParentId = intermediate.Id;
            (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == managerId)).GorevId = duty.Id;
            // A malformed ancestor cycle must not hang or select an unrelated manager.
            if (!hasDeputy) deputyUnit.ParentId = intermediate.Id;
            await db.SaveChangesAsync();
        }
        Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var periodId = Success(await Service("hr", true).CreatePeriodAsync("İmza testi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var report = Success(await Service("manager").GetReportAsync(periodId, seed.Unit, null));
        var signatures = report.UnitSignatures[seed.Unit];
        Assert.Equal("manager Test", signatures.ManagerName);
        Assert.Equal("İdari İşler Müdürü", signatures.ManagerDuty);
        Assert.Equal(hasDeputy ? "hr Test" : null, signatures.DeputyGeneralManagerName);
        var personal = Success(await Service("worker").GetReportAsync(periodId, null, null));
        Assert.Equal(signatures.DeputyGeneralManagerName, personal.UnitSignatures[seed.Unit].DeputyGeneralManagerName);
    }

    private async Task<OvertimePeriod> Period()
        => Assert.Single(Success(await Service("hr", true).LoadAsync("hr", Monday, Monday.AddDays(13))).Periods);

    private async Task<OvertimeDelivery> Delivery()
        => Assert.Single(Success(await Service("hr", true).LoadAsync("hr", Monday, Monday.AddDays(13))).Deliveries);

    [Fact]
    public async Task EmptyUnitsCannotIssueChartsAndDoNotBlockSignaturePreparation()
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        int emptyUnitId;
        await using (var db = database.CreateDbContext())
        {
            var unit = new BirimTanim { Adi = "Mesaisiz Birim", KisaAdi = "BOS", ParentId = 0, AmirId = otherId, Aktif = true, Sira = 2, BolgeId = 1 };
            db.BirimTanim_Table.Add(unit);
            await db.SaveChangesAsync();
            emptyUnitId = unit.Id;
            (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == otherId)).BirimId = unit.Id;
            await db.SaveChangesAsync();
        }
        var hr = Service("hr", true);
        var periodId = Success(await hr.CreatePeriodAsync("Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var workspace = Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6)));
        var empty = Assert.Single(workspace.Deliveries, x => x.UnitId == emptyUnitId);
        Assert.Equal(0, empty.EntryCount);
        Assert.Equal(0, empty.ApprovedEntryCount);
        Assert.False((await hr.IssueUnitAsync(empty.Id, empty.Version)).IsSuccess);
        Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        workspace = Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6)));
        Assert.Equal(0, Assert.Single(workspace.Deliveries, x => x.UnitId == seed.Unit).ApprovedEntryCount);
        Assert.False((await hr.PrepareSignatureAsync(periodId, (await Period()).Version)).IsSuccess);
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        // Counts cover the entire period even when the page filter covers only Monday.
        workspace = Success(await hr.LoadAsync("hr", Monday, Monday));
        var populated = Assert.Single(workspace.Deliveries, x => x.UnitId == seed.Unit);
        Assert.Equal(1, populated.EntryCount);
        Assert.Equal(1, populated.ApprovedEntryCount);
        Assert.False((await hr.PrepareSignatureAsync(periodId, (await Period()).Version)).IsSuccess);
        Success(await hr.IssueUnitAsync(populated.Id, populated.Version));
        workspace = Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6)));
        populated = Assert.Single(workspace.Deliveries, x => x.UnitId == seed.Unit);
        Success(await hr.ReceiveUnitAsync(populated.Id, populated.Version));
        Success(await hr.PrepareSignatureAsync(periodId, (await Period()).Version));
        Assert.Equal(OvertimePeriodStatus.AwaitingSignature, (await Period()).Status);
    }

    [Fact]
    public async Task ExternalPersonnelCanEnterAndDelegateOvertime_AndTypesRemainFrozenInReports()
    {
        var seed = await Reset();
        var externalId = await PersonId("other");
        await using (var db = database.CreateDbContext())
        {
            (await db.Personel_Table.SingleAsync(x => x.Id == externalId)).Tipi = PersonelTipi.KadroHarici;
            (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == externalId)).KadroHariciKurum = "Kurum A";
            await db.SaveChangesAsync();
        }
        var hr = Service("hr", true);
        // An external operator may still enter overtime for an assigned permanent employee.
        Success(await hr.SetDelegationsAsync(externalId, [seed.Worker], []));
        var delegated = Input(); delegated.PersonelId = seed.Worker;
        Success(await Service("other").SaveEntryAsync(delegated));
        Success(await Service("other").SaveEntryAsync(Input()));
        var manager = Service("manager");
        foreach (var entry in Success(await manager.LoadAsync("team", Monday, Monday.AddDays(6))).Entries)
            Success(await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var periodId = Success(await hr.CreatePeriodAsync("Karma personel", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var preview = Success(await hr.GetReportAsync(periodId, null, null));
        Assert.Equal(PersonelTipi.Kadrolu, Assert.Single(preview.Results, x => x.PersonelId == seed.Worker).PersonnelType);
        Assert.Equal(PersonelTipi.KadroHarici, Assert.Single(preview.Results, x => x.PersonelId == externalId).PersonnelType);
        Assert.Equal("Kurum A", Assert.Single(preview.Results, x => x.PersonelId == externalId).KadroHariciKurum);
        var delivery = await Delivery();
        Success(await manager.IssueUnitAsync(delivery.Id, delivery.Version));
        delivery = await Delivery();
        Success(await hr.ReceiveUnitAsync(delivery.Id, delivery.Version));
        Success(await hr.PrepareSignatureAsync(periodId, (await Period()).Version));
        await using (var db = database.CreateDbContext())
        {
            (await db.Personel_Table.SingleAsync(x => x.Id == seed.Worker)).Tipi = PersonelTipi.KadroHarici;
            (await db.Personel_Table.SingleAsync(x => x.Id == externalId)).Tipi = PersonelTipi.Kadrolu;
            (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == externalId)).KadroHariciKurum = "Kurum B";
            await db.SaveChangesAsync();
        }
        var frozen = Success(await hr.GetReportAsync(periodId, null, null));
        Assert.Equal(PersonelTipi.Kadrolu, Assert.Single(frozen.Results, x => x.PersonelId == seed.Worker).PersonnelType);
        Assert.Equal(PersonelTipi.KadroHarici, Assert.Single(frozen.Results, x => x.PersonelId == externalId).PersonnelType);
        Assert.Equal("Kurum A", Assert.Single(frozen.Results, x => x.PersonelId == externalId).KadroHariciKurum);
        Assert.Equal(120, Assert.Single(frozen.Results, x => x.PersonnelType == PersonelTipi.Kadrolu).RoundedMinutes);
        Assert.Equal(120, Assert.Single(frozen.Results, x => x.PersonnelType == PersonelTipi.KadroHarici).RoundedMinutes);
        var unitChart = Success(await manager.GetReportAsync(periodId, seed.Unit, null));
        Assert.Equal(PersonelTipi.KadroHarici, Assert.Single(unitChart.Entries, x => x.PersonelId == externalId).PersonnelType);
        Assert.Equal(externalId, Assert.Single(Success(await Service("other").GetReportAsync(periodId, null, null)).Entries).PersonelId);
        Success(await hr.FinalizeAsync(periodId, (await Period()).Version, "imzali.pdf", "%PDF-1.7\nTest"u8.ToArray()));
        Assert.Equal(PersonelTipi.KadroHarici, Assert.Single(Success(await hr.GetReportAsync(periodId, null, null)).Results, x => x.PersonelId == externalId).PersonnelType);
    }

    [Fact]
    public async Task ExternalInstitutionIsRequired_OnlyHrCanAssignIt_AndWorkInformationPersistsIt()
    {
        await Reset();
        var externalId = await PersonId("other");
        await using (var db = database.CreateDbContext())
        {
            (await db.Personel_Table.SingleAsync(x => x.Id == externalId)).Tipi = PersonelTipi.KadroHarici;
            await db.SaveChangesAsync();
        }
        var external = Service("other");
        Assert.False((await external.SaveEntryAsync(Input())).IsSuccess);
        Assert.False((await external.SetExternalInstitutionAsync(externalId, "Kurum A")).IsSuccess);
        var hr = Service("hr", true);
        Assert.False((await hr.SetExternalInstitutionAsync(externalId, " ")).IsSuccess);
        Assert.False((await hr.SetExternalInstitutionAsync(externalId, new string('a', 201))).IsSuccess);
        var workService = new IsBilgileriService(database, new NullLogService());
        var info = Success(await workService.GetByPersonelIdAsync(externalId));
        Assert.False((await workService.UpdateAsync(info)).IsSuccess);
        Success(await hr.SetExternalInstitutionAsync(externalId, "  Kurum    A  "));
        info = Success(await workService.GetByPersonelIdAsync(externalId));
        Assert.Equal("Kurum A", info.KadroHariciKurum);
        info.KadroHariciKurum = "  Kurum B  ";
        Assert.True((await workService.UpdateAsync(info)).IsSuccess);
        Assert.Equal("Kurum B", Success(await workService.GetByPersonelIdAsync(externalId)).KadroHariciKurum);
        Success(await external.SaveEntryAsync(Input()));
        Assert.Equal("Kurum B", (await Entry("other")).KadroHariciKurum);
        Assert.Equal("Kurum B", Assert.Single(Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).ExternalInstitutions).Institution);
        Assert.Empty(Success(await external.LoadAsync("mine", Monday, Monday.AddDays(6))).ExternalInstitutions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedActivityCreatesSeparateOwnedEntriesForEverySelectedPerson(bool submit)
    {
        var seed = await Reset();
        var operatorId = await PersonId("other");
        var managerId = await PersonId("manager");
        var hrId = await PersonId("hr");
        var targets = new List<int> { seed.Worker, managerId, hrId };
        var hr = Service("hr", true);
        Success(await hr.SetDelegationsAsync(operatorId, targets, []));
        var input = Input(); input.Submit = submit;
        input.PersonelIds = [.. targets, seed.Worker];
        input.Reason = "Yönetim Kurulu hazırlığı";
        input.Intervals = [new() { Start = new(17, 0), End = new(20, 0) }];
        var ids = Success(await Service("other").SaveEntriesAsync(input));
        Assert.Equal(3, ids.Count);
        await using var db = database.CreateDbContext();
        var entries = await db.OvertimeEntries.Include(x => x.Intervals).ToListAsync();
        Assert.Equal(targets.Order(), entries.Select(x => x.PersonelId).Order());
        Assert.All(entries, entry =>
        {
            Assert.Equal(submit ? OvertimeEntryStatus.Pending : OvertimeEntryStatus.Draft, entry.Status);
            Assert.Equal("Yönetim Kurulu hazırlığı", entry.Reason);
            Assert.Equal("other", entry.Olusturan);
            Assert.Equal(1020, Assert.Single(entry.Intervals).StartMinute);
            Assert.Equal(1200, Assert.Single(entry.Intervals).EndMinute);
        });
        Assert.Equal(3, await db.OvertimeEvents.CountAsync(x => x.EntryId != null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedActivityRollsBackEveryPersonsEntriesAndAuditWhenALaterPersonConflicts(bool overnight)
    {
        var seed = await Reset();
        var operatorId = await PersonId("other");
        var hrId = await PersonId("hr");
        Success(await Service("hr", true).SetDelegationsAsync(operatorId, [seed.Worker, hrId], []));
        Success(await Service("hr").SaveEntryAsync(Input(overnight ? Monday.AddDays(6) : Monday.AddDays(5))));
        var input = Input(); input.PersonelIds = [seed.Worker, hrId];
        if (overnight)
        {
            input.EndWorkDate = input.WorkDate.AddDays(1);
            input.Intervals = [new() { Start = new(22, 0), End = new(2, 0) }];
        }
        var result = await Service("other").SaveEntriesAsync(input);
        Assert.False(result.IsSuccess);
        Assert.Contains("hr Test", result.Error.Message);
        Assert.Single(_email.Messages);
        await using var db = database.CreateDbContext();
        Assert.Equal(hrId, Assert.Single(await db.OvertimeEntries.ToListAsync()).PersonelId);
        Assert.Single(await db.OvertimeIntervals.ToListAsync());
        Assert.Equal(1, await db.OvertimeEvents.CountAsync(x => x.EntryId != null));
    }

    [Fact]
    public async Task SharedActivityRejectsUnauthorizedTargetsAndRevokedPermissionsWithoutSavingAnything()
    {
        var seed = await Reset();
        var operatorId = await PersonId("other");
        var hr = Service("hr", true);
        Success(await hr.SetDelegationsAsync(operatorId, [seed.Worker], []));
        var input = Input(); input.PersonelIds = [seed.Worker, await PersonId("manager")];
        Assert.False((await Service("other").SaveEntriesAsync(input)).IsSuccess);
        input.PersonelIds = [seed.Worker];
        Success(await hr.SetDelegationsAsync(operatorId, [], [seed.Worker]));
        Assert.False((await Service("other").SaveEntriesAsync(input)).IsSuccess);
        await using var db = database.CreateDbContext();
        Assert.Empty(await db.OvertimeEntries.ToListAsync());
    }

    [Fact]
    public async Task MissingPersonnelTypeDoesNotBlockEntryButPreventsSignaturePreparation()
    {
        var seed = await Reset();
        await using (var db = database.CreateDbContext())
        {
            (await db.Personel_Table.SingleAsync(x => x.Id == seed.Worker)).Tipi = null;
            await db.SaveChangesAsync();
        }
        Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var hr = Service("hr", true);
        var periodId = Success(await hr.CreatePeriodAsync("Eksik tip", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.Null(Assert.Single(Success(await hr.GetReportAsync(periodId, null, null)).Results).PersonnelType);
        var delivery = await Delivery();
        Success(await hr.IssueUnitAsync(delivery.Id, delivery.Version));
        delivery = await Delivery();
        Success(await hr.ReceiveUnitAsync(delivery.Id, delivery.Version));
        Assert.False((await hr.PrepareSignatureAsync(periodId, (await Period()).Version)).IsSuccess);
    }

    [Theory]
    [InlineData("Personel ve İdari İşler Direktörlüğü")]
    [InlineData("Per.ve İd.İşl. Direktörlüğü")]
    public async Task SummaryDirectorComesFromActivePersonnelAndAdministrativeAffairsUnit(string unitName)
    {
        await Reset();
        var directorId = await PersonId("other");
        await using (var db = database.CreateDbContext())
        {
            var deputyUnit = new BirimTanim { Adi = "Genel Müdür Yardımcılığı", KisaAdi = "GMY", ParentId = 0, AmirId = await PersonId("manager"), Aktif = true, Sira = 1, BolgeId = 1 };
            db.BirimTanim_Table.Add(deputyUnit);
            await db.SaveChangesAsync();
            db.BirimTanim_Table.Add(new BirimTanim { Adi = unitName, KisaAdi = "PID", ParentId = deputyUnit.Id, AmirId = directorId, Aktif = true, Sira = 2, BolgeId = 1 });
            db.BirimTanim_Table.Add(new BirimTanim { Adi = unitName, KisaAdi = "ESKI", ParentId = 0, AmirId = await PersonId("manager"), Aktif = false, Sira = 3, BolgeId = 1 });
            await db.SaveChangesAsync();
        }
        var hr = Service("hr", true);
        var periodId = Success(await hr.CreatePeriodAsync("İmza testi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var report = Success(await hr.GetReportAsync(periodId, null, null));
        Assert.True(report.CanSeeSummary);
        Assert.Equal("other Test", report.PersonnelDirectorName);
        Assert.Equal("manager Test", report.SummaryDeputyGeneralManagerName);
    }

    [Fact]
    public async Task CompleteWorkflow_FreezesRecordsAndArchivesSignedDocument()
    {
        var seed = await Reset();
        IOvertimeService worker = Service("DOMAIN\\worker"), manager = Service("manager"), hr = Service("hr", true);
        Success(await worker.SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var id = Success(await hr.CreatePeriodAsync("Ekim son haftası", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var delivery = await Delivery();
        Success(await manager.IssueUnitAsync(delivery.Id, delivery.Version));
        var frozen = Success(await manager.GetReportAsync(id, seed.Unit, null));
        Assert.False(frozen.IsPreview);
        Assert.False((await worker.SaveEntryAsync(Input(Monday.AddDays(4)))).IsSuccess);
        delivery = await Delivery();
        Success(await hr.ReceiveUnitAsync(delivery.Id, delivery.Version));
        Assert.Equal(frozen.Reference, Success(await manager.GetReportAsync(id, seed.Unit, null)).Reference);
        var period = await Period();
        Success(await hr.PrepareSignatureAsync(id, period.Version));
        var report = Success(await hr.GetReportAsync(id, null, null));
        var person = Assert.Single(report.Results);
        Assert.Equal(120, person.RawMinutes);
        Assert.Equal(120, person.RoundedMinutes);
        Assert.False(report.IsPreview);
        var bytes = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\nTest signed document");
        period = await Period();
        Success(await hr.FinalizeAsync(id, period.Version, "imzali.pdf", bytes));
        var finalized = await Period();
        Assert.Equal(OvertimePeriodStatus.Finalized, finalized.Status);
        Assert.Equal(report.Reference, Success(await hr.GetReportAsync(id, null, null)).Reference);
        Assert.Equal(bytes, Success(await hr.GetSignedDocumentAsync(id)).Data);
        Assert.False((await hr.ReopenPeriodAsync(id, finalized.Version, "Değişiklik")).IsSuccess);
        Assert.False((await worker.GetSignedDocumentAsync(id)).IsSuccess);

        var corrected = "%PDF-1.7 corrected"u8.ToArray();
        Assert.False((await worker.SaveArchivedDocumentAsync(id, finalized.Version, "duzeltilmis.pdf", corrected)).IsSuccess);
        Assert.False((await hr.SaveArchivedDocumentAsync(id, finalized.Version, "imza.png", corrected)).IsSuccess);
        Assert.Equal(bytes, Success(await hr.GetSignedDocumentAsync(id)).Data);
        Success(await hr.SaveArchivedDocumentAsync(id, finalized.Version, "duzeltilmis.pdf", corrected));
        Assert.False((await hr.SaveArchivedDocumentAsync(id, finalized.Version, "eski.pdf", bytes)).IsSuccess);
        var archive = Success(await hr.GetSignedDocumentAsync(id));
        Assert.Equal("duzeltilmis.pdf", archive.Name);
        Assert.Equal("application/pdf", archive.ContentType);
        Assert.Equal(corrected, archive.Data);
        var updated = Success(await hr.GetReportAsync(id, null, null));
        Assert.Equal(finalized.FinalizedAt, updated.Period.FinalizedAt);
        Assert.Equal(OvertimePeriodStatus.Finalized, updated.Period.Status);
        Assert.Equal(report.Reference, updated.Reference);
        Assert.Equal(person.Id, Assert.Single(updated.Results).Id);
        Assert.Contains(updated.Events, e => e.Details == "imzali.pdf → duzeltilmis.pdf");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HrCanFillAnEmptyFinalizedArchive(bool zeroLength)
    {
        await Reset();
        var hr = Service("hr", true);
        var id = Success(await hr.CreatePeriodAsync("Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var bytes = "%PDF-1.7 signed"u8.ToArray();
        Assert.False((await hr.SaveArchivedDocumentAsync(id, (await Period()).Version, "imza.pdf", bytes)).IsSuccess);
        await using (var db = database.CreateDbContext())
        {
            var period = await db.OvertimePeriods.SingleAsync(p => p.Id == id);
            period.Status = OvertimePeriodStatus.Finalized;
            period.FinalizedAt = Monday;
            period.SignedDocument = zeroLength ? [] : null;
            period.SignedFileName = "eski.pdf";
            await db.SaveChangesAsync();
        }

        var header = Assert.Single(Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).Periods);
        Assert.Null(header.SignedFileName);
        Assert.False((await hr.GetSignedDocumentAsync(id)).IsSuccess);
        Success(await hr.SaveArchivedDocumentAsync(id, header.Version, "imza.pdf", bytes));
        Assert.Equal(bytes, Success(await hr.GetSignedDocumentAsync(id)).Data);
        Assert.Equal("imza.pdf", (await Period()).SignedFileName);
    }

    [Fact]
    public async Task EntryOwnership_ManagerScopeAndHrPermissionAreEnforcedInService()
    {
        await Reset();
        var worker = Service("worker");
        Success(await worker.SaveEntryAsync(Input()));
        var entry = await Entry();
        Assert.Empty(Success(await Service("other").LoadAsync("mine", Monday, Monday.AddDays(6))).Entries);
        Assert.Empty(Success(await Service("other").LoadAsync("team", Monday, Monday.AddDays(6))).Entries);
        Assert.False((await Service("other").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, "")).IsSuccess);
        Assert.False((await Service("other").GetEntryHistoryAsync(entry.Id)).IsSuccess);
        Assert.False((await worker.LoadAsync("hr", Monday, Monday.AddDays(6))).IsSuccess);
        Assert.False((await worker.CreatePeriodAsync("Test", Monday, Monday.AddDays(6), Monday.AddDays(7))).IsSuccess);
        var maliciousEdit = Input(); maliciousEdit.Id = entry.Id; maliciousEdit.Version = entry.Version;
        Assert.False((await Service("other").SaveEntryAsync(maliciousEdit)).IsSuccess);
        Assert.False((await Service("").LoadAsync("mine", Monday, Monday.AddDays(6))).IsSuccess);
    }

    [Theory]
    [InlineData(OvertimeEntryStatus.Approved)]
    [InlineData(OvertimeEntryStatus.Rejected)]
    [InlineData(OvertimeEntryStatus.Correction)]
    public async Task PendingReviewsShowOnlyActionableTeamEntries(OvertimeEntryStatus decision)
    {
        await Reset();
        var worker = Service("worker");
        var manager = Service("manager");
        var draft = Input(Monday);
        draft.Submit = false;
        Success(await worker.SaveEntryAsync(draft));
        var submittedId = Success(await worker.SaveEntryAsync(Input()));

        var reviews = Success(await manager.GetPendingReviewsAsync());
        Assert.Equal(reviews.Entries.Count, Success(await manager.CountPendingReviewsAsync()));
        Assert.Equal(0, Success(await worker.CountPendingReviewsAsync()));
        Assert.True(reviews.IsManager);
        var entry = Assert.Single(reviews.Entries);
        Assert.Equal(submittedId, entry.Id);
        Assert.Single(entry.Intervals);
        var hr = Success(await Service("hr", true).GetPendingReviewsAsync());
        Assert.False(hr.IsManager);
        Assert.Empty(hr.Entries);

        Success(await manager.ReviewAsync(entry.Id, entry.Version, decision, "Kontrol edildi."));
        Assert.Empty(Success(await manager.GetPendingReviewsAsync()).Entries);
        Assert.Equal(0, Success(await manager.CountPendingReviewsAsync()));
    }

    [Fact]
    public async Task CorrectionRequiresReasonAndKeepsHistoryAndConcurrency()
    {
        await Reset();
        IOvertimeService worker = Service("worker"), manager = Service("manager");
        Success(await worker.SaveEntryAsync(Input()));
        var entry = await Entry();
        await using (var db = database.CreateDbContext())
        {
            var submitted = await db.OvertimeEvents.SingleAsync(x => x.EntryId == entry.Id);
            Assert.Equal("Yöneticiye gönderildi", submitted.Action);
            submitted.Action = "Amire gönderildi";
            await db.SaveChangesAsync();
        }
        Assert.False((await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Correction, " ")).IsSuccess);
        Success(await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Correction, "Saatleri kontrol edin"));
        Assert.False((await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, "")).IsSuccess);
        var correction = await Entry();
        var input = Input(); input.Id = correction.Id; input.Version = correction.Version; input.Reason = "Düzeltilmiş açıklama";
        Success(await worker.SaveEntryAsync(input));
        var history = Success(await worker.GetEntryHistoryAsync(entry.Id));
        Assert.Equal(3, history.Count);
        Assert.Equal("Yöneticiye gönderildi", history[0].Action);
        Assert.Equal("Yöneticiye gönderildi", history[2].Action);
        using var snapshot = System.Text.Json.JsonDocument.Parse(history[0].Details);
        Assert.Equal("Havalimanı görevi", snapshot.RootElement.GetProperty("After").GetProperty("Reason").GetString());
        Assert.Contains("Saatleri kontrol edin", history[1].Details);
        Assert.Equal(OvertimeEntryStatus.Pending, (await Entry()).Status);
    }

    [Fact]
    public async Task ValidationRejectsMissingReasonOverlapDuplicateDayAndPartialWeeks()
    {
        await Reset();
        IOvertimeService worker = Service("worker"), hr = Service("hr", true);
        var blank = Input(); blank.Reason = " ";
        Assert.False((await worker.SaveEntryAsync(blank)).IsSuccess);
        var overlap = Input(); overlap.Intervals.Add(new() { Start = new(15, 0), End = new(17, 0) });
        Assert.False((await worker.SaveEntryAsync(overlap)).IsSuccess);
        Success(await worker.SaveEntryAsync(Input()));
        Assert.False((await worker.SaveEntryAsync(Input())).IsSuccess);
        Assert.False((await hr.CreatePeriodAsync("Bölünmüş", Monday.AddDays(1), Monday.AddDays(6), Monday.AddDays(7))).IsSuccess);
        Success(await hr.CreatePeriodAsync("Tam hafta", Monday, Monday.AddDays(6), Monday.AddDays(7)));
        Assert.False((await hr.CreatePeriodAsync("Çakışan", Monday, Monday.AddDays(13), Monday.AddDays(14))).IsSuccess);
    }

    [Fact]
    public async Task SignatureRequiresReceivedDocumentsAndReopeningInvalidatesPriorRevision()
    {
        await Reset(45);
        IOvertimeService worker = Service("worker"), manager = Service("manager"), hr = Service("hr", true);
        Success(await worker.SaveEntryAsync(Input()));
        var id = Success(await hr.CreatePeriodAsync("Test", Monday, Monday.AddDays(6), Monday.AddDays(8)));
        var delivery = await Delivery();
        Assert.False((await manager.IssueUnitAsync(delivery.Id, delivery.Version)).IsSuccess);
        var entry = await Entry();
        Success(await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        Success(await manager.IssueUnitAsync(delivery.Id, delivery.Version));
        var oldReference = Success(await manager.GetReportAsync(id, delivery.UnitId, null)).Reference;
        var period = await Period();
        Assert.False((await hr.PrepareSignatureAsync(id, period.Version)).IsSuccess);
        delivery = await Delivery();
        Success(await hr.ReopenUnitAsync(delivery.Id, delivery.Version, "Evrak ile saatler farklı"));
        var corrected = await Entry();
        Assert.Equal(OvertimeEntryStatus.Correction, corrected.Status);
        Assert.Null(corrected.PeriodId);
        var edit = Input(); edit.Id = corrected.Id; edit.Version = corrected.Version;
        Success(await worker.SaveEntryAsync(edit));
        corrected = await Entry();
        Success(await manager.ReviewAsync(corrected.Id, corrected.Version, OvertimeEntryStatus.Approved, ""));
        delivery = await Delivery();
        Success(await manager.IssueUnitAsync(delivery.Id, delivery.Version));
        Assert.NotEqual(oldReference, Success(await manager.GetReportAsync(id, delivery.UnitId, null)).Reference);
    }

    [Fact]
    public async Task ScheduleChangesPreserveAlreadyDeclaredWorkingGroup()
    {
        var seed = await Reset(40);
        Success(await Service("worker").SaveEntryAsync(Input()));
        Success(await Service("hr", true).SetScheduleAsync(seed.Title, 45));
        Assert.Equal(2400, (await Entry()).NormalWeeklyMinutes);
    }

    [Fact]
    public async Task HrTitleOptionsIgnoreLegacyNullAndBlankNames_AndKeepUnconfiguredTitles()
    {
        var seed = await Reset();
        await using (var db = database.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO UnvanTanim_Table (GorTipId, Adi)
                VALUES (1, NULL), (1, ''), (1, '   '), (1, 'Şoför');
                """);
        }

        var workspace = Success(await Service("hr", true).LoadAsync("hr", Monday, Monday.AddDays(6)));

        Assert.Equal(2, workspace.Titles.Count);
        Assert.Equal(40, Assert.Single(workspace.Titles, x => x.Id == seed.Title).WeeklyHours);
        Assert.Null(Assert.Single(workspace.Titles, x => x.Name == "Şoför").WeeklyHours);
    }

    [Fact]
    public async Task ManagerCannotApproveOwnEntry_ExistingParentUnitProvidesSuperiorApproval()
    {
        var seed = await Reset();
        await using (var db = database.CreateDbContext())
        {
            var manager = await db.Personel_Table.SingleAsync(x => x.KullaniciAdi == "manager");
            var superior = await db.Personel_Table.SingleAsync(x => x.KullaniciAdi == "other");
            var parent = new BirimTanim { Adi = "Üst Birim", KisaAdi = "UST", ParentId = 0, AmirId = superior.Id, Aktif = true, Sira = 2, BolgeId = 1 };
            db.BirimTanim_Table.Add(parent);
            await db.SaveChangesAsync();
            var unit = await db.BirimTanim_Table.SingleAsync(x => x.Id == seed.Unit);
            unit.ParentId = parent.Id;
            await db.SaveChangesAsync();
        }
        Success(await Service("manager").SaveEntryAsync(Input()));
        var entry = await Entry("manager");
        Assert.False((await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, "")).IsSuccess);
        var team = Success(await Service("other").LoadAsync("team", Monday, Monday.AddDays(6)));
        Assert.Equal(entry.Id, Assert.Single(team.Entries).Id);
        Success(await Service("other").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        Assert.Equal(new[] { "other@example.org", "manager@example.org" }, _email.Messages.Select(x => x.To));
    }

    [Fact]
    public async Task NonHrReportsCannotExposeAnotherPersonsRecordsOrUnit()
    {
        var seed = await Reset();
        Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var id = Success(await Service("hr", true).CreatePeriodAsync("Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var other = Service("other");
        Assert.False((await other.GetReportAsync(id, null, seed.Worker)).IsSuccess);
        Assert.False((await other.GetReportAsync(id, seed.Unit, null)).IsSuccess);
        Assert.False((await Service("manager").GetReportAsync(id, seed.Unit, seed.Worker)).IsSuccess);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("operatorLeft")]
    [InlineData("targetLeft")]
    public async Task DelegatedReportAccessIsLimitedToAssignedActivePersonnelAndRevokedImmediately(string change)
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        var managerId = await PersonId("manager");
        var hr = Service("hr", true);
        Success(await hr.SetDelegationsAsync(otherId, [seed.Worker], []));
        await using (var db = database.CreateDbContext())
        {
            var duty = new GorevTanim { Adi = "İdari İşler Görevlisi", BirimId = seed.Unit, Aktif = true };
            db.GorevTanim_Table.Add(duty);
            await db.SaveChangesAsync();
            (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == otherId)).GorevId = duty.Id;
            await db.SaveChangesAsync();
        }
        Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        // Unapproved entries must never appear on the printable chart.
        Success(await Service("worker").SaveEntryAsync(Input(Monday.AddDays(4))));
        var periodId = Success(await hr.CreatePeriodAsync("Yetkili çıktı testi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var delegated = Service("other");
        var report = Success(await delegated.GetReportAsync(periodId, null, seed.Worker));
        Assert.Equal(seed.Worker, Assert.Single(report.Entries).PersonelId);
        Assert.Equal(entry.Id, Assert.Single(report.Entries).Id);
        var previewCalculation = Assert.Single(report.Results);
        Assert.Equal(seed.Worker, previewCalculation.PersonelId);
        Assert.Equal(120, previewCalculation.RawMinutes);
        Assert.False(report.CanSeeSummary);
        Assert.Equal("other Test", report.DelegateName);
        Assert.Equal("İdari İşler Görevlisi", report.DelegateDuty);
        Assert.Null(Success(await Service("worker").GetReportAsync(periodId, null, null)).DelegateName);
        Assert.Empty(report.Events);
        Assert.False((await delegated.GetReportAsync(periodId, null, managerId)).IsSuccess);
        Assert.False((await delegated.GetReportAsync(periodId, seed.Unit, null)).IsSuccess);
        Assert.False((await delegated.GetReportAsync(periodId, seed.Unit, seed.Worker)).IsSuccess);
        Assert.Empty(Success(await delegated.GetReportAsync(periodId, null, null)).Entries);
        var manager = Service("manager");
        var pending = Assert.Single(Success(await manager.LoadAsync("team", Monday, Monday.AddDays(6))).Entries,
            x => x.Status == OvertimeEntryStatus.Pending);
        Success(await manager.ReviewAsync(pending.Id, pending.Version, OvertimeEntryStatus.Rejected, "Örnek ret"));
        Success(await delegated.SaveEntryAsync(Input()));
        var otherEntry = await Entry("other");
        Success(await manager.ReviewAsync(otherEntry.Id, otherEntry.Version, OvertimeEntryStatus.Approved, ""));
        var delivery = await Delivery();
        Success(await manager.IssueUnitAsync(delivery.Id, delivery.Version));
        delivery = await Delivery();
        Success(await hr.ReceiveUnitAsync(delivery.Id, delivery.Version));
        Success(await hr.PrepareSignatureAsync(periodId, (await Period()).Version));

        Assert.Equal(2, Success(await hr.GetReportAsync(periodId, null, null)).Results.Count);
        var frozenCalculation = Assert.Single(Success(await delegated.GetReportAsync(periodId, null, seed.Worker)).Results);
        Assert.Equal(seed.Worker, frozenCalculation.PersonelId);
        Assert.Equal(previewCalculation.WeeksJson, frozenCalculation.WeeksJson);

        if (change == "revoked")
            Success(await hr.SetDelegationsAsync(otherId, [], [seed.Worker]));
        else
        {
            await using var db = database.CreateDbContext();
            var id = change == "operatorLeft" ? otherId : seed.Worker;
            (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == id)).CalismaDurumu = CalismaDurumu.Ayrildi;
            await db.SaveChangesAsync();
        }
        Assert.False((await delegated.GetReportAsync(periodId, null, seed.Worker)).IsSuccess);
    }

    [Fact]
    public async Task ApprovedEntryCanReturnForCorrectionUntilUnitIsFrozen()
    {
        await Reset();
        var manager = Service("manager");
        Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        entry = await Entry();
        Success(await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Correction, "Görev saati düzeltilecek"));
        Assert.Equal(OvertimeEntryStatus.Correction, (await Entry()).Status);
    }

    [Fact]
    public async Task EditingOnlyIntervalsAlsoChangesEntryVersion()
    {
        await Reset();
        var worker = Service("worker");
        var initial = Input(); initial.Submit = false;
        Success(await worker.SaveEntryAsync(initial));
        var entry = await Entry();
        var update = Input(); update.Id = entry.Id; update.Version = entry.Version.ToArray(); update.Submit = false;
        update.Intervals[0].End = new(17, 0);
        Success(await worker.SaveEntryAsync(update));
        var updated = await Entry();
        Assert.False(entry.Version.SequenceEqual(updated.Version));
        Assert.False((await worker.SaveEntryAsync(update)).IsSuccess);
    }

    [Fact]
    public async Task RecalledSignatureRequiresNewRevision_AndRejectsInvalidSignedFile()
    {
        await Reset();
        IOvertimeService worker = Service("worker"), manager = Service("manager"), hr = Service("hr", true);
        Success(await worker.SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var id = Success(await hr.CreatePeriodAsync("Test", Monday, Monday.AddDays(6), Monday.AddDays(8)));
        var delivery = await Delivery();
        Success(await manager.IssueUnitAsync(delivery.Id, delivery.Version));
        delivery = await Delivery();
        Success(await hr.ReceiveUnitAsync(delivery.Id, delivery.Version));
        var period = await Period();
        Success(await hr.PrepareSignatureAsync(id, period.Version));
        var first = Success(await hr.GetReportAsync(id, null, null));
        period = await Period();
        Assert.False((await hr.FinalizeAsync(id, period.Version, "imza.pdf", [1, 2, 3])).IsSuccess);
        Assert.False((await hr.ReopenPeriodAsync(id, period.Version, " ")).IsSuccess);
        Success(await hr.ReopenPeriodAsync(id, period.Version, "Listeyi kontrol et"));
        var preview = Success(await hr.GetReportAsync(id, null, null));
        Assert.True(preview.IsPreview);
        Assert.Contains(preview.Events, x => x.Action == "İmza listesi geri alındı");
        period = await Period();
        Success(await hr.PrepareSignatureAsync(id, period.Version));
        Assert.NotEqual(first.Reference, Success(await hr.GetReportAsync(id, null, null)).Reference);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryWeekdayRejectsWorkHoursAndAllowsEvening(bool submit)
    {
        await Reset(45);
        var input = Input(Monday); input.Submit = submit;
        input.Intervals = [new() { Start = new(15, 59), End = new(20, 0) }];
        Assert.False((await Service("worker").SaveEntryAsync(input)).IsSuccess);
        input.Intervals = [new() { Start = new(16, 0), End = new(19, 0) }];
        Success(await Service("worker").SaveEntryAsync(input));
        if (submit)
        {
            var entry = await Entry();
            Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
            var hr = Service("hr", true);
            var periodId = Success(await hr.CreatePeriodAsync("Hafta içi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
            var result = Assert.Single(Success(await hr.GetReportAsync(periodId, null, null)).Results);
            Assert.Equal(180, result.RawMinutes);
        }
    }

    [Theory]
    [InlineData(719, 780, 0)]
    [InlineData(720, 781, 0)]
    [InlineData(720, 780, 60)]
    [InlineData(735, 760, 25)]
    public async Task OrdinaryWeekdayCountsOnlyWorkWithinLunchBreak(int startMinute, int endMinute, int expectedMinutes)
    {
        await Reset(45);
        var input = Input(Monday);
        input.Intervals = [new() { Start = TimeOnly.MinValue.AddMinutes(startMinute), End = TimeOnly.MinValue.AddMinutes(endMinute) }];
        var saved = await Service("worker").SaveEntryAsync(input);
        if (expectedMinutes == 0)
        {
            Assert.False(saved.IsSuccess);
            Assert.Contains("12:00–13:00", saved.Error.Message);
            return;
        }
        Success(saved);
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var hr = Service("hr", true);
        var periodId = Success(await hr.CreatePeriodAsync("Öğle arası", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.Equal(expectedMinutes, Assert.Single(Success(await hr.GetReportAsync(periodId, null, null)).Results).RawMinutes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ActiveHolidayCalendarEnablesDaytimeWorkAndWeekendRest(bool legacyDateFields, bool cancelled)
    {
        await Reset(45);
        var holiday = Monday.AddDays(3);
        await using (var db = database.CreateDbContext())
        {
            db.ResmiTatil_Table.Add(new() { Tatil = "Resmî tatil", Gun = holiday.Day, Ay = holiday.Month, Yil = holiday.Year,
                BaslamaTarihi = legacyDateFields ? default : holiday.AddDays(-1), BitisTarihi = legacyDateFields ? default : holiday.AddDays(1),
                IptalTarihi = cancelled ? holiday : null });
            await db.SaveChangesAsync();
        }
        var input = Input(holiday); input.Intervals = [new() { Start = new(8, 0), End = new(16, 0) }];
        var saved = await Service("worker").SaveEntryAsync(input);
        if (cancelled) { Assert.False(saved.IsSuccess); return; }
        Success(saved);
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var hr = Service("hr", true);
        var periodId = Success(await hr.CreatePeriodAsync("Tatil", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var preview = Assert.Single(Success(await hr.GetReportAsync(periodId, null, null)).Results);
        Assert.Equal(420, preview.RawMinutes);
        Assert.Equal("2026-11-v3", preview.RuleVersion);
        var delivery = await Delivery();
        Success(await hr.IssueUnitAsync(delivery.Id, delivery.Version));
        delivery = await Delivery();
        Success(await hr.ReceiveUnitAsync(delivery.Id, delivery.Version));
        Success(await hr.PrepareSignatureAsync(periodId, (await Period()).Version));
        await using (var db = database.CreateDbContext())
        {
            (await db.ResmiTatil_Table.SingleAsync()).IptalTarihi = holiday;
            await db.SaveChangesAsync();
        }
        Assert.Equal(420, Assert.Single(Success(await hr.GetReportAsync(periodId, null, null)).Results).RawMinutes);
    }

    [Theory]
    [InlineData(719, false, false)]
    [InlineData(720, true, false)]
    [InlineData(779, true, false)]
    [InlineData(780, true, false)]
    [InlineData(781, true, false)]
    [InlineData(1020, true, false)]
    [InlineData(779, true, true)]
    [InlineData(780, true, true)]
    public async Task HalfDayHolidayUsesCalendarStartTimeIncludingAnnualDefinitions(int startMinute, bool allowed, bool annual)
    {
        await Reset(45);
        var date = Monday.AddDays(2); // 28 October 2026.
        await using (var db = database.CreateDbContext())
        {
            var source = annual ? new DateTime(2000, 10, 28) : date;
            db.ResmiTatil_Table.Add(new() { Tatil = "Cumhuriyet Bayramı", Gun = 28, Ay = 10, Yil = annual ? 0 : 2026,
                BaslamaTarihi = source.AddHours(13), BitisTarihi = source.AddDays(1) });
            await db.SaveChangesAsync();
        }
        var input = Input(date);
        input.Intervals = [new() { Start = TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(startMinute)), End = new(20, 0) }];
        var result = await Service("worker").SaveEntryAsync(input);
        Assert.Equal(allowed, result.IsSuccess);
        if (!allowed) { Assert.Contains("13:00", result.Error.Message); return; }
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var hr = Service("hr", true);
        var periodId = Success(await hr.CreatePeriodAsync("Yarım gün", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var report = Success(await hr.GetReportAsync(periodId, null, null));
        Assert.Contains(date, report.PublicHolidays);
        var gross = 1200 - startMinute;
        var holidayMinutes = 1200 - Math.Max(startMinute, 780);
        Assert.Equal(gross - OvertimeCalculator.RestMinutes(holidayMinutes), Assert.Single(report.Results).RawMinutes);
        // The following full holiday has no 13:00 boundary.
        var nextDay = Input(date.AddDays(1)); nextDay.Intervals = [new() { Start = new(8, 0), End = new(12, 0) }];
        Success(await Service("worker").SaveEntryAsync(nextDay));
    }

    [Fact]
    public async Task HalfDayHolidayRejectsNormalWorkHoursButAllowsEarlyMorningOvernightPart()
    {
        await Reset(45);
        var date = Monday.AddDays(2);
        await using (var db = database.CreateDbContext())
        {
            db.ResmiTatil_Table.Add(new() { Tatil = "Yarım gün", Gun = 28, Ay = 10, Yil = 2026, BaslamaTarihi = date.AddHours(13), BitisTarihi = date });
            await db.SaveChangesAsync();
        }
        var input = Input(date);
        input.Intervals = [new() { Start = new(13, 0), End = new(14, 0) }, new() { Start = new(11, 59), End = new(12, 30) }];
        Assert.False((await Service("worker").SaveEntryAsync(input)).IsSuccess);
        input.WorkDate = date.AddDays(-1); input.EndWorkDate = date;
        input.Intervals = [new() { Start = new(22, 0), End = new(2, 0) }];
        Success(await Service("worker").SaveEntryAsync(input));
        await using var check = database.CreateDbContext();
        Assert.Equal(2, await check.OvertimeEntries.CountAsync());
        Assert.Equal(2, await check.OvertimeEvents.CountAsync());
    }

    [Fact]
    public async Task OvernightToOrdinaryWeekdayAllowsEarlyMorningPart()
    {
        await Reset(45);
        var input = Input(Monday.AddDays(6));
        input.EndWorkDate = Monday.AddDays(7);
        input.Intervals = [new() { Start = new(22, 0), End = new(2, 0) }];
        Success(await Service("worker").SaveEntryAsync(input));
        await using var db = database.CreateDbContext();
        Assert.Equal(2, await db.OvertimeEntries.CountAsync());
        Assert.Equal(2, await db.OvertimeEvents.CountAsync());
    }

    [Theory]
    [InlineData(360, 480, true)]
    [InlineData(479, 480, true)]
    [InlineData(420, 481, false)]
    [InlineData(480, 540, false)]
    [InlineData(420, 1200, false)]
    [InlineData(960, 1200, true)]
    [InlineData(990, 1200, true)]
    [InlineData(1020, 1200, true)]
    public async Task OrdinaryWeekdayAllowsOnlyIntervalsOutside0800To1600(int start, int end, bool allowed)
    {
        await Reset(45);
        var input = Input(Monday);
        input.Intervals = [new() { Start = TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(start)), End = TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(end)) }];
        Assert.Equal(allowed, (await Service("worker").SaveEntryAsync(input)).IsSuccess);
    }

    [Theory]
    [InlineData(false, 300)]
    [InlineData(true, 345)]
    public async Task MorningAndLaterWorkAreSavedTogetherWithoutRestOnNormalMorningHours(bool halfHoliday, int expectedNet)
    {
        await Reset(45);
        var date = halfHoliday ? Monday.AddDays(2) : Monday;
        if (halfHoliday)
        {
            await using var db = database.CreateDbContext();
            db.ResmiTatil_Table.Add(new() { Tatil = "Yarım gün", Gun = 28, Ay = 10, Yil = 2026, BaslamaTarihi = date.AddHours(13), BitisTarihi = date });
            await db.SaveChangesAsync();
        }
        var input = Input(date);
        input.Intervals = [new() { Start = new(6, 0), End = new(8, 0) },
            new() { Start = halfHoliday ? new(13, 0) : new(17, 0), End = halfHoliday ? new(17, 0) : new(20, 0) }];
        Success(await Service("worker").SaveEntryAsync(input));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var hr = Service("hr", true);
        var periodId = Success(await hr.CreatePeriodAsync("Sabah mesaisi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var report = Success(await hr.GetReportAsync(periodId, null, null));
        Assert.Equal(expectedNet, Assert.Single(report.Results).RawMinutes);
        Assert.Equal(expectedNet, OvertimeCalculator.NetMinutes(date, Assert.Single(report.Entries).Intervals, report.PublicHolidays, report.PublicHolidayStartMinutes));
    }

    [Fact]
    public async Task OvernightCrossing0800RollsBackBothDays()
    {
        await Reset(45);
        var input = Input(Monday.AddDays(6)); input.EndWorkDate = Monday.AddDays(7);
        input.Intervals = [new() { Start = new(22, 0), End = new(9, 0) }];
        Assert.False((await Service("worker").SaveEntryAsync(input)).IsSuccess);
        await using var db = database.CreateDbContext();
        Assert.Empty(await db.OvertimeEntries.ToListAsync());
        Assert.Empty(await db.OvertimeEvents.ToListAsync());
    }

    [Fact]
    public async Task OvernightEntrySplitsIntoCalendarDays_AndAppliesWeekendRestOnlyOnSaturday()
    {
        await Reset(45);
        var input = Input(Monday.AddDays(4));
        input.EndWorkDate = Monday.AddDays(5);
        input.Intervals = [new() { Start = new(22, 0), End = new(6, 0) }];
        Success(await Service("worker").SaveEntryAsync(input));

        var entries = Success(await Service("worker").LoadAsync("mine", Monday, Monday.AddDays(6))).Entries.OrderBy(x => x.WorkDate).ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal(Monday.AddDays(4), entries[0].WorkDate);
        Assert.Equal(1440, Assert.Single(entries[0].Intervals).EndMinute);
        Assert.Equal(Monday.AddDays(5), entries[1].WorkDate);
        Assert.Equal(0, Assert.Single(entries[1].Intervals).StartMinute);
        Assert.Equal(360, entries[1].Intervals[0].EndMinute);
        Assert.All(entries, x => Assert.Equal(OvertimeEntryStatus.Pending, x.Status));
        var week = Assert.Single(OvertimeCalculator.Calculate(entries, Monday, Monday.AddDays(6)));
        Assert.Equal(480, week.GrossMinutes);
        Assert.Equal(30, week.RestMinutes);
        Assert.Equal(450, week.OvertimeMinutes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OvernightConflictRollsBackEveryDayAndHistory(bool editExisting)
    {
        await Reset();
        var worker = Service("worker");
        var occupied = Input(Monday.AddDays(5));
        Success(await worker.SaveEntryAsync(occupied));
        var input = Input(Monday.AddDays(4));
        byte[]? previousVersion = null;
        if (editExisting)
        {
            var draft = Input(Monday.AddDays(4));
            draft.Submit = false;
            draft.Reason = "Önceki taslak";
            Success(await worker.SaveEntryAsync(draft));
            var entry = Success(await worker.LoadAsync("mine", Monday.AddDays(4), Monday.AddDays(4))).Entries.Single();
            input.Id = entry.Id;
            input.Version = entry.Version;
            previousVersion = entry.Version;
        }
        input.EndWorkDate = Monday.AddDays(5);
        input.Intervals = [new() { Start = new(22, 0), End = new(6, 0) }];

        Assert.False((await worker.SaveEntryAsync(input)).IsSuccess);

        var entries = Success(await worker.LoadAsync("mine", Monday, Monday.AddDays(6))).Entries;
        Assert.Equal(editExisting ? 2 : 1, entries.Count);
        await using var db = database.CreateDbContext();
        Assert.Equal(editExisting ? 2 : 1, await db.OvertimeEvents.CountAsync());
        if (editExisting)
        {
            var original = Assert.Single(entries, x => x.WorkDate == Monday.AddDays(4));
            Assert.Equal("Önceki taslak", original.Reason);
            Assert.Equal(OvertimeEntryStatus.Draft, original.Status);
            Assert.Equal(previousVersion, original.Version);
        }
    }

    [Fact]
    public async Task EndingExactlyAtMidnightDoesNotCreateAnEmptyNextDay()
    {
        await Reset();
        var input = Input(Monday);
        input.EndWorkDate = Monday.AddDays(1);
        input.Intervals = [new() { Start = new(22, 0), End = TimeOnly.MinValue }];
        Success(await Service("worker").SaveEntryAsync(input));
        var entry = await Entry();
        Assert.Equal(Monday, entry.WorkDate);
        Assert.Equal(1440, Assert.Single(entry.Intervals).EndMinute);
    }

    [Fact]
    public async Task InvalidOvernightDateRangeDoesNotCreateAnyRecords()
    {
        await Reset();
        var input = Input(Monday);
        input.EndWorkDate = Monday.AddDays(2);
        input.Intervals = [new() { Start = new(22, 0), End = new(6, 0) }];
        Assert.False((await Service("worker").SaveEntryAsync(input)).IsSuccess);
        await using var db = database.CreateDbContext();
        Assert.Empty(await db.OvertimeEntries.ToListAsync());
        Assert.Empty(await db.OvertimeEvents.ToListAsync());
    }

    [Fact]
    public async Task SecondEntryOnApprovedDayExplainsCorrectionAndPreservesExistingRecord()
    {
        await Reset();
        var worker = Service("worker");
        var input = Input();
        Success(await worker.SaveEntryAsync(input));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));

        var result = await worker.SaveEntryAsync(Input());

        Assert.False(result.IsSuccess);
        Assert.Contains("onaylı", result.Error.Message);
        Assert.Contains("düzeltmeye", result.Error.Message);
        Assert.Equal(OvertimeEntryStatus.Approved, (await Entry()).Status);
        Success(await worker.SaveEntryAsync(Input(input.WorkDate.AddDays(1))));
        Assert.Equal(2, Success(await worker.LoadAsync("mine", Monday, Monday.AddDays(13))).Entries.Count);
    }

    private async Task<int> PersonId(string login)
    {
        await using var db = database.CreateDbContext();
        return await db.Personel_Table.Where(x => x.KullaniciAdi == login).Select(x => x.Id).SingleAsync();
    }

    [Fact]
    public async Task OnlyHrCanManageEntryDelegations_AndGrantRequiresAUserAccount()
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        var ordinary = Service("other");
        Assert.False((await ordinary.GetDelegationsAsync()).IsSuccess);
        Assert.False((await ordinary.SetDelegationsAsync(otherId, [seed.Worker], [])).IsSuccess);
        var hr = Service("hr", true);
        Assert.False((await hr.SetDelegationsAsync(otherId, [otherId], [])).IsSuccess);
        Assert.False((await hr.SetDelegationsAsync(otherId, [int.MaxValue], [])).IsSuccess);
        await using (var db = database.CreateDbContext())
        {
            var noAccount = new Personel { Adi = "Hesapsız", Soyadi = "Personel", SicilNo = 99 };
            db.Personel_Table.Add(noAccount);
            await db.SaveChangesAsync();
            Assert.False((await hr.SetDelegationsAsync(noAccount.Id, [seed.Worker], [])).IsSuccess);
        }
        Assert.Empty(Success(await hr.GetDelegationsAsync()).Assignments);
    }

    [Fact]
    public async Task DelegateCanEnterForAssignedPersonnel_WithCorrectOwnerAndAudit_ButCannotApprove()
    {
        var seed = await Reset(40);
        var otherId = await PersonId("other");
        Success(await Service("hr", true).SetDelegationsAsync(otherId, [seed.Worker], []));
        var delegated = Service("other");
        var input = Input(); input.PersonelId = seed.Worker; input.Submit = false;
        Success(await delegated.SaveEntryAsync(input));

        var entry = await Entry();
        Assert.Equal(seed.Worker, entry.PersonelId);
        Assert.Equal("worker Test", entry.FullName);
        Assert.Equal("other", entry.Olusturan);
        Assert.Equal(seed.Unit, entry.UnitId);
        Assert.Equal(2400, entry.NormalWeeklyMinutes);
        Assert.Empty(Success(await delegated.LoadAsync("mine", Monday, Monday.AddDays(6))).Entries);
        var workspace = Success(await delegated.LoadAsync("delegated", Monday, Monday.AddDays(6)));
        Assert.Equal(seed.Worker, Assert.Single(workspace.DelegatedPeople).Id);
        Assert.Equal(entry.Id, Assert.Single(workspace.Entries).Id);
        Assert.Equal("other", Assert.Single(Success(await delegated.GetEntryHistoryAsync(entry.Id))).Olusturan);
        input.Id = entry.Id; input.Version = entry.Version; input.Submit = true;
        Success(await delegated.SaveEntryAsync(input));
        entry = await Entry();
        Assert.False((await delegated.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, "")).IsSuccess);
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        input.Version = (await Entry()).Version;
        Assert.False((await delegated.SaveEntryAsync(input)).IsSuccess);
    }

    [Fact]
    public async Task RevocationImmediatelyBlocksReadsEditsWithdrawalsAndNewEntries_WithoutDeletingRecords()
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        var hr = Service("hr", true);
        Success(await hr.SetDelegationsAsync(otherId, [seed.Worker], []));
        var delegated = Service("other");
        var input = Input(); input.PersonelId = seed.Worker;
        Success(await delegated.SaveEntryAsync(input));
        var entry = await Entry();
        Success(await hr.SetDelegationsAsync(otherId, [], [seed.Worker]));

        input.Id = entry.Id; input.Version = entry.Version;
        Assert.False((await delegated.SaveEntryAsync(input)).IsSuccess);
        Assert.False((await delegated.WithdrawAsync(entry.Id, entry.Version)).IsSuccess);
        Assert.False((await delegated.GetEntryHistoryAsync(entry.Id)).IsSuccess);
        var newInput = Input(Monday.AddDays(4)); newInput.PersonelId = seed.Worker;
        Assert.False((await delegated.SaveEntryAsync(newInput)).IsSuccess);
        var workspace = Success(await delegated.LoadAsync("delegated", Monday, Monday.AddDays(6)));
        Assert.Empty(workspace.Entries);
        Assert.Empty(workspace.DelegatedPeople);
        Assert.Equal(entry.Id, (await Entry()).Id);
        await using var db = database.CreateDbContext();
        Assert.False(Assert.Single(await db.OvertimeDelegations.ToListAsync()).IsActive);
        Assert.Equal(2, await db.OvertimeEvents.CountAsync(x => x.Action == "Mesai giriş yetkileri güncellendi"));
    }

    [Fact]
    public async Task ReplacingDelegationsRemovesOldTargets_AndStaleChangesCannotOverwriteNewPermissions()
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        var managerId = await PersonId("manager");
        var hr = Service("hr", true);
        Success(await hr.SetDelegationsAsync(otherId, [seed.Worker], []));
        Success(await hr.SetDelegationsAsync(otherId, [managerId], [seed.Worker]));
        Assert.False((await hr.SetDelegationsAsync(otherId, [], [seed.Worker])).IsSuccess);
        Assert.Equal(managerId, Assert.Single(Success(await hr.GetDelegationsAsync()).Assignments).TargetPersonelId);
        var input = Input(); input.PersonelId = seed.Worker;
        Assert.False((await Service("other").SaveEntryAsync(input)).IsSuccess);
        Success(await hr.SetDelegationsAsync(otherId, [seed.Worker], [managerId]));
        Success(await Service("other").SaveEntryAsync(input));
        await using var db = database.CreateDbContext();
        Assert.Equal(2, await db.OvertimeDelegations.CountAsync());
        Assert.Equal(1, await db.OvertimeDelegations.CountAsync(x => x.IsActive));
    }

    [Fact]
    public async Task DelegationScopeCannotBeExpandedByTamperingWithPersonOrEntryIds()
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        var managerId = await PersonId("manager");
        var hr = Service("hr", true);
        var input = Input(); input.PersonelId = seed.Worker;
        Assert.False((await Service("other").SaveEntryAsync(input)).IsSuccess);
        Assert.False((await hr.SaveEntryAsync(input)).IsSuccess);
        Success(await hr.SetDelegationsAsync(otherId, [seed.Worker, managerId], []));
        input.Submit = false;
        Success(await Service("other").SaveEntryAsync(input));
        var entry = await Entry();
        input.Id = entry.Id; input.Version = entry.Version; input.PersonelId = managerId;
        Assert.False((await Service("other").SaveEntryAsync(input)).IsSuccess);
        Assert.Equal(seed.Worker, (await Entry()).PersonelId);
    }

    [Fact]
    public async Task OvernightDelegatedEntryKeepsAssignedOwnerOnBothDays()
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        Success(await Service("hr", true).SetDelegationsAsync(otherId, [seed.Worker], []));
        var input = Input(Monday.AddDays(4));
        input.PersonelId = seed.Worker;
        input.EndWorkDate = Monday.AddDays(5);
        input.Intervals = [new() { Start = new(22, 0), End = new(6, 0) }];
        Success(await Service("other").SaveEntryAsync(input));
        var entries = Success(await Service("worker").LoadAsync("mine", Monday, Monday.AddDays(6))).Entries;
        Assert.Equal(2, entries.Count);
        Assert.All(entries, x => { Assert.Equal(seed.Worker, x.PersonelId); Assert.Equal("other", x.Olusturan); });
    }

    [Fact]
    public async Task PersonnelWithoutLoginCanBeATarget_AndTheirOwnWorkScheduleIsUsed()
    {
        var seed = await Reset(40);
        var otherId = await PersonId("other");
        int targetId;
        await using (var db = database.CreateDbContext())
        {
            var driver = new Personel { Adi = "Şoför", Soyadi = "Test", SicilNo = 88 };
            var title = new UnvanTanim { Adi = "Şoför", GorTipId = 1 };
            db.Personel_Table.Add(driver);
            db.UnvanTanim_Table.Add(title);
            await db.SaveChangesAsync();
            targetId = driver.Id;
            db.IsBilgileri_Table.Add(new() { PersonelId = driver.Id, BirimId = seed.Unit, UnvanId = title.Id, CalismaDurumu = CalismaDurumu.Calisiyor });
            db.OvertimeSchedules.Add(new() { TitleId = title.Id, WeeklyHours = 45 });
            await db.SaveChangesAsync();
        }
        Success(await Service("hr", true).SetDelegationsAsync(otherId, [targetId], []));
        var input = Input(); input.PersonelId = targetId;
        Success(await Service("other").SaveEntryAsync(input));
        var workspace = Success(await Service("other").LoadAsync("delegated", Monday, Monday.AddDays(6)));
        Assert.Equal("", Assert.Single(workspace.DelegatedPeople).UserName);
        var entry = Assert.Single(workspace.Entries);
        Assert.Equal(targetId, entry.PersonelId);
        Assert.Equal(2700, entry.NormalWeeklyMinutes);
        Assert.Equal("Şoför Test", entry.FullName);
    }

    [Fact]
    public async Task DelegationPeopleListsExcludeDepartedPersonnelAndPeopleWithoutWorkInformation()
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        int departedId, noInfoId;
        await using (var db = database.CreateDbContext())
        {
            var departed = new Personel { Adi = "Ayrılan", Soyadi = "Personel", KullaniciAdi = "departed", SicilNo = 77 };
            var noInfo = new Personel { Adi = "Bilgisiz", Soyadi = "Personel", KullaniciAdi = "noinfo", SicilNo = 78 };
            db.Personel_Table.AddRange(departed, noInfo);
            await db.SaveChangesAsync();
            departedId = departed.Id; noInfoId = noInfo.Id;
            db.IsBilgileri_Table.Add(new() { PersonelId = departedId, BirimId = seed.Unit, UnvanId = seed.Title, CalismaDurumu = CalismaDurumu.Ayrildi });
            await db.SaveChangesAsync();
        }
        var hr = Service("hr", true);
        var people = Success(await hr.GetDelegationsAsync()).People;
        Assert.Contains(people, x => x.Id == seed.Worker);
        Assert.DoesNotContain(people, x => x.Id == departedId || x.Id == noInfoId);
        Assert.False((await hr.SetDelegationsAsync(otherId, [departedId], [])).IsSuccess);
        Assert.False((await hr.SetDelegationsAsync(otherId, [noInfoId], [])).IsSuccess);
        Assert.False((await hr.SetDelegationsAsync(departedId, [seed.Worker], [])).IsSuccess);
        Assert.False((await hr.SetDelegationsAsync(noInfoId, [seed.Worker], [])).IsSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingDelegationStopsWhenOperatorOrTargetIsNoLongerWorking(bool operatorLeaves)
    {
        var seed = await Reset();
        var otherId = await PersonId("other");
        var hr = Service("hr", true);
        var delegated = Service("other");
        Success(await hr.SetDelegationsAsync(otherId, [seed.Worker], []));
        var input = Input(); input.PersonelId = seed.Worker;
        Success(await delegated.SaveEntryAsync(input));
        var entry = await Entry();
        await using (var db = database.CreateDbContext())
        {
            var id = operatorLeaves ? otherId : seed.Worker;
            var info = await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == id);
            info.CalismaDurumu = CalismaDurumu.Ayrildi;
            await db.SaveChangesAsync();
        }

        var workspace = Success(await delegated.LoadAsync("delegated", Monday, Monday.AddDays(6)));
        Assert.Empty(workspace.DelegatedPeople);
        Assert.Empty(workspace.Entries);
        Assert.False((await delegated.GetEntryHistoryAsync(entry.Id)).IsSuccess);
        var newInput = Input(Monday.AddDays(4)); newInput.PersonelId = seed.Worker;
        Assert.False((await delegated.SaveEntryAsync(newInput)).IsSuccess);
        Assert.False((await hr.SetDelegationsAsync(otherId, [seed.Worker], [seed.Worker])).IsSuccess);
        Success(await hr.SetDelegationsAsync(otherId, [], [seed.Worker]));
        Assert.Equal(entry.Id, (await Entry()).Id);
    }
}
