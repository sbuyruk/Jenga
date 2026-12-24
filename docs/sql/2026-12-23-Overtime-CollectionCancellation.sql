-- Mevcut fazla mesai kurulumu için, uygulama güncellenmeden önce hedef Jenga veritabanında çalıştırılır.
-- PortalApps geçişinden sonra 2026-12-23-EmailQueue.sql ile ortak kuyruğu doğrulayın.
-- Önceki dönemler için doğrulanmış alıcı kaydı yoktur. Bu dönemler iptal edilirse e-posta gönderilmez.
SET XACT_ABORT ON;
IF OBJECT_ID(N'dbo.OvertimePeriod_Table', N'U') IS NULL
    THROW 50001, N'Fazla mesai dönem tablosu bulunamadı. Hedef veritabanını kontrol edin.', 1;

BEGIN TRANSACTION;
ALTER TABLE dbo.OvertimePeriod_Table DROP CONSTRAINT IF EXISTS CK_OvertimePeriod_Status;
ALTER TABLE dbo.OvertimePeriod_Table WITH CHECK ADD CONSTRAINT CK_OvertimePeriod_Status CHECK (Status BETWEEN 0 AND 3);

COMMIT TRANSACTION;
