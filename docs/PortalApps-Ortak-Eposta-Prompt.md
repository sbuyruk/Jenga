PortalApps projesinde mevcut toplantı e-posta kuyruğunu JENGA ile ortak kullanılacak şekilde genelleştir. Çalışmayı yalnızca PortalApps deposunda yap. AGENTS.md kurallarına uy. JENGA kodunu değiştirme. Gerçek e-posta gönderme, canlı veritabanında işlem yapma, yayımlama, commit veya push yapma. Kaynak değişikliklerini, tekrar çalıştırılabilir SQL geçişini, kontrolleri ve test sunucusu için doğrulama adımlarını hazırla.

## Amaç ve mevcut kod

Yeni bir kuyruk, teslim tablosu veya ikinci job oluşturma. Mevcut dbo.PortalToplantiOutbox_Table ve dbo.PortalToplantiDelivery_Table tabloları ile portalapps-toplanti-bildirim SharePoint Timer Job'ını kullan. JENGA artık SMTP'ye bağlanmayacak, aynı veritabanına alıcı başına bir hazır HTML e-postası yazacak. Gönderimi yalnızca mevcut SharePoint görevi yapacak. JENGA kendi kayıtlarının durumlarını, son hatasını ve teslim kayıtlarını okuyacak, iptal ve manuel tekrar işlemlerini yapacak.

Önce şu dosyaları ve ilgili çağrı noktalarını incele.

- Database/Migrations/20261026_PortalToplantiOutbox.sql ve Database/Diagnostics/PortalToplantiOutboxKontrol.sql
- DAO/Repositories/Portal/PortalToplantiOutboxRepository.cs
- Model/Services/Portal/PortalToplantiOutboxDispatcher.cs, PortalToplantiNotificationService.cs ve PortalToplantiWriteService.cs
- Portal_WebParts/Jobs/ToplantiBildirimJob.cs ve Portal_WebParts/Features/ToplantiBildirim/ToplantiBildirimEventReceiver.cs

Aşağıdaki sözleşme JENGA tarafında uygulanmıştır. Varsa komşu Jenga deposundaki docs/sql/2026-12-23-EmailQueue.sql, Jenga.Models/Common/QueuedEmail.cs, Jenga.DataAccess/Services/Common/EmailQueue.cs ve EmailQueueAdminService.cs dosyalarını salt okunur karşılaştır. Komşu depoya erişim yoksa bu metin yeterlidir. Uyuşmazlık varsa sözleşmeyi sessizce değiştirme, açıkça bildir.

## Veritabanı sözleşmesi

Mevcut geçişi ve verileri koru. Yeni, sürümlü ve idempotent bir geçiş betiği hazırla. Hata halinde işlemi geri al. Mevcut kolonların tiplerini ve isimlerini koru. MeetingId int NULL olacak. Mevcut kayıtlar Meeting türünde ve PortalApps kaynaklı kalacak. Eski uygulamanın INSERT cümleleri çalışmaya devam etmeli. Yeni kayıtlar için varsayılanları da tanımla. Eski kayıtların durumlarını, tarihlerini, teslimlerini, XML Payload ve DeliveryPlan içeriklerini değiştirme, yeniden gönderme.

dbo.PortalToplantiOutbox_Table üzerinde eklenecek kolonlar tam olarak şunlar.

- SourceApp varchar(32) NOT NULL DEFAULT 'PortalApps'
- MessageKind varchar(32) NOT NULL DEFAULT 'Meeting'
- Topic nvarchar(80) NULL
- BatchId int NULL
- Recipient nvarchar(320) COLLATE Latin1_General_100_CI_AS NULL
- RecipientName nvarchar(512) NULL
- Subject nvarchar(500) NULL
- UpdatedUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(). Mevcut kayıtlar için SentUtc veya CreatedUtc ile doldur.
- StopRequested bit NOT NULL DEFAULT 0
- DependsOnOutboxId int NULL. Aynı tabloya bağlı isteğe bağlı üst kayıt. Uygun indeks ekle, zincirleme silme kullanma.

CK_PortalToplantiOutbox_Status kısıtını tek bir kısıt olarak Pending, Processing, Sent, Failed, Cancelled, Waiting durumlarına genişlet. AttemptCount >= 0 kuralını koru. UX_PortalToplantiOutbox_HtmlEmail adında benzersiz filtreli indeks ekle. Anahtar sırası (SourceApp, MessageKind, Topic, BatchId, Recipient), filtre BatchId IS NOT NULL AND MessageKind = 'HtmlEmail'. BatchId boşsa aynı adrese bağımsız bildirim gidebilir. Geçiş, eksik veya uyumsuz bir ön koşul bulursa verileri silmeden açıklayıcı hata vermeli. SQL Server'da aynı batch içinde yeni kolonlara referansların derleme zamanına dikkat et. dbo.PortalToplantiDelivery_Table mevcut (OutboxId, Recipient) anahtarı ve SentUtc ile aynen kalacak.

## İki ayrı mesaj türü

1. Meeting türünde mevcut XML serileştirmesini, toplantı değişikliklerini, dondurulmuş alıcı planını, toplantı bazlı sıralamayı, takvim eklerini, göndereni ve başarılı alıcılara tekrar göndermeme davranışını koru. Sıra engelini yalnızca aynı MeetingId değerine sahip Meeting satırlarına uygula.
2. SourceApp='JENGA', MessageKind='HtmlEmail' kayıtlarında MeetingId ve DeliveryPlan NULL, Payload doğrudan HTML, Subject konu, Recipient tek adres, RecipientName isteğe bağlı ilk hitap bilgisidir. HTML'yi toplantı XML'i gibi ayrıştırma, ikinci kez HTML kodlama, alıcıları tekrar hesaplama, davetiye veya imza ekleme. Türkçe UTF-8 gönder. Mevcut ortak SMTP parametresi ve yedek sunucu davranışını kullan. Göndereni JENGA için güvenilir sunucu ayarından seç, varsayılan ikys@tskgv.org.tr. Toplantı göndericisini değiştirme. Tek bir geçerli alıcı ve güvenli konu doğrulaması yap, CR/LF ve fazladan alıcı kabul etme. Bilinmeyen kaynak/türleri gönderme.
3. JENGA mevcut UserLogin, WebPart, PagePath, OperationId, CreatedUtc, NextAttemptUtc, Status, AttemptCount kolonlarına da değer yazar. WebPart bildirim türünü taşır. Topic örnekleri Overtime.Collection, Overtime.Cancellation, Overtime.Entry, Leave.Office, Task.Approved ve General. Job iş kurallarını Topic üzerinden yeniden üretmesin. Topic ve BatchId aynı kaydın birden fazla kez üretilmesini önleyen gruplama bilgisidir.

## İşleme, hata ve iptal kuralları

- Mevcut job kimliğini, bir dakikalık periyodu ve tur başına en fazla 20 kayıt sınırını koru. İşleri adil sırada al. Her satırı atomik sahiplen. Bekleyen zamanında Pending veya süresi geçmiş Processing satırlarını işle. Waiting, Sent, Failed, Cancelled kayıtlarını doğrudan gönderme. Beş dakikalık LeaseId ve LeaseUntilUtc denetimini, güvenli sahiplik yenilemeyi ve çoklu worker korumasını koru. SMTP çağrısını SQL işlemi içinde bekletme.
- Hazır HTML satırında gönderimden hemen önce sahipliği ve StopRequested değerini tekrar kontrol et. Aynı OutboxId ve Recipient için teslim kaydı varsa tekrar SMTP çağırma, Sent ile uzlaştır. SMTP kabulünde aynı kısa SQL işlemi içinde teslim kaydını bir kez oluştur, SentUtc ve UpdatedUtc yaz, Status='Sent', LastError=NULL yap ve kilidi bırak. JENGA Sent ve teslim kaydını birlikte bekliyor. HTML Payload alanını yalnızca Sent veya Cancelled olduğunda boş dize yap. Recipient, RecipientName, Subject ve diğer takip bilgilerini koru. Bu temizliği toplantı XML'ine uygulama.
- Her gerçek denemede AttemptCount değerini artır. En fazla sekiz deneme yap. Hatalarda sırasıyla 2, 4, 8, 16, 32, 60, 60 dakika sonra yeniden dene. Sekizinci başarısızlıkta Failed bırak, Payload korunsun. Her geçişte UpdatedUtc güncellensin. İşlem bitince LeaseId ve LeaseUntilUtc temizlensin. Süresi dolan son denemede teslimi kontrol etmeden dokuzuncu gönderimi yapma. SMTP kabulü ile SQL kaydı arasında kesinti durumunda belirsiz teslim riskini belgele.
- LastError içine her başarısız denemede anlaşılır Türkçe açıklama ve varsa SMTP kodu yaz. Alıcı bulunamadı, kutu dolu, gönderim kuralı, SMTP kimlik doğrulama, DNS, TLS, bağlantı ve zaman aşımı durumlarını ayır. Ham istisna metni, posta gövdesi, kimlik bilgileri ve bağlantı dizgeleri kullanıcıya veya ULS kayıtlarına taşınmasın. OperationId ve OutboxId ile izleme sağla. Bir hatalı adres diğer kayıtları engellemesin.
- JENGA iptal sırasında henüz gönderilmemiş Pending veya Failed kayıtlarını Cancelled yapar. Processing satırında sadece durdurma talebini işaretler, aktif sahibi veya kilidi değiştirmez. StopRequested=1 ise yeni SMTP çağrısı başlatma, başarısız veya yarım kalan gönderimi tekrar deneme. Devam eden SMTP çağrısı kabul edildiyse Sent ve teslim kaydı mutlaka yazılmalı. Aksi durumda Cancelled yap. Süresi dolan durdurulmuş Processing satırları da teslim kaydıyla uzlaştırılmalı.
- JENGA henüz sonucu bilinmeyen ilk gönderim için gerektiğinde aynı alıcıya bir Waiting satırı yazar. DependsOnOutboxId ilk kaydın Id değeridir. Eşleşen kaynak, tür, alıcı ve BatchId bilgilerini doğrula. Üst kayıt Sent ve teslim kaydı mevcut olduğunda bu satırı Pending yap, NextAttemptUtc değerini şimdiye getir. Üst kayıt Failed veya Cancelled olduğunda ya da alt kayıt durdurulmuşsa alt kaydı Cancelled yap ve gövdeyi temizle. Bu işlemi üst kaydın son durumuyla aynı transaction içinde yap. Açıkta kalmış Waiting satırlarını sonraki turlarda da uzlaştır. Üst kayıt sonuçlanmadan alt kayıt gönderilemez. Job kendisi ikinci bir iptal e-postası üretmeyecek. JENGA zaten Sent olan çağrılara ait iptal bildirimlerini doğrudan Pending yazar.
- JENGA yönetim ekranı yalnızca kendi Failed kayıtlarını, teslim yoksa ve StopRequested=0 ise aynı Id ile yeniden Pending yapar, denemeyi sıfırlar. Task ve izin bildirimlerinde olduğu gibi bunları da normal sıradan al. Manuel tekrar, teslim kaydını silmemeli.

## Teslim ve geçiş

Mevcut bağlantı adını ve yetki modelini koru. Sadece gerekli veritabanı izinlerini belgele. Eski job yeni HTML satırlarını XML sanabileceği için güvenli yayın sırası ver. Önce eski job durdurulmalı, yedeğin ardından SQL geçişi uygulanmalı, güncel SharePoint paketi yüklenip timer servisinin yeni kodu kullandığı doğrulanmalı, ardından JENGA yayımlanmalı. Geri dönüşte HTML satırları varken eski job'ın bunları almasını engelle. Test sunucusunda toplantı regresyonu, hazır HTML gönderimi, hatalı adres, manuel tekrar, çoklu worker, bekleyen ve devam eden gönderim iptali, idempotent geçiş ve eski kayıtların korunması için gerçek personele gönderim yapmayan bir test planı yaz. Sonuçta değiştirilen dosyaları, uygulanacak SQL sırasını, job'ın görünen adını, kullanıcı tarafından yapılacak derleme/yayın işlemlerini ve doğrulanmamış noktaları belirt.
