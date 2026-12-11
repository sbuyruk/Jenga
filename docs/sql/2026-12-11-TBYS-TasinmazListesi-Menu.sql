SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @ParentId int, @MenuId int;
SELECT TOP (1) @ParentId = Id FROM dbo.Auth_MenuItem_Table
WHERE ParentId IS NULL AND Title = N'TBYS' ORDER BY Id;
IF @ParentId IS NULL
    SELECT TOP (1) @ParentId = ParentId FROM dbo.Auth_MenuItem_Table
    WHERE Url IN (N'/tbys/tasinmaz-harita', N'/tbys/tasinmaz-kontrol') AND ParentId IS NOT NULL ORDER BY Id;
IF @ParentId IS NULL
    THROW 50000, N'TBYS ana menüsü bulunamadı.', 1;

SELECT TOP (1) @MenuId = Id FROM dbo.Auth_MenuItem_Table WITH (UPDLOCK, HOLDLOCK)
WHERE Url IN (N'/tbys/tasinmaz-listesi', N'tbys/tasinmaz-listesi') ORDER BY Id;
IF @MenuId IS NULL
BEGIN
    INSERT dbo.Auth_MenuItem_Table (Title, ParentId, Url, DisplayOrder, IsVisible, Aciklama)
    SELECT N'Taşınmaz Listesi', @ParentId, N'/tbys/tasinmaz-listesi', ISNULL(MAX(DisplayOrder), 0) + 1, 1,
           N'Yetkili bölgelerdeki taşınmaz envanteri'
    FROM dbo.Auth_MenuItem_Table WHERE ParentId = @ParentId;
    SET @MenuId = SCOPE_IDENTITY();
END
ELSE
    UPDATE dbo.Auth_MenuItem_Table SET Title = N'Taşınmaz Listesi', ParentId = @ParentId,
        Url = N'/tbys/tasinmaz-listesi', IsVisible = 1 WHERE Id = @MenuId;

-- TBYS.View ve üst izni TBYS.Manage olan roller için menü yolunu görünür yap.
;WITH MenuYolu AS (
    SELECT Id, ParentId FROM dbo.Auth_MenuItem_Table WHERE Id = @MenuId
    UNION ALL
    SELECT m.Id, m.ParentId FROM dbo.Auth_MenuItem_Table m JOIN MenuYolu y ON m.Id = y.ParentId
), Roller AS (
    SELECT DISTINCT rp.RoleId FROM dbo.Auth_RoleModulePermission_Table rp
    JOIN dbo.Auth_ModulePermission_Table p ON p.Id = rp.ModulePermissionId
    WHERE p.Module = 1 AND p.Operation IN (0, 4)
)
INSERT dbo.Auth_RoleMenu_Table (RoleId, MenuId, Aciklama)
SELECT r.RoleId, y.Id, N'TBYS taşınmaz listesi'
FROM Roller r CROSS JOIN MenuYolu y
WHERE NOT EXISTS (SELECT 1 FROM dbo.Auth_RoleMenu_Table rm WHERE rm.RoleId = r.RoleId AND rm.MenuId = y.Id);
COMMIT;
