using Jenga.DataAccess.Data;
using Jenga.DataAccess.Services.TBYS;
using Jenga.Models.Common;
using Jenga.Models.TBYS;
using Jenga.Models.TBYS.Kontrol;
using Jenga.Utility.Logging;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;
using Jenga.DataAccess.Services.Common;
using Jenga.Models.Enums;

namespace Jenga.BlazorUI.Tests;

public class KontrolPlanTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task KiraBilgileri_TasinmazinAktifSozlesmesiYoksaBosKalir(bool? aktif)
    {
        await using var factory = await Database.AcAsync();
        var baslangic = DateTime.Today.AddMonths(-1);
        await using (var db = factory.CreateDbContext())
        {
            db.Kiraci_Table.Add(new() { Id = 1, Adi = "Ali", Soyadi = "Demir" });
            db.KiraSozlesme_Table.Add(new() { Id = 1, KiraciId = 1, Aktif = aktif, KiraBedeli = 9876.54m,
                IlkSozlesmeTar = baslangic.AddYears(-2), SozBasTar = baslangic, SozBitTar = baslangic.AddYears(1), OdemeSekli = "Peşin" });
            db.SozlesmeTasinmaz_Table.Add(new() { TasinmazId = 1, SozlesmeId = 1 });
            // Aynı tablodaki başka sözleşme bu taşınmaza bağlı değildir.
            db.KiraSozlesme_Table.Add(new() { Id = 2, KiraciId = 1, Aktif = true, SozBasTar = DateTime.Today, KiraBedeli = 99999m });
            await db.SaveChangesAsync();
        }
        var servis = Servis(factory);
        var sonuc = await servis.GetByIdAsync(1);
        Assert.True(sonuc.IsSuccess, sonuc.IsFailure ? sonuc.Error.Message : "");
        var cevaplar = KontrolCevaplari.FromJson(sonuc.Value.CevaplarJson);
        Assert.Empty(cevaplar.Alanlar);
    }

    [Fact]
    public async Task KiraBilgileri_SadeceBedelBossaDoldurur_DigerCevaplariKorur()
    {
        await using var factory = await Database.AcAsync();
        await KiraKayitlariniEkleAsync(factory);
        var cevaplar = new KontrolCevaplari();
        cevaplar.Koy("kira_kiraci_adi", "Kayıtlı Kiracı");
        cevaplar.Koy("kira_baslangic", "2020-01-01");
        cevaplar.Koy("kira_sozlesme_baslangic", "2026-01-01");
        cevaplar.Koy("kira_bitis", "2027-01-01");
        cevaplar.Koy("kira_odeme_duzeni", "Kayıtlı ödeme şekli");
        await using (var db = factory.CreateDbContext())
        {
            (await db.TasinmazKontrol_Table.SingleAsync()).CevaplarJson = cevaplar.ToJson();
            await db.SaveChangesAsync();
        }
        var sonuc = await Servis(factory).GetByIdAsync(1);
        Assert.True(sonuc.IsSuccess, sonuc.IsFailure ? sonuc.Error.Message : "");
        var dolu = KontrolCevaplari.FromJson(sonuc.Value.CevaplarJson);
        Assert.Equal("12345.67", dolu.Al("kira_bedel"));
        foreach (var alan in cevaplar.Alanlar) Assert.Equal(alan.Value, dolu.Al(alan.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KiraBilgileri_GuncelSozlesmedenDolar_KaydetVeYenidenAcmadaKorunur(bool yeniKontrol)
    {
        await using var factory = await Database.AcAsync();
        await KiraKayitlariniEkleAsync(factory);
        var servis = Servis(factory);
        var id = 1;
        if (yeniKontrol)
        {
            await using (var db = factory.CreateDbContext())
            {
                (await db.TasinmazKontrol_Table.SingleAsync()).Durum = KontrolDurumu.Tamamlandi;
                await db.SaveChangesAsync();
            }
            var baslat = await servis.BaslatAsync(new() { TasinmazId = 1, KontrolTarihi = DateTime.Today });
            Assert.True(baslat.IsSuccess, baslat.IsFailure ? baslat.Error.Message : "");
            id = baslat.Value;
        }
        await using (var db = factory.CreateDbContext())
        {
            var kontrol = await db.TasinmazKontrol_Table.SingleAsync(k => k.Id == id);
            var mevcut = KontrolCevaplari.FromJson(kontrol.CevaplarJson);
            mevcut.GrupSatirlari("irtibat_kisiler").Add(new() { ["irtibat_ad"] = "Kayıtlı kişi" });
            kontrol.CevaplarJson = mevcut.ToJson();
            await db.SaveChangesAsync();
        }
        var sonuc = await servis.GetByIdAsync(id);
        Assert.True(sonuc.IsSuccess, sonuc.IsFailure ? sonuc.Error.Message : "");
        var cevaplar = KontrolCevaplari.FromJson(sonuc.Value.CevaplarJson);
        Assert.Equal("12345.67", cevaplar.Al("kira_bedel"));
        Assert.Equal("Ayşe Yılmaz", cevaplar.Al("kira_kiraci_adi"));
        Assert.Equal(DateTime.Today.AddYears(-3).ToString("yyyy-MM-dd"), cevaplar.Al("kira_baslangic"));
        Assert.Equal(DateTime.Today.AddMonths(-1).ToString("yyyy-MM-dd"), cevaplar.Al("kira_sozlesme_baslangic"));
        Assert.Equal(DateTime.Today.AddYears(1).ToString("yyyy-MM-dd"), cevaplar.Al("kira_bitis"));
        Assert.Equal("Aylık", cevaplar.Al("kira_odeme_duzeni"));
        cevaplar.Koy("kira_kiraci_adi", "Elle güncellenen isim");
        cevaplar.Koy("kira_bedel", "geçersiz");
        cevaplar.GrupSatirlari("irtibat_kisiler").Clear();
        cevaplar.GrupSatirlari("irtibat_kisiler").Add(new() { ["irtibat_ad"] = "Elle eklenen kişi" });
        var kaydet = await servis.TaslakKaydetAsync(id, sonuc.Value.KayitSurumu, cevaplar, null, DateTime.Today);
        Assert.True(kaydet.IsSuccess, kaydet.IsFailure ? kaydet.Error.Message : "");
        await using var kayitDb = factory.CreateDbContext();
        var kayit = await kayitDb.TasinmazKontrol_Table.SingleAsync(k => k.Id == id);
        var kayitliCevaplar = KontrolCevaplari.FromJson(kayit.CevaplarJson);
        Assert.Equal("Ayşe Yılmaz", kayitliCevaplar.Al("kira_kiraci_adi"));
        Assert.Equal("12345.67", kayitliCevaplar.Al("kira_bedel"));
        Assert.Equal("Kayıtlı kişi", Assert.Single(kayitliCevaplar.GrupSatirlari("irtibat_kisiler"))["irtibat_ad"]);
    }

    [Fact]
    public async Task KiraBilgileri_SozlesmeYokkenBosKalir_TamamlanmisRaporuDegistirmez()
    {
        await using var factory = await Database.AcAsync();
        var servis = Servis(factory);
        var bos = await servis.GetByIdAsync(1);
        Assert.True(bos.IsSuccess);
        Assert.Null(KontrolCevaplari.FromJson(bos.Value.CevaplarJson).Al("kira_kiraci_adi"));
        await KiraKayitlariniEkleAsync(factory);
        await using (var db = factory.CreateDbContext())
        {
            var kontrol = await db.TasinmazKontrol_Table.SingleAsync();
            kontrol.Durum = KontrolDurumu.Tamamlandi;
            kontrol.CevaplarJson = "{}";
            await db.SaveChangesAsync();
        }
        Assert.Equal("{}", (await servis.GetByIdAsync(1)).Value.CevaplarJson);
    }

    private static async Task KiraKayitlariniEkleAsync(Database factory)
    {
        await using var db = factory.CreateDbContext();
        db.Kiraci_Table.Add(new() { Id = 1, Adi = "Ayşe", Soyadi = "Yılmaz" });
        db.KiraSozlesme_Table.AddRange(
            new KiraSozlesme { Id = 1, KiraciId = 1, Aktif = true, SozBasTar = DateTime.Today.AddYears(-2), OdemeSekli = "Eski" },
            new KiraSozlesme { Id = 2, KiraciId = 1, Aktif = true, KiraBedeli = 12345.67m, SozBasTar = DateTime.Today.AddMonths(-1), IlkSozlesmeTar = DateTime.Today.AddYears(-3), SozBitTar = DateTime.Today.AddYears(1), OdemeSekli = "Aylık" },
            new KiraSozlesme { Id = 3, KiraciId = 1, Aktif = true, SozBasTar = DateTime.Today.AddMonths(1), OdemeSekli = "Gelecek" },
            new KiraSozlesme { Id = 4, KiraciId = 1, Aktif = false, SozBasTar = DateTime.Today, OdemeSekli = "Pasif" });
        for (int i = 1; i <= 4; i++) db.SozlesmeTasinmaz_Table.Add(new() { SozlesmeId = i, TasinmazId = 1 });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("TM")]
    [InlineData("ÇM")]
    public async Task ListeVePlan_BolgeKisaAdiMulkiyetVeBagisciyiGetirir(string mulkiyet)
    {
        await using var factory = await Database.AcAsync();
        await using (var db = factory.CreateDbContext())
        {
            db.Bolge_Table.Add(new() { Id = 1, Adi = "Merkez Bölge", KisaAdi = "MRK" });
            db.Il_Table.Add(new() { Id = 1, IlAdi = "Ankara", BolgeId = 1 });
            var tasinmaz = await db.Tasinmaz_Table.SingleAsync();
            tasinmaz.IlId = 1; tasinmaz.EnvanterdeMi = 1;
            tasinmaz.MulkiyetSekli = mulkiyet; tasinmaz.Bagisci = "Ayşe Yılmaz";
            var kontrol = await db.TasinmazKontrol_Table.SingleAsync();
            kontrol.BolgeId = 1; kontrol.BolgeAdi = "Merkez Bölge";
            await db.SaveChangesAsync();
        }
        var servis = Servis(factory, new HaritaYetkisi(true, [1]));
        var planSonucu = await servis.GetPlanListesiAsync();
        Assert.True(planSonucu.IsSuccess, planSonucu.IsFailure ? planSonucu.Error.Message : "");
        var plan = Assert.Single(planSonucu.Value);
        Assert.Equal("MRK", plan.BolgeKisaAdi);
        Assert.Equal("Merkez Bölge", plan.BolgeAdi);
        Assert.Equal(mulkiyet, plan.MulkiyetSekli);
        Assert.Equal("Ayşe Yılmaz", plan.Bagisci);
        var listeSonucu = await servis.GetListeAsync();
        Assert.True(listeSonucu.IsSuccess, listeSonucu.IsFailure ? listeSonucu.Error.Message : "");
        var kayit = Assert.Single(listeSonucu.Value);
        Assert.Equal("MRK", kayit.BolgeKisaAdi);
        Assert.Equal("Merkez Bölge", kayit.BolgeAdi);
        Assert.Equal(mulkiyet, kayit.MulkiyetSekli);
        Assert.Equal("Ayşe Yılmaz", kayit.Bagisci);
    }

    [Fact]
    public async Task Harita_YetkiliTasinmazlarinSonGecerliKoordinatiniVeParselSiniriniGetirir()
    {
        const string geometri = """{"type":"Polygon","coordinates":[[[32,39],[33,39],[33,40],[32,39]]]}""";
        await using var factory = await Database.AcAsync();
        await using (var db = factory.CreateDbContext())
        {
            db.Bolge_Table.AddRange(new Bolge { Id = 1, Adi = "Yetkili", KisaAdi = "YT" }, new Bolge { Id = 2, Adi = "Diğer", KisaAdi = "DG" });
            db.Il_Table.AddRange(new Il { Id = 1, BolgeId = 1, IlAdi = "Ankara" }, new Il { Id = 2, BolgeId = 2, IlAdi = "İzmir" });
            var t = await db.Tasinmaz_Table.SingleAsync();
            t.IlId = 1; t.EmlakSicilNo = "S-1"; t.Adres = "Test adresi"; t.Cinsi = "Mesken"; t.Ili = "Ankara"; t.Ilcesi = "Çankaya";
            t.ParselGeometrisiGeoJson = geometri;
            t.EnvanterdeMi = 1;
            t.KiraDurumu = "Kirada";
            db.Tasinmaz_Table.AddRange(
                new Tasinmaz { Id = 2, IlId = 1, EnvanterdeMi = 1 },
                new Tasinmaz { Id = 3, IlId = 2, EnvanterdeMi = 1, ParselGeometrisiGeoJson = geometri },
                new Tasinmaz { Id = 4, IlId = 1, EnvanterdeMi = 1 },
                new Tasinmaz { Id = 5, IlId = 1, EnvanterdeMi = 1, KiraDurumu = "Kirada Değil - Yeniden İnşa", ParselGeometrisiGeoJson = geometri },
                new Tasinmaz { Id = 6, IlId = 1, EnvanterdeMi = 0, ParselGeometrisiGeoJson = geometri },
                new Tasinmaz { Id = 7, IlId = 1, ParselGeometrisiGeoJson = geometri },
                new Tasinmaz { Id = 8, IlId = 1 },
                new Tasinmaz { Id = 9, IlId = 2 });
            var ilk = await db.TasinmazKontrol_Table.SingleAsync();
            ilk.KontrolTarihi = new(2020, 1, 1); ilk.CevaplarJson = KoordinatJson("38, 31");
            db.TasinmazKontrol_Table.AddRange(
                Rapor(2, 1, "39, 32", KontrolDurumu.Tamamlandi),
                Rapor(3, 1, "40, 33"),
                Rapor(4, 1, "91, 34"),
                Rapor(5, 1, "41, 34", KontrolDurumu.IptalEdildi),
                Rapor(6, 1, "42, 35", KontrolDurumu.RevizeEdildi),
                Rapor(7, 2, "40, 33"),
                Rapor(8, 3, "38, 27"),
                Rapor(9, 4, "koordinat yok"),
                Rapor(11, 6, "39, 32"),
                Rapor(12, 7, "39, 32"));
            var bozuk = Rapor(10, 1, ""); bozuk.CevaplarJson = "bozuk JSON";
            db.TasinmazKontrol_Table.Add(bozuk);
            await db.SaveChangesAsync();
        }
        var servis = Servis(factory, new HaritaYetkisi(true, [1]));
        var sonuc = await servis.GetHaritaNoktalariAsync();
        Assert.True(sonuc.IsSuccess, sonuc.IsFailure ? sonuc.Error.Message : "");
        Assert.Equal(new[] { 1, 2, 5 }, sonuc.Value.Select(n => n.TasinmazId).OrderBy(id => id));
        var nokta = Assert.Single(sonuc.Value, n => n.TasinmazId == 1);
        Assert.Equal(3, nokta.KontrolId);
        Assert.Equal(40m, nokta.Enlem); Assert.Equal(33m, nokta.Boylam);
        Assert.Equal("S-1", nokta.EmlakSicilNo); Assert.Equal("Test adresi", nokta.Adres);
        Assert.Equal("Mesken", nokta.Cinsi); Assert.Equal("Ankara", nokta.Ili); Assert.Equal("Çankaya", nokta.Ilcesi);
        Assert.True(nokta.Taslak);
        Assert.Equal("Kirada", nokta.KiraDurumu);
        Assert.Equal(geometri, nokta.ParselGeometrisiGeoJson);
        var sadeceParsel = Assert.Single(sonuc.Value, n => n.TasinmazId == 5);
        Assert.Equal("Kirada Değil - Yeniden İnşa", sadeceParsel.KiraDurumu);
        Assert.Equal(geometri, sadeceParsel.ParselGeometrisiGeoJson);
        Assert.Null(sadeceParsel.KontrolId);
        Assert.Null(sadeceParsel.Enlem);
        Assert.Null(sadeceParsel.Boylam);
        var belirsizler = await servis.GetEnvanterDurumuBelirsizTasinmazlarAsync();
        Assert.True(belirsizler.IsSuccess);
        Assert.Equal(new[] { 7, 8 }, belirsizler.Value.Select(t => t.Id));
        Assert.True((await Servis(factory, new HaritaYetkisi(false, [1])).GetEnvanterDurumuBelirsizTasinmazlarAsync()).IsFailure);
        Assert.Empty((await Servis(factory, new HaritaYetkisi(true, [])).GetHaritaNoktalariAsync()).Value);
        Assert.True((await Servis(factory, new HaritaYetkisi(false, [1, 2])).GetHaritaNoktalariAsync()).IsFailure);
    }

    [Fact]
    public async Task ParselSiniri_YetkiyiBolgeyiVeOnizlenenEskiSiniriKayittaKontrolEder()
    {
        await using var factory = await Database.AcAsync();
        await using (var db = factory.CreateDbContext())
        {
            db.Bolge_Table.Add(new Bolge { Id = 1, Adi = "Bölge", KisaAdi = "B" });
            db.Il_Table.Add(new Il { Id = 1, BolgeId = 1, IlAdi = "Ankara" });
            var t = await db.Tasinmaz_Table.SingleAsync();
            t.IlId = 1;
            t.Adres = "Kayıtlı adres";
            await db.SaveChangesAsync();
        }
        async Task<ParselSiniri> KmlOku(string koordinatlar)
        {
            var kml = $"""<kml xmlns="http://www.opengis.net/kml/2.2"><Polygon><outerBoundaryIs><LinearRing><coordinates>{koordinatlar}</coordinates></LinearRing></outerBoundaryIs></Polygon></kml>""";
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(kml));
            return await ParselSiniri.KmlOkuAsync(stream);
        }
        var ilk = await KmlOku("32,39 33,39 33,40");
        var ikinci = await KmlOku("32,39 34,39 34,40");
        foreach (var izin in new IServiceAuthorizationContext?[] { null, new HaritaYetkisi(true, [1], Operation.View), new HaritaYetkisi(true, [2]) })
        {
            var servis = Servis(factory, izin);
            Assert.True((await servis.GetDuzenlenecekParselAsync(1)).IsFailure);
            Assert.True((await servis.ParselSiniriniGuncelleAsync(1, null, ilk)).IsFailure);
        }
        var yonetici = Servis(factory, new HaritaYetkisi(true, [1], Operation.Manage));
        Assert.Null((await yonetici.GetDuzenlenecekParselAsync(1)).Value);
        Assert.True((await yonetici.ParselSiniriniGuncelleAsync(1, null, ilk)).IsSuccess);
        Assert.True((await yonetici.ParselSiniriniGuncelleAsync(1, null, ikinci)).IsFailure);
        Assert.Equal(ilk.GeoJson, (await yonetici.GetDuzenlenecekParselAsync(1)).Value);
        Assert.True((await yonetici.ParselSiniriniGuncelleAsync(1, ilk.GeoJson, ikinci)).IsSuccess);
        await using var sonuc = factory.CreateDbContext();
        var kayit = await sonuc.Tasinmaz_Table.SingleAsync();
        Assert.Equal(ikinci.GeoJson, kayit.ParselGeometrisiGeoJson);
        Assert.Equal("Kayıtlı adres", kayit.Adres);
    }

    [Fact]
    public async Task TasinmazListesiVeDetayi_TbysViewVeIlBolgeYetkisiniBirlikteUygular()
    {
        await using var factory = await Database.AcAsync();
        await using (var db = factory.CreateDbContext())
        {
            db.Bolge_Table.AddRange(new Bolge { Id = 1, Adi = "Batı", KisaAdi = "B" }, new Bolge { Id = 2, Adi = "Doğu", KisaAdi = "D" });
            db.Il_Table.AddRange(new Il { Id = 10, BolgeId = 1, IlAdi = "Ankara" }, new Il { Id = 20, BolgeId = 2, IlAdi = "Van" });
            var ilk = await db.Tasinmaz_Table.SingleAsync();
            ilk.IlId = 10;
            ilk.EnvanterdeMi = 1;
            ilk.Bagisci = "Eski ad";
            ilk.SorumluBolge = "Kayıtlı bölge";
            ilk.KullanimSekli = "Konut";
            ilk.EmlakBeyanDegeri = 125000.75m;
            ilk.TahminiRayicDegeri = 250000m;
            ilk.YaklasikPiyasaDegeri = 325000m;
            db.TasinmazBagisci_Table.Add(new() { Id = 10, Adi = "Gizli", Soyadi = "Bağışçı", Gizli = true });
            db.TasinmazBagis_Table.AddRange(
                new Bagis { Id = 1, TasinmazId = 1, BagisTarihi = new(2020, 5, 3) },
                new Bagis { Id = 2, TasinmazId = 1, BagisciId = 10, BagisTarihi = new(2022, 4, 9), BagisYili = 2022 });
            db.Tasinmaz_Table.AddRange(
                new Tasinmaz { Id = 2, IlId = 20, EnvanterdeMi = 1, SorumluBolge = "Batı" },
                new Tasinmaz { Id = 3, IlId = 10, EnvanterdeMi = 0 },
                new Tasinmaz { Id = 4, Ili = "Ankara", EnvanterdeMi = 1 });
            db.KiraSozlesme_Table.Add(new() { Id = 1 });
            db.SozlesmeTasinmaz_Table.AddRange(
                new SozlesmeTasinmaz { Id = 1, SozlesmeId = 1, TasinmazId = 1 },
                new SozlesmeTasinmaz { Id = 2, SozlesmeId = 1, TasinmazId = 2 });
            await db.SaveChangesAsync();
        }
        TbysSearchService Servis(bool izin, params int[] bolgeler) =>
            new(factory, new NullLogService(), new HaritaYetkisi(izin, bolgeler, Operation.View));

        var bati = Servis(true, 1);
        var liste = await bati.GetTasinmazListesiAsync();
        Assert.True(liste.IsSuccess, liste.IsFailure ? liste.Error.Message : "");
        var satir = Assert.Single(liste.Value);
        Assert.Equal(1, satir.Id);
        Assert.Equal("Kayıtlı bölge", satir.SorumluBolge);
        Assert.Equal("Konut", satir.KullanimSekli);
        Assert.Equal(125000.75m, satir.EmlakBeyanDegeri);
        Assert.Equal(250000m, satir.TahminiRayicDegeri);
        Assert.Equal(325000m, satir.YaklasikPiyasaDegeri);
        Assert.Equal("***", satir.Bagisci);
        Assert.Equal("2022", satir.BagisYili);
        Assert.Equal(new DateTime(2022, 4, 9), satir.BagisTarihi);
        var detay = await bati.GetTasinmazDetayAsync(1);
        Assert.True(detay.IsSuccess, detay.IsFailure ? detay.Error.Message : "");
        Assert.Equal(1, detay.Value.Tasinmaz.Id);
        Assert.Equal(1, Assert.Single(Assert.Single(detay.Value.Sozlesmeler).Tasinmazlar).Id);
        Assert.True((await bati.GetTasinmazDetayAsync(2)).IsFailure);
        Assert.True((await bati.GetTasinmazDetayAsync(4)).IsFailure);
        Assert.Equal(2, (await Servis(true, 1, 2).GetTasinmazListesiAsync()).Value.Count);
        Assert.Empty((await Servis(true).GetTasinmazListesiAsync()).Value);
        Assert.True((await Servis(false, 1).GetTasinmazListesiAsync()).IsFailure);
        Assert.True((await Servis(false, 1).GetTasinmazDetayAsync(1)).IsFailure);
    }

    private static string KoordinatJson(string deger)
    {
        var cevaplar = new KontrolCevaplari(); cevaplar.Koy("konum_koordinat", deger); return cevaplar.ToJson();
    }
    private static TasinmazKontrol Rapor(int id, int tasinmazId, string koordinat, KontrolDurumu durum = KontrolDurumu.Taslak)
        => new() { Id = id, TasinmazId = tasinmazId, KontrolTarihi = new(2026, 1, 1), Durum = durum, CevaplarJson = KoordinatJson(koordinat) };
    private sealed class HaritaYetkisi(bool izin, IReadOnlyList<int> bolgeler, Operation? islem = null) : IServiceAuthorizationContext
    {
        public Task<bool> HasPermissionAsync(ModuleName module, Operation operation, CancellationToken cancellationToken = default) =>
            Task.FromResult(izin && module == ModuleName.TBYS && (islem is null || islem == operation));
        public Task<string?> GetUserNameAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>("Test");
        public Task<IReadOnlyList<int>> GetAuthorizedRegionIdsAsync(CancellationToken cancellationToken = default) => Task.FromResult(bolgeler);
    }

    [Theory]
    [InlineData("1Yil", 1)]
    [InlineData("3Yil", 3)]
    [InlineData("5Yil", 5)]
    [InlineData("10Yil", 10)]
    public async Task Tamamla_RapordakiSikliktanPlaniVeTarihiOlusturur(string kod, int yil)
    {
        await using var factory = await Database.AcAsync();
        var servis = Servis(factory);
        var istek = Istek(kod);
        var sonuc = await servis.TamamlaAsync(istek);
        Assert.True(sonuc.IsSuccess, sonuc.IsFailure ? sonuc.Error.Message : "");
        await using var db = factory.CreateDbContext();
        var plan = await db.TasinmazKontrolPlani_Table.SingleAsync();
        var kontrol = await db.TasinmazKontrol_Table.SingleAsync();
        Assert.Equal(yil, plan.PeriyotSure);
        Assert.Equal(PeriyotBirimi.Yil, plan.PeriyotBirim);
        Assert.Equal(istek.KontrolTarihi.AddYears(yil), plan.SonrakiKontrolTarihi);
        Assert.Equal(plan.SonrakiKontrolTarihi, kontrol.HesaplananSonrakiTarih);
        Assert.Equal(kontrol.Id, plan.KaynakKontrolId);
        Assert.True(kontrol.PlanGuncellendi);
    }

    [Fact]
    public async Task Tamamla_SiklikDegisimindeGerekceIster_EskiPlaniKorur()
    {
        await using var factory = await Database.AcAsync();
        await using (var db = factory.CreateDbContext())
        {
            db.TasinmazKontrolPlani_Table.Add(new() { TasinmazId = 1, PeriyotSure = 1, PeriyotBirim = PeriyotBirimi.Yil });
            await db.SaveChangesAsync();
        }
        var servis = Servis(factory);
        var istek = Istek("3Yil");
        var sonuc = await servis.TamamlaAsync(istek);
        Assert.True(sonuc.IsFailure);
        Assert.Contains("gerekçe", sonuc.Error.Message);
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(1, (await db.TasinmazKontrolPlani_Table.SingleAsync()).PeriyotSure);
            Assert.Equal(KontrolDurumu.Taslak, (await db.TasinmazKontrol_Table.SingleAsync()).Durum);
        }
        istek.PeriyotDegisiklikGerekcesi = "Taşınmazın mevcut durumu uygundur.";
        Assert.True((await servis.TamamlaAsync(istek)).IsSuccess);
    }

    private static TasinmazKontrolService Servis(Database factory, IServiceAuthorizationContext? auth = null) => new(factory, new DbContextScopeFactory(factory),
        new DosyaSistemiKontrolEkDeposu(new ConfigurationBuilder().Build()), new NullLogService(), auth);

    private static KontrolTamamlaIstegi Istek(string kod)
    {
        var cevaplar = new KontrolCevaplari();
        cevaplar.Koy("siklik_oneri", kod);
        cevaplar.Koy("kanaat_ozet", "Taşınmaz iyi durumdadır.");
        cevaplar.Koy("kanaat_oneri", "Mevcut kullanım sürdürülebilir.");
        return new() { KontrolId = 1, KontrolTarihi = new DateTime(2020, 11, 17), ImzalayanMakam = "Test", Cevaplar = cevaplar };
    }

    private sealed class Database(string cs, SqliteConnection anchor) : IDbContextFactory<ApplicationDbContext>, IAsyncDisposable
    {
        public ApplicationDbContext CreateDbContext() => new Context(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(cs).Options);
        public static async Task<Database> AcAsync()
        {
            var cs = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var anchor = new SqliteConnection(cs);
            await anchor.OpenAsync();
            var factory = new Database(cs, anchor);
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.Tasinmaz_Table.Add(new() { Id = 1 });
            db.TasinmazKontrol_Table.Add(new() { Id = 1, TasinmazId = 1 });
            await db.SaveChangesAsync();
            return factory;
        }
        public ValueTask DisposeAsync() => anchor.DisposeAsync();
    }

    private sealed class Context(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var types = new[] { typeof(Tasinmaz), typeof(TasinmazKontrol), typeof(TasinmazKontrolPlani), typeof(TasinmazKontrolEk), typeof(Il), typeof(Bolge), typeof(KiraSozlesme), typeof(Kiraci), typeof(SozlesmeTasinmaz), typeof(OdemePlani), typeof(Bagis), typeof(TasinmazBagisci) };
            foreach (var type in builder.Model.GetEntityTypes().Select(x => x.ClrType).Where(t => !types.Contains(t)).ToArray())
                builder.Ignore(type);
            builder.Entity<KiraSozlesme>().Property(s => s.TeminatAciklama).HasColumnType("TEXT");
        }
    }
}
