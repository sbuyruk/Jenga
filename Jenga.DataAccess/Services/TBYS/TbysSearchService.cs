using Jenga.DataAccess.Data;
using Jenga.DataAccess.Services.Common;
using Jenga.Models.Common;
using Jenga.Models.Enums;
using Jenga.Models.TBYS;
using Jenga.Models.TBYS.Search;
using Jenga.Utility.Logging;
using Jenga.Utility.Results;
using Microsoft.EntityFrameworkCore;

namespace Jenga.DataAccess.Services.TBYS
{
    /// <summary>
    /// TBYS'e özgü detay sorgularını içerir.
    /// Genel (global) arama için GlobalSearchService kullanılır.
    /// </summary>
    public class TbysSearchService : ServiceBase, ITbysSearchService
    {
        private const string Source = nameof(TbysSearchService);

        private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
        private readonly ILogService _logService;
        private readonly IServiceAuthorizationContext _auth;

        public TbysSearchService(IDbContextFactory<ApplicationDbContext> dbFactory, ILogService logService,
            IServiceAuthorizationContext auth) : base(auth)
        {
            _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
            _logService = logService ?? throw new ArgumentNullException(nameof(logService));
            _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        }

        private async Task<IQueryable<Il>> YetkiliIllerAsync(ApplicationDbContext db, CancellationToken ct)
        {
            var bolgeler = await _auth.GetAuthorizedRegionIdsAsync(ct);
            return db.Il_Table.AsNoTracking().Where(il => il.BolgeId.HasValue && bolgeler.Contains(il.BolgeId.Value));
        }

        public async Task<Result<List<TasinmazListeSatiri>>> GetTasinmazListesiAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var yetki = await CheckAsync(ModuleName.TBYS, Operation.View, cancellationToken);
                if (yetki is not null) return Result<List<TasinmazListeSatiri>>.Failure(yetki.Error);

                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var iller = await YetkiliIllerAsync(db, cancellationToken);
                var sorgu = from t in db.Tasinmaz_Table.AsNoTracking()
                            join il in iller on t.IlId equals il.Id
                            join bolge in db.Bolge_Table on il.BolgeId equals bolge.Id
                            let sonBagisId = db.TasinmazBagis_Table.Where(b => b.TasinmazId == t.Id)
                                .OrderByDescending(b => b.BagisTarihi).ThenByDescending(b => b.Id)
                                .Select(b => (int?)b.Id).FirstOrDefault()
                            join bagisKaydi in db.TasinmazBagis_Table on sonBagisId equals bagisKaydi.Id into bagislar
                            from bagis in bagislar.DefaultIfEmpty()
                            join kisi in db.TasinmazBagisci_Table on (bagis.BagisciId ?? t.BagisciId) equals kisi.Id into kisiler
                            from bagisci in kisiler.DefaultIfEmpty()
                            where t.EnvanterdeMi == 1
                            orderby il.IlAdi, t.Ilcesi, t.EmlakSicilNo, t.Id
                            select new TasinmazListeSatiri(t.Id, t.EmlakSicilNo,
                                string.IsNullOrWhiteSpace(t.SorumluBolge) ? bolge.KisaAdi ?? bolge.Adi : t.SorumluBolge,
                                bagisci == null ? t.Bagisci : bagisci.Gizli == true ? "***" : (bagisci.Adi + " " + (bagisci.Soyadi ?? "")).Trim(),
                                t.Adres, t.Mahalle, il.IlAdi ?? t.Ili, t.Ilcesi, t.MulkiyetSekli, t.Cinsi, t.KullanimSekli,
                                bagis.BagisYili.HasValue ? bagis.BagisYili.Value.ToString() : t.BagisYili,
                                bagis.BagisTarihi, t.AdaNo, t.ParselNo, t.KiraDurumu)
                            {
                                EmlakBeyanDegeri = t.EmlakBeyanDegeri,
                                TahminiRayicDegeri = t.TahminiRayicDegeri,
                                YaklasikPiyasaDegeri = t.YaklasikPiyasaDegeri
                            };
                return Result.Success(await sorgu.ToListAsync(cancellationToken));
            }
            catch (Exception ex)
            {
                _logService.LogError($"{Source}.GetTasinmazListesiAsync hata.", ex);
                return Result<List<TasinmazListeSatiri>>.Failure(Error.Unexpected("Taşınmaz listesi alınamadı.", ex));
            }
        }

        public async Task<Result<KiraciDetayVM>> GetKiraciDetayAsync(int kiraciId, CancellationToken cancellationToken = default)
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

                var kiraci = await db.Kiraci_Table.AsNoTracking()
                    .FirstOrDefaultAsync(k => k.Id == kiraciId, cancellationToken);

                if (kiraci is null)
                    return Result<KiraciDetayVM>.Failure(Error.NotFound("Kiracı bulunamadı."));

                var sozlesmeler = await db.KiraSozlesme_Table.AsNoTracking()
                    .Where(s => s.KiraciId == kiraciId)
                    .OrderByDescending(s => s.SozBasTar)
                    .ToListAsync(cancellationToken);

                var sozlesmeIds = sozlesmeler.Select(s => s.Id).ToList();

                var sozlesmeTasinmazlar = await db.SozlesmeTasinmaz_Table
                    .AsNoTracking()
                    .Where(st => st.SozlesmeId != null && sozlesmeIds.Contains(st.SozlesmeId.Value))
                    .ToListAsync(cancellationToken);

                var tasinmazIds = sozlesmeTasinmazlar
                    .Where(st => st.TasinmazId.HasValue)
                    .Select(st => st.TasinmazId!.Value)
                    .Distinct()
                    .ToList();

                var tasinmazlar = await db.Tasinmaz_Table.AsNoTracking()
                    .Where(t => tasinmazIds.Contains(t.Id))
                    .ToListAsync(cancellationToken);

                var odemePlanlari = await db.OdemePlani_Table.AsNoTracking()
                    .Where(op => op.SozlesmeId != null && sozlesmeIds.Contains(op.SozlesmeId.Value))
                    .ToListAsync(cancellationToken);

                var vm = new KiraciDetayVM
                {
                    Kiraci = kiraci,
                    Sozlesmeler = sozlesmeler.Select(s => new KiraSozlesmeDetayVM
                    {
                        Sozlesme = s,
                        Tasinmazlar = sozlesmeTasinmazlar
                            .Where(st => st.SozlesmeId == s.Id && st.TasinmazId.HasValue)
                            .Select(st => tasinmazlar.FirstOrDefault(t => t.Id == st.TasinmazId!.Value)!)
                            .Where(t => t is not null)
                            .ToList(),
                        OdemePlanlari = odemePlanlari
                            .Where(op => op.SozlesmeId == s.Id)
                            .OrderBy(op => op.VadeBasTar)
                            .ToList()
                    }).ToList()
                };

                return Result<KiraciDetayVM>.Success(vm);
            }
            catch (Exception ex)
            {
                _logService.LogError($"{Source}.GetKiraciDetayAsync hata.", ex);
                return Result<KiraciDetayVM>.Failure(Error.Unexpected("Kiracı detayı alınamadı.", ex));
            }
        }

        public async Task<Result<TasinmazDetayVM>> GetTasinmazDetayAsync(int tasinmazId, CancellationToken cancellationToken = default)
        {
            try
            {
                var yetki = await CheckAsync(ModuleName.TBYS, Operation.View, cancellationToken);
                if (yetki is not null) return Result<TasinmazDetayVM>.Failure(yetki.Error);

                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var iller = await YetkiliIllerAsync(db, cancellationToken);
                var yetkiliTasinmazlar = db.Tasinmaz_Table.AsNoTracking().Where(t => iller.Any(il => il.Id == t.IlId));
                var tasinmaz = await yetkiliTasinmazlar
                    .FirstOrDefaultAsync(t => t.Id == tasinmazId, cancellationToken);

                if (tasinmaz is null)
                    return Result<TasinmazDetayVM>.Failure(Error.NotFound("Taşınmaz bulunamadı."));

                TasinmazBagisci? bagisci = null;
                if (tasinmaz.BagisciId.HasValue)
                {
                    bagisci = await db.TasinmazBagisci_Table.AsNoTracking()
                        .FirstOrDefaultAsync(b => b.Id == tasinmaz.BagisciId.Value, cancellationToken);
                }

                // Sözleşme - Taşınmaz bağlantılarını bul
                var sozlesmeTasinmazlar = await db.SozlesmeTasinmaz_Table.AsNoTracking()
                    .Where(st => st.TasinmazId == tasinmazId)
                    .ToListAsync(cancellationToken);

                var sozlesmeIds = sozlesmeTasinmazlar
                    .Where(st => st.SozlesmeId.HasValue)
                    .Select(st => st.SozlesmeId!.Value)
                    .Distinct()
                    .ToList();

                var sozlesmeler = await db.KiraSozlesme_Table.AsNoTracking()
                    .Where(s => sozlesmeIds.Contains(s.Id))
                    .OrderByDescending(s => s.SozBasTar)
                    .ToListAsync(cancellationToken);

                var kiraciIds = sozlesmeler
                    .Where(s => s.Aktif == true && s.KiraciId.HasValue)
                    .Select(s => s.KiraciId!.Value)
                    .Distinct()
                    .ToList();

                var kiracilar = await db.Kiraci_Table.AsNoTracking()
                    .Where(k => kiraciIds.Contains(k.Id))
                    .Select(k => new { k.Id, k.Adi, k.Soyadi, k.Adres })
                    .ToDictionaryAsync(k => k.Id, cancellationToken);

                // Her sözleşmenin diğer taşınmazlarını da getir
                var tumSozlesmeTasinmazlar = await db.SozlesmeTasinmaz_Table.AsNoTracking()
                    .Where(st => st.SozlesmeId != null && sozlesmeIds.Contains(st.SozlesmeId.Value))
                    .ToListAsync(cancellationToken);

                var tumTasinmazIds = tumSozlesmeTasinmazlar
                    .Where(st => st.TasinmazId.HasValue)
                    .Select(st => st.TasinmazId!.Value)
                    .Distinct()
                    .ToList();

                var sozlesmeTasinmazDetay = await yetkiliTasinmazlar
                    .Where(t => tumTasinmazIds.Contains(t.Id))
                    .ToListAsync(cancellationToken);

                var odemePlanlari = await db.OdemePlani_Table.AsNoTracking()
                    .Where(op => op.SozlesmeId != null && sozlesmeIds.Contains(op.SozlesmeId.Value))
                    .ToListAsync(cancellationToken);

                var vm = new TasinmazDetayVM
                {
                    Tasinmaz = tasinmaz,
                    Bagisci = bagisci,
                    Sozlesmeler = sozlesmeler.Select(s =>
                    {
                        var kiraci = s.Aktif == true && s.KiraciId is int kiraciId
                            ? kiracilar.GetValueOrDefault(kiraciId)
                            : null;
                        return new KiraSozlesmeDetayVM
                        {
                            Sozlesme = s,
                            KiraciAdi = kiraci is null ? null : $"{kiraci.Adi?.Trim()} {kiraci.Soyadi?.Trim()}".Trim(),
                            KiraciAdresi = kiraci?.Adres,
                            Tasinmazlar = tumSozlesmeTasinmazlar
                                .Where(st => st.SozlesmeId == s.Id && st.TasinmazId.HasValue)
                                .Select(st => sozlesmeTasinmazDetay.FirstOrDefault(t => t.Id == st.TasinmazId!.Value)!)
                                .Where(t => t is not null)
                                .ToList(),
                            OdemePlanlari = odemePlanlari
                                .Where(op => op.SozlesmeId == s.Id)
                                .OrderBy(op => op.VadeBasTar)
                                .ToList()
                        };
                    }).ToList()
                };

                return Result<TasinmazDetayVM>.Success(vm);
            }
            catch (Exception ex)
            {
                _logService.LogError($"{Source}.GetTasinmazDetayAsync hata.", ex);
                return Result<TasinmazDetayVM>.Failure(Error.Unexpected("Taşınmaz detayı alınamadı.", ex));
            }
        }

        public async Task<Result<BagisciDetayVM>> GetBagisciDetayAsync(int bagisciId, CancellationToken cancellationToken = default)
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

                var bagisci = await db.TasinmazBagisci_Table.AsNoTracking()
                    .FirstOrDefaultAsync(b => b.Id == bagisciId, cancellationToken);

                if (bagisci is null)
                    return Result<BagisciDetayVM>.Failure(Error.NotFound("Bağışçı bulunamadı."));

                var tasinmazlar = await db.Tasinmaz_Table.AsNoTracking()
                    .Where(t => t.BagisciId == bagisciId)
                    .OrderBy(t => t.Ili)
                    .ToListAsync(cancellationToken);

                var yakinlar = await db.BagisciYakinlari_Table.AsNoTracking()
                    .Where(y => y.BagisciId == bagisciId)
                    .OrderBy(y => y.Sira)
                    .ToListAsync(cancellationToken);

                var talepler = await db.BagisciTalepleri_Table.AsNoTracking()
                    .Where(t => t.BagisciId == bagisciId)
                    .ToListAsync(cancellationToken);

                var vm = new BagisciDetayVM
                {
                    Bagisci    = bagisci,
                    Tasinmazlar = tasinmazlar,
                    Yakinlar   = yakinlar,
                    Talepler   = talepler
                };

                return Result<BagisciDetayVM>.Success(vm);
            }
            catch (Exception ex)
            {
                _logService.LogError($"{Source}.GetBagisciDetayAsync hata.", ex);
                return Result<BagisciDetayVM>.Failure(Error.Unexpected("Bağışçı detayı alınamadı.", ex));
            }
        }
    }
}
