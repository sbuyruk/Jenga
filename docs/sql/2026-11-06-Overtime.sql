-- Fazla mesai modülü. Hedef Jenga veritabanında bir kez uygulanır; tekrar çalıştırılabilir.
-- Uygulama bu betiği otomatik çalıştırmaz. Mevcut rol/izinler değiştirilmez.
-- PortalApps geçişinden sonra 2026-12-23-EmailQueue.sql ile ortak kuyruğu doğrulayın.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF OBJECT_ID(N'dbo.Personel_Table', N'U') IS NULL OR OBJECT_ID(N'dbo.IsBilgileri_Table', N'U') IS NULL
    THROW 50001, N'Seçili veritabanında dbo.Personel_Table ve dbo.IsBilgileri_Table bulunmalıdır. Hedef Jenga veritabanını kontrol edin.', 1;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.OvertimePeriod_Table', N'U') IS NULL
CREATE TABLE dbo.OvertimePeriod_Table (
    Id int IDENTITY PRIMARY KEY, Name nvarchar(200) NOT NULL,
    StartDate date NOT NULL, EndDate date NOT NULL, DueDate date NOT NULL,
    Status int NOT NULL, SignatureRevision int NOT NULL DEFAULT 0, FinalizedAt datetime2 NULL,
    SignedFileName nvarchar(200) NULL, SignedContentType nvarchar(100) NULL, SignedDocument varbinary(max) NULL,
    Version rowversion NOT NULL,
    Aciklama nvarchar(max) NULL, Olusturan nvarchar(max) NULL, OlusturmaTarihi datetime2 NULL,
    Degistiren nvarchar(max) NULL, DegistirmeTarihi datetime2 NULL,
    CONSTRAINT CK_OvertimePeriod_Dates CHECK (EndDate >= StartDate AND DueDate >= EndDate
        AND DATEDIFF(day, CONVERT(date,'19000101',112), StartDate) % 7 = 0
        AND DATEDIFF(day, CONVERT(date,'19000107',112), EndDate) % 7 = 0),
    CONSTRAINT CK_OvertimePeriod_Status CHECK (Status BETWEEN 0 AND 3),
    CONSTRAINT CK_OvertimePeriod_Finalized CHECK (Status <> 2 OR (SignedDocument IS NOT NULL AND FinalizedAt IS NOT NULL))
);

IF OBJECT_ID(N'dbo.OvertimeEntry_Table', N'U') IS NULL
CREATE TABLE dbo.OvertimeEntry_Table (
    NotifyByEmail bit NOT NULL CONSTRAINT DF_OvertimeEntry_NotifyByEmail DEFAULT (1),
    KadroHariciKurum nvarchar(200) NULL,
    PersonnelType int NULL,
    Id int IDENTITY PRIMARY KEY, PersonelId int NOT NULL, UnitId int NOT NULL, WorkDate date NOT NULL,
    ApprovalUnitId int NULL, ApprovalUnitName nvarchar(200) NULL,
    FullName nvarchar(200) NOT NULL, SicilNo int NOT NULL, UnitName nvarchar(200) NOT NULL, Title nvarchar(200) NOT NULL,
    NormalWeeklyMinutes int NOT NULL, Reason nvarchar(2000) NOT NULL, Status int NOT NULL,
    ReviewReason nvarchar(2000) NULL, PeriodId int NULL, Version rowversion NOT NULL,
    Aciklama nvarchar(max) NULL, Olusturan nvarchar(max) NULL, OlusturmaTarihi datetime2 NULL,
    Degistiren nvarchar(max) NULL, DegistirmeTarihi datetime2 NULL,
    CONSTRAINT FK_OvertimeEntry_Period FOREIGN KEY (PeriodId) REFERENCES dbo.OvertimePeriod_Table(Id),
    CONSTRAINT CK_OvertimeEntry_Normal CHECK (NormalWeeklyMinutes IN (2400,2700)),
    CONSTRAINT CK_OvertimeEntry_Status CHECK (Status BETWEEN 0 AND 4),
    CONSTRAINT CK_OvertimeEntry_Reason CHECK (LEN(LTRIM(RTRIM(Reason))) > 0)
);

IF OBJECT_ID(N'dbo.OvertimeInterval_Table', N'U') IS NULL
CREATE TABLE dbo.OvertimeInterval_Table (
    Id int IDENTITY PRIMARY KEY, EntryId int NOT NULL, StartMinute int NOT NULL, EndMinute int NOT NULL,
    CONSTRAINT FK_OvertimeInterval_Entry FOREIGN KEY (EntryId) REFERENCES dbo.OvertimeEntry_Table(Id) ON DELETE CASCADE,
    CONSTRAINT CK_OvertimeInterval_Range CHECK (StartMinute >= 0 AND StartMinute < 1440 AND EndMinute > StartMinute AND EndMinute <= 1440)
);

IF OBJECT_ID(N'dbo.OvertimeDelivery_Table', N'U') IS NULL
CREATE TABLE dbo.OvertimeDelivery_Table (
    Id int IDENTITY PRIMARY KEY, PeriodId int NOT NULL, UnitId int NOT NULL, ManagerId int NULL,
    SignaturesJson nvarchar(max) NULL,
    UnitName nvarchar(200) NOT NULL, Status int NOT NULL, Revision int NOT NULL DEFAULT 0,
    IssuedAt datetime2 NULL, ReceivedAt datetime2 NULL, Version rowversion NOT NULL,
    Aciklama nvarchar(max) NULL, Olusturan nvarchar(max) NULL, OlusturmaTarihi datetime2 NULL,
    Degistiren nvarchar(max) NULL, DegistirmeTarihi datetime2 NULL,
    CONSTRAINT FK_OvertimeDelivery_Period FOREIGN KEY (PeriodId) REFERENCES dbo.OvertimePeriod_Table(Id),
    CONSTRAINT CK_OvertimeDelivery_Status CHECK (Status BETWEEN 0 AND 2)
);

IF OBJECT_ID(N'dbo.OvertimeSchedule_Table', N'U') IS NULL
CREATE TABLE dbo.OvertimeSchedule_Table (
    Id int IDENTITY PRIMARY KEY, TitleId int NOT NULL, WeeklyHours int NOT NULL,
    Aciklama nvarchar(max) NULL, Olusturan nvarchar(max) NULL, OlusturmaTarihi datetime2 NULL,
    Degistiren nvarchar(max) NULL, DegistirmeTarihi datetime2 NULL,
    CONSTRAINT CK_OvertimeSchedule_Hours CHECK (WeeklyHours IN (40,45))
);

IF OBJECT_ID(N'dbo.OvertimeResult_Table', N'U') IS NULL
CREATE TABLE dbo.OvertimeResult_Table (
    KadroHariciKurum nvarchar(200) NULL,
    PersonnelType int NULL,
    Id int IDENTITY PRIMARY KEY, PeriodId int NOT NULL, PersonelId int NOT NULL,
    FullName nvarchar(200) NOT NULL, SicilNo int NOT NULL, RawMinutes int NOT NULL, RoundedMinutes int NOT NULL,
    RuleVersion nvarchar(50) NOT NULL, WeeksJson nvarchar(max) NOT NULL,
    Aciklama nvarchar(max) NULL, Olusturan nvarchar(max) NULL, OlusturmaTarihi datetime2 NULL,
    Degistiren nvarchar(max) NULL, DegistirmeTarihi datetime2 NULL,
    CONSTRAINT FK_OvertimeResult_Period FOREIGN KEY (PeriodId) REFERENCES dbo.OvertimePeriod_Table(Id),
    CONSTRAINT CK_OvertimeResult_Minutes CHECK (RawMinutes >= 0 AND RoundedMinutes >= RawMinutes AND RoundedMinutes % 30 = 0)
);

IF OBJECT_ID(N'dbo.OvertimeEvent_Table', N'U') IS NULL
CREATE TABLE dbo.OvertimeEvent_Table (
    Id int IDENTITY PRIMARY KEY, EntryId int NULL, PeriodId int NULL, Action nvarchar(80) NOT NULL, Details nvarchar(max) NOT NULL,
    Aciklama nvarchar(max) NULL, Olusturan nvarchar(max) NULL, OlusturmaTarihi datetime2 NULL,
    Degistiren nvarchar(max) NULL, DegistirmeTarihi datetime2 NULL
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeEntry_Table') AND name = N'UX_OvertimeEntry_PersonDate')
    CREATE UNIQUE INDEX UX_OvertimeEntry_PersonDate ON dbo.OvertimeEntry_Table(PersonelId, WorkDate);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeEntry_Table') AND name = N'IX_OvertimeEntry_UnitDate')
    CREATE INDEX IX_OvertimeEntry_UnitDate ON dbo.OvertimeEntry_Table(UnitId, WorkDate);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeEntry_Table') AND name = N'IX_OvertimeEntry_Period')
    CREATE INDEX IX_OvertimeEntry_Period ON dbo.OvertimeEntry_Table(PeriodId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeInterval_Table') AND name = N'IX_OvertimeInterval_Entry')
    CREATE INDEX IX_OvertimeInterval_Entry ON dbo.OvertimeInterval_Table(EntryId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeDelivery_Table') AND name = N'UX_OvertimeDelivery_PeriodUnit')
    CREATE UNIQUE INDEX UX_OvertimeDelivery_PeriodUnit ON dbo.OvertimeDelivery_Table(PeriodId, UnitId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeSchedule_Table') AND name = N'UX_OvertimeSchedule_Title')
    CREATE UNIQUE INDEX UX_OvertimeSchedule_Title ON dbo.OvertimeSchedule_Table(TitleId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeResult_Table') AND name = N'UX_OvertimeResult_PeriodPerson')
    CREATE UNIQUE INDEX UX_OvertimeResult_PeriodPerson ON dbo.OvertimeResult_Table(PeriodId, PersonelId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeEvent_Table') AND name = N'IX_OvertimeEvent_Entry')
    CREATE INDEX IX_OvertimeEvent_Entry ON dbo.OvertimeEvent_Table(EntryId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeEvent_Table') AND name = N'IX_OvertimeEvent_Period')
    CREATE INDEX IX_OvertimeEvent_Period ON dbo.OvertimeEvent_Table(PeriodId);

IF OBJECT_ID(N'dbo.OvertimeDelegation_Table', N'U') IS NULL
CREATE TABLE dbo.OvertimeDelegation_Table (
    Id int IDENTITY PRIMARY KEY,
    DelegatePersonelId int NOT NULL, TargetPersonelId int NOT NULL, IsActive bit NOT NULL,
    IsSigner bit NOT NULL CONSTRAINT DF_OvertimeDelegation_IsSigner DEFAULT (0),
    Aciklama nvarchar(max) NULL, Olusturan nvarchar(max) NULL, OlusturmaTarihi datetime2 NULL,
    Degistiren nvarchar(max) NULL, DegistirmeTarihi datetime2 NULL,
    CONSTRAINT FK_OvertimeDelegation_Delegate FOREIGN KEY (DelegatePersonelId) REFERENCES dbo.Personel_Table(Id),
    CONSTRAINT FK_OvertimeDelegation_Target FOREIGN KEY (TargetPersonelId) REFERENCES dbo.Personel_Table(Id),
    CONSTRAINT CK_OvertimeDelegation_OtherPerson CHECK (DelegatePersonelId <> TargetPersonelId)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeDelegation_Table') AND name = N'UX_OvertimeDelegation_DelegateTarget')
    CREATE UNIQUE INDEX UX_OvertimeDelegation_DelegateTarget ON dbo.OvertimeDelegation_Table(DelegatePersonelId, TargetPersonelId);
IF COL_LENGTH(N'dbo.OvertimeDelegation_Table', N'IsSigner') IS NULL
    ALTER TABLE dbo.OvertimeDelegation_Table ADD IsSigner bit NOT NULL CONSTRAINT DF_OvertimeDelegation_IsSigner DEFAULT (0);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.OvertimeDelegation_Table') AND name = N'UX_OvertimeDelegation_Signer')
    EXEC(N'CREATE UNIQUE INDEX UX_OvertimeDelegation_Signer ON dbo.OvertimeDelegation_Table(TargetPersonelId) WHERE IsSigner = 1;');

IF COL_LENGTH(N'dbo.OvertimeEntry_Table', N'PersonnelType') IS NULL
    ALTER TABLE dbo.OvertimeEntry_Table ADD PersonnelType int NULL;
IF COL_LENGTH(N'dbo.OvertimeEntry_Table', N'NotifyByEmail') IS NULL
    ALTER TABLE dbo.OvertimeEntry_Table ADD NotifyByEmail bit NOT NULL
        CONSTRAINT DF_OvertimeEntry_NotifyByEmail DEFAULT (1) WITH VALUES;
IF COL_LENGTH(N'dbo.OvertimeResult_Table', N'PersonnelType') IS NULL
    ALTER TABLE dbo.OvertimeResult_Table ADD PersonnelType int NULL;

IF COL_LENGTH(N'dbo.IsBilgileri_Table', N'KadroHariciKurum') IS NULL
    ALTER TABLE dbo.IsBilgileri_Table ADD KadroHariciKurum nvarchar(200) NULL;
IF COL_LENGTH(N'dbo.OvertimeEntry_Table', N'KadroHariciKurum') IS NULL
    ALTER TABLE dbo.OvertimeEntry_Table ADD KadroHariciKurum nvarchar(200) NULL;
IF COL_LENGTH(N'dbo.OvertimeResult_Table', N'KadroHariciKurum') IS NULL
    ALTER TABLE dbo.OvertimeResult_Table ADD KadroHariciKurum nvarchar(200) NULL;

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
