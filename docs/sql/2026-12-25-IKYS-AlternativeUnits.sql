-- Mevcut fazla mesai kurulumu için uygulama güncellemesinden önce çalıştırın.
-- Eski kayıtların birimini ve imza bilgilerini değiştirmez. Tekrar çalıştırılabilir.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF OBJECT_ID(N'dbo.OvertimeEntry_Table', N'U') IS NULL OR OBJECT_ID(N'dbo.OvertimeDelivery_Table', N'U') IS NULL
    THROW 50001, N'Önce fazla mesai kurulumu gereklidir.', 1;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.PersonelAlternatifBirim_Table', N'U') IS NULL
CREATE TABLE dbo.PersonelAlternatifBirim_Table (
    Id int IDENTITY PRIMARY KEY, PersonelId int NOT NULL, UnitId int NOT NULL,
    Scope int NOT NULL, StartDate date NOT NULL, EndDate date NULL, IsActive bit NOT NULL,
    PreviousId int NULL, Aciklama nvarchar(max) NULL,
    Olusturan nvarchar(max) NULL, OlusturmaTarihi datetime2 NULL,
    Degistiren nvarchar(max) NULL, DegistirmeTarihi datetime2 NULL,
    CONSTRAINT FK_AlternativeUnit_Person FOREIGN KEY (PersonelId) REFERENCES dbo.Personel_Table(Id),
    CONSTRAINT FK_AlternativeUnit_Unit FOREIGN KEY (UnitId) REFERENCES dbo.BirimTanim_Table(Id),
    CONSTRAINT FK_AlternativeUnit_Previous FOREIGN KEY (PreviousId) REFERENCES dbo.PersonelAlternatifBirim_Table(Id),
    CONSTRAINT CK_AlternativeUnit_Dates CHECK (EndDate IS NULL OR EndDate >= StartDate)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PersonelAlternatifBirim_Table') AND name = N'IX_AlternativeUnit_Range')
    CREATE INDEX IX_AlternativeUnit_Range ON dbo.PersonelAlternatifBirim_Table(PersonelId, Scope, IsActive, StartDate) INCLUDE (EndDate, UnitId);

IF COL_LENGTH(N'dbo.OvertimeEntry_Table', N'ApprovalUnitId') IS NULL
    ALTER TABLE dbo.OvertimeEntry_Table ADD ApprovalUnitId int NULL;
IF COL_LENGTH(N'dbo.OvertimeEntry_Table', N'ApprovalUnitName') IS NULL
    ALTER TABLE dbo.OvertimeEntry_Table ADD ApprovalUnitName nvarchar(200) NULL;
IF COL_LENGTH(N'dbo.OvertimeDelivery_Table', N'SignaturesJson') IS NULL
    ALTER TABLE dbo.OvertimeDelivery_Table ADD SignaturesJson nvarchar(max) NULL;

COMMIT;
