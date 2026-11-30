-- Mevcut fazla mesai kurulumunda uygulama güncellenmeden önce çalıştırılır.
IF COL_LENGTH(N'dbo.OvertimeEntry_Table', N'NotifyByEmail') IS NULL
    ALTER TABLE dbo.OvertimeEntry_Table ADD NotifyByEmail bit NOT NULL
        CONSTRAINT DF_OvertimeEntry_NotifyByEmail DEFAULT (1) WITH VALUES;
