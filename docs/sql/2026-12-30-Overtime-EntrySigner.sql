-- Mesai giriş yetkilerini korur. Seçim yapılana kadar ilk aktif atama imza yetkilisidir.
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
BEGIN TRANSACTION;

IF COL_LENGTH(N'dbo.OvertimeDelegation_Table', N'IsSigner') IS NULL
    ALTER TABLE dbo.OvertimeDelegation_Table ADD IsSigner bit NOT NULL CONSTRAINT DF_OvertimeDelegation_IsSigner DEFAULT (0);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeDelegation_Table') AND name = N'UX_OvertimeDelegation_Signer')
    EXEC(N'CREATE UNIQUE INDEX UX_OvertimeDelegation_Signer ON dbo.OvertimeDelegation_Table(TargetPersonelId) WHERE IsSigner = 1;');

COMMIT;
