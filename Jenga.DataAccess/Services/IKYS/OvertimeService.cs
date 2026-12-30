using System.Data;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using Jenga.DataAccess.Data;
using Jenga.DataAccess.Services.Common;
using Jenga.Models.Common;
using Jenga.Models.Enums;
using Jenga.Models.IKYS;
using Jenga.Utility.Logging;
using Jenga.Utility.Results;
using Microsoft.EntityFrameworkCore;

namespace Jenga.DataAccess.Services.IKYS;

public sealed partial class OvertimeService(IDbContextFactory<ApplicationDbContext> factory,
    IServiceAuthorizationContext authorization, ILogService log) : IOvertimeService
{
    private const string SentToManagerAction = "Yöneticiye gönderildi";
    internal const string CancelledAction = "Toplama çağrısı geri çekildi";
    private const string CancelledWithoutEmailAction = "Toplama çağrısı e-posta gönderilmeden geri çekildi";

    private sealed record Actor(int Id, string UserName, string FullName, bool IsHr, List<int> ManagedUnits, List<int> EscalatedUnits)
    {
        public bool IsManager => ManagedUnits.Count > 0 || EscalatedUnits.Count > 0;
        public List<(OvertimeEntry Entry, OvertimeEvent Event)> EntriesToNotify { get; } = [];
    }
    private sealed class RuleException(Error error) : Exception(error.Message)
    {
        public Error Error { get; } = error;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new RuleException(Error.Validation(message, "Overtime.Validation"));
    }

    private static void Hr(Actor actor)
    {
        if (!actor.IsHr) throw new RuleException(Error.Forbidden("Bu işlem için mevcut İKYS yönetim yetkisi gereklidir."));
    }

    private async Task<Result<T>> Run<T>(bool write, Func<ApplicationDbContext, Actor, Task<T>> action, CancellationToken ct)
    {
        try
        {
            var userName = await authorization.GetUserNameAsync(ct);
            Require(!string.IsNullOrWhiteSpace(userName), "Oturum bilgisi bulunamadı.");
            var login = userName!.Split('\\').Last().Split('@')[0];
            await using var db = await factory.CreateDbContextAsync(ct);
            var person = await db.Personel_Table.AsNoTracking().SingleOrDefaultAsync(x => x.KullaniciAdi == login, ct);
            Require(person is not null, "Oturumunuz bir personel kaydıyla eşleştirilemedi.");
            var organization = await db.BirimTanim_Table.AsNoTracking().Where(x => x.Aktif == true).ToListAsync(ct);
            var units = organization.Where(x => x.AmirId == person!.Id).Select(x => x.Id).ToList();
            var escalated = organization.Where(unit => unit.AmirId.HasValue && unit.AmirId != person!.Id &&
                SuperiorManager(unit, organization) == person!.Id).Select(x => x.Id).ToList();
            var actor = new Actor(person!.Id, userName!, $"{person.Adi} {person.Soyadi}",
                await authorization.HasPermissionAsync(ModuleName.IKYS, Operation.Manage, ct), units, escalated);
            db.SetCurrentUser(actor.UserName);
            // A submission and a unit freeze must not commit against different sets of entries.
            await using var transaction = write ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var value = await action(db, actor);
            if (write)
            {
                await db.SaveChangesAsync(ct);
                foreach (var (entry, audit) in actor.EntriesToNotify)
                    await QueueNotificationAsync(db, entry, audit.Id, organization, ct);
                if (actor.EntriesToNotify.Count > 0) await db.SaveChangesAsync(ct);
                await transaction!.CommitAsync(ct);
            }
            return Result.Success(value);
        }
        catch (RuleException ex) { return Result.Failure<T>(ex.Error); }
        catch (DbUpdateConcurrencyException) { return Result.Failure<T>(Error.Conflict("Kayıt başka bir işlemde değişti. Ekranı yenileyip tekrar deneyin.")); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogException(ex, nameof(OvertimeService));
            return Result.Failure<T>(Error.Unexpected("Fazla mesai işlemi tamamlanamadı. Kurulumun yapıldığını kontrol edin; ekranı yenileyip tekrar deneyin.", ex));
        }
    }

    private static string? PreferredEmail(string? internet, string? intranet)
        => (string.IsNullOrWhiteSpace(internet) ? intranet : internet)?.Trim();

    private static (string Subject, string Body) CollectionCallEmail(OvertimePeriod period, string? fullName)
    {
        var dates = $"{period.StartDate:dd.MM.yyyy} – {period.EndDate:dd.MM.yyyy}";
        var addressee = string.IsNullOrWhiteSpace(fullName) ? "Çalışma Arkadaşımız" : WebUtility.HtmlEncode(fullName);
        var greeting = $"<p>Sayın {addressee},</p>";
        const string signature = "<p>İyi çalışmalar dileriz.<br><strong>Personel Kısmı</strong></p>";
        if (period.Status == OvertimePeriodStatus.Cancelled)
            return ($"Fazla Mesai Toplama Çağrısının İptali ({dates})", $"""
                {greeting}
                <p>Daha önce duyurulan <strong>{WebUtility.HtmlEncode(period.Name)}</strong> fazla mesai toplama çağrısı geri çekilmiştir.</p>
                <p>Bu kapsamda daha önce sisteme girmiş olduğunuz fazla mesai kayıtları korunmaktadır.</p>
                <p>Yeni toplama çağrısı açıldığında ayrıca bilgilendirileceksiniz.</p>
                {signature}
                """);
        var subject = $"Fazla mesai kayıtları için hatırlatma ({dates})";
        var body = $"""
            {greeting}
            <p><strong>{WebUtility.HtmlEncode(period.Name)}</strong> kapsamında {dates} tarihleri arasındaki fazla mesai kayıtlarını topluyoruz.</p>
            <p>Bu dönemde fazla mesai yaptıysanız lütfen JENGA'da İKYS İşlemleri menüsünden <a href="https://jenga.tskgv.org.tr/ikys/overtime"><strong>"Fazla Mesai Girişi"</strong></a> ekranını açarak kayıtlarınızı kontrol ediniz.</p>
            <ul>
                <li>Eksik kayıtlarınız için <strong>Mesai Ekle</strong> düğmesini kullanınız.</li>
                <li>Yeni kayıtlarınızı ve taslaklarınızı <strong>Yöneticiye Gönder</strong> düğmesiyle onaya sununuz.</li>
            </ul>
            <p>Son teslim tarihi <strong>{period.DueDate:dd.MM.yyyy}</strong> olarak belirlenmiştir.</p>
            <p><strong>Son teslim tarihi mesai bitimine kadar "Aylık Fazla Çalışma Çizelgesi"nin dökümünü alarak imzalı şekilde teslim ediniz.</strong></p>
            <p>Bu dönemde fazla mesai yapmadıysanız herhangi bir işlem yapmanız gerekmez.</p>
            {signature}
            """;
        return (subject, body);
    }

    private static void QueueCollectionMail(ApplicationDbContext db, OvertimePeriod period, string address,
        string? name, int? waitFor = null)
    {
        var (subject, body) = CollectionCallEmail(period, name);
        var topic = period.Status == OvertimePeriodStatus.Cancelled ? EmailQueue.Cancellation : EmailQueue.Collection;
        var mail = EmailQueue.Enqueue(db, topic, address, subject, body, period.Id);
        mail.RecipientName = name;
        if (waitFor.HasValue)
        {
            // The SharePoint job releases this message only if the original SMTP call succeeds.
            mail.Status = EmailStatus.Waiting;
            mail.DependsOnOutboxId = waitFor;
        }
    }

    private async Task QueueNotificationAsync(ApplicationDbContext db, OvertimeEntry entry, int eventId,
        List<BirimTanim> organization, CancellationToken ct)
    {
        try
        {
            int? recipientId = entry.PersonelId;
            string subject;
            string body;
            if (entry.Status == OvertimeEntryStatus.Pending)
            {
                var unit = organization.SingleOrDefault(x => x.Id == entry.EffectiveUnitId);
                recipientId = unit is not null && unit.AmirId == entry.PersonelId
                    ? SuperiorManager(unit, organization) : unit?.AmirId;
                subject = "Fazla mesai kaydı onayınızı bekliyor";
                body = $"<p>{WebUtility.HtmlEncode(entry.FullName)} için girilen {entry.WorkDate:dd.MM.yyyy} tarihli fazla mesai kaydı onayınızı bekliyor.</p>" +
                    "<p>Kaydı Mesailerim ekranındaki Yönetici İşlemleri sekmesinde inceleyebilirsiniz.</p>";
            }
            else
            {
                subject = $"Fazla mesai kaydınız – {entry.Status.Label()}";
                body = $"<p>{entry.WorkDate:dd.MM.yyyy} tarihli fazla mesai kaydınızın durumu: <strong>{entry.Status.Label()}</strong>.</p>";
                if (!string.IsNullOrWhiteSpace(entry.ReviewReason))
                    body += $"<p>Yönetici açıklaması: {WebUtility.HtmlEncode(entry.ReviewReason)}</p>";
                if (entry.Status == OvertimeEntryStatus.Correction)
                    body += "<p>Mesailerim ekranında kaydınızı düzenleyip yeniden onaya gönderebilirsiniz.</p>";
            }

            var contact = await db.IletisimBilgileri_Table.AsNoTracking().Where(x => x.PersonelId == recipientId)
                .Select(x => new { x.InternetEPosta, x.IntranetEPosta }).FirstOrDefaultAsync(ct);
            var recipient = PreferredEmail(contact?.InternetEPosta, contact?.IntranetEPosta);
            if (string.IsNullOrWhiteSpace(recipient))
            {
                log.LogWarning($"Fazla mesai e-postası için alıcı adresi bulunamadı. Kayıt {entry.Id}, durum {entry.Status.Label()}.");
                return;
            }

            // Corrections and resubmissions on the same entry are separate notifications.
            EmailQueue.Enqueue(db, EmailQueue.Entry, recipient, subject, body, eventId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogException(ex, nameof(QueueNotificationAsync), $"Fazla mesai e-postası kuyruğa alınamadı. Kayıt {entry.Id}.");
        }
    }

    private static void CheckVersion(byte[] current, byte[] expected)
        => Require(current.SequenceEqual(expected), "Kayıt değişti. Ekranı yenileyip tekrar deneyin.");

    private static int? SuperiorManager(BirimTanim unit, List<BirimTanim> organization)
    {
        var visited = new HashSet<int> { unit.Id };
        var parentId = unit.ParentId;
        while (parentId.HasValue && visited.Add(parentId.Value))
        {
            var parent = organization.SingleOrDefault(x => x.Id == parentId.Value);
            if (parent is null) break;
            if (parent.AmirId.HasValue && parent.AmirId != unit.AmirId) return parent.AmirId;
            parentId = parent.ParentId;
        }
        return null;
    }

    private static IQueryable<OvertimeEntry> Reviewable(ApplicationDbContext db, Actor actor)
        => db.OvertimeEntries.Where(x => x.PersonelId != actor.Id &&
            (actor.ManagedUnits.Contains(x.ApprovalUnitId ?? x.UnitId) || (actor.EscalatedUnits.Contains(x.ApprovalUnitId ?? x.UnitId) &&
                db.BirimTanim_Table.Any(u => u.Id == (x.ApprovalUnitId ?? x.UnitId) && u.AmirId == x.PersonelId))));

    private static IQueryable<OvertimeDelivery> ManagedDeliveries(IQueryable<OvertimeDelivery> deliveries, Actor actor)
        => deliveries.Where(d => d.Status == OvertimeDeliveryStatus.Requested
            ? actor.ManagedUnits.Contains(d.UnitId) : d.ManagerId == actor.Id);

    private static IQueryable<int> WorkingPersonIds(ApplicationDbContext db)
        => db.IsBilgileri_Table.Where(x => x.CalismaDurumu == CalismaDurumu.Calisiyor).Select(x => x.PersonelId).Distinct();

    internal static async Task<(IQueryable<OvertimeEntry> Entries, List<int> DelegatedIds)> SearchableEntriesAsync(
        ApplicationDbContext db, int personelId, bool isHr, CancellationToken ct)
    {
        if (isHr) return (db.OvertimeEntries.AsNoTracking(), []);

        var organization = await db.BirimTanim_Table.AsNoTracking().Where(x => x.Aktif == true).ToListAsync(ct);
        var managed = organization.Where(x => x.AmirId == personelId).Select(x => x.Id).ToList();
        var escalated = organization.Where(x => x.AmirId.HasValue && x.AmirId != personelId &&
            SuperiorManager(x, organization) == personelId).Select(x => x.Id).ToList();
        var actor = new Actor(personelId, "", "", false, managed, escalated);
        var delegated = await DelegatedPersonIds(db, actor).ToListAsync(ct);
        var reviewableIds = Reviewable(db, actor).Select(x => x.Id);
        return (db.OvertimeEntries.AsNoTracking().Where(x => x.PersonelId == personelId ||
            delegated.Contains(x.PersonelId) || reviewableIds.Contains(x.Id)), delegated);
    }

    private static IQueryable<OvertimeDelegation> ActiveDelegations(ApplicationDbContext db)
        => db.OvertimeDelegations.Where(x => x.IsActive
            && WorkingPersonIds(db).Contains(x.DelegatePersonelId) && WorkingPersonIds(db).Contains(x.TargetPersonelId));

    private static IQueryable<int> DelegatedPersonIds(ApplicationDbContext db, Actor actor)
        => ActiveDelegations(db).Where(x => x.DelegatePersonelId == actor.Id).Select(x => x.TargetPersonelId);

    private static IQueryable<OvertimeDelegation> SigningDelegations(ApplicationDbContext db)
    {
        var active = ActiveDelegations(db);
        // İK seçim yapmadıysa veya seçilen kişi artık yetkili değilse ilk aktif atama imzalar.
        return active.Where(link => link.Id == active.Where(x => x.TargetPersonelId == link.TargetPersonelId)
            .OrderByDescending(x => x.IsSigner).ThenBy(x => x.Id).Select(x => x.Id).First());
    }

    private static IQueryable<OvertimePersonOption> PersonOptions(ApplicationDbContext db, IQueryable<int>? personelIds = null)
    {
        var people = db.Personel_Table.AsNoTracking().Where(x => !string.IsNullOrWhiteSpace(x.Adi) && !string.IsNullOrWhiteSpace(x.Soyadi)
            && WorkingPersonIds(db).Contains(x.Id));
        if (personelIds is not null) people = people.Where(x => personelIds.Contains(x.Id));
        return people.OrderBy(x => x.Adi).ThenBy(x => x.Soyadi)
            .Select(x => new OvertimePersonOption(x.Id, x.Adi + " " + x.Soyadi, x.KullaniciAdi ?? "", x.SicilNo));
    }

    private static async Task RequireEntryAccess(ApplicationDbContext db, Actor actor, int personelId, CancellationToken ct)
    {
        if (personelId != actor.Id && !await DelegatedPersonIds(db, actor).ContainsAsync(personelId, ct))
            throw new RuleException(Error.Forbidden("Bu personel adına mesai girişi yapma yetkiniz bulunmuyor. İK ile görüşün."));
    }

    public Task<Result<OvertimeDelegationAdminData>> GetDelegationsAsync(CancellationToken cancellationToken = default)
        => Run(false, async (db, actor) =>
        {
            Hr(actor);
            var signerIds = SigningDelegations(db).Select(x => x.Id);
            return new OvertimeDelegationAdminData
            {
                People = await PersonOptions(db).ToListAsync(cancellationToken),
                Assignments = await db.OvertimeDelegations.AsNoTracking().Where(x => x.IsActive)
                    .Select(x => new OvertimeDelegationLink(x.DelegatePersonelId, x.TargetPersonelId, signerIds.Contains(x.Id))).ToListAsync(cancellationToken)
            };
        }, cancellationToken);

    public Task<Result<bool>> SetEntrySignerAsync(int targetPersonelId, int delegatePersonelId, int expectedSignerId, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            var currentId = await SigningDelegations(db).Where(x => x.TargetPersonelId == targetPersonelId)
                .Select(x => x.DelegatePersonelId).SingleOrDefaultAsync(cancellationToken);
            if (currentId != expectedSignerId)
                throw new RuleException(Error.Conflict("İmza yetkilisi değişti. Sayfayı yenileyip tekrar deneyin."));
            var selected = await ActiveDelegations(db).SingleOrDefaultAsync(x => x.TargetPersonelId == targetPersonelId &&
                x.DelegatePersonelId == delegatePersonelId, cancellationToken);
            Require(selected != null, "Yalnızca bu personel için aktif mesai giriş yetkisi olan bir kişi seçilebilir.");
            if (selected!.IsSigner) return true;

            var previous = await db.OvertimeDelegations.SingleOrDefaultAsync(x => x.TargetPersonelId == targetPersonelId && x.IsSigner, cancellationToken);
            if (previous != null)
            {
                previous.IsSigner = false;
                await db.SaveChangesAsync(cancellationToken);
            }
            selected.IsSigner = true;
            Audit(db, "Mesai imza yetkilisi değiştirildi", $"Personel: {targetPersonelId}, önceki yetkili: {currentId}, yeni yetkili: {delegatePersonelId}.");
            return true;
        }, cancellationToken);

    public Task<Result<bool>> SetDelegationsAsync(int delegatePersonelId, List<int> targetPersonelIds, List<int> expectedTargetPersonelIds, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            var targets = targetPersonelIds.Distinct().OrderBy(x => x).ToList();
            Require(!targets.Contains(delegatePersonelId), "Kullanıcı kendi mesaisini zaten girebilir. Yetki listesinde başka personelleri seçin.");
            var user = await db.Personel_Table.AsNoTracking().Where(x => x.Id == delegatePersonelId)
                .Select(x => new { x.Id, x.KullaniciAdi }).SingleOrDefaultAsync(cancellationToken);
            Require(user is not null && (targets.Count == 0 || !string.IsNullOrWhiteSpace(user.KullaniciAdi)), "Mesai girişi yapacak kullanıcı için geçerli bir kullanıcı hesabı seçin.");
            Require(targets.Count == 0 || await WorkingPersonIds(db).ContainsAsync(delegatePersonelId, cancellationToken), "Yetki verilecek kullanıcının çalışma durumu Çalışıyor (1) olmalıdır.");
            Require(await WorkingPersonIds(db).CountAsync(id => targets.Contains(id), cancellationToken) == targets.Count,
                "Yalnızca çalışma durumu Çalışıyor (1) olan personeller için yetki tanımlanabilir. Listeyi yenileyin.");
            var assignments = await db.OvertimeDelegations.Where(x => x.DelegatePersonelId == delegatePersonelId).ToListAsync(cancellationToken);
            var current = assignments.Where(x => x.IsActive).Select(x => x.TargetPersonelId).OrderBy(x => x).ToList();
            if (!current.SequenceEqual(expectedTargetPersonelIds.Distinct().OrderBy(x => x)))
                throw new RuleException(Error.Conflict("Bu kullanıcının yetkileri başka bir işlemde değişti. Listeyi yenileyip tekrar deneyin."));
            if (current.SequenceEqual(targets)) return true;
            foreach (var assignment in assignments)
            {
                assignment.IsActive = targets.Contains(assignment.TargetPersonelId);
                if (!assignment.IsActive) assignment.IsSigner = false;
            }
            foreach (var target in targets.Where(id => assignments.All(x => x.TargetPersonelId != id)))
                db.OvertimeDelegations.Add(new() { DelegatePersonelId = delegatePersonelId, TargetPersonelId = target, IsActive = true });
            Audit(db, "Mesai giriş yetkileri güncellendi", $"Kullanıcı: {user!.KullaniciAdi} (personel {delegatePersonelId}). Önceki personel listesi: {string.Join(", ", current)}. Yeni personel listesi: {string.Join(", ", targets)}.");
            return true;
        }, cancellationToken);

    private static OvertimeEvent Audit(ApplicationDbContext db, string action, string details, int? entryId = null, int? periodId = null)
        => db.OvertimeEvents.Add(new() { EntryId = entryId, PeriodId = periodId, Action = action, Details = details }).Entity;

    private static IQueryable<OvertimePeriod> ActivePeriods(ApplicationDbContext db)
        => db.OvertimePeriods.Where(x => x.Status != OvertimePeriodStatus.Cancelled);

    private static IQueryable<OvertimePeriod> PeriodHeaders(ApplicationDbContext db) => ActivePeriods(db).Select(x => new OvertimePeriod
    {
        Id = x.Id, Name = x.Name, StartDate = x.StartDate, EndDate = x.EndDate, DueDate = x.DueDate,
        Status = x.Status, SignatureRevision = x.SignatureRevision, Version = x.Version, FinalizedAt = x.FinalizedAt,
        SignedFileName = x.SignedDocument == null || x.SignedDocument.Length == 0 ? null
            : string.IsNullOrEmpty(x.SignedFileName) ? "imzali-belge" : x.SignedFileName
    });

    public Task<Result<bool>> SetExternalInstitutionAsync(int personelId, string institution, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            var name = PersonnelInstitution.Normalize(institution);
            Require(name.Length is > 0 and <= 200, "Kadro harici personel için kurum adı zorunludur ve en fazla 200 karakter olabilir.");
            var info = await db.IsBilgileri_Table.Include(x => x.Personel).SingleOrDefaultAsync(x => x.PersonelId == personelId, cancellationToken);
            Require(info?.Personel.Tipi == PersonelTipi.KadroHarici, "Kurum bilgisi yalnızca kadro harici personel için tanımlanabilir.");
            var names = await db.IsBilgileri_Table.Where(x => x.KadroHariciKurum != null).Select(x => x.KadroHariciKurum).Distinct().ToListAsync(cancellationToken);
            info!.KadroHariciKurum = names.Select(PersonnelInstitution.Normalize).FirstOrDefault(x => PersonnelInstitution.Key(x) == PersonnelInstitution.Key(name)) ?? name;
            Audit(db, "Kadro harici personel kurumu güncellendi", $"Personel {personelId}; Kurum: {info.KadroHariciKurum}. Önceden girilmiş mesai kayıtlarının kurumu korunur.");
            return true;
        }, cancellationToken);

    private static IQueryable<OvertimeEntry> PendingReviews(ApplicationDbContext db, Actor actor)
        => Reviewable(db, actor).Where(x => x.Status == OvertimeEntryStatus.Pending && x.PeriodId == null);

    public Task<Result<int>> CountPendingReviewsAsync(CancellationToken cancellationToken = default)
        => Run(false, (db, actor) => actor.IsManager
            ? PendingReviews(db, actor).CountAsync(cancellationToken)
            : Task.FromResult(0), cancellationToken);

    public Task<Result<(bool IsManager, List<OvertimeEntry> Entries)>> GetPendingReviewsAsync(CancellationToken cancellationToken = default)
        => Run(false, async (db, actor) =>
        {
            List<OvertimeEntry> entries = actor.IsManager
                ? await PendingReviews(db, actor).AsNoTracking().Include(x => x.Intervals)
                    .OrderByDescending(x => x.WorkDate).ThenBy(x => x.FullName).ToListAsync(cancellationToken)
                : [];
            return (actor.IsManager, entries);
        }, cancellationToken);

    public Task<Result<DateTime?>> GetNextPeriodStartAsync(CancellationToken cancellationToken = default)
        => Run(false, async (db, actor) =>
        {
            Hr(actor);
            var end = await db.OvertimePeriods.Where(x => x.Status == OvertimePeriodStatus.Finalized)
                .MaxAsync(x => (DateTime?)x.EndDate, cancellationToken);
            return end?.AddDays(1);
        }, cancellationToken);

    public Task<Result<OvertimeWorkspace>> LoadAsync(string scope, DateTime start, DateTime end, CancellationToken cancellationToken = default)
        => Run(false, async (db, actor) =>
        {
            Require(OvertimeCalculator.IsValidFilterRange(start, end), "En fazla bir yıllık tarih aralığı seçin.");
            Require(scope is "mine" or "delegated" or "team" or "hr", "Geçersiz görünüm.");
            if (scope == "hr") Hr(actor);
            var entries = db.OvertimeEntries.AsNoTracking().Include(x => x.Intervals)
                .Where(x => x.WorkDate >= start.Date && x.WorkDate <= end.Date);
            if (scope == "mine") entries = entries.Where(x => x.PersonelId == actor.Id);
            if (scope == "delegated") entries = entries.Where(x => DelegatedPersonIds(db, actor).Contains(x.PersonelId));
            if (scope == "team") entries = entries.Where(x => Reviewable(db, actor).Select(e => e.Id).Contains(x.Id));
            var deliveries = db.OvertimeDeliveries.AsNoTracking();
            if (scope != "hr") deliveries = ManagedDeliveries(deliveries, actor);
            var periodsInRange = ActivePeriods(db).Where(p => p.EndDate >= start.Date && p.StartDate <= end.Date);
            var periodEntries = from period in periodsInRange
                from e in db.OvertimeEntries
                where e.WorkDate >= period.StartDate && e.WorkDate <= period.EndDate
                select new { PeriodId = period.Id, UnitId = e.ApprovalUnitId ?? e.UnitId, Status = (OvertimeEntryStatus?)e.Status };
            var deliveryRows = await (from delivery in deliveries
                where periodsInRange.Any(p => p.Id == delivery.PeriodId)
                join e in periodEntries on new { delivery.PeriodId, delivery.UnitId } equals new { e.PeriodId, e.UnitId } into matches
                from entry in matches.DefaultIfEmpty()
                group entry by delivery into unit
                orderby unit.Key.UnitName
                select new
                {
                    Delivery = unit.Key,
                    Draft = unit.Count(e => e.Status == OvertimeEntryStatus.Draft),
                    Pending = unit.Count(e => e.Status == OvertimeEntryStatus.Pending),
                    Correction = unit.Count(e => e.Status == OvertimeEntryStatus.Correction),
                    Rejected = unit.Count(e => e.Status == OvertimeEntryStatus.Rejected),
                    Approved = unit.Count(e => e.Status == OvertimeEntryStatus.Approved)
                }).ToListAsync(cancellationToken);
            foreach (var row in deliveryRows)
            {
                row.Delivery.DraftEntryCount = row.Draft;
                row.Delivery.PendingEntryCount = row.Pending;
                row.Delivery.CorrectionEntryCount = row.Correction;
                row.Delivery.RejectedEntryCount = row.Rejected;
                row.Delivery.ApprovedEntryCount = row.Approved;
            }
            var result = new OvertimeWorkspace
            {
                PersonelId = actor.Id, FullName = actor.FullName, IsHr = actor.IsHr, IsManager = actor.IsManager,
                DelegatedPeople = await PersonOptions(db, DelegatedPersonIds(db, actor)).ToListAsync(cancellationToken),
                Entries = await entries.OrderByDescending(x => x.WorkDate).ThenBy(x => x.FullName).ToListAsync(cancellationToken),
                Periods = await PeriodHeaders(db).Where(x => x.EndDate >= start.Date && x.StartDate <= end.Date)
                    .OrderByDescending(x => x.StartDate).ToListAsync(cancellationToken),
                Deliveries = deliveryRows.Select(x => x.Delivery).ToList()
            };
            if (actor.IsManager && scope is "delegated" or "hr")
            {
                var pendingIds = result.Entries.Where(e => e.Status == OvertimeEntryStatus.Pending && e.PeriodId == null)
                    .Select(e => e.Id).ToList();
                if (pendingIds.Count > 0)
                {
                    var mine = await PendingReviews(db, actor).Where(e => pendingIds.Contains(e.Id))
                        .Select(e => e.Id).ToHashSetAsync(cancellationToken);
                    foreach (var entry in result.Entries) entry.AwaitingMyReview = mine.Contains(entry.Id);
                }
            }
            if (scope == "delegated" && result.Periods.Count > 0 && result.DelegatedPeople.Count > 0)
            {
                // The date filter can cover only part of a period. The report covers the full period.
                var personIds = result.DelegatedPeople.Select(p => p.Id).ToList();
                var matches = await (from period in ActivePeriods(db)
                    where period.EndDate >= start.Date && period.StartDate <= end.Date
                    from entry in db.OvertimeEntries
                    where personIds.Contains(entry.PersonelId) &&
                        entry.WorkDate >= period.StartDate && entry.WorkDate <= period.EndDate
                    select new { PeriodId = period.Id, entry.PersonelId }).Distinct().ToListAsync(cancellationToken);
                var peopleByPeriod = matches.ToLookup(x => x.PeriodId, x => x.PersonelId);
                foreach (var period in result.Periods)
                {
                    var ids = peopleByPeriod[period.Id].ToHashSet();
                    period.DelegatedReportPeople = result.DelegatedPeople.Where(p => ids.Contains(p.Id)).ToList();
                }
            }
            if (scope == "hr")
            {
                var periodIds = result.Periods.Select(p => p.Id).ToList();
                var counts = await db.EmailQueue.Where(x => x.Topic == EmailQueue.Collection
                        && x.BatchId.HasValue && periodIds.Contains(x.BatchId.Value))
                    .GroupBy(x => x.BatchId!.Value)
                    .Select(g => new { Id = g.Key, Total = g.Count(), Accepted = g.Count(x => x.Status == EmailStatus.Sent),
                        Pending = g.Count(x => x.Status == EmailStatus.Pending || x.Status == EmailStatus.Processing) })
                    .ToDictionaryAsync(x => x.Id, cancellationToken);
                foreach (var period in result.Periods)
                {
                    if (!counts.TryGetValue(period.Id, out var count)) continue;
                    period.RecipientCount = count.Total;
                    period.AcceptedCount = count.Accepted;
                    period.QueuedCount = count.Pending;
                }
                var cancellations = db.EmailQueue.Where(m => m.Topic == EmailQueue.Cancellation);
                result.CancelledCalls = await (from period in db.OvertimePeriods
                    join audit in db.OvertimeEvents on period.Id equals audit.PeriodId
                    where period.Status == OvertimePeriodStatus.Cancelled
                        && (audit.Action == CancelledAction || audit.Action == CancelledWithoutEmailAction)
                        && period.EndDate >= start.Date && period.StartDate <= end.Date
                    orderby audit.Id descending
                    select new CancelledOvertimeCall(period.Id, period.Name, period.StartDate, period.EndDate,
                        audit.Details, audit.Olusturan, audit.OlusturmaTarihi,
                        cancellations.Count(m => m.BatchId == period.Id && m.Status != EmailStatus.Waiting && m.Status != EmailStatus.Cancelled),
                        cancellations.Count(m => m.BatchId == period.Id && m.Status == EmailStatus.Sent),
                        cancellations.Count(m => m.BatchId == period.Id && (m.Status == EmailStatus.Pending || m.Status == EmailStatus.Processing)),
                        cancellations.Any(m => m.BatchId == period.Id && m.Status == EmailStatus.Waiting))).ToListAsync(cancellationToken);
            }
            if (scope == "hr")
                result.ExternalInstitutions = await db.Personel_Table.AsNoTracking()
                    .Where(x => x.Tipi == PersonelTipi.KadroHarici && x.IsBilgileri.CalismaDurumu == CalismaDurumu.Calisiyor)
                    .OrderBy(x => x.Adi).ThenBy(x => x.Soyadi)
                    .Select(x => new OvertimeExternalInstitution(x.Id, x.Adi + " " + x.Soyadi, x.IsBilgileri.KadroHariciKurum)).ToListAsync(cancellationToken);
            if (scope == "hr")
                // Legacy rows can have null names despite Required; filter before materialization.
                result.Titles = await (from title in db.UnvanTanim_Table.AsNoTracking().Where(x => !string.IsNullOrWhiteSpace(x.Adi))
                    join schedule in db.OvertimeSchedules.AsNoTracking() on title.Id equals schedule.TitleId into schedules
                    from schedule in schedules.DefaultIfEmpty()
                    orderby title.Adi
                    select new OvertimeTitleOption(title.Id, title.Adi ?? "", schedule == null ? null : schedule.WeeklyHours))
                    .ToListAsync(cancellationToken);
            return result;
        }, cancellationToken);

    private static async Task<int?> EnsureOpen(ApplicationDbContext db, int unitId, DateTime date, CancellationToken ct)
    {
        var period = await ActivePeriods(db).Where(x => x.StartDate <= date && x.EndDate >= date).SingleOrDefaultAsync(ct);
        if (period is null) return null;
        Require(period.Status == OvertimePeriodStatus.Collecting, "Bu tarih imzaya çıkarılmış veya kesinleşmiş bir döneme ait.");
        var delivery = await db.OvertimeDeliveries.SingleOrDefaultAsync(x => x.PeriodId == period.Id && x.UnitId == unitId, ct);
        Require(delivery is not null, "Birim bu dönemin kapsamında değil. İK ile görüşün.");
        Require(delivery!.Status == OvertimeDeliveryStatus.Requested, "Birim çizelgesi imzaya çıkarıldı. Değişiklik için İK'nın birimi yeniden açması gerekir.");
        return period.Id;
    }

    public Task<Result<int>> SaveEntryAsync(OvertimeEntryInput input, CancellationToken cancellationToken = default)
        => Run(true, (db, actor) => SaveEntryCore(db, actor, input, cancellationToken), cancellationToken);

    public Task<Result<List<int>>> SaveEntriesAsync(OvertimeEntryInput input, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Require(input.Id == 0 && !input.PersonelId.HasValue, "Çoklu personel seçimi yalnızca yeni mesai girişinde kullanılabilir.");
            var targets = input.PersonelIds.Distinct().ToList();
            Require(targets.Count > 0, "Mesaisi girilecek personelleri seçin.");
            Require(await DelegatedPersonIds(db, actor).CountAsync(x => targets.Contains(x), cancellationToken) == targets.Count,
                "Seçilen personellerden biri için mesai giriş yetkiniz bulunmuyor veya personelin çalışma durumu uygun değil.");
            var names = await db.Personel_Table.Where(x => targets.Contains(x.Id))
                .Select(x => new { x.Id, Name = x.Adi + " " + x.Soyadi }).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
            var ids = new List<int>();
            foreach (var target in targets)
            {
                var personInput = new OvertimeEntryInput
                {
                    PersonelId = target, WorkDate = input.WorkDate, EndWorkDate = input.EndWorkDate,
                    Reason = input.Reason, Submit = input.Submit, NotifyByEmail = input.NotifyByEmail, Intervals = input.Intervals
                };
                try { ids.Add(await SaveEntryCore(db, actor, personInput, cancellationToken)); }
                catch (RuleException ex) { throw new RuleException(Error.Validation($"{names[target]}: {ex.Message}")); }
            }
            return ids;
        }, cancellationToken);

    private static async Task<int> SaveEntryCore(ApplicationDbContext db, Actor actor, OvertimeEntryInput input, CancellationToken cancellationToken)
    {
            if (!input.EndWorkDate.HasValue || input.EndWorkDate.Value.Date == input.WorkDate.Date)
                return await SaveDayEntry(db, actor, input, cancellationToken);

            Require(input.Intervals.Count == 1, "Gece yarısını aşan çalışma için tek saat aralığı girin.");
            var interval = input.Intervals[0];
            var start = input.WorkDate.Date.AddMinutes(interval.StartMinute);
            var end = input.EndWorkDate.Value.Date.AddMinutes(interval.End.Hour * 60 + interval.End.Minute);
            Require(end > start && end - start <= TimeSpan.FromHours(24), "Bitiş başlangıçtan sonra olmalı; tek çalışma aralığı 24 saati aşmamalıdır.");
            var firstId = 0;
            // Save all calendar-day parts in the same transaction; a conflict must roll back every part.
            while (start < end)
            {
                var until = end < start.Date.AddDays(1) ? end : start.Date.AddDays(1);
                var day = new OvertimeEntryInput
                {
                    PersonelId = input.PersonelId,
                    Id = firstId == 0 ? input.Id : 0,
                    Version = firstId == 0 ? input.Version : [],
                    WorkDate = start.Date, Reason = input.Reason, Submit = input.Submit, NotifyByEmail = input.NotifyByEmail,
                    Intervals = [new OvertimeTimeInput
                    {
                        Start = TimeOnly.FromDateTime(start), End = TimeOnly.FromDateTime(until),
                        EndsNextDay = until.Date > start.Date
                    }]
                };
                var id = await SaveDayEntry(db, actor, day, cancellationToken);
                if (firstId == 0) firstId = id;
                start = until;
            }
            return firstId;
    }

    private static async Task<int> SaveDayEntry(ApplicationDbContext db, Actor actor, OvertimeEntryInput input, CancellationToken cancellationToken)
    {
        var personelId = input.PersonelId ?? actor.Id;
        await RequireEntryAccess(db, actor, personelId, cancellationToken);
        Require(!string.IsNullOrWhiteSpace(input.Reason) && input.Reason.Trim().Length <= 2000, "Çalışma sebebi zorunludur ve en fazla 2000 karakter olabilir.");
        Require(input.Intervals.Count is > 0 and <= 12, "Bir gün için 1–12 çalışma aralığı girin.");
        var intervals = input.Intervals.OrderBy(x => x.StartMinute).ToList();
        foreach (var interval in intervals)
        {
            Require(interval.EndMinute > interval.StartMinute && interval.EndMinute - interval.StartMinute <= 1440, "Bitiş başlangıçtan sonra olmalı; aralık 24 saati aşmamalıdır.");
            Require(interval.EndMinute <= 1440, "Çalışma aralığının başlangıç ve bitiş tarihlerini kontrol edin.");
        }
        Require(!intervals.Zip(intervals.Skip(1)).Any(x => x.First.EndMinute > x.Second.StartMinute), "Çalışma aralıkları çakışamaz.");
        if (input.WorkDate.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
        {
            var holidayStarts = await PublicHolidayStartMinutesAsync(db, input.WorkDate.Date, input.WorkDate.Date, cancellationToken);
            const int eveningStart = 16 * 60;
            var earliest = holidayStarts.TryGetValue(input.WorkDate.Date, out var holidayStart)
                ? Math.Min(eveningStart, holidayStart)
                : eveningStart;
            const int lunchStart = 12 * 60;
            const int lunchEnd = 13 * 60;
            // When a holiday starts during lunch or at 13:00, the two eligible windows are continuous.
            var afternoonStart = earliest <= lunchEnd ? Math.Min(earliest, lunchStart) : earliest;
            Require(intervals.All(x => x.EndMinute <= 8 * 60 || x.StartMinute >= afternoonStart ||
                (x.StartMinute >= lunchStart && x.EndMinute <= lunchEnd)),
                $"{input.WorkDate:dd.MM.yyyy} günü 08:00’e kadar, 12:00–13:00 arasında ve {OvertimeDisplay.Duration(earliest)} itibarıyla fazla mesai girilebilir. Normal mesai saatleriyle çakışan aralıkları ayırın.");
        }
        var entry = input.Id == 0 ? null : await db.OvertimeEntries.Include(x => x.Intervals)
            .SingleOrDefaultAsync(x => x.Id == input.Id && x.PersonelId == personelId, cancellationToken);
        if (input.Id != 0)
        {
            Require(entry is not null, "Kayıt bulunamadı.");
            CheckVersion(entry!.Version, input.Version);
            Require(entry.Status is OvertimeEntryStatus.Draft or OvertimeEntryStatus.Correction, "Yalnızca taslak veya düzeltmeye gönderilen kayıt düzenlenebilir.");
            Require(entry.PeriodId is null, "İmzaya çıkarılan kayıt değiştirilemez.");
            await EnsureOpen(db, entry.EffectiveUnitId, entry.WorkDate, cancellationToken);
        }
        var info = await db.IsBilgileri_Table.AsNoTracking().Include(x => x.BirimTanim).Include(x => x.UnvanTanim)
            .SingleOrDefaultAsync(x => x.PersonelId == personelId, cancellationToken);
        Require(info is not null, "Personelin iş bilgileri bulunamadı. İK ile görüşün.");
        Require(info!.BirimId.HasValue && info.BirimTanim is not null, "Personelin birim bilgisi eksik veya geçersiz. İK ile görüşün.");
        Require(info.BirimTanim!.Aktif == true, $"“{info.BirimTanim.Adi}” birimi aktif değil. İK’dan personelin birim kaydını güncellemesini isteyin.");
        Require(info.UnvanId.HasValue, "Personelin unvanı tanımlanmamış. İK ile görüşün.");
        var hours = await db.OvertimeSchedules.Where(x => x.TitleId == info.UnvanId).Select(x => (int?)x.WeeklyHours).SingleOrDefaultAsync(cancellationToken);
        Require(hours is 40 or 45, "Unvanınızın 40/45 saat çalışma grubu İK tarafından tanımlanmalıdır.");
        var alternativeId = await AlternativeUnits.ResolveAsync(db, AssignmentScope.Overtime, personelId, input.WorkDate, cancellationToken);
        var alternative = alternativeId.HasValue ? await AlternativeUnits.TargetAsync(db, alternativeId.Value, personelId, cancellationToken) : null;
        Require(!alternativeId.HasValue || alternative != null, AlternativeUnits.InvalidTarget);
        await EnsureOpen(db, alternativeId ?? info.BirimId!.Value, input.WorkDate.Date, cancellationToken);
        var existing = await db.OvertimeEntries.Where(x => x.PersonelId == personelId && x.WorkDate == input.WorkDate.Date && x.Id != input.Id)
            .Select(x => new { x.Status, x.PeriodId }).SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            var message = existing.PeriodId.HasValue
                ? "Bu tarihte imza çizelgesine alınmış bir mesai kaydınız var. Değişiklik için İK ile görüşün."
                : existing.Status switch
                {
                    OvertimeEntryStatus.Approved => "Bu tarihte onaylı bir mesai kaydınız var. Ek çalışma girmek için yöneticinizden mevcut kaydı düzeltmeye göndermesini isteyin.",
                    OvertimeEntryStatus.Pending => "Bu tarihte yönetici onayında bir kaydınız var. Mesailerim listesinden Geri Çek işlemini yapıp Düzenle ile ek saat aralığını girin.",
                    OvertimeEntryStatus.Rejected => "Bu tarihte reddedilmiş bir mesai kaydınız var. Yeniden giriş için yöneticinizle görüşün.",
                    _ => "Bu tarihte bir mesai kaydınız var. Mesailerim listesindeki Düzenle düğmesiyle aynı güne ek saat aralığı ekleyin."
                };
            Require(false, message);
        }
        var person = await db.Personel_Table.AsNoTracking().SingleAsync(x => x.Id == personelId, cancellationToken);
        var isNew = entry is null;
        entry ??= new OvertimeEntry { PersonelId = personelId };
        var before = isNew ? null : EntrySnapshot(entry);
        entry.WorkDate = input.WorkDate.Date;
        entry.UnitId = info.BirimId!.Value;
        entry.ApprovalUnitId = alternative?.Id;
        entry.ApprovalUnitName = alternative?.Adi;
        entry.UnitName = info.BirimTanim!.Adi ?? "";
        entry.Title = info.UnvanTanim?.Adi ?? "";
        entry.NormalWeeklyMinutes = hours!.Value * 60;
        entry.FullName = $"{person.Adi} {person.Soyadi}";
        entry.SicilNo = person.SicilNo;
        entry.PersonnelType = person.Tipi;
        var institution = PersonnelInstitution.Normalize(info.KadroHariciKurum);
        Require(person.Tipi != PersonelTipi.KadroHarici || institution.Length is > 0 and <= 200,
            "Kadro harici personelin kurum bilgisi İK tarafından tanımlanmalıdır.");
        entry.KadroHariciKurum = person.Tipi == PersonelTipi.KadroHarici ? institution : null;
        entry.Reason = input.Reason.Trim();
        entry.Status = input.Submit ? OvertimeEntryStatus.Pending : OvertimeEntryStatus.Draft;
        entry.NotifyByEmail = input.NotifyByEmail;
        entry.ReviewReason = null;
        db.OvertimeIntervals.RemoveRange(entry.Intervals);
        entry.Intervals = intervals.Select(x => new OvertimeInterval { StartMinute = x.StartMinute, EndMinute = x.EndMinute }).ToList();
        if (isNew) db.OvertimeEntries.Add(entry);
        else db.Entry(entry).Property(x => x.Reason).IsModified = true;
        await db.SaveChangesAsync(cancellationToken);
        var audit = Audit(db, input.Submit ? SentToManagerAction : "Taslak kaydedildi", JsonSerializer.Serialize(new { Before = before, After = EntrySnapshot(entry) }), entry.Id);
        if (input.Submit && entry.NotifyByEmail) actor.EntriesToNotify.Add((entry, audit));
        return entry.Id;
    }

    private static object EntrySnapshot(OvertimeEntry entry) => new
    {
        entry.PersonelId, entry.FullName, entry.PersonnelType, entry.KadroHariciKurum, entry.WorkDate, entry.Reason, entry.Status, entry.UnitId, entry.UnitName, entry.ApprovalUnitId, entry.ApprovalUnitName, entry.Title, entry.NormalWeeklyMinutes,
        entry.NotifyByEmail, Intervals = entry.Intervals.Select(x => new { x.StartMinute, x.EndMinute }).ToArray()
    };

    public Task<Result<bool>> WithdrawAsync(int entryId, byte[] version, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            var entry = await db.OvertimeEntries.SingleOrDefaultAsync(x => x.Id == entryId &&
                (x.PersonelId == actor.Id || DelegatedPersonIds(db, actor).Contains(x.PersonelId)), cancellationToken);
            Require(entry is not null, "Kayıt bulunamadı.");
            CheckVersion(entry!.Version, version);
            Require(entry.PeriodId is null && entry.Status is OvertimeEntryStatus.Draft or OvertimeEntryStatus.Correction or OvertimeEntryStatus.Pending,
                "Bu kayıt geri çekilemez.");
            await EnsureOpen(db, entry.EffectiveUnitId, entry.WorkDate, cancellationToken);
            entry.Status = OvertimeEntryStatus.Draft;
            Audit(db, "Kayıt geri çekildi", "Giriş yetkisi bulunan kullanıcı düzenlemek için kaydı taslağa aldı.", entryId);
            return true;
        }, cancellationToken);

    public Task<Result<bool>> DeleteDraftAsync(int entryId, byte[] version, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            var entry = await db.OvertimeEntries.Include(x => x.Intervals)
                .SingleOrDefaultAsync(x => x.Id == entryId &&
                    (x.PersonelId == actor.Id || DelegatedPersonIds(db, actor).Contains(x.PersonelId)), cancellationToken);
            Require(entry is not null, "Kayıt bulunamadı.");
            CheckVersion(entry!.Version, version);
            Require(entry.Status == OvertimeEntryStatus.Draft && entry.PeriodId is null, "Yalnızca çizelgeye alınmamış taslak kayıtlar silinebilir.");
            var periodId = await EnsureOpen(db, entry.EffectiveUnitId, entry.WorkDate, cancellationToken);
            Audit(db, "Taslak silindi", JsonSerializer.Serialize(EntrySnapshot(entry)), entry.Id, periodId);
            db.OvertimeEntries.Remove(entry);
            return true;
        }, cancellationToken);

    public Task<Result<bool>> ReviewAsync(int entryId, byte[] version, OvertimeEntryStatus decision, string reason, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Require(decision is OvertimeEntryStatus.Approved or OvertimeEntryStatus.Rejected or OvertimeEntryStatus.Correction, "Geçersiz karar.");
            Require(reason.Length <= 2000 && (decision == OvertimeEntryStatus.Approved || !string.IsNullOrWhiteSpace(reason)), "Ret veya düzeltme gerekçesi zorunludur (en fazla 2000 karakter).");
            var entry = await Reviewable(db, actor).SingleOrDefaultAsync(x => x.Id == entryId, cancellationToken);
            Require(entry is not null && entry.PersonelId != actor.Id, "Bu kayda yönetici olarak işlem yapamazsınız; kendi kaydınızı onaylayamazsınız.");
            CheckVersion(entry!.Version, version);
            Require(entry.PeriodId is null && (entry.Status == OvertimeEntryStatus.Pending ||
                (entry.Status == OvertimeEntryStatus.Approved && decision == OvertimeEntryStatus.Correction)),
                "Onay bekleyen kayıt incelenebilir; onaylı kayıt yalnızca çizelgeye alınmadan önce düzeltmeye gönderilebilir.");
            await EnsureOpen(db, entry.EffectiveUnitId, entry.WorkDate, cancellationToken);
            entry.Status = decision;
            entry.ReviewReason = reason.Trim();
            var audit = Audit(db, decision.Label(), reason.Trim(), entryId);
            if (entry.NotifyByEmail) actor.EntriesToNotify.Add((entry, audit));
            return true;
        }, cancellationToken);

    public Task<Result<List<OvertimeEvent>>> GetEntryHistoryAsync(int entryId, CancellationToken cancellationToken = default)
        => Run(false, async (db, actor) =>
        {
            Require(await db.OvertimeEntries.AnyAsync(x => x.Id == entryId &&
                (actor.IsHr || x.PersonelId == actor.Id || DelegatedPersonIds(db, actor).Contains(x.PersonelId) || Reviewable(db, actor).Select(e => e.Id).Contains(x.Id)), cancellationToken), "Kayıt bulunamadı veya erişim yetkiniz yok.");
            var history = await db.OvertimeEvents.AsNoTracking().Where(x => x.EntryId == entryId)
                .OrderBy(x => x.Id).ToListAsync(cancellationToken);
            foreach (var item in history.Where(x => x.Action == "Amire gönderildi"))
                item.Action = SentToManagerAction;
            return history;
        }, cancellationToken);

    private static string? ValidAddress(string? value)
        => MailAddress.TryCreate(value, out var address) && address.Address.Length <= 320 ? address.Address : null;

    private sealed class CollectionRecipient
    {
        public required int PersonelId { get; init; }
        public required string Address { get; init; }
        public string? FullName { get; set; }
    }

    private sealed record CollectionPlan(OvertimeCollectionPreview Preview, List<BirimTanim> Units,
        List<CollectionRecipient> Recipients, List<int> Missing);

    private static async Task<CollectionPlan> PlanCollectionAsync(ApplicationDbContext db, Actor actor, string name,
        DateTime start, DateTime end, DateTime dueDate, bool sendEmail, CancellationToken ct)
    {
        Hr(actor);
        Require(!string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 200, "Dönem adı zorunludur (en fazla 200 karakter).");
        Require(start.DayOfWeek == DayOfWeek.Monday && end.DayOfWeek == DayOfWeek.Sunday && end.Date >= start.Date && (end.Date - start.Date).TotalDays <= 370,
            "Dönem Pazartesi başlayıp Pazar bitmeli, en az bir tam hafta ve en fazla bir yıl olmalıdır.");
        Require(dueDate.Date >= end.Date, "Son teslim tarihi dönem bitişinden önce olamaz.");
        Require(!await ActivePeriods(db).AnyAsync(x => x.StartDate <= end.Date && x.EndDate >= start.Date, ct), "Bu tarihlerle çakışan bir dönem var.");
        var assigned = AlternativeUnits.During(db, AssignmentScope.Overtime, start.Date, end.Date);
        var units = await db.BirimTanim_Table.AsNoTracking().Where(x => x.Aktif == true &&
            (db.IsBilgileri_Table.Any(i => i.BirimId == x.Id) || assigned.Any(a => a.UnitId == x.Id) ||
             db.OvertimeEntries.Any(e => (e.ApprovalUnitId ?? e.UnitId) == x.Id && e.WorkDate >= start.Date && e.WorkDate <= end.Date)))
            .ToListAsync(ct);
        Require(units.Count > 0, "Döneme alınabilecek aktif personel birimi bulunamadı.");
        if (!sendEmail)
            return new(new OvertimeCollectionPreview(name.Trim(), start.Date, end.Date, dueDate.Date,
                0, 0, 0, "", SendEmail: false), units, [], []);

        var contacts = await (from id in WorkingPersonIds(db)
            join employee in db.Personel_Table on id equals employee.Id
            join contact in db.IletisimBilgileri_Table on id equals contact.PersonelId into matches
            from contact in matches.DefaultIfEmpty()
            orderby id, contact.Id
            select new { PersonelId = id, employee.Adi, employee.Soyadi, contact.InternetEPosta, contact.IntranetEPosta }).ToListAsync(ct);
        var byAddress = new Dictionary<string, CollectionRecipient>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<int>();
        var duplicates = 0;
        foreach (var person in contacts.GroupBy(x => x.PersonelId))
        {
            var address = person.Select(x => ValidAddress(x.InternetEPosta) ?? ValidAddress(x.IntranetEPosta)).FirstOrDefault(x => x != null);
            if (address is null) missing.Add(person.Key);
            else if (byAddress.TryGetValue(address, out var shared))
            {
                // A shared mailbox must not be addressed to just one of its owners.
                shared.FullName = null;
                duplicates++;
            }
            else
            {
                var employee = person.First();
                byAddress.Add(address, new() { PersonelId = person.Key, Address = address,
                    FullName = $"{employee.Adi?.Trim()} {employee.Soyadi?.Trim()}".Trim() });
            }
        }
        var recipients = byAddress.Values.ToList();
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(recipients.Select(x => new { x.PersonelId, x.Address, x.FullName }));
        var preview = new OvertimeCollectionPreview(name.Trim(), start.Date, end.Date, dueDate.Date,
            recipients.Count, missing.Count, duplicates, Convert.ToHexString(SHA256.HashData(snapshot)));
        return new(preview, units, recipients, missing);
    }

    public Task<Result<OvertimeCollectionPreview>> PreviewPeriodAsync(string name, DateTime start, DateTime end, DateTime dueDate, bool sendEmail = true, CancellationToken cancellationToken = default)
        => Run(false, async (db, actor) =>
            (await PlanCollectionAsync(db, actor, name, start, end, dueDate, sendEmail, cancellationToken)).Preview, cancellationToken);

    public Task<Result<int>> CreatePeriodAsync(OvertimeCollectionPreview confirmation, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            var plan = await PlanCollectionAsync(db, actor, confirmation.Name, confirmation.Start, confirmation.End, confirmation.DueDate, confirmation.SendEmail, cancellationToken);
            Require(confirmation == plan.Preview, "Alıcı listesi değişti. Çağrıyı yeniden önizleyip onaylayın.");
            var period = new OvertimePeriod { Name = confirmation.Name, StartDate = confirmation.Start, EndDate = confirmation.End, DueDate = confirmation.DueDate };
            db.OvertimePeriods.Add(period);
            await db.SaveChangesAsync(cancellationToken);
            db.OvertimeDeliveries.AddRange(plan.Units.Select(x => new OvertimeDelivery { PeriodId = period.Id, UnitId = x.Id, UnitName = x.Adi ?? "", ManagerId = x.AmirId }));
            foreach (var id in plan.Missing)
                log.LogWarning($"Fazla mesai toplama çağrısı için e-posta adresi bulunamadı. Dönem {period.Id}, personel {id}.");
            foreach (var recipient in plan.Recipients)
                QueueCollectionMail(db, period, recipient.Address, recipient.FullName);
            var notification = confirmation.SendEmail ? $"alıcı sayısı {plan.Recipients.Count}" : "e-posta gönderimi kapalı";
            Audit(db, "Toplama çağrısı açıldı", $"{period.Name}: {period.StartDate:dd.MM.yyyy}–{period.EndDate:dd.MM.yyyy}; son teslim {period.DueDate:dd.MM.yyyy}; {notification}", periodId: period.Id);
            return period.Id;
        }, cancellationToken);

    public Task<Result<bool>> CancelPeriodAsync(int periodId, byte[] version, string reason, bool sendEmail = true, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            Require(!string.IsNullOrWhiteSpace(reason) && reason.Length <= 2000, "Geri çekme gerekçesi zorunludur (en fazla 2000 karakter).");
            var period = await CollectingPeriod(db, periodId, cancellationToken);
            CheckVersion(period.Version, version);
            Require(!await db.OvertimeDeliveries.AnyAsync(x => x.PeriodId == periodId && x.Status != OvertimeDeliveryStatus.Requested, cancellationToken)
                && !await db.OvertimeEntries.AnyAsync(x => x.PeriodId == periodId, cancellationToken)
                && !await db.OvertimeResults.AnyAsync(x => x.PeriodId == periodId, cancellationToken),
                "Önce sabitlenmiş birim çizelgelerini ve varsa evrak teslimlerini geri alın.");
            await EmailQueue.CancelBatchAsync(db, EmailQueue.Collection, periodId, cancellationToken);
            period.Status = OvertimePeriodStatus.Cancelled;
            Audit(db, sendEmail ? CancelledAction : CancelledWithoutEmailAction, reason.Trim(), periodId: periodId);
            if (sendEmail)
            {
                var originals = await db.EmailQueue.Where(m => m.Topic == EmailQueue.Collection && m.BatchId == periodId
                        && (m.Status == EmailStatus.Processing || (m.Status == EmailStatus.Sent &&
                            db.EmailDeliveries.Any(d => d.OutboxId == m.Id && d.Recipient == m.Recipient))))
                    .Select(m => new { m.Id, m.Recipient, m.RecipientName, m.Status }).ToListAsync(cancellationToken);
                foreach (var original in originals)
                    QueueCollectionMail(db, period, original.Recipient, original.RecipientName,
                        original.Status == EmailStatus.Processing ? original.Id : null);
            }
            return true;
        }, cancellationToken);

    private static async Task<OvertimePeriod> CollectingPeriod(ApplicationDbContext db, int id, CancellationToken ct)
    {
        var period = await db.OvertimePeriods.SingleOrDefaultAsync(x => x.Id == id, ct);
        Require(period?.Status == OvertimePeriodStatus.Collecting, "Dönem toplama aşamasında değil.");
        return period!;
    }

    public Task<Result<bool>> IssueUnitAsync(int deliveryId, byte[] version, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            var delivery = await db.OvertimeDeliveries.SingleOrDefaultAsync(x => x.Id == deliveryId, cancellationToken);
            Require(delivery is not null && (actor.ManagedUnits.Contains(delivery.UnitId) || actor.IsHr), "Birim çizelgesine erişim yetkiniz yok.");
            CheckVersion(delivery!.Version, version);
            var period = await CollectingPeriod(db, delivery.PeriodId, cancellationToken);
            Require(delivery.Status == OvertimeDeliveryStatus.Requested, "Birim çizelgesi zaten oluşturulmuş.");
            var entries = await db.OvertimeEntries.Where(x => (x.ApprovalUnitId ?? x.UnitId) == delivery.UnitId && x.WorkDate >= period.StartDate && x.WorkDate <= period.EndDate).ToListAsync(cancellationToken);
            Require(entries.Any(x => x.Status == OvertimeEntryStatus.Approved), "Bu birimde dönem içinde onaylı fazla mesai kaydı bulunmuyor.");
            Require(entries.All(x => x.Status is OvertimeEntryStatus.Approved or OvertimeEntryStatus.Rejected), "Birimde taslak, onay veya düzeltme bekleyen kayıtlar var. Önce bu kayıtları sonuçlandırın.");
            Require(entries.All(x => x.PeriodId == null), "Başka bir çizelgeye alınmış kayıt var.");
            foreach (var entry in entries.Where(x => x.Status == OvertimeEntryStatus.Approved)) entry.PeriodId = period.Id;
            var signatures = await ReportSignaturesAsync(db, [delivery.UnitId], cancellationToken);
            await SetHomeUnitDeputiesAsync(db, entries.Where(x => x.Status == OvertimeEntryStatus.Approved), signatures, cancellationToken);
            delivery.SignaturesJson = JsonSerializer.Serialize(signatures[delivery.UnitId]);
            delivery.ManagerId = await db.BirimTanim_Table.Where(u => u.Id == delivery.UnitId && u.Aktif == true)
                .Select(u => u.AmirId).SingleOrDefaultAsync(cancellationToken);
            delivery.Status = OvertimeDeliveryStatus.Issued;
            delivery.Revision++;
            delivery.IssuedAt = DateTime.Now;
            Audit(db, "Birim çizelgesi sabitlendi", $"{delivery.UnitName}; {entries.Count(x => x.Status == OvertimeEntryStatus.Approved)} onaylı kayıt", periodId: period.Id);
            return true;
        }, cancellationToken);

    public Task<Result<bool>> ReceiveUnitAsync(int deliveryId, byte[] version, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            var delivery = await db.OvertimeDeliveries.SingleOrDefaultAsync(x => x.Id == deliveryId, cancellationToken);
            Require(delivery is not null, "Birim teslim kaydı bulunamadı.");
            CheckVersion(delivery!.Version, version);
            await CollectingPeriod(db, delivery.PeriodId, cancellationToken);
            Require(delivery.Status == OvertimeDeliveryStatus.Issued, "Önce birim çizelgesi oluşturulmalıdır.");
            delivery.Status = OvertimeDeliveryStatus.Received;
            delivery.ReceivedAt = DateTime.Now;
            Audit(db, "İmzalı birim çizelgesi teslim alındı", delivery.UnitName, periodId: delivery.PeriodId);
            return true;
        }, cancellationToken);

    public Task<Result<bool>> ReopenUnitAsync(int deliveryId, byte[] version, string reason, CancellationToken cancellationToken = default)
        => ResetUnitAsync(deliveryId, version, reason, true, cancellationToken);

    public Task<Result<bool>> ReleaseUnitAsync(int deliveryId, byte[] version, string reason, CancellationToken cancellationToken = default)
        => ResetUnitAsync(deliveryId, version, reason, false, cancellationToken);

    private Task<Result<bool>> ResetUnitAsync(int deliveryId, byte[] version, string reason, bool requestCorrection, CancellationToken cancellationToken)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            Require(!string.IsNullOrWhiteSpace(reason) && reason.Length <= 2000, "Yeniden açma gerekçesi zorunludur (en fazla 2000 karakter).");
            var delivery = await db.OvertimeDeliveries.SingleOrDefaultAsync(x => x.Id == deliveryId, cancellationToken);
            Require(delivery is not null, "Birim teslim kaydı bulunamadı.");
            CheckVersion(delivery!.Version, version);
            await CollectingPeriod(db, delivery.PeriodId, cancellationToken);
            Require(delivery.Status != OvertimeDeliveryStatus.Requested, "Birim zaten açık.");
            var entries = await db.OvertimeEntries.Where(x => x.PeriodId == delivery.PeriodId && (x.ApprovalUnitId ?? x.UnitId) == delivery.UnitId).ToListAsync(cancellationToken);
            foreach (var entry in entries)
            {
                entry.PeriodId = null;
                if (!requestCorrection) continue;
                entry.Status = OvertimeEntryStatus.Correction;
                entry.ReviewReason = reason.Trim();
                Audit(db, "İK düzeltmeye açtı", reason.Trim(), entry.Id, delivery.PeriodId);
            }
            if (!requestCorrection && delivery.Status == OvertimeDeliveryStatus.Received)
                Audit(db, "İmzalı evrak teslimi geri alındı", $"{delivery.UnitName}: {reason.Trim()}", periodId: delivery.PeriodId);
            delivery.Status = OvertimeDeliveryStatus.Requested;
            delivery.IssuedAt = delivery.ReceivedAt = null;
            delivery.SignaturesJson = null;
            Audit(db, requestCorrection ? "Birim yeniden açıldı" : "Birim çizelgesi geri alındı", $"{delivery.UnitName}: {reason.Trim()}. Önceki çıktı geçersizdir.", periodId: delivery.PeriodId);
            return true;
        }, cancellationToken);

    private static List<OvertimePersonResult> CalculateResults(int periodId, List<OvertimeEntry> entries, DateTime start, DateTime end, IReadOnlySet<DateTime> publicHolidays, IReadOnlyDictionary<DateTime, int>? holidayStarts = null)
        => entries.GroupBy(x => x.PersonelId).Select(person =>
        {
            Require(person.Select(x => x.PersonnelType).Distinct().Count() == 1,
                $"{person.First().FullName}: Dönem içinde farklı personel tipleriyle kayıt var. Kayıtları İK ile kontrol edin.");
            Require(person.Where(x => x.PersonnelType == PersonelTipi.KadroHarici).Select(x => PersonnelInstitution.Key(x.KadroHariciKurum)).Distinct().Count() <= 1,
                $"{person.First().FullName}: Dönem içinde farklı kurumlarla kayıt var. Kayıtları İK ile kontrol edin.");
            List<OvertimeWeek> weeks;
            try { weeks = OvertimeCalculator.Calculate(person, start, end, publicHolidays, holidayStarts); }
            catch (ArgumentException ex) { throw new RuleException(Error.Validation($"{person.First().FullName}: {ex.Message}")); }
            var raw = weeks.Sum(x => x.OvertimeMinutes);
            return new OvertimePersonResult
            {
                PeriodId = periodId, PersonelId = person.Key, FullName = person.First().FullName, SicilNo = person.First().SicilNo, PersonnelType = person.First().PersonnelType, KadroHariciKurum = person.First().KadroHariciKurum,
                RawMinutes = raw, RoundedMinutes = OvertimeCalculator.RoundTotal(raw), WeeksJson = JsonSerializer.Serialize(weeks), RuleVersion = "2026-11-v3"
            };
        }).OrderBy(x => x.FullName).ToList();

    public Task<Result<bool>> PrepareSignatureAsync(int periodId, byte[] version, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            var period = await CollectingPeriod(db, periodId, cancellationToken);
            CheckVersion(period.Version, version);
            Require(await db.OvertimeDeliveries.AnyAsync(x => x.PeriodId == periodId, cancellationToken) &&
                !await db.OvertimeDeliveries.AnyAsync(x => x.PeriodId == periodId && x.Status != OvertimeDeliveryStatus.Received &&
                    db.OvertimeEntries.Any(e => (e.ApprovalUnitId ?? e.UnitId) == x.UnitId && e.WorkDate >= period.StartDate && e.WorkDate <= period.EndDate && e.Status == OvertimeEntryStatus.Approved), cancellationToken), "Onaylı mesaisi bulunan bütün birimlerin imzalı çizelgeleri teslim alınmalıdır.");
            Require(!await db.OvertimeEntries.AnyAsync(x => x.WorkDate >= period.StartDate && x.WorkDate <= period.EndDate &&
                (x.Status != OvertimeEntryStatus.Rejected && (x.Status != OvertimeEntryStatus.Approved || x.PeriodId != periodId)), cancellationToken), "Dönem içinde çizelge dışında kalan veya sonuçlandırılmamış kayıtlar var.");
            var entries = await db.OvertimeEntries.Include(x => x.Intervals).Where(x => x.PeriodId == periodId).ToListAsync(cancellationToken);
            await ResolvePersonnelTypesAsync(db, entries, cancellationToken);
            Require(entries.All(x => x.PersonnelType is PersonelTipi.Kadrolu or PersonelTipi.KadroHarici),
                "Personel tipi eksik veya geçersiz kayıtlar var. İmzaya hazırlamadan önce İK personel tiplerini tanımlamalıdır.");
            Require(entries.All(x => x.PersonnelType != PersonelTipi.KadroHarici || PersonnelInstitution.Normalize(x.KadroHariciKurum).Length is > 0 and <= 200),
                "Kadro harici personelin kurum bilgileri eksik. İmzaya hazırlamadan önce kurum bilgilerini tamamlayın.");
            var holidays = await PublicHolidayStartMinutesAsync(db, period.StartDate, period.EndDate, cancellationToken);
            var results = CalculateResults(periodId, entries, period.StartDate, period.EndDate, holidays.Keys.ToHashSet(), holidays);
            db.OvertimeResults.AddRange(results);
            period.Status = OvertimePeriodStatus.AwaitingSignature;
            period.SignatureRevision++;
            Audit(db, "GMY ıslak imzasına çıkarıldı", $"{results.Count} personel; hesaplar sabitlendi; kural 2026-11-v1.", periodId: periodId);
            return true;
        }, cancellationToken);

    public Task<Result<bool>> ReopenPeriodAsync(int periodId, byte[] version, string reason, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            Require(!string.IsNullOrWhiteSpace(reason) && reason.Length <= 2000, "Geri alma gerekçesi zorunludur (en fazla 2000 karakter).");
            var period = await db.OvertimePeriods.SingleOrDefaultAsync(x => x.Id == periodId, cancellationToken);
            Require(period?.Status == OvertimePeriodStatus.AwaitingSignature, "Yalnızca imzada bekleyen dönem geri alınabilir. Kesinleşmiş dönem değiştirilemez.");
            CheckVersion(period!.Version, version);
            var results = await db.OvertimeResults.Where(x => x.PeriodId == periodId).ToListAsync(cancellationToken);
            Audit(db, "İmza listesi geri alındı", JsonSerializer.Serialize(new { Reason = reason.Trim(), InvalidatedResults = results }), periodId: periodId);
            db.OvertimeResults.RemoveRange(results);
            period.Status = OvertimePeriodStatus.Collecting;
            return true;
        }, cancellationToken);

    public Task<Result<bool>> FinalizeAsync(int periodId, byte[] version, string fileName, byte[] document, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            var period = await db.OvertimePeriods.SingleOrDefaultAsync(x => x.Id == periodId, cancellationToken);
            Require(period?.Status == OvertimePeriodStatus.AwaitingSignature, "Yalnızca ıslak imza bekleyen dönem kesinleştirilebilir.");
            CheckVersion(period!.Version, version);
            SetSignedDocument(period, fileName, document);
            period.FinalizedAt = DateTime.Now;
            period.Status = OvertimePeriodStatus.Finalized;
            Audit(db, "İmzalı belge alındı ve dönem kesinleştirildi", period.SignedFileName!, periodId: periodId);
            return true;
        }, cancellationToken);

    public Task<Result<bool>> SaveArchivedDocumentAsync(int periodId, byte[] version, string fileName, byte[] document, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            var period = await db.OvertimePeriods.SingleOrDefaultAsync(x => x.Id == periodId, cancellationToken);
            Require(period?.Status == OvertimePeriodStatus.Finalized, "Arşiv belgesi yalnızca kesinleşmiş dönemlerde güncellenebilir.");
            CheckVersion(period!.Version, version);
            var replacing = period.SignedDocument is { Length: > 0 };
            var previousName = period.SignedFileName;
            SetSignedDocument(period, fileName, document);
            Audit(db, replacing ? "İmzalı arşiv belgesi değiştirildi" : "İmzalı arşiv belgesi yüklendi",
                replacing ? $"{previousName} → {period.SignedFileName}" : period.SignedFileName!, periodId: periodId);
            return true;
        }, cancellationToken);

    private static void SetSignedDocument(OvertimePeriod period, string fileName, byte[] document)
    {
        Require(document.Length is > 0 and <= 10 * 1024 * 1024, "İmzalı belge en fazla 10 MB olabilir.");
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var isPdf = extension == ".pdf" && document.AsSpan().StartsWith("%PDF-"u8);
        var isPng = extension == ".png" && document.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var isJpeg = (extension is ".jpg" or ".jpeg") && document.AsSpan().StartsWith(new byte[] { 255, 216, 255 });
        Require(isPdf || isPng || isJpeg, "İmzalı nüsha PDF, JPEG veya PNG olmalı; dosya içeriği uzantısıyla eşleşmelidir.");
        var name = Path.GetFileName(fileName);
        Require(name.Length <= 200, "Belge adı en fazla 200 karakter olabilir.");
        period.SignedFileName = name;
        period.SignedContentType = isPdf ? "application/pdf" : isPng ? "image/png" : "image/jpeg";
        period.SignedDocument = document;
    }

    public Task<Result<bool>> SetScheduleAsync(int titleId, int weeklyHours, CancellationToken cancellationToken = default)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            Require(weeklyHours is 40 or 45, "Çalışma grubu 40 veya 45 saat olmalıdır.");
            Require(await db.UnvanTanim_Table.AnyAsync(x => x.Id == titleId, cancellationToken), "Unvan bulunamadı.");
            var schedule = await db.OvertimeSchedules.SingleOrDefaultAsync(x => x.TitleId == titleId, cancellationToken);
            if (schedule is null) db.OvertimeSchedules.Add(new() { TitleId = titleId, WeeklyHours = weeklyHours });
            else schedule.WeeklyHours = weeklyHours;
            Audit(db, "Unvan çalışma grubu tanımlandı", $"Unvan {titleId}: {weeklyHours} saat. Önceden girilmiş kayıtların grubu korunur.");
            return true;
        }, cancellationToken);

    public Task<Result<OvertimeReport>> GetReportAsync(int periodId, int? unitId, int? personelId, CancellationToken cancellationToken = default)
        => Run(false, async (db, actor) =>
        {
            var period = await PeriodHeaders(db).SingleOrDefaultAsync(x => x.Id == periodId, cancellationToken);
            Require(period is not null, "Dönem bulunamadı.");
            Require(!unitId.HasValue || !personelId.HasValue, "Birim ve personel filtresi birlikte kullanılamaz. Birim çizelgesi bütün onaylı kayıtları içermelidir.");
            if (!unitId.HasValue && !actor.IsHr)
                personelId ??= actor.Id;

            var isDelegatedReport = personelId is int targetId && targetId != actor.Id &&
                await DelegatedPersonIds(db, actor).ContainsAsync(targetId, cancellationToken);

            if (unitId.HasValue)
                Require(actor.IsHr || await ManagedDeliveries(db.OvertimeDeliveries, actor).AnyAsync(x => x.PeriodId == periodId && x.UnitId == unitId, cancellationToken), "Birim çizelgesini görme yetkiniz yok.");
            else if (!actor.IsHr && personelId != actor.Id && !isDelegatedReport)
                throw new RuleException(Error.Forbidden("Bu personelin çizelgesini görme yetkiniz bulunmuyor."));
            var entries = db.OvertimeEntries.AsNoTracking()
                .Where(x => x.WorkDate >= period!.StartDate && x.WorkDate <= period.EndDate);
            if (unitId.HasValue) entries = entries.Where(x => (x.ApprovalUnitId ?? x.UnitId) == unitId);
            if (personelId.HasValue) entries = entries.Where(x => x.PersonelId == personelId);
            var list = await entries.Where(x => x.Status == OvertimeEntryStatus.Approved).Include(x => x.Intervals)
                .OrderBy(x => x.FullName).ThenBy(x => x.WorkDate).ToListAsync(cancellationToken);
            await ResolvePersonnelTypesAsync(db, list, cancellationToken);
            var summary = actor.IsHr && !unitId.HasValue && !personelId.HasValue;
            var delivery = unitId.HasValue ? await db.OvertimeDeliveries.AsNoTracking().SingleOrDefaultAsync(x => x.PeriodId == periodId && x.UnitId == unitId, cancellationToken) : null;
            var frozenPersonal = personelId.HasValue && list.Count > 0 && list.All(x => x.PeriodId == periodId);
            var result = new OvertimeReport
            {
                Period = period!, Entries = list, CanSeeSummary = summary,
                PublicHolidayStartMinutes = await PublicHolidayStartMinutesAsync(db, period!.StartDate, period.EndDate, cancellationToken),
                IsPreview = summary ? period!.Status == OvertimePeriodStatus.Collecting : unitId.HasValue ? delivery?.Status is null or OvertimeDeliveryStatus.Requested : !frozenPersonal,
                Reference = unitId.HasValue ? $"FM-{periodId}/B-{unitId}/R-{delivery?.Revision ?? 0}" : summary ? $"FM-{periodId}/R-{period!.SignatureRevision}" : $"FM-{periodId}/P-{personelId}"
            };
            result.PublicHolidays = result.PublicHolidayStartMinutes.Keys.ToHashSet();
            if (personelId.HasValue && list.Count == 0)
            {
                result.PersonelName = personelId == actor.Id ? actor.FullName
                    : await db.Personel_Table.AsNoTracking().Where(x => x.Id == personelId)
                        .Select(x => ((x.Adi ?? "") + " " + (x.Soyadi ?? "")).Trim()).SingleOrDefaultAsync(cancellationToken);
                result.EntryStatusCounts = await entries.Where(x => x.Status != OvertimeEntryStatus.Approved)
                    .GroupBy(x => x.Status).Select(g => new { Status = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.Status, x => x.Count, cancellationToken);
            }
            if (!summary)
            {
                var unitIds = list.Select(x => x.EffectiveUnitId).Distinct().ToList();
                var frozen = await db.OvertimeDeliveries.AsNoTracking().Where(d => d.PeriodId == periodId &&
                    unitIds.Contains(d.UnitId) && d.Status != OvertimeDeliveryStatus.Requested && d.SignaturesJson != null)
                    .Select(d => new { d.UnitId, d.ManagerId, d.SignaturesJson }).ToListAsync(cancellationToken);
                result.UnitSignatures = await ReportSignaturesAsync(db, unitIds.Except(frozen.Select(d => d.UnitId)).ToList(), cancellationToken);
                foreach (var item in frozen)
                {
                    var signatures = JsonSerializer.Deserialize<OvertimeUnitSignatures>(item.SignaturesJson!)!;
                    signatures.ManagerId ??= item.ManagerId;
                    result.UnitSignatures[item.UnitId] = signatures;
                }
                await SetHomeUnitDeputiesAsync(db, list, result.UnitSignatures, cancellationToken);
                var targets = list.Where(x => x.ApprovalUnitId.HasValue).Select(x => x.PersonelId).Distinct().ToList();
                if (targets.Count > 0)
                    result.EntrySigners = await EntrySignersAsync(db, targets, cancellationToken);
            }
            else
            {
                var directorUnits = await db.BirimTanim_Table.AsNoTracking().Where(x => x.Aktif == true && x.AmirId.HasValue)
                    .Select(x => new { x.Id, x.Adi, x.AmirId }).ToListAsync(cancellationToken);
                var matchingDirectorUnits = directorUnits.Where(x =>
                {
                    var name = NormalizeOrganizationName(x.Adi);
                    return name.Contains("PERSONELVEIDARIISLER") || name.Contains("PERSONELIDARIISLER") || name.Contains("PERVEIDISL");
                }).ToList();
                var directorIds = matchingDirectorUnits.Select(x => x.AmirId!.Value).Distinct().ToList();
                if (directorIds.Count == 1)
                {
                    var name = await db.Personel_Table.AsNoTracking().Where(x => x.Id == directorIds[0])
                        .Select(x => (x.Adi ?? "") + " " + (x.Soyadi ?? "")).SingleOrDefaultAsync(cancellationToken);
                    if (!string.IsNullOrWhiteSpace(name)) result.PersonnelDirectorName = name.Trim();
                    var signatures = await ReportSignaturesAsync(db, matchingDirectorUnits.Select(x => x.Id).ToList(), cancellationToken);
                    var deputyNames = signatures.Values.Select(x => x.DeputyGeneralManagerName).Distinct().ToList();
                    if (deputyNames.Count == 1) result.SummaryDeputyGeneralManagerName = deputyNames[0];
                }
            }
            if (isDelegatedReport)
            {
                result.DelegatePersonelId = actor.Id;
                result.DelegateName = actor.FullName;
                var info = await db.IsBilgileri_Table.AsNoTracking().Where(x => x.PersonelId == actor.Id)
                    .Select(x => new
                    {
                        Duty = x.GorevTanim != null ? x.GorevTanim.Adi : null,
                        Title = x.UnvanTanim != null ? x.UnvanTanim.Adi : null
                    }).SingleOrDefaultAsync(cancellationToken);
                result.DelegateDuty = !string.IsNullOrWhiteSpace(info?.Duty) ? info.Duty
                    : !string.IsNullOrWhiteSpace(info?.Title) ? info.Title : "Görev tanımlanmamış";
            }
            if (summary || personelId == actor.Id || isDelegatedReport)
            {
                if (period!.Status == OvertimePeriodStatus.Collecting)
                {
                    result.Results = CalculateResults(periodId, list, period.StartDate, period.EndDate, result.PublicHolidays, result.PublicHolidayStartMinutes);
                }
                else
                    result.Results = await db.OvertimeResults.AsNoTracking()
                        .Where(x => x.PeriodId == periodId && (summary || x.PersonelId == personelId))
                        .OrderBy(x => x.FullName).ToListAsync(cancellationToken);
                foreach (var item in result.Results.Where(x => x.PersonnelType is null))
                    item.PersonnelType = list.FirstOrDefault(x => x.PersonelId == item.PersonelId)?.PersonnelType;
                foreach (var item in result.Results.Where(x => x.PersonnelType == PersonelTipi.KadroHarici && string.IsNullOrWhiteSpace(x.KadroHariciKurum)))
                    item.KadroHariciKurum = list.FirstOrDefault(x => x.PersonelId == item.PersonelId)?.KadroHariciKurum;
            }
            if (actor.IsHr)
                result.Events = await db.OvertimeEvents.AsNoTracking().Where(x => x.PeriodId == periodId).OrderBy(x => x.Id).ToListAsync(cancellationToken);
            return result;
        }, cancellationToken);

    private static async Task<Dictionary<DateTime, int>> PublicHolidayStartMinutesAsync(ApplicationDbContext db, DateTime start, DateTime end, CancellationToken ct)
    {
        var rows = await db.ResmiTatil_Table.AsNoTracking().Where(x => x.IptalTarihi == null &&
            (x.Yil == 0 || (x.BaslamaTarihi.Date <= end.Date && x.BitisTarihi.Date >= start.Date) || (x.Yil >= start.Year && x.Yil <= end.Year)))
            .Select(x => new { x.BaslamaTarihi, x.BitisTarihi, x.Yil, x.Ay, x.Gun }).ToListAsync(ct);
        var dates = new Dictionary<DateTime, int>();
        void AddRange(DateTime from, DateTime until)
        {
            var first = from.Date < start.Date ? start.Date : from.Date;
            var last = until.Date > end.Date ? end.Date : until.Date;
            for (var day = first; day <= last; day = day.AddDays(1))
            {
                var minute = day == from.Date ? (int)Math.Ceiling(from.TimeOfDay.TotalMinutes) : 0;
                if (!dates.TryGetValue(day, out var old) || minute < old) dates[day] = minute;
            }
        }
        foreach (var row in rows)
        {
            if (row.BaslamaTarihi.Date > DateTime.MinValue.Date && row.BitisTarihi.Date >= row.BaslamaTarihi.Date)
            {
                if (row.Yil != 0) AddRange(row.BaslamaTarihi, row.BitisTarihi);
                else
                {
                    // Yil=0 denotes an annually recurring holiday in the existing calendar.
                    for (var year = Math.Max(1, start.Year - 1); year <= end.Year; year++)
                    {
                        var endYear = year + (row.BitisTarihi.Month < row.BaslamaTarihi.Month ||
                            (row.BitisTarihi.Month == row.BaslamaTarihi.Month && row.BitisTarihi.Day < row.BaslamaTarihi.Day) ? 1 : 0);
                        if (endYear > 9999 || row.BaslamaTarihi.Day > DateTime.DaysInMonth(year, row.BaslamaTarihi.Month) ||
                            row.BitisTarihi.Day > DateTime.DaysInMonth(endYear, row.BitisTarihi.Month)) continue;
                        AddRange(new DateTime(year, row.BaslamaTarihi.Month, row.BaslamaTarihi.Day).Add(row.BaslamaTarihi.TimeOfDay),
                            new DateTime(endYear, row.BitisTarihi.Month, row.BitisTarihi.Day).Add(row.BitisTarihi.TimeOfDay));
                    }
                }
            }
            else if (row.Yil is >= 1 and <= 9999 && row.Ay is >= 1 and <= 12 && row.Gun >= 1 && row.Gun <= DateTime.DaysInMonth(row.Yil, row.Ay))
            {
                // Legacy holiday rows may have only Gun/Ay/Yil populated.
                var day = new DateTime(row.Yil, row.Ay, row.Gun);
                if (day >= start.Date && day <= end.Date) AddRange(day, day);
            }
        }
        return dates;
    }

    private static async Task ResolvePersonnelTypesAsync(ApplicationDbContext db, List<OvertimeEntry> entries, CancellationToken ct)
    {
        var ids = entries.Where(x => x.PersonnelType is null || (x.PersonnelType == PersonelTipi.KadroHarici && string.IsNullOrWhiteSpace(x.KadroHariciKurum)))
            .Select(x => x.PersonelId).Distinct().ToList();
        if (ids.Count == 0) return;
        var types = await db.Personel_Table.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Tipi, x.IsBilgileri.KadroHariciKurum }).ToDictionaryAsync(x => x.Id, ct);
        foreach (var entry in entries)
        {
            if (!types.TryGetValue(entry.PersonelId, out var info)) continue;
            entry.PersonnelType ??= info.Tipi;
            if (entry.PersonnelType == PersonelTipi.KadroHarici && string.IsNullOrWhiteSpace(entry.KadroHariciKurum))
                entry.KadroHariciKurum = PersonnelInstitution.Normalize(info.KadroHariciKurum);
        }
    }

    private static async Task<Dictionary<int, OvertimeSigner>> EntrySignersAsync(
        ApplicationDbContext db, List<int> targets, CancellationToken ct)
    {
        var rows = await (from link in SigningDelegations(db)
                          join person in db.Personel_Table on link.DelegatePersonelId equals person.Id
                          where targets.Contains(link.TargetPersonelId)
                          select new
                          {
                              link.TargetPersonelId, person.Id,
                              Name = (person.Adi ?? "") + " " + (person.Soyadi ?? ""),
                              Duty = person.IsBilgileri.GorevTanim != null ? person.IsBilgileri.GorevTanim.Adi : null,
                              Title = person.IsBilgileri.UnvanTanim != null ? person.IsBilgileri.UnvanTanim.Adi : null
                          }).ToListAsync(ct);
        return rows.Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .ToDictionary(x => x.TargetPersonelId, x => new OvertimeSigner(x.Id, x.Name.Trim(),
                !string.IsNullOrWhiteSpace(x.Duty) ? x.Duty : !string.IsNullOrWhiteSpace(x.Title) ? x.Title : "Görev tanımlanmamış"));
    }

    private static async Task SetHomeUnitDeputiesAsync(ApplicationDbContext db, IEnumerable<OvertimeEntry> entries,
        Dictionary<int, OvertimeUnitSignatures> signatures, CancellationToken ct)
    {
        // Aynı alternatif amire farklı asıl birimlerden personel bağlanabilir. Sabitlenen boş GMY alanını da koru.
        var missing = entries.Where(x => x.ApprovalUnitId.HasValue)
            .Select(x => (x.EffectiveUnitId, x.UnitId)).Distinct()
            .Where(x => !signatures[x.EffectiveUnitId].HomeUnitDeputies.ContainsKey(x.UnitId)).ToList();
        if (missing.Count == 0) return;

        var homes = await ReportSignaturesAsync(db, missing.Select(x => x.UnitId).Distinct().ToList(), ct, includeUnitManager: true);
        foreach (var (approvalId, homeId) in missing)
            signatures[approvalId].HomeUnitDeputies[homeId] = homes[homeId].Deputy();
    }

    private static async Task<Dictionary<int, OvertimeUnitSignatures>> ReportSignaturesAsync(
        ApplicationDbContext db, List<int> unitIds, CancellationToken ct, bool includeUnitManager = false)
    {
        var result = new Dictionary<int, OvertimeUnitSignatures>();
        if (unitIds.Count == 0) return result;
        var units = await db.BirimTanim_Table.AsNoTracking().Where(x => x.Aktif == true).ToDictionaryAsync(x => x.Id, ct);
        var managerIds = new HashSet<int>();
        foreach (var unitId in unitIds)
        {
            var visited = new HashSet<int>();
            var currentId = unitId;
            while (visited.Add(currentId) && units.TryGetValue(currentId, out var unit))
            {
                if (unit.AmirId.HasValue) managerIds.Add(unit.AmirId.Value);
                if (!unit.ParentId.HasValue) break;
                currentId = unit.ParentId.Value;
            }
        }
        var managers = await db.Personel_Table.AsNoTracking().Where(x => managerIds.Contains(x.Id))
            .Select(x => new
            {
                x.Id,
                Name = (x.Adi ?? "") + " " + (x.Soyadi ?? ""),
                Duty = x.IsBilgileri.GorevTanim != null ? x.IsBilgileri.GorevTanim.Adi : null,
                Title = x.IsBilgileri.UnvanTanim != null ? x.IsBilgileri.UnvanTanim.Adi : null
            }).ToDictionaryAsync(x => x.Id, ct);
        foreach (var unitId in unitIds)
        {
            var signatures = new OvertimeUnitSignatures();
            result[unitId] = signatures;
            if (!units.TryGetValue(unitId, out var unit)) continue;
            if (unit.AmirId.HasValue && managers.TryGetValue(unit.AmirId.Value, out var manager))
            {
                signatures.ManagerId = manager.Id;
                signatures.ManagerName = manager.Name.Trim();
                signatures.ManagerDuty = !string.IsNullOrWhiteSpace(manager.Duty) ? manager.Duty
                    : !string.IsNullOrWhiteSpace(manager.Title) ? manager.Title : "Birim Yöneticisi";
            }
            var visited = includeUnitManager ? new HashSet<int>() : new HashSet<int> { unitId };
            var parentId = includeUnitManager ? unitId : unit.ParentId;
            while (parentId.HasValue && visited.Add(parentId.Value) && units.TryGetValue(parentId.Value, out var parent))
            {
                if (parent.AmirId.HasValue && managers.TryGetValue(parent.AmirId.Value, out var superior) &&
                    (IsDeputyGeneralManager(parent.Adi) || IsDeputyGeneralManager(superior.Duty) || IsDeputyGeneralManager(superior.Title)))
                {
                    signatures.DeputyGeneralManagerId = superior.Id;
                    signatures.DeputyGeneralManagerName = superior.Name.Trim();
                    break;
                }
                parentId = parent.ParentId;
            }
        }
        return result;
    }

    private static bool IsDeputyGeneralManager(string? name)
    {
        var normalized = NormalizeOrganizationName(name);
        return normalized.Contains("GENELMUDURYARD") || normalized.Contains("GENELMUDURYRD") || normalized == "GMY";
    }

    private static string NormalizeOrganizationName(string? name)
        => new((name ?? "").ToUpperInvariant().Replace('İ', 'I').Replace('Ü', 'U').Replace('Ö', 'O')
            .Replace('Ş', 'S').Replace('Ğ', 'G').Replace('Ç', 'C')
            .Where(char.IsLetterOrDigit).ToArray());

    public Task<Result<(string Name, string ContentType, byte[] Data)>> GetSignedDocumentAsync(int periodId, CancellationToken cancellationToken = default)
        => Run(false, async (db, actor) =>
        {
            Hr(actor);
            var file = await ActivePeriods(db).AsNoTracking().Where(x => x.Id == periodId)
                .Select(x => new { x.SignedFileName, x.SignedContentType, x.SignedDocument }).SingleOrDefaultAsync(cancellationToken);
            Require(file?.SignedDocument is { Length: > 0 }, "İmzalı belge bulunamadı.");
            return (string.IsNullOrEmpty(file!.SignedFileName) ? "imzali-belge" : file.SignedFileName,
                file.SignedContentType ?? "application/octet-stream", file.SignedDocument!);
        }, cancellationToken);
}
