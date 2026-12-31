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
                typeof(Role), typeof(PersonelRole), typeof(AlternativeUnit),
                typeof(QueuedEmail), typeof(OvertimeEntry), typeof(OvertimeInterval), typeof(OvertimePeriod), typeof(OvertimeDelivery), typeof(EmailDelivery),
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
    // Test-only fixture for the states written by the external SharePoint job. No SMTP or timer runs in JENGA.
    private sealed class SharePointStub
    {
        public List<(string To, string Subject, string Body)> Messages { get; } = [];
        public bool FailDelivery { get; set; }
        public bool FailFirst { get; set; }
        public Func<Task<bool>>? OnSend { get; set; }
    }

    private readonly SharePointStub _email = new();
    private async Task<int> Dispatch(int batchSize = 20)
    {
        await using var db = database.CreateDbContext();
        var processed = 0;
        while (processed < batchSize)
        {
            // Use the same clock as the producer. SQLite strftime truncates fractional seconds.
            var now = DateTime.UtcNow;
            var item = await db.EmailQueue.OrderBy(x => x.Id)
                .FirstOrDefaultAsync(x => x.Status == EmailStatus.Pending && x.AvailableUtc <= now);
            if (item is null) break;
            item.Status = EmailStatus.Processing;
            item.Attempts++;
            await db.SaveChangesAsync();
            _email.Messages.Add((item.Recipient, item.Subject, item.HtmlBody));
            var ok = _email.OnSend != null ? await _email.OnSend() :
                !_email.FailDelivery && !(_email.FailFirst && _email.Messages.Count == 1);
            await db.Entry(item).ReloadAsync();
            item.UpdatedUtc = DateTime.UtcNow;
            item.Status = ok ? EmailStatus.Sent : item.StopRequested ? EmailStatus.Cancelled
                : item.Attempts >= QueuedEmail.MaxAttempts ? EmailStatus.Failed : EmailStatus.Pending;
            if (ok)
            {
                item.SentUtc = item.UpdatedUtc;
                db.EmailDeliveries.Add(new() { OutboxId = item.Id, Recipient = item.Recipient, SentUtc = item.UpdatedUtc });
            }
            item.LastError = item.Status is EmailStatus.Failed or EmailStatus.Pending ? "SMTP 550 (5.1.1) · Alıcı posta kutusu bulunamadı." : null;
            if (item.Status == EmailStatus.Pending) item.AvailableUtc = item.UpdatedUtc.AddMinutes(2);
            if (item.Status is EmailStatus.Sent or EmailStatus.Cancelled) item.HtmlBody = "";
            foreach (var child in await db.EmailQueue.Where(x => x.DependsOnOutboxId == item.Id && x.Status == EmailStatus.Waiting).ToListAsync())
            {
                child.Status = ok ? EmailStatus.Pending : EmailStatus.Cancelled;
                if (!ok) child.HtmlBody = "";
            }
            await db.SaveChangesAsync();
            processed++;
        }
        return processed;
    }
    private sealed class RecordingLogWriter : ILogWriter
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public void Write(LogLevel level, string message) => Entries.Add((level, message));
    }
    private readonly RecordingLogWriter _log = new();
    private IOvertimeService Service(string user, bool hr = false) => new OvertimeService(database, new TestAuthorization(user, hr), new LogService([_log]));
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
            DELETE FROM PortalToplantiDelivery_Table; DELETE FROM PortalToplantiOutbox_Table; DELETE FROM OvertimeDelegation_Table; DELETE FROM OvertimeEvent_Table; DELETE FROM OvertimeInterval_Table;
            DELETE FROM OvertimeResult_Table; DELETE FROM OvertimeEntry_Table; DELETE FROM OvertimeDelivery_Table;
            DELETE FROM OvertimePeriod_Table; DELETE FROM OvertimeSchedule_Table;
            DELETE FROM PersonelAlternatifBirim_Table;
            DELETE FROM ResmiTatil_Table;
            DELETE FROM IletisimBilgileri_Table;
            DELETE FROM Auth_PersonnelRole_Table; DELETE FROM Auth_Role_Table;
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

    private static async Task<Result<int>> CreatePeriod(IOvertimeService service, string name, DateTime start, DateTime end, DateTime due)
    {
        var preview = await service.PreviewPeriodAsync(name, start, end, due);
        return preview.IsSuccess ? await service.CreatePeriodAsync(preview.Value) : Result.Failure<int>(preview.Error);
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    public async Task WithdrawalStopsPendingAndReconcilesTheInFlightMessage(bool notify, bool smtpAccepts, int expected)
    {
        await Reset();
        var hr = Service("hr", true);
        var id = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var period = await Period();
        Assert.Equal(4, period.QueuedCount);
        Assert.Empty(_email.Messages);
        // Hold SMTP open until the competing withdrawal transaction has committed.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _email.OnSend = () => { started.TrySetResult(); return resume.Task; };
        var first = Dispatch(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Success(await hr.CancelPeriodAsync(id, period.Version, "Düzeltme", notify));
            var waiting = Assert.Single(Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).CancelledCalls);
            Assert.Equal(notify, waiting.WaitingForReceipt);
            Assert.Equal(0, await Dispatch());
        }
        finally
        {
            _email.OnSend = null;
            resume.SetResult(smtpAccepts);
        }
        Assert.Equal(1, await first);
        var call = Assert.Single(Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).CancelledCalls);
        Assert.Equal(expected, call.QueuedCount);
        Assert.False(call.WaitingForReceipt);
        Assert.Equal(expected, await Dispatch());
        Assert.Equal(1 + expected, _email.Messages.Count);
        if (expected == 1)
        {
            Assert.Equal(_email.Messages[0].To, _email.Messages[1].To);
            Assert.Contains("İptali", _email.Messages[1].Subject);
        }
        await using var db = database.CreateDbContext();
        Assert.Equal(smtpAccepts ? 3 : notify ? 5 : 4, await db.EmailQueue.CountAsync(x => x.Status == EmailStatus.Cancelled));
        Assert.False(await db.EmailQueue.AnyAsync(x => x.HtmlBody != "" || x.LeaseId != null));
    }

    [Fact]
    public async Task SharedFailureIsVisibleAndAdminCanRetryOneOriginalMessage()
    {
        await Reset();
        var hr = Service("hr", true);
        Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        await using var db = database.CreateDbContext();
        await db.EmailQueue.ExecuteUpdateAsync(s => s.SetProperty(x => x.Attempts, 7));
        _email.FailFirst = true;
        Assert.Equal(4, await Dispatch());
        var failed = await db.EmailQueue.SingleAsync(x => x.Status == EmailStatus.Failed);
        Assert.Equal(8, failed.Attempts);
        Assert.Contains("SMTP 550 (5.1.1)", failed.LastError);
        Assert.Contains("posta kutusu bulunamadı", failed.LastError);
        Assert.Equal(failed.LastError, Assert.Single(Success(await QueueAdmin().ListAsync(MailFilter.Failed, null, 1)).Rows).LastError);
        Assert.Contains("Fazla Mesai Girişi", failed.HtmlBody);
        Assert.Equal(1, _email.Messages.Count(x => x.To == failed.Recipient));
        Assert.Equal(3, await db.EmailQueue.CountAsync(x => x.Status == EmailStatus.Sent));
        Assert.Equal(1, await db.EmailQueue.CountAsync(x => x.Status == EmailStatus.Failed));
        Assert.Equal(0, await Dispatch());
        var retry = new MailRetry(failed.Id, failed.UpdatedUtc);
        Assert.True((await QueueAdmin().RetryAsync([retry])).IsSuccess);
        Assert.Null((await db.EmailQueue.AsNoTracking().SingleAsync(x => x.Id == failed.Id)).LastError);
        Assert.True((await QueueAdmin().RetryAsync([retry])).IsFailure);
        Assert.Equal(1, (await Period()).QueuedCount);
        _email.FailDelivery = false;
        Assert.Equal(1, await Dispatch());
        Assert.Equal(4, (await Period()).AcceptedCount);
        Assert.Equal(_email.Messages[0], _email.Messages.Last());
        await db.Entry(failed).ReloadAsync();
        Assert.Equal(EmailStatus.Sent, failed.Status);
        Assert.Null(failed.LastError);
        Assert.Equal(1, failed.Attempts);
        Assert.Empty(failed.HtmlBody);
    }

    private sealed class QueueAuthorization(bool view, bool manage, string login) : IServiceAuthorizationContext
    {
        public Task<string?> GetUserNameAsync(CancellationToken ct = default) => Task.FromResult<string?>(login);
        public Task<IReadOnlyList<int>> GetAuthorizedRegionIdsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<int>>([]);
        public Task<bool> HasPermissionAsync(ModuleName module, Operation op, CancellationToken ct = default)
            => Task.FromResult(module == ModuleName.Admin && (op == Operation.View && view || op == Operation.Manage && manage));
    }

    private EmailQueueAdminService QueueAdmin(bool view = true, bool manage = true, string login = "queue-admin")
    {
        var log = new LogService([_log]);
        return new(database, new QueueAuthorization(view, manage, login), log);
    }

    [Fact]
    public async Task TestMailUsesCurrentAdministratorAndOnlyEnqueuesOneConfirmedAddress()
    {
        var seed = await Reset();
        await using var db = database.CreateDbContext();
        var person = await db.Personel_Table.SingleAsync(p => p.Id == seed.Worker);
        person.Adi = "Ali <A>";
        var contact = await db.IletisimBilgileri_Table.SingleAsync(x => x.PersonelId == person.Id);
        contact.IntranetEPosta = "backup@example.org";
        db.PersonelRol_Table.Add(new() { PersonelId = person.Id, Role = new Role { Name = "Sistem Yöneticisi" } });
        await db.SaveChangesAsync();
        var admin = QueueAdmin(login: @"DOMAIN\worker");
        var profile = Success(await admin.ListAsync(MailFilter.All, null, 1)).TestProfile!;
        Assert.Equal("worker@example.org", profile.Address);
        Assert.Equal("Ali <A> Test", profile.FullName);
        foreach (var invalid in new[] { "", "not an email", "a@example.org,b@example.org", "a@example.org;b@example.org",
                     "a@example.org\r\nBcc: b@example.org", "Ali <a@example.org>" })
            Assert.True((await admin.EnqueueTestAsync(invalid)).IsFailure);
        Assert.Empty(await db.EmailQueue.ToListAsync());
        var id = Success(await admin.EnqueueTestAsync(" worker@example.org "));
        var mail = await db.EmailQueue.SingleAsync();
        Assert.Equal(id, mail.Id);
        Assert.Equal("worker@example.org", mail.Recipient);
        Assert.Equal(@"DOMAIN\worker", mail.UserLogin);
        Assert.Equal("JENGA – Test E-postası", mail.Subject);
        Assert.Equal(("JENGA", "HtmlEmail", EmailQueue.Test, EmailStatus.Pending),
            (mail.SourceApp, mail.MessageKind, mail.Topic, mail.Status));
        Assert.Contains("Sayın Ali &lt;A&gt; Test,", mail.HtmlBody);
        Assert.Contains("Gönderim talebi tarihi", mail.HtmlBody);
        Assert.Contains("JENGA Sistem Yönetimi", mail.HtmlBody);
        Assert.Empty(_email.Messages);
        Assert.Equal(1, await Dispatch());
        Assert.Equal("worker@example.org", Assert.Single(_email.Messages).To);
        contact.InternetEPosta = "invalid";
        await db.SaveChangesAsync();
        Assert.Equal("backup@example.org", Success(await admin.ListAsync(MailFilter.All, null, 1)).TestProfile!.Address);
        var other = Success(await admin.EnqueueTestAsync("other@example.org"));
        var second = await db.EmailQueue.SingleAsync(x => x.Id == other);
        Assert.Equal("other@example.org", second.Recipient);
        Assert.Contains("Merhaba,", second.HtmlBody);
        Assert.DoesNotContain("Ali", second.HtmlBody);
    }

    [Fact]
    public async Task TestMailRequiresSystemRoleEvenForManagersAndRechecksBeforeEnqueueAndRetry()
    {
        var seed = await Reset();
        await using var db = database.CreateDbContext();
        const string address = "worker@example.org";
        var role = new PersonelRole { PersonelId = seed.Worker, Role = new Role { Name = "Sistem Yöneticisi" } };
        db.PersonelRol_Table.Add(role);
        await db.SaveChangesAsync();
        var admin = QueueAdmin(login: "worker@example.org");
        var viewer = QueueAdmin(manage: false, login: "worker");
        Assert.Null(Success(await viewer.ListAsync(MailFilter.All, null, 1)).TestProfile);
        Assert.True((await viewer.EnqueueTestAsync(address)).IsFailure);
        Assert.NotNull(Success(await admin.ListAsync(MailFilter.All, null, 1)).TestProfile);
        var id = Success(await admin.EnqueueTestAsync(address));
        var mail = await db.EmailQueue.SingleAsync();
        mail.Status = EmailStatus.Failed;
        db.PersonelRol_Table.Remove(role);
        await db.SaveChangesAsync();
        Assert.True((await admin.EnqueueTestAsync(address)).IsFailure);
        var list = Success(await admin.ListAsync(MailFilter.Failed, null, 1));
        Assert.Null(list.TestProfile);
        Assert.False(Assert.Single(list.Rows).CanRetry);
        Assert.True((await admin.RetryAsync([new(id, mail.UpdatedUtc)])).IsFailure);
        Assert.Equal(1, await db.EmailQueue.CountAsync(x => x.Status == EmailStatus.Failed));
    }

    [Fact]
    public async Task QueueAdminEnforcesPermissionsPaginatesAndRejectsStaleOrUnavailableMessages()
    {
        await Reset();
        await using var db = database.CreateDbContext();
        for (var i = 0; i < 30; i++)
            EmailQueue.Enqueue(db, "General", $"user{i}@example.org", $"Konu {i}", "Body");
        await db.SaveChangesAsync();
        var messages = await db.EmailQueue.OrderBy(x => x.Id).ToListAsync();
        messages[0].Status = EmailStatus.Sent;
        messages[1].Status = EmailStatus.Processing;
        messages[2].Status = EmailStatus.Cancelled;
        foreach (var row in messages.Skip(3).Take(3))
        {
            row.Status = EmailStatus.Failed;
            row.Attempts = 8;
        }
        messages[3].HtmlBody = "";
        await db.SaveChangesAsync();
        var admin = QueueAdmin();
        var viewer = QueueAdmin(manage: false);
        Assert.True((await QueueAdmin(false, false).ListAsync(MailFilter.All, null, 1)).IsFailure);
        var waiting = Success(await viewer.ListAsync(MailFilter.Waiting, null, 1));
        Assert.Equal((25, 1, 3, 1), (waiting.Waiting, waiting.Sent, waiting.Failed, waiting.Cancelled));
        Assert.False(waiting.CanManage);
        Assert.Contains(waiting.Rows, x => x.Status == EmailStatus.Processing);
        Assert.Equal(5, Success(await admin.ListAsync(MailFilter.All, "", 2)).Rows.Count);
        Assert.Single(Success(await admin.ListAsync(MailFilter.Sent, "user0@", 1)).Rows);
        var old = Assert.Single(Success(await admin.ListAsync(MailFilter.Failed, "Konu 3", 1)).Rows);
        Assert.False(old.CanRetry);
        MailRetry Select(int i) => new(messages[i].Id, messages[i].UpdatedUtc);
        Assert.True((await viewer.RetryAsync([Select(4)])).IsFailure);
        foreach (var i in new[] { 0, 1, 2, 3, 6 })
            Assert.True((await admin.RetryAsync([Select(4), Select(i)])).IsFailure);
        Assert.True((await admin.RetryAsync([new(messages[4].Id, DateTime.UtcNow.AddDays(-1))])).IsFailure);
        Assert.True((await admin.RetryAsync([Select(4), Select(5)])).IsSuccess);
        Assert.Equal(1, Success(await admin.ListAsync(MailFilter.Failed, null, 1)).Failed);
        Assert.Empty(_email.Messages);
    }

    [Fact]
    public async Task RetryingACancellationUpdatesOnlyTheCancellationReceipt()
    {
        await Reset();
        var hr = Service("hr", true);
        var period = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.Equal(1, await Dispatch(1));
        Success(await hr.CancelPeriodAsync(period, (await Period()).Version, "Tarih"));
        await using var db = database.CreateDbContext();
        await db.EmailQueue.Where(x => x.Status == EmailStatus.Pending).ExecuteUpdateAsync(s => s.SetProperty(x => x.Attempts, 7));
        _email.FailDelivery = true;
        Assert.Equal(1, await Dispatch());
        var failed = Assert.Single(Success(await QueueAdmin().ListAsync(MailFilter.Failed, null, 1)).Rows);
        Assert.Equal(EmailQueue.Cancellation, failed.Topic);
        Assert.True((await QueueAdmin().RetryAsync([new(failed.Id, failed.UpdatedUtc)])).IsSuccess);
        Assert.True(await db.EmailQueue.AnyAsync(x => x.Topic == EmailQueue.Cancellation && x.Status == EmailStatus.Pending));
        _email.FailDelivery = false;
        Assert.Equal(1, await Dispatch());
        Assert.Equal(_email.Messages[1], _email.Messages[2]);
        Assert.True(await db.EmailQueue.AnyAsync(x => x.Topic == EmailQueue.Cancellation && x.Status == EmailStatus.Sent));
    }

    [Fact]
    public async Task WithdrawalDisablesFailedCallRetriesAndClearsRetainedContent()
    {
        await Reset();
        var hr = Service("hr", true);
        var period = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        await using var db = database.CreateDbContext();
        await db.EmailQueue.ExecuteUpdateAsync(s => s.SetProperty(x => x.Attempts, 7));
        _email.FailDelivery = true;
        await Dispatch();
        var first = Success(await QueueAdmin().ListAsync(MailFilter.Failed, null, 1)).Rows.First();
        Success(await hr.CancelPeriodAsync(period, (await Period()).Version, "İptal"));
        Assert.True((await QueueAdmin().RetryAsync([new(first.Id, first.UpdatedUtc)])).IsFailure);
        Assert.False(await db.EmailQueue.AnyAsync(x => x.HtmlBody != "" || !x.StopRequested));
        Assert.Equal(0, await Dispatch());
    }

    [Fact]
    public async Task StandaloneEmailApiPersistsSeparateCopiesAndNeverCallsSmtpInline()
    {
        await Reset();
        IEmailService service = new QueuedEmailService(database, new LogService([_log]));
        await service.SendAsync("one@example.org", "First", "First body");
        Assert.True(await service.TrySendAsync(["two@example.org", "TWO@example.org", "three@example.org"], "Second", "Second body"));
        Assert.False(await service.TrySendAsync(["other@example.org", "invalid address"], "Invalid", "Invalid body"));
        await using var db = database.CreateDbContext();
        Assert.Equal(3, await db.EmailQueue.CountAsync(x => x.Topic == "General" && x.Status == EmailStatus.Pending));
        Assert.Empty(_email.Messages);
        Assert.Equal(3, await Dispatch());
        Assert.Equal(new[] { "one@example.org", "three@example.org", "two@example.org" },
            _email.Messages.Select(x => x.To).Order());
    }

    [Fact]
    public async Task AdminAndCancellationCannotTouchPortalOrMeetingRowsOrResendDeliveredMessages()
    {
        await Reset();
        await using var db = database.CreateDbContext();
        var other = EmailQueue.Enqueue(db, EmailQueue.Collection, "portal@example.org", "Portal", "secret", 10);
        other.SourceApp = "PortalApps";
        var meeting = EmailQueue.Enqueue(db, EmailQueue.Collection, "meeting@example.org", "Meeting", "secret", 10);
        meeting.MessageKind = "Meeting";
        var sent = EmailQueue.Enqueue(db, "General", "sent@example.org", "Sent", "secret");
        foreach (var m in new[] { other, meeting, sent }) m.Status = EmailStatus.Failed;
        await db.SaveChangesAsync();
        db.EmailDeliveries.Add(new() { OutboxId = sent.Id, Recipient = sent.Recipient, SentUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var admin = QueueAdmin();
        var rows = Success(await admin.ListAsync(MailFilter.All, "", 1)).Rows;
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, x => x.Id == other.Id && x.SourceApp == "PortalApps");
        Assert.DoesNotContain(rows, x => x.Id == meeting.Id);
        Assert.All(rows, row => Assert.False(row.CanRetry));
        foreach (var row in new[] { other, meeting, sent })
            Assert.True((await admin.RetryAsync([new(row.Id, row.UpdatedUtc)])).IsFailure);
        Assert.Equal(0, await EmailQueue.CancelBatchAsync(db, EmailQueue.Collection, 10));
        Assert.Equal(3, await db.EmailQueue.IgnoreQueryFilters().CountAsync(x => x.Status == EmailStatus.Failed));
    }

    [Fact]
    public async Task SharedQueueScopesSearchCountsAndRetriesWithoutExposingMeetingPayloads()
    {
        await Reset();
        await using var db = database.CreateDbContext();
        var jenga = EmailQueue.Enqueue(db, EmailQueue.Test, "admin@example.org", "Test", "Body");
        var meeting = new QueuedEmail
        {
            SourceApp = "PortalApps", MessageKind = "Meeting", MeetingId = 98412,
            Recipient = null!, Topic = null!, Subject = null!, HtmlBody = "<private>secret</private>",
            Status = EmailStatus.Failed, LastError = "SMTP 550", Attempts = 8,
            CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow, AvailableUtc = DateTime.UtcNow
        };
        db.EmailQueue.Add(meeting);
        var html = EmailQueue.Enqueue(db, "NBYS.FTK", "ftk@example.org", "FTK", "Body");
        html.SourceApp = "PortalApps";
        html.Status = EmailStatus.Sent;
        var calendar = EmailQueue.Enqueue(db, "MTS.Activity", "mts@example.org", "Faaliyet", "Body");
        calendar.SourceApp = "PortalApps";
        calendar.MessageKind = "CalendarEmail";
        calendar.Status = EmailStatus.Failed;
        var unknown = EmailQueue.Enqueue(db, "Hidden", "hidden@example.org", "Other", "Body");
        unknown.SourceApp = "Other";
        await db.SaveChangesAsync();
        foreach (var address in new[] { "first@example.org", "second@example.org" })
            db.EmailDeliveries.Add(new() { OutboxId = meeting.Id, Recipient = address, SentUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var admin = QueueAdmin();
        var all = Success(await admin.ListAsync(MailFilter.All, null, 1));
        Assert.Equal((4, 1, 2, 1), (all.Rows.Count, all.Sent, all.Failed, all.Waiting));
        var portal = Success(await admin.ListAsync(MailFilter.Failed, null, 1, MailSource.PortalApps));
        Assert.Equal((2, 1, 0), (portal.Rows.Count, portal.Sent, portal.Waiting));
        Assert.All(portal.Rows, row => Assert.False(row.CanRetry));
        var row = Assert.Single(portal.Rows, x => x.MessageKind == "Meeting");
        Assert.Equal(98412, row.MeetingId);
        Assert.Equal(2, row.DeliveryCount);
        Assert.Equal("SMTP 550", row.LastError);
        Assert.DoesNotContain("secret", row.ToString());
        foreach (var term in new[] { "98412", "second@example.org" })
            Assert.Equal(meeting.Id, Assert.Single(Success(await admin.ListAsync(MailFilter.All, term, 1)).Rows).Id);
        Assert.Equal(html.Id, Assert.Single(Success(await admin.ListAsync(MailFilter.All, "FTK", 1, MailSource.PortalApps)).Rows).Id);
        Assert.Equal(jenga.Id, Assert.Single(Success(await admin.ListAsync(MailFilter.All, null, 1, MailSource.Jenga)).Rows).Id);
        Assert.True((await admin.ListAsync(MailFilter.All, null, 1, (MailSource)999)).IsFailure);
        Assert.True((await QueueAdmin(false, false).ListAsync(MailFilter.All, null, 1, MailSource.PortalApps)).IsFailure);
        foreach (var item in portal.Rows)
            Assert.True((await admin.RetryAsync([new(item.Id, item.UpdatedUtc)])).IsFailure);
        Assert.Equal(jenga.Id, (await db.EmailQueue.SingleAsync()).Id);
    }

    [Fact]
    public async Task WithdrawalBeforeFirstDispatchNeverSendsEitherMessage()
    {
        await Reset();
        var hr = Service("hr", true);
        var id = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Success(await hr.CancelPeriodAsync(id, (await Period()).Version, "Yanlış tarih"));
        Assert.Equal(0, await Dispatch());
        await using var db = database.CreateDbContext();
        Assert.Equal(4, await db.EmailQueue.CountAsync(x => x.Status == EmailStatus.Cancelled && x.Attempts == 0));
        Assert.Empty(_email.Messages);
    }

    [Fact]
    public async Task DuplicateBatchAddressFailsAtomicallyAndOtherTopicsRemainIndependent()
    {
        await Reset();
        await using var db = database.CreateDbContext();
        EmailQueue.Enqueue(db, "One", "test@example.org", "A", "A", 42);
        EmailQueue.Enqueue(db, "One", "test@example.org", "B", "B", 42);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        Assert.False(await db.EmailQueue.AnyAsync());
        EmailQueue.Enqueue(db, "One", "test@example.org", "A", "A", 42);
        EmailQueue.Enqueue(db, "Two", "test@example.org", "B", "B", 42);
        await db.SaveChangesAsync();
        Assert.Equal(1, await EmailQueue.CancelBatchAsync(db, "One", 42));
        Assert.Equal(1, await Dispatch());
        Assert.Equal("B", Assert.Single(_email.Messages).Subject);
    }

    [Fact]
    public async Task CollectionWithoutEmailSkipsRecipientsAndCannotSendCancellationEvenWhenReenabled()
    {
        await Reset();
        var hr = Service("hr", true);
        var preview = Success(await hr.PreviewPeriodAsync("Sessiz", Monday, Monday.AddDays(6), Monday.AddDays(9), sendEmail: false));
        Assert.False(preview.SendEmail);
        Assert.Equal((0, 0, 0), (preview.RecipientCount, preview.MissingCount, preview.DuplicateCount));
        Assert.True((await hr.CreatePeriodAsync(preview with { SendEmail = true })).IsFailure);
        var id = Success(await hr.CreatePeriodAsync(preview));
        Assert.Equal(id, (await Delivery()).PeriodId);
        Assert.Empty(_email.Messages);
        await using var db = database.CreateDbContext();
        Assert.False(await db.EmailQueue.AnyAsync());
        Success(await hr.CancelPeriodAsync(id, (await Period()).Version, "İptal", sendEmail: true));
        Assert.Empty(_email.Messages);
        var cancelled = Assert.Single(Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).CancelledCalls);
        Assert.Equal(0, cancelled.NotificationCount);
    }

    [Fact]
    public async Task DisablingEmailBeforeCancellationPreservesInitialReceiptsAndSkipsCancellationMail()
    {
        await Reset();
        var hr = Service("hr", true);
        var preview = Success(await hr.PreviewPeriodAsync("Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.True(preview.SendEmail);
        var id = Success(await hr.CreatePeriodAsync(preview));
        Assert.Empty(_email.Messages);
        await Dispatch();
        Assert.Equal(4, _email.Messages.Count);
        _email.Messages.Clear();
        Success(await hr.CancelPeriodAsync(id, (await Period()).Version, "Tarih hatası", sendEmail: false));
        Assert.Equal(0, await Dispatch());
        Assert.Empty(_email.Messages);
        var cancelled = Assert.Single(Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).CancelledCalls);
        Assert.Equal((0, 0, "Tarih hatası"), (cancelled.NotificationCount, cancelled.AcceptedCount, cancelled.Reason));
        await using var db = database.CreateDbContext();
        Assert.Equal(4, await db.EmailDeliveries.CountAsync());
    }

    [Fact]
    public async Task CollectionPreviewIsReadOnlyAndChangesRequireFreshConfirmation()
    {
        var seed = await Reset();
        var hr = Service("hr", true);
        var worker = Service("worker");
        var end = Monday.AddDays(6);
        var other = await PersonId("other");
        await using var db = database.CreateDbContext();
        var contact = await db.IletisimBilgileri_Table.SingleAsync(x => x.PersonelId == seed.Worker);
        contact.InternetEPosta = "invalid";
        (await db.IletisimBilgileri_Table.SingleAsync(x => x.PersonelId == other)).InternetEPosta = "HR@example.org";
        await db.SaveChangesAsync();

        Assert.True((await worker.PreviewPeriodAsync("Test", Monday, end, end)).IsFailure);
        var preview = Success(await hr.PreviewPeriodAsync("Test", Monday, end, end));
        Assert.Equal((2, 1, 1), (preview.RecipientCount, preview.MissingCount, preview.DuplicateCount));
        Assert.True((await worker.CreatePeriodAsync(preview)).IsFailure);
        contact.IntranetEPosta = "new@example.org";
        await db.SaveChangesAsync();
        Assert.True((await hr.CreatePeriodAsync(preview)).IsFailure);
        var updated = Success(await hr.PreviewPeriodAsync("Test", Monday, end, end));
        Assert.Equal(3, updated.RecipientCount);
        contact.IntranetEPosta = "replacement@example.org";
        await db.SaveChangesAsync();
        Assert.True((await hr.CreatePeriodAsync(updated)).IsFailure);
        Assert.False(await db.OvertimePeriods.AnyAsync());
        Assert.Empty(_email.Messages);
        var confirmed = Success(await hr.PreviewPeriodAsync("Test", Monday, end, end));
        Success(await hr.CreatePeriodAsync(confirmed));
        Assert.Empty(_email.Messages);
        await Dispatch();
        Assert.Equal(confirmed.RecipientCount, _email.Messages.Count);
        Assert.Contains(_email.Messages, x => x.To == "replacement@example.org");
    }

    [Fact]
    public async Task CancellationNotifiesOnlyOriginalAcceptedRecipientsAndReleasesDates()
    {
        var seed = await Reset();
        var hr = Service("hr", true);
        var manager = Service("manager");
        _email.FailFirst = true;
        var id = Success(await CreatePeriod(hr, "Ekim <1>", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        await Dispatch();
        var original = _email.Messages.Skip(1).Select(x => x.To).Order().ToArray();
        var period = await Period();
        Assert.Equal(3, period.AcceptedCount);
        Assert.Equal(1, period.QueuedCount);
        var delivery = await Delivery();
        _email.Messages.Clear();
        _email.FailFirst = false;
        await using var db = database.CreateDbContext();
        foreach (var contact in await db.IletisimBilgileri_Table.ToListAsync())
            contact.InternetEPosta = $"new{contact.PersonelId}@example.org";
        await db.SaveChangesAsync();
        Assert.True((await manager.CancelPeriodAsync(id, period.Version, "test")).IsFailure);
        Assert.True((await hr.CancelPeriodAsync(id, [], "test")).IsFailure);
        Assert.True((await hr.CancelPeriodAsync(id, period.Version, "  ")).IsFailure);
        Assert.True((await hr.CancelPeriodAsync(id, period.Version, new string('x', 2001))).IsFailure);
        Assert.Empty(_email.Messages);
        Success(await hr.CancelPeriodAsync(id, period.Version, "  Tarih hatası  "));
        Assert.True((await hr.CancelPeriodAsync(id, period.Version, "tekrar")).IsFailure);
        Assert.Empty(_email.Messages);
        await Dispatch();
        Assert.Equal(original, _email.Messages.Select(x => x.To).Order());
        Assert.All(_email.Messages, x =>
        {
            Assert.Contains("İptali", x.Subject);
            Assert.StartsWith($"<p>Sayın {x.To.Split('@')[0]} Test,</p>", x.Body);
            Assert.EndsWith("<p>İyi çalışmalar dileriz.<br><strong>Personel Kısmı</strong></p>", x.Body);
            Assert.Contains("Ekim &lt;1&gt;", x.Body);
            Assert.DoesNotContain("Tarih hatası", x.Body);
        });
        Assert.Equal(3, await db.EmailQueue.CountAsync(x => x.Topic == EmailQueue.Cancellation && x.Status == EmailStatus.Sent));
        var history = Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6)));
        var cancelled = Assert.Single(history.CancelledCalls);
        Assert.Equal((3, 3), (cancelled.NotificationCount, cancelled.AcceptedCount));
        Assert.Equal((id, "Tarih hatası", "hr"), (cancelled.Id, cancelled.Reason, cancelled.CancelledBy));
        Assert.NotNull(cancelled.CancelledAt);
        Assert.Empty(history.Periods);
        Assert.Empty(history.Deliveries);
        var team = Success(await manager.LoadAsync("team", Monday, Monday.AddDays(6)));
        Assert.Empty(team.Periods);
        Assert.Empty(team.CancelledCalls);
        Assert.Empty(team.Deliveries);
        Assert.True((await hr.GetReportAsync(id, null, null)).IsFailure);
        Assert.True((await manager.GetReportAsync(id, seed.Unit, null)).IsFailure);
        Assert.True((await manager.IssueUnitAsync(delivery.Id, delivery.Version)).IsFailure);
        var next = Success(await CreatePeriod(hr, "Yeni", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.NotEqual(id, next);
        Success(await Service("worker").SaveEntryAsync(Input()));
        Assert.Equal(next, (await Period()).Id);
    }

    [Fact]
    public async Task CancellationKeepsTheOriginalGreetingForPersonalAndSharedAddresses()
    {
        var seed = await Reset();
        var hr = Service("hr", true);
        await using var db = database.CreateDbContext();
        var employee = await db.Personel_Table.SingleAsync(x => x.Id == seed.Worker);
        employee.Adi = "Ayşe Nur";
        employee.Soyadi = "Çelik <Test>";
        var shared = await db.IletisimBilgileri_Table.SingleAsync(x => x.InternetEPosta == "other@example.org");
        shared.InternetEPosta = "hr@example.org";
        await db.SaveChangesAsync();
        var id = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        await Dispatch();
        _email.Messages.Clear();
        employee.Soyadi = "Yeni";
        shared.InternetEPosta = "other@example.org";
        await db.SaveChangesAsync();

        Success(await hr.CancelPeriodAsync(id, (await Period()).Version, "Tarih hatası"));
        await Dispatch();
        Assert.Equal(3, _email.Messages.Count);
        var personal = Assert.Single(_email.Messages, x => x.To == "worker@example.org");
        Assert.StartsWith("<p>Sayın Ayşe Nur Çelik <Test>,</p>", System.Net.WebUtility.HtmlDecode(personal.Body));
        Assert.DoesNotContain("<Test>", personal.Body);
        var common = Assert.Single(_email.Messages, x => x.To == "hr@example.org");
        Assert.StartsWith("<p>Sayın Çalışma Arkadaşımız,</p>", common.Body);
        Assert.Contains("<strong>Personel Kısmı</strong>", common.Body);
    }

    [Fact]
    public async Task CancellationReleasesReceivedChartOnlyAfterSignatureRecallAndPreservesApprovals()
    {
        await Reset();
        var hr = Service("hr", true);
        var manager = Service("manager");
        Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await manager.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, "Uygun"));
        var id = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var period = await Period();
        var delivery = await Delivery();
        Success(await manager.IssueUnitAsync(delivery.Id, delivery.Version));
        Assert.True((await hr.CancelPeriodAsync(id, period.Version, "Hata")).IsFailure);
        delivery = await Delivery();
        Success(await hr.ReceiveUnitAsync(delivery.Id, delivery.Version));
        Assert.True((await hr.CancelPeriodAsync(id, period.Version, "Hata")).IsFailure);
        Success(await hr.PrepareSignatureAsync(id, period.Version));
        period = await Period();
        delivery = await Delivery();
        Assert.True((await hr.CancelPeriodAsync(id, period.Version, "Hata")).IsFailure);
        Assert.True((await hr.ReleaseUnitAsync(delivery.Id, delivery.Version, "Hata")).IsFailure);
        Success(await hr.ReopenPeriodAsync(id, period.Version, "Hata"));
        Assert.True((await manager.ReleaseUnitAsync(delivery.Id, delivery.Version, "Hata")).IsFailure);
        Assert.True((await hr.ReleaseUnitAsync(delivery.Id, delivery.Version, " ")).IsFailure);
        Success(await hr.ReleaseUnitAsync(delivery.Id, delivery.Version, "Çağrı iptali"));
        delivery = await Delivery();
        Assert.Null(delivery.ReceivedAt);
        Assert.Null(delivery.IssuedAt);
        Assert.Equal(OvertimeDeliveryStatus.Requested, delivery.Status);
        Success(await hr.CancelPeriodAsync(id, (await Period()).Version, "Hata"));
        var kept = await Entry();
        Assert.Equal(entry.Id, kept.Id);
        Assert.Equal(OvertimeEntryStatus.Approved, kept.Status);
        Assert.Null(kept.PeriodId);
        Assert.Equal("Uygun", kept.ReviewReason);
    }

    [Fact]
    public async Task WithdrawalRequiresMatchingSharedDeliveryEvenIfStatusIsSent()
    {
        await Reset();
        var hr = Service("hr", true);
        var id = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        await using var db = database.CreateDbContext();
        await db.EmailQueue.ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, EmailStatus.Sent));
        var first = await db.EmailQueue.FirstAsync();
        db.EmailDeliveries.Add(new() { OutboxId = first.Id, Recipient = "wrong@example.org", SentUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Success(await hr.CancelPeriodAsync(id, (await Period()).Version, "Tarih"));
        Assert.False(await db.EmailQueue.AnyAsync(x => x.Topic == EmailQueue.Cancellation));
    }

    [Fact]
    public async Task LegacyPeriodWithoutRecordedRecipientsCancelsWithoutSendingMail()
    {
        await Reset();
        await using var db = database.CreateDbContext();
        var period = new OvertimePeriod { Name = "Önceki", StartDate = Monday, EndDate = Monday.AddDays(6), DueDate = Monday.AddDays(7) };
        db.OvertimePeriods.Add(period);
        await db.SaveChangesAsync();
        Success(await Service("hr", true).CancelPeriodAsync(period.Id, period.Version, "İptal"));
        Assert.Empty(_email.Messages);
        Assert.Equal(OvertimePeriodStatus.Cancelled, (await db.OvertimePeriods.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task CollectionCallReachesAllWorkingStaffWithOrWithoutOvertimeOrUnit()
    {
        var seed = await Reset();
        var other = await PersonId("other");
        var input = Input();
        input.NotifyByEmail = false;
        Success(await Service("worker").SaveEntryAsync(input));
        await using var db = database.CreateDbContext();
        (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == other)).BirimId = null;
        var employee = await db.Personel_Table.SingleAsync(x => x.Id == other);
        employee.Adi = "  Ayşe Nur ";
        employee.Soyadi = " Çelik <Test> ";
        var contact = await db.IletisimBilgileri_Table.SingleAsync(x => x.PersonelId == other);
        contact.InternetEPosta = " ";
        contact.IntranetEPosta = " other@intranet.test ";
        await db.SaveChangesAsync();

        var hr = Service("hr", true);
        var id = Success(await CreatePeriod(hr, "Ekim <1>", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.False((await CreatePeriod(hr, "Tekrar", Monday, Monday.AddDays(6), Monday.AddDays(9))).IsSuccess);
        Assert.Empty(_email.Messages);
        await Dispatch();
        Assert.Equal(new[] { "hr@example.org", "manager@example.org", "other@intranet.test", "worker@example.org" },
            _email.Messages.Select(x => x.To).Order(StringComparer.Ordinal));
        Assert.All(_email.Messages, message =>
        {
            Assert.Equal("Fazla mesai kayıtları için hatırlatma (26.10.2026 – 01.11.2026)", message.Subject);
            Assert.Contains("Ekim &lt;1&gt;", message.Body);
            Assert.Contains("26.10.2026 – 01.11.2026", message.Body);
            Assert.Contains("04.11.2026", message.Body);
            var name = message.To == "other@intranet.test" ? "Ayşe Nur Çelik <Test>" : $"{message.To.Split('@')[0]} Test";
            Assert.StartsWith($"<p>Sayın {name},</p>", System.Net.WebUtility.HtmlDecode(message.Body));
            Assert.DoesNotContain("<Test>", message.Body);
            Assert.Contains("""lütfen JENGA'da İKYS İşlemleri menüsünden <a href="https://jenga.tskgv.org.tr/ikys/overtime"><strong>"Fazla Mesai Girişi"</strong></a> ekranını açarak kayıtlarınızı kontrol ediniz.""", message.Body);
            Assert.Contains("<strong>Mesai Ekle</strong> düğmesini kullanınız.", message.Body);
            Assert.Contains("<strong>Yöneticiye Gönder</strong> düğmesiyle onaya sununuz.", message.Body);
            Assert.Contains("""<p><strong>Son teslim tarihi mesai bitimine kadar "Aylık Fazla Çalışma Çizelgesi"nin dökümünü alarak imzalı şekilde teslim ediniz.</strong></p>""", message.Body);
            Assert.EndsWith("<p>İyi çalışmalar dileriz.<br><strong>Personel Kısmı</strong></p>", message.Body);
            Assert.DoesNotContain("Test Birimi", message.Body);
        });
        Assert.Equal(4, await db.EmailDeliveries.CountAsync());
    }

    [Fact]
    public async Task CollectionCallExcludesDepartedStaffSkipsMissingAddressesAndDeduplicatesRecipients()
    {
        var seed = await Reset();
        var other = await PersonId("other");
        var manager = await PersonId("manager");
        await using var db = database.CreateDbContext();
        (await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == manager)).CalismaDurumu = CalismaDurumu.Ayrildi;
        db.IletisimBilgileri_Table.Remove(await db.IletisimBilgileri_Table.SingleAsync(x => x.PersonelId == other));
        (await db.IletisimBilgileri_Table.SingleAsync(x => x.PersonelId == seed.Worker)).InternetEPosta = " HR@example.org ";
        await db.SaveChangesAsync();
        _email.FailDelivery = true;

        var id = Success(await CreatePeriod(Service("hr", true), "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.Equal(id, (await Period()).Id);
        await Dispatch();
        Assert.Equal("hr@example.org", Assert.Single(_email.Messages).To, ignoreCase: true);
        Assert.StartsWith("<p>Sayın Çalışma Arkadaşımız,</p>", _email.Messages[0].Body);
        Assert.Contains(_log.Entries, x => x.Level == LogLevel.Warning && x.Message.Contains("e-posta adresi bulunamadı") && x.Message.Contains($"personel {other}"));
        Assert.True(await db.EmailQueue.AnyAsync(x => x.Status == EmailStatus.Pending && x.LastError != null));
    }

    [Fact]
    public async Task CollectionCallContinuesAfterAnEmailException()
    {
        await Reset();
        _email.FailFirst = true;
        var id = Success(await CreatePeriod(Service("hr", true), "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.Equal(id, (await Period()).Id);
        await Dispatch();
        Assert.Equal(4, _email.Messages.Count);
        Assert.Equal(3, (await Period()).AcceptedCount);
        Assert.Equal(1, (await Period()).QueuedCount);
    }

    [Fact]
    public async Task RolledBackCollectionCallDoesNotSendEmail()
    {
        await Reset();
        await using var db = database.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TRIGGER FailDeliveryInsert BEFORE INSERT ON OvertimeDelivery_Table
            BEGIN SELECT RAISE(ABORT, 'Delivery failed'); END;
            """);
        try
        {
            Assert.False((await CreatePeriod(Service("hr", true), "Test", Monday, Monday.AddDays(6), Monday.AddDays(9))).IsSuccess);
            Assert.False(await db.OvertimePeriods.AnyAsync());
            Assert.False(await db.EmailQueue.AnyAsync());
            Assert.Empty(_email.Messages);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER FailDeliveryInsert");
        }
    }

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

    [Fact]
    public async Task SubmissionAndDecisionWriteOneSharedRowPerEventAndWaitForExternalDelivery()
    {
        await Reset();
        var id = Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(id, entry.Version, OvertimeEntryStatus.Approved, ""));
        await using var db = database.CreateDbContext();
        var rows = await db.EmailQueue.OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(new[] { "manager@example.org", "worker@example.org" }, rows.Select(x => x.Recipient));
        Assert.Equal(new[] { "worker", "manager" }, rows.Select(x => x.UserLogin));
        Assert.All(rows, row =>
        {
            Assert.Equal(("JENGA", "HtmlEmail", "Overtime.Entry"), (row.SourceApp, row.MessageKind, row.Topic));
            Assert.Equal(EmailStatus.Pending, row.Status);
            Assert.NotEqual(Guid.Empty, row.OperationId);
        });
        Assert.NotEqual(rows[0].OperationId, rows[1].OperationId);
        Assert.False(await db.EmailDeliveries.AnyAsync());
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

        Assert.Empty(_email.Messages);
        Assert.Equal(4, await Dispatch());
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
        Assert.Equal(0, await Dispatch());
        Assert.Empty(_email.Messages);

        if (decision == OvertimeEntryStatus.Correction)
        {
            input.NotifyByEmail = true;
            input.Version = reviewed.Version;
            Success(await worker.SaveEntryAsync(input));
            Assert.Equal(1, await Dispatch());
            Assert.Equal("manager@example.org", Assert.Single(_email.Messages).To);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegatedOvernightEntriesKeepNotificationPreferenceForEachPersonAndDay(bool extraRange)
    {
        var seed = await Reset();
        var targets = new List<int> { seed.Worker, await PersonId("hr") };
        Success(await Service("hr", true).SetDelegationsAsync(await PersonId("other"), targets, []));
        var input = Input();
        input.NotifyByEmail = false;
        input.PersonelIds = targets;
        input.EndWorkDate = input.WorkDate.AddDays(extraRange ? 0 : 1);
        input.Intervals = [new() { Start = new(22, 0), End = new(2, 0) }];
        if (extraRange) input.Intervals.Insert(0, new());
        Success(await Service("other").SaveEntriesAsync(input));
        await using var db = database.CreateDbContext();
        var entries = await db.OvertimeEntries.ToListAsync();
        Assert.Equal(4, entries.Count);
        Assert.Equal(extraRange ? 6 : 4, await db.OvertimeIntervals.CountAsync());
        Assert.All(entries, entry => Assert.False(entry.NotifyByEmail));
        Assert.False(await db.EmailQueue.AnyAsync());
        Assert.Empty(_email.Messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerCanDeleteDraftOrWithdrawnEntryAndReuseDate(bool withdraw)
    {
        await Reset();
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
        Assert.False((await Service("other").DeleteDraftAsync(id, entry.Version)).IsSuccess);
        Assert.False((await Service("manager").DeleteDraftAsync(id, entry.Version)).IsSuccess);

        await Dispatch();
        var messageCount = _email.Messages.Count;
        Success(await worker.DeleteDraftAsync(id, entry.Version));
        Assert.False((await worker.DeleteDraftAsync(id, entry.Version)).IsSuccess);
        Assert.Equal(0, await Dispatch());
        Assert.Equal(messageCount, _email.Messages.Count);
        await using var db = database.CreateDbContext();
        Assert.False(await db.OvertimeEntries.AnyAsync(x => x.Id == id));
        Assert.False(await db.OvertimeIntervals.AnyAsync(x => x.EntryId == id));
        Assert.Equal("worker", (await db.OvertimeEvents.SingleAsync(x => x.EntryId == id && x.Action == "Taslak silindi")).Olusturan);
        Success(await worker.SaveEntryAsync(input));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegateCanDeleteAssignedDraftAndPeriodHistoryRetainsActorAndEntry(bool createdByDelegate)
    {
        var seed = await Reset();
        var hr = Service("hr", true);
        var delegated = Service("other");
        Success(await hr.SetDelegationsAsync(await PersonId("other"), [seed.Worker], []));
        var periodId = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(8)));
        var input = Input();
        input.Submit = false;
        input.PersonelId = seed.Worker;
        var id = Success(await (createdByDelegate ? delegated : Service("worker")).SaveEntryAsync(input));
        var entry = await Entry();
        Assert.False((await delegated.DeleteDraftAsync(id, [])).IsSuccess);
        Success(await delegated.DeleteDraftAsync(id, entry.Version));
        Assert.False((await delegated.DeleteDraftAsync(id, entry.Version)).IsSuccess);

        var workspace = Success(await delegated.LoadAsync("delegated", Monday, Monday.AddDays(6)));
        Assert.Empty(workspace.Entries);
        Assert.Empty(Assert.Single(workspace.Periods).DelegatedReportPeople);
        var report = Success(await hr.GetReportAsync(periodId, null, null));
        var deleted = Assert.Single(report.Events, x => x.EntryId == id && x.Action == "Taslak silindi");
        Assert.Equal("other", deleted.Olusturan);
        Assert.NotNull(deleted.OlusturmaTarihi);
        var details = OvertimeDisplay.EventDetails(deleted.Details);
        Assert.Contains(entry.FullName, details);
        Assert.Contains(entry.WorkDate.ToString("dd.MM.yyyy"), details);
        Assert.Contains(entry.Reason, details);
        Assert.Contains("8:00–16:00", details);
        await using var db = database.CreateDbContext();
        Assert.False(await db.OvertimeIntervals.AnyAsync(x => x.EntryId == id));
    }

    [Fact]
    public async Task DelegateCannotDeletePendingEntryOrDraftAfterRevocation()
    {
        var seed = await Reset();
        var hr = Service("hr", true);
        var operatorId = await PersonId("other");
        var delegated = Service("other");
        Success(await hr.SetDelegationsAsync(operatorId, [seed.Worker], []));
        var id = Success(await Service("worker").SaveEntryAsync(Input()));
        var pending = await Entry();
        Assert.False((await delegated.DeleteDraftAsync(id, pending.Version)).IsSuccess);
        Success(await delegated.WithdrawAsync(id, pending.Version));
        var draft = await Entry();
        Success(await hr.SetDelegationsAsync(operatorId, [], [seed.Worker]));
        Assert.False((await delegated.DeleteDraftAsync(id, draft.Version)).IsSuccess);
        Assert.Equal(OvertimeEntryStatus.Draft, (await Entry()).Status);
        await using var db = database.CreateDbContext();
        Assert.False(await db.OvertimeEvents.AnyAsync(x => x.Action == "Taslak silindi"));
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
        Assert.Equal(1, await Dispatch());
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
        var periodId = Success(await CreatePeriod(Service("hr", true), "İmza testi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
    public async Task DeliveryCountsStatusesForTheEntirePeriodWhenFilterCoversOnlyOneDay()
    {
        var seed = await Reset();
        var hr = Service("hr", true);
        Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        await using var db = database.CreateDbContext();
        void AddEntry(int day, OvertimeEntryStatus status) => db.OvertimeEntries.Add(new()
        {
            UnitId = seed.Unit, PersonelId = seed.Worker, WorkDate = Monday.AddDays(day), Status = status, Reason = "Test"
        });
        AddEntry(0, OvertimeEntryStatus.Draft);
        AddEntry(1, OvertimeEntryStatus.Pending);
        AddEntry(2, OvertimeEntryStatus.Pending);
        AddEntry(3, OvertimeEntryStatus.Correction);
        AddEntry(6, OvertimeEntryStatus.Rejected);
        AddEntry(7, OvertimeEntryStatus.Approved);
        await db.SaveChangesAsync();

        var workspace = Success(await hr.LoadAsync("hr", Monday, Monday));
        Assert.Single(workspace.Entries);
        var delivery = Assert.Single(workspace.Deliveries);
        Assert.Equal(5, delivery.EntryCount);
        Assert.Equal(1, delivery.DraftEntryCount);
        Assert.Equal(2, delivery.PendingEntryCount);
        Assert.Equal(1, delivery.CorrectionEntryCount);
        Assert.Equal(1, delivery.RejectedEntryCount);
        Assert.Equal(0, delivery.ApprovedEntryCount);
    }

    [Fact]
    public async Task EmptyPersonalReportCountsOnlyTheSelectedPersonsEntriesInThePeriod()
    {
        var seed = await Reset();
        var hr = Service("hr", true);
        var delegated = Service("other");
        var worker = Service("worker");
        Success(await hr.SetDelegationsAsync(await PersonId("other"), [seed.Worker], []));
        var periodId = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        Assert.Empty(Success(await delegated.GetReportAsync(periodId, null, seed.Worker)).EntryStatusCounts);

        await using var db = database.CreateDbContext();
        void AddEntry(int personId, int day, OvertimeEntryStatus status) => db.OvertimeEntries.Add(new()
        {
            UnitId = seed.Unit, PersonelId = personId, WorkDate = Monday.AddDays(day), Status = status, Reason = "Test"
        });
        AddEntry(seed.Worker, 0, OvertimeEntryStatus.Pending);
        AddEntry(seed.Worker, 1, OvertimeEntryStatus.Draft);
        AddEntry(seed.Worker, 2, OvertimeEntryStatus.Rejected);
        AddEntry(seed.Worker, 3, OvertimeEntryStatus.Correction);
        AddEntry(seed.Worker, 6, OvertimeEntryStatus.Pending);
        AddEntry(seed.Worker, 7, OvertimeEntryStatus.Pending);
        AddEntry(await PersonId("other"), 0, OvertimeEntryStatus.Pending);
        await db.SaveChangesAsync();

        var report = Success(await delegated.GetReportAsync(periodId, null, seed.Worker));
        Assert.Equal("worker Test", report.PersonelName);
        Assert.Empty(report.Entries);
        Assert.Empty(report.Results);
        Assert.Equal(4, report.EntryStatusCounts.Count);
        Assert.Equal(2, report.EntryStatusCounts[OvertimeEntryStatus.Pending]);
        Assert.Equal(1, report.EntryStatusCounts[OvertimeEntryStatus.Draft]);
        Assert.Equal(1, report.EntryStatusCounts[OvertimeEntryStatus.Rejected]);
        Assert.Equal(1, report.EntryStatusCounts[OvertimeEntryStatus.Correction]);
        Assert.Equal(report.EntryStatusCounts, Success(await worker.GetReportAsync(periodId, null, null)).EntryStatusCounts);
        Assert.False((await Service("manager").GetReportAsync(periodId, null, seed.Worker)).IsSuccess);
    }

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
        var periodId = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        var periodId = Success(await CreatePeriod(hr, "Karma personel", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        Assert.Equal(1, await Dispatch());
        Assert.Single(_email.Messages);
        await using var db = database.CreateDbContext();
        Assert.Equal(hrId, Assert.Single(await db.OvertimeEntries.ToListAsync()).PersonelId);
        Assert.Single(await db.OvertimeIntervals.ToListAsync());
        Assert.Equal(1, await db.OvertimeEvents.CountAsync(x => x.EntryId != null));
    }

    [Fact]
    public async Task SharedActivityNamesTheInactiveUnitAndRollsBackUntilReassignment()
    {
        var seed = await Reset();
        var hrId = await PersonId("hr");
        var targets = new List<int> { hrId, seed.Worker };
        Success(await Service("hr", true).SetDelegationsAsync(await PersonId("other"), targets, []));
        await using var db = database.CreateDbContext();
        var info = await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == seed.Worker);
        info.BirimTanim = new BirimTanim
        {
            Adi = "Eski Birim", KisaAdi = "ESKI", Aktif = false, ParentId = 0,
            AmirId = await PersonId("manager"), Sira = 2, BolgeId = 1
        };
        await db.SaveChangesAsync();

        var input = Input();
        input.PersonelIds = targets;
        var service = Service("other");
        var result = await service.SaveEntriesAsync(input);
        Assert.False(result.IsSuccess);
        Assert.StartsWith("worker Test: “Eski Birim” birimi aktif değil.", result.Error.Message);
        Assert.Empty(await db.OvertimeEntries.ToListAsync());
        Assert.Empty(_email.Messages);

        info.BirimId = seed.Unit;
        await db.SaveChangesAsync();
        Assert.Equal(2, Success(await service.SaveEntriesAsync(input)).Count);
        Assert.All(await db.OvertimeEntries.ToListAsync(), entry => Assert.Equal(seed.Unit, entry.UnitId));
    }

    [Theory]
    [InlineData(true, "birim bilgisi eksik")]
    [InlineData(false, "unvanı tanımlanmamış")]
    public async Task MissingAssignmentIdentifiesTheAffectedField(bool missingUnit, string expected)
    {
        var seed = await Reset();
        await using var db = database.CreateDbContext();
        var info = await db.IsBilgileri_Table.SingleAsync(x => x.PersonelId == seed.Worker);
        if (missingUnit) info.BirimId = null;
        else info.UnvanId = null;
        await db.SaveChangesAsync();

        var result = await Service("worker").SaveEntryAsync(Input());
        Assert.False(result.IsSuccess);
        Assert.Contains(expected, result.Error.Message);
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
        var periodId = Success(await CreatePeriod(hr, "Eksik tip", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        var periodId = Success(await CreatePeriod(hr, "İmza testi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        var id = Success(await CreatePeriod(hr, "Ekim son haftası", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        Assert.True((await hr.CancelPeriodAsync(id, finalized.Version, "Hata")).IsFailure);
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
        var id = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        Assert.False((await CreatePeriod(worker, "Test", Monday, Monday.AddDays(6), Monday.AddDays(7))).IsSuccess);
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
        Assert.False((await CreatePeriod(hr, "Bölünmüş", Monday.AddDays(1), Monday.AddDays(6), Monday.AddDays(7))).IsSuccess);
        Success(await CreatePeriod(hr, "Tam hafta", Monday, Monday.AddDays(6), Monday.AddDays(7)));
        Assert.False((await CreatePeriod(hr, "Çakışan", Monday, Monday.AddDays(13), Monday.AddDays(14))).IsSuccess);
    }

    [Fact]
    public async Task SignatureRequiresReceivedDocumentsAndReopeningInvalidatesPriorRevision()
    {
        await Reset(45);
        IOvertimeService worker = Service("worker"), manager = Service("manager"), hr = Service("hr", true);
        Success(await worker.SaveEntryAsync(Input()));
        var id = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(8)));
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

    private async Task<int> AddApprovalUnit()
    {
        await using var db = database.CreateDbContext();
        var unit = new BirimTanim { Adi = "Özel Kalem", KisaAdi = "ÖK", ParentId = 0, AmirId = await PersonId("other"),
            Aktif = true, Sira = 2, BolgeId = 1 };
        db.BirimTanim_Table.Add(unit);
        await db.SaveChangesAsync();
        return unit.Id;
    }

    [Fact]
    public async Task AlternativeAssignmentIsScopedVersionedAndReroutesOpenEntriesOnly()
    {
        var seed = await Reset();
        var target = await AddApprovalUnit();
        var worker = Service("worker");
        var hr = Service("hr", true);
        var manager = Service("manager");
        var other = Service("other");
        var input = new AssignmentInput(0, seed.Worker, target, Monday, null, "Makam şoförü");
        Assert.False((await worker.GetAssignmentsAsync()).IsSuccess);
        Assert.False((await worker.SaveAssignmentAsync(input)).IsSuccess);
        Assert.False((await hr.SaveAssignmentAsync(input with { UnitId = seed.Unit })).IsSuccess);
        Assert.False((await hr.SaveAssignmentAsync(input with { PersonelId = await PersonId("other") })).IsSuccess);
        Assert.False((await hr.SaveAssignmentAsync(input with { EndDate = Monday.AddDays(-1) })).IsSuccess);
        var preview = Success(await hr.PreviewPeriodAsync("Dönem", Monday, Monday.AddDays(6), Monday.AddDays(8), sendEmail: false));
        var period = Success(await hr.CreatePeriodAsync(preview));
        Success(await worker.SaveEntryAsync(Input()));
        var original = await Entry();
        Assert.Equal(1, Success(await hr.SaveAssignmentAsync(input)));
        var data = Success(await hr.GetAssignmentsAsync());
        var first = Assert.Single(data.Rows).Assignment;
        Assert.Equal("hr", first.Olusturan);
        Assert.Equal("other Test", Assert.Single(data.Units, u => u.Id == target).Manager);
        Assert.False((await hr.SaveAssignmentAsync(input with { StartDate = Monday.AddDays(30) })).IsSuccess);
        Assert.False((await manager.RemoveAssignmentAsync(first.Id)).IsSuccess);
        Assert.Equal(0, Success(await manager.CountPendingReviewsAsync()));
        Assert.Equal(1, Success(await other.CountPendingReviewsAsync()));
        Assert.False((await manager.GetEntryHistoryAsync(original.Id)).IsSuccess);
        var routed = await Entry();
        Assert.Equal(seed.Unit, routed.UnitId);
        Assert.Equal(target, routed.ApprovalUnitId);
        Assert.False((await manager.ReviewAsync(routed.Id, routed.Version, OvertimeEntryStatus.Approved, "")).IsSuccess);
        Assert.Equal(1, Success(await hr.SaveAssignmentAsync(input with { Id = first.Id, EndDate = Monday.AddDays(4) })));
        Assert.False((await hr.RemoveAssignmentAsync(first.Id)).IsSuccess);
        Assert.Null((await Entry()).ApprovalUnitId);
        var rows = Success(await hr.GetAssignmentsAsync()).Rows;
        var current = Assert.Single(rows, r => r.Assignment.IsActive).Assignment;
        Assert.Equal(first.Id, current.PreviousId);
        Assert.Equal("hr", Assert.Single(rows, r => !r.Assignment.IsActive).Assignment.Degistiren);
        Assert.Equal(0, Success(await hr.RemoveAssignmentAsync(current.Id)));
        Assert.Equal(1, Success(await hr.SaveAssignmentAsync(input)));
        routed = await Entry();
        Assert.Equal(1, await Dispatch());
        Assert.Equal("other@example.org", Assert.Single(_email.Messages).To);
        Success(await other.ReviewAsync(routed.Id, routed.Version, OvertimeEntryStatus.Approved, ""));
        var active = Assert.Single(Success(await hr.GetAssignmentsAsync()).Rows, r => r.Assignment.IsActive);
        Assert.Equal(0, Success(await hr.RemoveAssignmentAsync(active.Assignment.Id)));
        Assert.Equal(target, (await Entry()).EffectiveUnitId);
        Assert.Single(Success(await other.GetReportAsync(period, target, null)).Entries);
        Assert.Empty(Success(await manager.GetReportAsync(period, seed.Unit, null)).Entries);
        Assert.False((await manager.GetReportAsync(period, target, null)).IsSuccess);
        Assert.Equal(1, Assert.Single(Success(await other.LoadAsync("team", Monday, Monday)).Deliveries).ApprovedEntryCount);
    }

    [Fact]
    public async Task BackdatingAssignmentMovesPendingReviewFromHomeToAlternativeManager()
    {
        var seed = await Reset();
        var target = await AddApprovalUnit();
        var hr = Service("hr", true);
        var home = Service("manager");
        var alternate = Service("other");
        var alternateId = await PersonId("other");
        Success(await hr.SetDelegationsAsync(alternateId, [seed.Worker], []));
        var input = new AssignmentInput(0, seed.Worker, target, Monday.AddDays(1), null, null);
        Success(await hr.SaveAssignmentAsync(input));
        Success(await Service("worker").SaveEntryAsync(Input(Monday)));
        var pending = Assert.Single(Success(await home.GetPendingReviewsAsync()).Entries);
        Assert.Empty(Success(await alternate.GetPendingReviewsAsync()).Entries);
        Assert.False(Assert.Single(Success(await alternate.LoadAsync("delegated", Monday, Monday)).Entries).AwaitingMyReview);
        var id = Assert.Single(Success(await hr.GetAssignmentsAsync()).Rows).Assignment.Id;
        Assert.Equal(1, Success(await hr.SaveAssignmentAsync(input with { Id = id, StartDate = Monday })));
        Assert.Empty(Success(await home.GetPendingReviewsAsync()).Entries);
        var routed = Assert.Single(Success(await alternate.GetPendingReviewsAsync()).Entries);
        Assert.Equal(pending.Id, routed.Id);
        Assert.Equal(target, routed.ApprovalUnitId);
        Assert.True(Assert.Single(Success(await alternate.LoadAsync("delegated", Monday, Monday)).Entries).AwaitingMyReview);
        Assert.Equal(routed.Id, Assert.Single(Success(await alternate.LoadAsync("team", Monday, Monday)).Entries).Id);
        Assert.False((await home.ReviewAsync(routed.Id, routed.Version, OvertimeEntryStatus.Approved, "")).IsSuccess);
        Success(await alternate.ReviewAsync(routed.Id, routed.Version, OvertimeEntryStatus.Approved, ""));
        var period = Success(await CreatePeriod(hr, "Dönem", Monday, Monday.AddDays(6), Monday.AddDays(8)));
        var report = Success(await alternate.GetReportAsync(period, null, seed.Worker));
        Assert.Equal(alternateId, report.DelegatePersonelId);
        Assert.Equal(alternateId, report.UnitSignatures[target].ManagerId);
        Assert.Equal(alternateId, Assert.Single(report.MonthlySignatures(Assert.Single(report.Entries))).PersonelId);
    }

    [Fact]
    public async Task AssignmentCannotMoveOpenEntriesIntoFrozenChartAndRollsBack()
    {
        var seed = await Reset();
        var target = await AddApprovalUnit();
        var hr = Service("hr", true);
        var worker = Service("worker");
        var other = Service("other");
        var input = new AssignmentInput(0, seed.Worker, target, Monday, Monday, null);
        Success(await hr.SaveAssignmentAsync(input));
        Success(await worker.SaveEntryAsync(Input(Monday)));
        var entry = await Entry();
        Success(await other.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var draft = Input(Monday.AddDays(1));
        draft.Submit = false;
        Success(await worker.SaveEntryAsync(draft));
        Success(await CreatePeriod(hr, "Dönem", Monday, Monday.AddDays(6), Monday.AddDays(8)));
        var delivery = Assert.Single(Success(await other.LoadAsync("team", Monday, Monday.AddDays(6))).Deliveries);
        Success(await other.IssueUnitAsync(delivery.Id, delivery.Version));
        var original = Assert.Single(Success(await hr.GetAssignmentsAsync()).Rows).Assignment;
        var extend = input with { Id = original.Id, EndDate = null };
        Assert.False((await hr.SaveAssignmentAsync(extend)).IsSuccess);
        var unchanged = Assert.Single(Success(await hr.GetAssignmentsAsync()).Rows).Assignment;
        Assert.True(unchanged.IsActive);
        Assert.Equal(Monday, unchanged.EndDate);
        var pendingDraft = Assert.Single(Success(await worker.LoadAsync("mine", draft.WorkDate, draft.WorkDate)).Entries);
        Assert.Null(pendingDraft.ApprovalUnitId);
        var frozen = Assert.Single(Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).Deliveries, d => d.UnitId == target);
        Success(await hr.ReleaseUnitAsync(frozen.Id, frozen.Version, "Görevlendirme"));
        Assert.Equal(1, Success(await hr.SaveAssignmentAsync(extend)));
        Assert.Equal(target, Assert.Single(Success(await worker.LoadAsync("mine", draft.WorkDate, draft.WorkDate)).Entries).ApprovalUnitId);
    }

    [Fact]
    public async Task OnlyHrCanSwitchAlternativeSheetSignerWithoutChangingEntryRights()
    {
        var seed = await Reset();
        var target = await AddApprovalUnit();
        var hr = Service("hr", true);
        var first = await PersonId("manager");
        var second = await PersonId("hr");
        var alternate = Service("other");
        Success(await hr.SetDelegationsAsync(first, [seed.Worker], []));
        Success(await hr.SetDelegationsAsync(second, [seed.Worker], []));
        Success(await hr.SaveAssignmentAsync(new(0, seed.Worker, target, Monday, null, null)));
        Success(await Service("worker").SaveEntryAsync(Input(Monday)));
        var entry = await Entry();
        Success(await alternate.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var period = Success(await CreatePeriod(hr, "Dönem", Monday, Monday.AddDays(6), Monday.AddDays(8)));

        async Task<int> CurrentSigner()
        {
            var data = Success(await hr.GetDelegationsAsync());
            return Assert.Single(data.Assignments, x => x.TargetPersonelId == seed.Worker && x.IsSigner).DelegatePersonelId;
        }
        Assert.Equal(first, await CurrentSigner());
        Assert.False((await Service("manager").SetEntrySignerAsync(seed.Worker, second, first)).IsSuccess);
        Assert.False((await hr.SetEntrySignerAsync(seed.Worker, await PersonId("other"), first)).IsSuccess);
        Success(await hr.SetEntrySignerAsync(seed.Worker, second, first));
        Assert.Equal(second, await CurrentSigner());
        Assert.False((await hr.SetEntrySignerAsync(seed.Worker, first, first)).IsSuccess);
        foreach (var viewer in new[] { Service("manager"), hr, Service("worker") })
        {
            var report = Success(await viewer.GetReportAsync(period, null, seed.Worker));
            Assert.Equal(["hr Test", "other Test"], report.MonthlySignatures(Assert.Single(report.Entries)).Select(x => x.Name));
        }
        Success(await hr.SetEntrySignerAsync(seed.Worker, first, second));
        Assert.Equal(first, await CurrentSigner());
        Success(await hr.SetDelegationsAsync(first, [], [seed.Worker]));
        Assert.Equal(second, await CurrentSigner());
        Assert.False((await hr.SetEntrySignerAsync(seed.Worker, first, second)).IsSuccess);
    }

    [Fact]
    public async Task AlternativeApprovalUsesActiveDelegateAndFreezesHomeDeputyInsteadOfApprovalDeputy()
    {
        var seed = await Reset();
        var target = await AddApprovalUnit();
        var hr = Service("hr", true);
        var worker = Service("worker");
        var alternate = Service("other");
        var delegateId = await PersonId("manager");
        var deputyId = await PersonId("hr");
        await using (var db = database.CreateDbContext())
        {
            var homeParent = new BirimTanim { Adi = "Genel Müdür Yardımcılığı", KisaAdi = "GMY", ParentId = 0,
                AmirId = deputyId, Aktif = true, Sira = 3, BolgeId = 1 };
            var alternateParent = new BirimTanim { Adi = "Genel Müdür Yardımcılığı", KisaAdi = "GMY2", ParentId = 0,
                AmirId = delegateId, Aktif = true, Sira = 4, BolgeId = 1 };
            db.BirimTanim_Table.AddRange(homeParent, alternateParent);
            await db.SaveChangesAsync();
            (await db.BirimTanim_Table.SingleAsync(x => x.Id == seed.Unit)).ParentId = homeParent.Id;
            (await db.BirimTanim_Table.SingleAsync(x => x.Id == target)).ParentId = alternateParent.Id;
            await db.SaveChangesAsync();
        }
        Success(await hr.SetDelegationsAsync(delegateId, [seed.Worker], []));
        Success(await hr.SaveAssignmentAsync(new(0, seed.Worker, target, Monday, null, null)));
        Success(await worker.SaveEntryAsync(Input(Monday)));
        var entry = await Entry();
        Success(await alternate.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var period = Success(await CreatePeriod(hr, "Dönem", Monday, Monday.AddDays(6), Monday.AddDays(8)));

        static string[] Names(OvertimeReport report) =>
            report.MonthlySignatures(Assert.Single(report.Entries)).Select(x => x.Name).ToArray();
        string[] expected = ["manager Test", "other Test", "hr Test"];
        Assert.Equal(expected, Names(Success(await worker.GetReportAsync(period, null, null))));
        Assert.Equal(expected, Names(Success(await Service("manager").GetReportAsync(period, null, seed.Worker))));
        var delivery = Assert.Single(Success(await alternate.LoadAsync("team", Monday, Monday.AddDays(6))).Deliveries, d => d.UnitId == target);
        Success(await alternate.IssueUnitAsync(delivery.Id, delivery.Version));
        await using (var db = database.CreateDbContext())
        {
            (await db.BirimTanim_Table.SingleAsync(x => x.Id == seed.Unit)).ParentId = 0;
            await db.SaveChangesAsync();
        }
        Assert.Equal(expected, Names(Success(await alternate.GetReportAsync(period, target, null))));
        Success(await hr.SetDelegationsAsync(delegateId, [], [seed.Worker]));
        Assert.Equal(["other Test", "hr Test"], Names(Success(await worker.GetReportAsync(period, null, null))));
    }

    [Fact]
    public async Task DateBoundAlternativeRoutesEmailFreezesSignatureAndKeepsOneCalculation()
    {
        var seed = await Reset();
        var target = await AddApprovalUnit();
        var hr = Service("hr", true);
        var worker = Service("worker");
        var other = Service("other");
        var manager = Service("manager");
        Success(await hr.SaveAssignmentAsync(new(0, seed.Worker, target, Monday, Monday, null)));
        Success(await worker.SaveEntryAsync(Input(Monday)));
        Success(await worker.SaveEntryAsync(Input(Monday.AddDays(1))));
        Assert.Equal(2, await Dispatch());
        Assert.Equal(new[] { "other@example.org", "manager@example.org" }, _email.Messages.Select(m => m.To));
        var period = Success(await CreatePeriod(hr, "Dönem", Monday, Monday.AddDays(6), Monday.AddDays(8)));
        foreach (var approver in new[] { other, manager })
        {
            var team = Success(await approver.LoadAsync("team", Monday, Monday.AddDays(6)));
            var entry = Assert.Single(team.Entries);
            var delivery = Assert.Single(team.Deliveries);
            Assert.Equal(entry.EffectiveUnitId, delivery.UnitId);
            Assert.Equal(1, delivery.PendingEntryCount);
            Success(await approver.ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
            Success(await approver.IssueUnitAsync(delivery.Id, delivery.Version));
        }
        await using (var db = database.CreateDbContext())
        {
            (await db.BirimTanim_Table.SingleAsync(u => u.Id == target)).AmirId = await PersonId("hr");
            await db.SaveChangesAsync();
        }
        var report = Success(await worker.GetReportAsync(period, null, null));
        Assert.Equal(2, report.Entries.Count);
        Assert.Equal("other Test", report.UnitSignatures[target].ManagerName);
        Assert.Equal("manager Test", report.UnitSignatures[seed.Unit].ManagerName);
        Assert.Single(report.Results);
        var deliveries = Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).Deliveries;
        foreach (var d in deliveries) Success(await hr.ReceiveUnitAsync(d.Id, d.Version));
        Success(await hr.PrepareSignatureAsync(period, (await Period()).Version));
        Assert.Single(Success(await hr.GetReportAsync(period, null, null)).Results);
        var alt = Assert.Single(Success(await hr.LoadAsync("hr", Monday, Monday.AddDays(6))).Deliveries, d => d.UnitId == target);
        Success(await hr.ReopenPeriodAsync(period, (await Period()).Version, "Düzeltme"));
        Success(await hr.ReopenUnitAsync(alt.Id, alt.Version, "Düzeltme"));
        var remaining = Assert.Single(Success(await worker.GetReportAsync(period, null, null)).Entries);
        Assert.Equal(seed.Unit, remaining.EffectiveUnitId);
        Assert.Equal(period, remaining.PeriodId);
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
        Assert.Equal(2, await Dispatch());
        Assert.Equal(new[] { "other@example.org", "manager@example.org" }, _email.Messages.Select(x => x.To));
    }

    [Fact]
    public async Task NonHrReportsCannotExposeAnotherPersonsRecordsOrUnit()
    {
        var seed = await Reset();
        Success(await Service("worker").SaveEntryAsync(Input()));
        var entry = await Entry();
        Success(await Service("manager").ReviewAsync(entry.Id, entry.Version, OvertimeEntryStatus.Approved, ""));
        var id = Success(await CreatePeriod(Service("hr", true), "Test", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        var periodId = Success(await CreatePeriod(hr, "Yetkili çıktı testi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
        var delegated = Service("other");
        var report = Success(await delegated.GetReportAsync(periodId, null, seed.Worker));
        Assert.Empty(report.EntryStatusCounts);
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
        var id = Success(await CreatePeriod(hr, "Test", Monday, Monday.AddDays(6), Monday.AddDays(8)));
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
            var periodId = Success(await CreatePeriod(hr, "Hafta içi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        var periodId = Success(await CreatePeriod(hr, "Öğle arası", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        var periodId = Success(await CreatePeriod(hr, "Tatil", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        var periodId = Success(await CreatePeriod(hr, "Yarım gün", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
        var periodId = Success(await CreatePeriod(hr, "Sabah mesaisi", Monday, Monday.AddDays(6), Monday.AddDays(9)));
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
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(0, true)]
    public async Task ExtraEveningRangeSplitsAtMidnightAndKeepsTheOriginalHours(int endHour, bool editDraft)
    {
        await Reset();
        var worker = Service("worker");
        var date = new DateTime(2026, 12, 29);
        var input = Input(date);
        input.Intervals = [new()];
        input.EndWorkDate = date;
        if (editDraft)
        {
            input.Submit = false;
            input.Id = Success(await worker.SaveEntryAsync(input));
            var draft = Assert.Single(Success(await worker.LoadAsync("mine", date, date)).Entries);
            input.Version = draft.Version;
        }
        input.Intervals.Add(new() { Start = new(22, 0), End = new(endHour, 0) });
        input.Submit = true;
        var id = Success(await worker.SaveEntryAsync(input));
        var entries = Success(await worker.LoadAsync("mine", date, date.AddDays(1))).Entries;
        Assert.Equal(endHour == 0 ? 1 : 2, entries.Count);
        var first = Assert.Single(entries, x => x.WorkDate == date);
        Assert.Equal(id, first.Id);
        if (editDraft) Assert.Equal(input.Id, id);
        Assert.Equal([(1020, 1140), (1320, 1440)], first.Intervals.OrderBy(x => x.StartMinute).Select(x => (x.StartMinute, x.EndMinute)));
        if (endHour != 0)
        {
            var second = Assert.Single(entries, x => x.WorkDate == date.AddDays(1));
            var range = Assert.Single(second.Intervals);
            Assert.Equal((0, 120), (range.StartMinute, range.EndMinute));
        }
        Assert.All(entries, x => Assert.Equal(OvertimeEntryStatus.Pending, x.Status));
        Assert.Equal((4 + endHour) * 60, entries.SelectMany(x => x.Intervals).Sum(x => x.EndMinute - x.StartMinute));
    }

    [Theory]
    [InlineData(18, 2)]
    [InlineData(22, 22)]
    [InlineData(22, 9)]
    public async Task InvalidExtraRangeLeavesBothDaysEmpty(int start, int end)
    {
        await Reset();
        var input = Input(Monday);
        input.Intervals = [new(), new() { Start = new(start, 0), End = new(end, 0) }];
        Assert.False((await Service("worker").SaveEntryAsync(input)).IsSuccess);
        await using var db = database.CreateDbContext();
        Assert.Empty(await db.OvertimeEntries.ToListAsync());
        Assert.Empty(await db.OvertimeEvents.ToListAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OvernightConflictRollsBackEveryDayAndHistory(bool editExisting, bool extraRange)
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
        input.EndWorkDate = input.WorkDate.AddDays(extraRange ? 0 : 1);
        input.Intervals = [new() { Start = new(22, 0), End = new(6, 0) }];
        if (extraRange) input.Intervals.Insert(0, new());
        var result = await worker.SaveEntryAsync(input);
        Assert.False(result.IsSuccess);
        Assert.Contains(occupied.WorkDate.ToString("dd.MM.yyyy"), result.Error.Message);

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
    public async Task DelegatedReportPeopleAreDistinctAndScopedToEachFullPeriodAndCurrentAssignments()
    {
        var seed = await Reset();
        var hr = Service("hr", true);
        var delegated = Service("other");
        var operatorId = await PersonId("other");
        var secondId = await PersonId("hr");
        var managerId = await PersonId("manager");
        Success(await hr.SetDelegationsAsync(operatorId, [seed.Worker, secondId], []));
        var first = Success(await CreatePeriod(hr, "İlk", Monday, Monday.AddDays(6), Monday.AddDays(8)));
        var second = Success(await CreatePeriod(hr, "İkinci", Monday.AddDays(7), Monday.AddDays(13), Monday.AddDays(15)));
        var empty = Success(await CreatePeriod(hr, "Üçüncü", Monday.AddDays(14), Monday.AddDays(20), Monday.AddDays(22)));
        await using var db = database.CreateDbContext();
        void Add(int personId, int day, OvertimeEntryStatus status) => db.OvertimeEntries.Add(new()
        {
            PersonelId = personId, UnitId = seed.Unit, WorkDate = Monday.AddDays(day), Status = status, Reason = "Test"
        });
        Add(seed.Worker, 0, OvertimeEntryStatus.Pending);
        Add(seed.Worker, 1, OvertimeEntryStatus.Correction);
        Add(secondId, 7, OvertimeEntryStatus.Draft);
        Add(managerId, 7, OvertimeEntryStatus.Approved);
        Add(operatorId, 14, OvertimeEntryStatus.Approved);
        await db.SaveChangesAsync();

        var workspace = Success(await delegated.LoadAsync("delegated", Monday.AddDays(2), Monday.AddDays(14)));
        Assert.Equal(2, workspace.DelegatedPeople.Count);
        Assert.Equal(seed.Worker, Assert.Single(workspace.Periods.Single(p => p.Id == first).DelegatedReportPeople).Id);
        Assert.Equal(secondId, Assert.Single(workspace.Periods.Single(p => p.Id == second).DelegatedReportPeople).Id);
        Assert.Empty(workspace.Periods.Single(p => p.Id == empty).DelegatedReportPeople);

        Success(await hr.SetDelegationsAsync(operatorId, [secondId], [seed.Worker, secondId]));
        workspace = Success(await delegated.LoadAsync("delegated", Monday, Monday.AddDays(6)));
        Assert.Empty(Assert.Single(workspace.Periods).DelegatedReportPeople);
        Assert.Equal(secondId, Assert.Single(workspace.DelegatedPeople).Id);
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
