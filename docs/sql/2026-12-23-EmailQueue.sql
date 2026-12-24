-- Salt okunur. PortalApps geçişinden sonra JENGA DefaultConnection veritabanında çalıştırın.
-- Verileri ve şemayı değiştirmez. Beklenen sonuç sıfır uyumsuzluk ve son satırda başarıdır.
SET NOCOUNT ON;
SELECT DB_NAME() AS Veritabani;

DECLARE @Outbox int = OBJECT_ID(N'dbo.PortalToplantiOutbox_Table', N'U');
DECLARE @Delivery int = OBJECT_ID(N'dbo.PortalToplantiDelivery_Table', N'U');
IF @Outbox IS NULL OR @Delivery IS NULL
    THROW 50001, N'PortalApps ortak tabloları bulunamadı. Veritabanını ve PortalApps geçişini kontrol edin.', 1;

-- Uzunluk karakter cinsindendir. -1 sınırsız metni belirtir.
SELECT OBJECT_NAME(v.Tablo) AS Tablo, v.Alan, v.Tip, v.Uzunluk, v.BosOlabilir
FROM (VALUES
    (@Outbox,'Id','int',NULL,0),
    (@Outbox,'MeetingId','int',NULL,1),
    (@Outbox,'Payload','nvarchar',-1,0),
    (@Outbox,'DeliveryPlan','nvarchar',-1,1),
    (@Outbox,'CreatedUtc','datetime2',NULL,0),
    (@Outbox,'NextAttemptUtc','datetime2',NULL,0),
    (@Outbox,'Status','varchar',16,0),
    (@Outbox,'AttemptCount','int',NULL,0),
    (@Outbox,'LeaseId','uniqueidentifier',NULL,1),
    (@Outbox,'LeaseUntilUtc','datetime2',NULL,1),
    (@Outbox,'SentUtc','datetime2',NULL,1),
    (@Outbox,'LastError','nvarchar',2000,1),
    (@Outbox,'UserLogin','nvarchar',256,0),
    (@Outbox,'WebPart','nvarchar',256,0),
    (@Outbox,'PagePath','nvarchar',1024,0),
    (@Outbox,'OperationId','uniqueidentifier',NULL,0),
    (@Outbox,'SourceApp','varchar',32,0),
    (@Outbox,'MessageKind','varchar',32,0),
    (@Outbox,'Topic','nvarchar',80,1),
    (@Outbox,'BatchId','int',NULL,1),
    (@Outbox,'Recipient','nvarchar',320,1),
    (@Outbox,'RecipientName','nvarchar',512,1),
    (@Outbox,'Subject','nvarchar',500,1),
    (@Outbox,'UpdatedUtc','datetime2',NULL,0),
    (@Outbox,'StopRequested','bit',NULL,0),
    (@Outbox,'DependsOnOutboxId','int',NULL,1),
    (@Delivery,'OutboxId','int',NULL,0),
    (@Delivery,'Recipient','nvarchar',320,0),
    (@Delivery,'SentUtc','datetime2',NULL,0)
) AS v(Tablo,Alan,Tip,Uzunluk,BosOlabilir)
LEFT JOIN sys.columns c ON c.object_id = v.Tablo AND c.name = v.Alan
WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id) <> v.Tip OR c.is_nullable <> v.BosOlabilir
    OR (v.Tip = 'datetime2' AND c.scale <> 3)
    OR (v.Uzunluk IS NOT NULL AND c.max_length <> CASE WHEN v.Tip='nvarchar' AND v.Uzunluk>0 THEN 2*v.Uzunluk ELSE v.Uzunluk END)
    OR (v.Alan = 'Recipient' AND c.collation_name <> 'Latin1_General_100_CI_AS');
IF @@ROWCOUNT > 0
    THROW 50002, N'PortalApps ortak posta şeması uyumsuz. Bu sürümü henüz yayımlamayın.', 1;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @Outbox AND name = 'UX_PortalToplantiOutbox_HtmlEmail'
    AND is_unique = 1 AND has_filter = 1 AND is_disabled = 0)
    THROW 50003, N'Ortak kuyruk mükerrer alıcı denetimi eksik.', 1;
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = @Outbox AND is_disabled = 0
    AND definition LIKE '%Waiting%' AND definition LIKE '%Cancelled%' AND definition LIKE '%Processing%')
    THROW 50004, N'Ortak kuyruk durum kısıtı uyumsuz.', 1;
SELECT N'Ortak kuyruk şema kontrolü başarılı. SharePoint job sürümünü ayrıca doğrulayın.' AS Sonuc;
