# JENGA ve PortalApps ortak e-posta kuyruğu

JENGA fazla mesai, izin ve görev bildirimlerini alıcı başına bir satır olarak `dbo.PortalToplantiOutbox_Table` tablosuna yazar. PortalApps’in `portalapps-toplanti-bildirim` SharePoint Timer Job’ı gönderimi yürütür ve SMTP sunucusunun kabul ettiği adresleri `dbo.PortalToplantiDelivery_Table` tablosuna kaydeder. JENGA’da ayrı bir kuyruk tablosu, zamanlayıcı veya SMTP ayarı yoktur.

## Yayın sırası

1. [PortalApps değişiklikleri için promptu](PortalApps-Ortak-Eposta-Prompt.md) PortalApps projesinde uygulayın. Önce test ortamında JENGA’nın `DefaultConnection` ve PortalApps’in `TSKGV_Connection` bağlantılarının aynı SQL Server veritabanına eriştiğini doğrulayın. JENGA hesabı için kuyrukta SELECT, INSERT ve UPDATE, teslim kayıtlarında SELECT gerekir.
2. Mevcut job’ı durdurun, yedek alın ve PortalApps’in hazırlayacağı SQL geçişini uygulayın. Güncel SharePoint paketini yükleyin. Görevin yeni kodla çalıştığını, toplantı davetlerini koruduğunu ve hazır HTML e-postalarını test alıcısıyla işlediğini doğrulayın. Eski job, hazır HTML içeriğini toplantı XML’i olarak okumaya çalışabilir.
3. JENGA veritabanında [salt okunur şema kontrolünü](sql/2026-12-23-EmailQueue.sql) çalıştırın. Bu dosya tablo oluşturmaz. Herhangi bir uyumsuzluk varsa yayını durdurun. Mevcut fazla mesai kurulumunda [dönem iptali durumunu](sql/2026-12-23-Overtime-CollectionCancellation.sql) ve mevcut yönetim menüsü için [kuyruk bağlantısını](sql/2026-12-23-EmailQueue-Menu.sql) uygulayın.
4. JENGA’yı güncelleyin. Test adresleriyle kuyruğa alma, gönderim, hata, tekrar deneme ve çağrı iptali senaryolarını doğrulayın. Test kuyruğunu gerçek personel adreslerine açık bırakmayın.

Önceki bağımsız JENGA kuyruğu bir ortamda kurulduysa geçişten önce o göndericiyi durdurun. Bekleyen ve teslim edilmiş kayıtları kontrol edin. Bu sürüm eski kayıtları otomatik taşımaz veya silmez. Geri dönüşte HTML kayıtları varken eski SharePoint görevinin bu kayıtları almasına izin vermeyin.

## Takip ve tekrar gönderme

`/admin/email-queue` ekranı **Tümü** seçili olarak açılır. **Kaynak uygulama** bölümünden **JENGA** veya **PortalApps** seçilebilir. Durum sayaçları, arama ve sayfalama seçilen kaynağa göre güncellenir. Görüntüleme için `Admin/View`, JENGA kayıtlarını yeniden kuyruğa almak için `Admin/Manage` gerekir. PortalApps kayıtları yalnızca görüntülenebilir. Zamanlar veritabanında UTC olarak tutulur ve ekranda Türkiye saatiyle gösterilir.

JENGA için `HtmlEmail`, PortalApps için `Meeting`, `HtmlEmail` ve `CalendarEmail` kayıtları desteklenir. Bir toplantıda çok sayıda alıcı olabilir. Liste her toplantı bildirimini bir kuyruk kaydı olarak sayar ve toplantı numarasıyla birlikte teslimi kaydedilen alıcı sayısını gösterir. Başarısız bir toplantı bildiriminde bazı alıcılara teslim gerçekleşmiş olabilir. Toplantı numarasıyla veya teslim kaydındaki alıcı adresiyle arama yapılabilir. E-posta gövdesi, toplantı XML’i ve gönderim planı gösterilmez.

Doğrudan SMTP ile gönderilen iletiler kuyrukta kayıt oluşturmaz. [PortalApps üreticilerini ortak kuyruğa taşıma promptu](PortalApps-SMTP-Ortak-Kuyruk-Prompt.md) uygulandıktan sonra bu modüllerin yeni bildirimleri de PortalApps filtresinde görünür. Geçmiş SMTP gönderimleri geriye dönük eklenmez.

- **Bekleyen** grubunda sıradaki, işlenmekte olan ve ilk gönderimin sonucunu bekleyen iletiler yer alır.
- **Gönderilen** durumu SMTP sunucusunun kabulünü gösterir. Alıcının iletiyi okuduğu anlamına gelmez.
- **Başarısız** kayıtların son hata açıklamasını SharePoint görevi `LastError` alanına yazar. Sekiz deneme sonrasında otomatik tekrar biter. Yetkili kullanıcı uygun kayıtları seçerek aynı satırı yeniden kuyruğa alabilir. Teslimi kaydedilmiş, durdurulmuş, içeriği silinmiş veya dönem durumu değişmiş iletiler tekrar gönderilemez.
- **İptal edilen** kayıtlar tekrar işlenmez. Fazla mesai çağrısı geri çekildiğinde bekleyen gönderimler durur. İptal e-postası seçildiyse ilk çağrının teslim kaydı ve alıcı adresi doğrulanır. Gönderim sürüyorsa ilgili iptal iletisi `Waiting` durumunda bekler. SharePoint görevi ilk iletinin sonucuna göre iptal iletisini sıraya alır veya iptal eder. Teslim kaydı olmayan eski dönemler için alıcı listesi yeniden üretilmez.

## Test e-postası gönderme

1. **Yetkilendirme → E-posta Kuyruğu** ekranında **Test E-postası Gönder** düğmesini seçin. Test gönderimi ve başarısız testleri tekrarlama için **Sistem Yöneticisi** rolü ve `Admin/Manage` yetkisi gerekir.
2. JENGA, oturumdaki personelin geçerli internet e-posta adresini, yoksa intranet adresini getirir. Adres bulunamazsa alan boş açılır. Tek bir adres girin ve önizlemeyi kontrol edin. Kayıtlı adresinizde adınız ve soyadınız, farklı bir adreste genel bir selamlama kullanılır.
3. **Onayla ve kuyruğa al** düğmesine basın. **Vazgeç** seçeneği kayıt oluşturmaz. İleti, diğer bildirimlerle aynı SharePoint görevi tarafından işlenir.
4. Ekran aramayı temizler ve tüm kaynaklarla durumları gösteren ilk sayfaya döner. Test iletisinin kayıt numarası onay mesajında yer alır. Gerekirse bu numarayla arayın. **Yenile** ile durumu ve varsa hata açıklamasını inceleyin. İletinin ulaştığını alıcının posta kutusundan doğrulayın.

## Yeni bildirim ekleme

İşlemle birlikte kaydetmek için aynı `ApplicationDbContext` içinde `EmailQueue.Enqueue` veya `EmailQueue.TryEnqueue` kullanın ve değişiklikleri birlikte kaydedin. Toplu bildirimler için aynı tür, grup ve adres birleşimi benzersizdir. Bağımsız iletilerde `IEmailService.SendAsync` kullanılabilir. Başarılı dönüş, iletinin kuyruğa kaydedildiğini gösterir. Adres ve konuyu doğrulayın, kullanıcıdan gelen içeriği HTML için kodlayın. Gönderim kuralları ve veritabanı alanları [PortalApps sözleşmesinde](PortalApps-Ortak-Eposta-Prompt.md) açıklanmıştır.
