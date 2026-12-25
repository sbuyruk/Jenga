using Jenga.DataAccess.Data;
using Jenga.Models.IKYS;
using Jenga.Models.Enums;
using Jenga.Utility.Results;
using Microsoft.EntityFrameworkCore;

namespace Jenga.DataAccess.Services.IKYS;

// Call inside the consuming workflow's transaction. Both endpoints are inclusive.
internal static class AlternativeUnits
{
    internal static IQueryable<AlternativeUnit> During(ApplicationDbContext db, AssignmentScope scope,
        DateTime start, DateTime? end)
        => db.AlternativeUnits.Where(a => a.Scope == scope && a.IsActive &&
            (end == null || a.StartDate <= end) && (a.EndDate == null || a.EndDate >= start));

    internal static Task<int?> ResolveAsync(ApplicationDbContext db, AssignmentScope scope,
        int personelId, DateTime date, CancellationToken ct)
        => During(db, scope, date.Date, date.Date).Where(a => a.PersonelId == personelId)
            .Select(a => (int?)a.UnitId).SingleOrDefaultAsync(ct);

    private static IQueryable<int> WorkingPersonIds(ApplicationDbContext db) =>
        db.IsBilgileri_Table.Where(i => i.CalismaDurumu == CalismaDurumu.Calisiyor).Select(i => i.PersonelId);

    internal static async Task<AssignmentAdminData> ListAsync(ApplicationDbContext db, AssignmentScope scope, CancellationToken ct)
    {
        var people = await db.Personel_Table.Where(p => WorkingPersonIds(db).Contains(p.Id))
            .OrderBy(p => p.Adi).ThenBy(p => p.Soyadi)
            .Select(p => new AssignmentPerson(p.Id, p.Adi + " " + p.Soyadi, p.SicilNo,
                p.IsBilgileri.BirimId, p.IsBilgileri.BirimTanim.Adi)).ToListAsync(ct);
        var units = await (from u in db.BirimTanim_Table
            join m in db.Personel_Table on u.AmirId equals m.Id
            where u.Aktif == true && WorkingPersonIds(db).Contains(m.Id) && !string.IsNullOrWhiteSpace(m.KullaniciAdi)
            orderby u.Adi
            select new AssignmentUnit(u.Id, u.Adi ?? "", m.Id, m.Adi + " " + m.Soyadi)).ToListAsync(ct);
        var rows = await (from a in db.AlternativeUnits.AsNoTracking()
            join p in db.Personel_Table on a.PersonelId equals p.Id
            join u in db.BirimTanim_Table on a.UnitId equals u.Id
            where a.Scope == scope
            orderby a.IsActive descending, a.Id descending
            select new AssignmentRow(a, p.Adi + " " + p.Soyadi, p.SicilNo, p.IsBilgileri.BirimTanim.Adi, u.Adi ?? ""))
            .ToListAsync(ct);
        return new AssignmentAdminData(people, units, rows);
    }

    internal static Task<BirimTanim?> TargetAsync(ApplicationDbContext db, int unitId, int personId, CancellationToken ct)
        => db.BirimTanim_Table.AsNoTracking().SingleOrDefaultAsync(u => u.Id == unitId && u.Aktif == true &&
            u.AmirId != personId && db.Personel_Table.Any(p => p.Id == u.AmirId && WorkingPersonIds(db).Contains(p.Id)
                && !string.IsNullOrWhiteSpace(p.KullaniciAdi)), ct);

    internal const string InvalidTarget = "Alternatif birim aktif olmalı ve personelden farklı, kullanıcı hesabı olan çalışan bir amiri bulunmalıdır.";

    internal sealed record Change(int PersonId, AlternativeUnit? Previous, AlternativeUnit? Next, BirimTanim? Target);

    // The caller authorizes the scope, then commits the change and dependent records together
    // at serializable isolation so that concurrent date ranges cannot overlap.
    internal static async Task<Result<Change>> ChangeAsync(ApplicationDbContext db, AssignmentScope scope,
        int id, AssignmentInput? input, CancellationToken ct)
    {
        AlternativeUnit? previous = null;
        if (id != 0 || input is null)
        {
            previous = await db.AlternativeUnits.SingleOrDefaultAsync(a => a.Id == id && a.Scope == scope && a.IsActive, ct);
            if (previous == null) return Error.Conflict("Tanım değişti veya kaldırıldı. Listeyi yenileyin.");
        }
        if (input is null)
        {
            previous!.IsActive = false;
            return new Change(previous.PersonelId, previous, null, null);
        }

        if (previous != null && previous.PersonelId != input.PersonelId)
            return Error.Validation("Düzenleme sırasında personel değiştirilemez.");
        if (input.StartDate.Date == default || input.EndDate?.Date < input.StartDate.Date)
            return Error.Validation("Başlangıç ve bitiş tarihlerini kontrol edin.");
        if (input.Reason?.Length > 500) return Error.Validation("Açıklama en fazla 500 karakter olabilir.");
        var home = await db.IsBilgileri_Table.Where(x => x.PersonelId == input.PersonelId && x.CalismaDurumu == CalismaDurumu.Calisiyor)
            .Select(x => x.BirimId).SingleOrDefaultAsync(ct);
        if (!home.HasValue || home == input.UnitId)
            return Error.Validation("Çalışan personel ve kadro biriminden farklı bir birim seçin.");
        var target = await TargetAsync(db, input.UnitId, input.PersonelId, ct);
        if (target == null) return Error.Validation(InvalidTarget);

        var next = new AlternativeUnit { PersonelId = input.PersonelId, Scope = scope, UnitId = input.UnitId,
            StartDate = input.StartDate.Date, EndDate = input.EndDate?.Date, Aciklama = input.Reason?.Trim(), PreviousId = previous?.Id };
        if (await During(db, scope, next.StartDate, next.EndDate).AnyAsync(a => a.PersonelId == input.PersonelId && a.Id != id, ct))
            return Error.Validation("Bu tarihlerde personelin aynı kapsamda başka bir tanımı var.");
        if (previous != null) previous.IsActive = false;
        db.AlternativeUnits.Add(next);
        return new Change(input.PersonelId, previous, next, target);
    }
}
