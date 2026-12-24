-- Mevcut JENGA kurulumu. Menü bağlantısını ekler, modül yetkilerini değiştirmez.
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @ParentId int, @MenuId int, @RoleId int;
SELECT TOP (1) @ParentId = ParentId FROM dbo.Auth_MenuItem_Table
WHERE Url IN (N'/admin/online', N'/admin/navigation-summary', N'/admin/switch-user')
  AND ParentId IS NOT NULL ORDER BY Id;
IF @ParentId IS NULL
    SELECT TOP (1) @ParentId = Id FROM dbo.Auth_MenuItem_Table WHERE Title = N'Yetkilendirme' ORDER BY Id;
IF @ParentId IS NULL
    THROW 50001, N'Yetkilendirme menüsü bulunamadı. Hedef veritabanını kontrol edin.', 1;

SELECT TOP (1) @MenuId = Id FROM dbo.Auth_MenuItem_Table WITH (UPDLOCK,HOLDLOCK)
WHERE Url = N'/admin/email-queue' ORDER BY Id;
IF @MenuId IS NULL
BEGIN
    INSERT dbo.Auth_MenuItem_Table(Title, ParentId, Url, DisplayOrder, IsVisible, Aciklama)
    VALUES(N'E-posta Kuyruğu', @ParentId, N'/admin/email-queue', 9, 1, N'E-posta gönderimlerini izle ve başarısız gönderimleri tekrarla');
    SET @MenuId = SCOPE_IDENTITY();
END;

SELECT TOP (1) @RoleId = Id FROM dbo.Auth_Role_Table WHERE Name = N'Sistem Yöneticisi' ORDER BY Id;
IF @RoleId IS NULL
    PRINT N'Sistem Yöneticisi rolü bulunamadı. Menü erişimini Rol Yönetimi ekranından tanımlayın.';
ELSE IF NOT EXISTS (SELECT 1 FROM dbo.Auth_RoleMenu_Table WHERE RoleId = @RoleId AND MenuId = @MenuId)
    INSERT dbo.Auth_RoleMenu_Table(RoleId, MenuId, Aciklama)
    VALUES(@RoleId, @MenuId, N'Sistem Yöneticisi -> E-posta Kuyruğu');

COMMIT TRANSACTION;
