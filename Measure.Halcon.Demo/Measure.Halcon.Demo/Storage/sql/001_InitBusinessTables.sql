-- ============================================================
-- 001_InitBusinessTables.sql
-- 版本 1：NG 码字典、用户、测量结果
-- 幂等：表已存在则跳过，可重复执行
-- ============================================================

-- ── 1. NG 码字典 ──────────────────────────────────────────
IF OBJECT_ID('dbo.NgCatalog', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.NgCatalog
    (
        NgCode      NVARCHAR(30)  NOT NULL PRIMARY KEY,
        NgName      NVARCHAR(100) NOT NULL,
        Category    NVARCHAR(30)  NULL,
        Severity    TINYINT       NOT NULL DEFAULT 1,
        IsEnabled   BIT           NOT NULL DEFAULT 1
    );
END;

-- 种子数据：字典表为空时才插入
IF NOT EXISTS (SELECT 1 FROM dbo.NgCatalog)
BEGIN
    INSERT INTO dbo.NgCatalog (NgCode, NgName, Category, Severity)
    VALUES
        (N'DIM_OVER',    N'尺寸超差', N'DIM',  2),
        (N'EDGE_BROKEN', N'边缘破损', N'EDGE', 2),
        (N'SYS_ERROR',   N'系统异常', N'SYS',  3);
END;

-- ── 2. 用户 ───────────────────────────────────────────────
IF OBJECT_ID('dbo.[User]', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.[User]
    (
        UserId           INT           IDENTITY(1,1) NOT NULL PRIMARY KEY,
        UserName         NVARCHAR(50)  NOT NULL,
        PasswordHash     VARBINARY(32) NOT NULL,
        PasswordSalt     VARBINARY(16) NOT NULL,
        RoleCode         NVARCHAR(20)  NOT NULL DEFAULT N'Operator',
        IsEnabled        BIT           NOT NULL DEFAULT 1,
        FailedLoginCount INT           NOT NULL DEFAULT 0,
        LockedUntil      DATETIME2(3)  NULL,
        RealName         NVARCHAR(50)  NULL,
        EmployeeNo       NVARCHAR(30)  NULL,
        LastLoginAt      DATETIME2(3)  NULL,
        CreatedAt        DATETIME2(3)  NOT NULL DEFAULT SYSUTCDATETIME()
    );

    CREATE UNIQUE INDEX UX_User_UserName ON dbo.[User](UserName);
END;

-- ── 3. 测量结果 ───────────────────────────────────────────
IF OBJECT_ID('dbo.Measurement', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Measurement
    (
        MeasurementId  BIGINT        IDENTITY(1,1) NOT NULL PRIMARY KEY,
        WorkpieceId    NVARCHAR(64)  NOT NULL,
        Judge          CHAR(2)       NOT NULL,
        NgCode         NVARCHAR(30)  NULL,
        DiameterMm     DECIMAL(10,4) NULL,
        RowCenter      DECIMAL(10,4) NULL,
        ColCenter      DECIMAL(10,4) NULL,
        ElapsedMs      INT           NULL,
        MeasuredAt     DATETIME2(3)  NOT NULL,
        StoredAt       DATETIME2(3)  NOT NULL DEFAULT SYSUTCDATETIME(),
        ImagePath      NVARCHAR(300) NULL,
        OperatorId     INT           NULL,
        ProgramVersion NVARCHAR(50)  NULL,

        CONSTRAINT CK_Measurement_Judge CHECK (Judge IN ('OK', 'NG')),
        CONSTRAINT FK_Measurement_NgCatalog FOREIGN KEY (NgCode)
            REFERENCES dbo.NgCatalog (NgCode)
    );

    CREATE UNIQUE INDEX UX_Measurement_WorkpieceId ON dbo.Measurement(WorkpieceId);
    CREATE INDEX IX_Measurement_MeasuredAt ON dbo.Measurement(MeasuredAt DESC);
    CREATE INDEX IX_Measurement_Judge_NgCode ON dbo.Measurement(Judge, NgCode);
END;

-- ── 4. 版本记录 ───────────────────────────────────────────
IF NOT EXISTS (SELECT 1 FROM dbo.SchemaVersion WHERE [Version] = 1)
BEGIN
    INSERT INTO dbo.SchemaVersion
        ([Version], ScriptName, AppliedAt, AppVersion, AppliedBy, Note)
    VALUES
        (1, N'001_InitBusinessTables.sql', SYSUTCDATETIME(), NULL, SUSER_SNAME(),
         N'NG 码字典、用户、测量结果');
END;
