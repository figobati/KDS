-- ============================================================================
-- KDS 配置同步 — 云端增量表 DDL（SQL Server 2016+）
-- 交付对象：云端「系统设置模块」PM / 后端；执行库：云端 KDS 配置同步库
-- 设计依据：docs/Design/config-cloud-sync.md（卡 t_9d2718d7）
-- 生成依据：KDS-07 附录 9A（字段权威）+ KDS-DDL-SqlServer.sql（字段类型）
-- 边界：本脚本只建 KDS 配置同步所需的增量表，**不建**云端门店表 / 设备台账表
--       （云端已有）；对门店的关联只落 StoreCode 逻辑外键，**不建物理 FK**
--       （对齐 KDS「DDL 不建物理 FK」约定）。幂等：可重复执行（IF OBJECT_ID IS NULL）。
-- 表清单（5 张）：
--   核心：KdsStoreConfig（门店级配置）/ KdsTerminalConfig（屏幕级配置）/ KdsConfigPush（下发记录）
--   附属：KdsConfigTemplate（总部全局默认模板，合并规则真值）/ KdsConfigReport（上行上报 + 幂等 + 冲突留痕）
-- 列口径：KdsStoreConfig = StoreConfig 的 Shared(30) + Cloud(15) = 45 字段列；
--         KdsConfigTemplate = StoreConfig 可继承 Shared 27 字段列（全 NULL 可空）；
--         KdsTerminalConfig = TerminalConfig 的 Shared 40 字段列。
-- ============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ----------------------------------------------------------------------------
-- 1. KdsConfigTemplate 总部全局默认模板（一模板一行；同一时刻只允许一个默认模板）
--    只覆盖 StoreConfig 的可继承 Shared 字段（27 个）；列 NULL = 模板未设该字段默认值
-- ----------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.KdsConfigTemplate', N'U') IS NULL
BEGIN
CREATE TABLE dbo.KdsConfigTemplate (
    TemplateId                       uniqueidentifier NOT NULL CONSTRAINT PK_KdsConfigTemplate PRIMARY KEY DEFAULT NEWID(),
    TemplateName                     nvarchar(100)    NOT NULL,
    IsDefault                        bit              NOT NULL CONSTRAINT DF_KdsConfigTemplate_IsDefault DEFAULT 0,
    TemplateVersion                  int              NOT NULL CONSTRAINT DF_KdsConfigTemplate_Version DEFAULT 1,
    EnableWorkflowState              BIT              NULL,
    FlowMode                         NVARCHAR(16)     NULL,
    DefaultTotalTimeoutSeconds       INT              NULL,
    WarnRatio                        DECIMAL(5,2)     NULL,
    BusinessDayStartHour             INT              NULL,
    MealPeriods                      NVARCHAR(MAX)    NULL,
    CompareDivisorMode               NVARCHAR(32)     NULL,
    CrossDayHandleMode               NVARCHAR(32)     NULL,
    CrossDayAutoCloseDays            INT              NULL,
    CrossDayPromptOnSwitch           BIT              NULL,
    TreatPlacedAsFired               BIT              NULL,
    SoldOutMode                      NVARCHAR(32)     NULL,
    EnableUndo                       BIT              NULL,
    UndoWindowSeconds                INT              NULL,
    UndoScope                        NVARCHAR(32)     NULL,
    UndoRequireSameOperator          BIT              NULL,
    UndoPrintVoidSlip                BIT              NULL,
    DefaultLang                      NVARCHAR(16)     NULL,
    MainLang                         NVARCHAR(16)     NULL,
    TtsProvider                      NVARCHAR(32)     NULL,
    TtsVolume                        INT              NULL,
    TtsRate                          INT              NULL,
    CallCooldownSeconds              INT              NULL,
    CallQuietHours                   NVARCHAR(50)     NULL,
    CallAutoOnAllExpo                BIT              NULL,
    LogLevel                         NVARCHAR(16)     NULL,
    StaffSource                      NVARCHAR(24)     NULL,
    RowVersion                       rowversion       NOT NULL,
    CreatedAt                        datetimeoffset   NOT NULL CONSTRAINT DF_KdsConfigTemplate_CreatedAt DEFAULT SYSUTCDATETIME(),
    CreatedBy                        nvarchar(64)     NULL,
    UpdatedAt                        datetimeoffset   NOT NULL CONSTRAINT DF_KdsConfigTemplate_UpdatedAt DEFAULT SYSUTCDATETIME(),
    UpdatedBy                        nvarchar(64)     NULL
);
CREATE UNIQUE INDEX UX_KdsConfigTemplate_Default ON dbo.KdsConfigTemplate (IsDefault) WHERE IsDefault = 1;
END
GO

-- ----------------------------------------------------------------------------
-- 2. KdsStoreConfig 门店级配置（一店一行；关联云端现有门店表 = StoreCode）
--    可继承 Shared 列：是否覆盖以 OverrideMaskJson 为准（mask[F]=true → 该列为门店覆盖值，
--      允许 NULL=门店显式清空；mask[F]=false/缺省 → 该列应为 NULL=继承模板值，模板亦空则取 KDS 默认）
--    Cloud 列 / 非模板 Shared 列：恒有值（云端权威或门店直填值）
--    StoreCode 为逻辑外键 → 云端现有门店表（主键/编码列名以云端设置模块为准，未决 U1）
-- ----------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.KdsStoreConfig', N'U') IS NULL
BEGIN
CREATE TABLE dbo.KdsStoreConfig (
    StoreCode                        nvarchar(64)     NOT NULL,
    TemplateId                       uniqueidentifier NULL,
    StoreConfigVersion               int              NOT NULL CONSTRAINT DF_KdsStoreConfig_Version DEFAULT 0,
    CloudDigest                      char(64)         NULL,
    OverrideMaskJson                 nvarchar(max)    NOT NULL CONSTRAINT DF_KdsStoreConfig_Mask DEFAULT N'{}',
    FieldMetaJson                    nvarchar(max)    NULL,
    StoreName                        NVARCHAR(200)    NOT NULL,
    EnableWorkflowState              BIT              NULL,
    FlowMode                         NVARCHAR(16)     NULL,
    DefaultTotalTimeoutSeconds       INT              NULL,
    WarnRatio                        DECIMAL(5,2)     NULL,
    BusinessDayStartHour             INT              NULL,
    MealPeriods                      NVARCHAR(MAX)    NULL,
    CompareDivisorMode               NVARCHAR(32)     NULL,
    CrossDayHandleMode               NVARCHAR(32)     NULL,
    CrossDayAutoCloseDays            INT              NULL,
    CrossDayPromptOnSwitch           BIT              NULL,
    TreatPlacedAsFired               BIT              NULL,
    SoldOutMode                      NVARCHAR(32)     NULL,
    AllowKitchenCancel               BIT              NOT NULL DEFAULT 0,
    EnableUndo                       BIT              NULL,
    UndoWindowSeconds                INT              NULL,
    UndoScope                        NVARCHAR(32)     NULL,
    UndoRequireSameOperator          BIT              NULL,
    UndoPrintVoidSlip                BIT              NULL,
    EnableManageUndo                 BIT              NOT NULL DEFAULT 0,
    DefaultLang                      NVARCHAR(16)     NULL,
    MainLang                         NVARCHAR(16)     NULL,
    TtsProvider                      NVARCHAR(32)     NULL,
    TtsVolume                        INT              NULL,
    TtsRate                          INT              NULL,
    CallCooldownSeconds              INT              NULL,
    CallQuietHours                   NVARCHAR(50)     NULL,
    CallAutoOnAllExpo                BIT              NULL,
    LogLevel                         NVARCHAR(16)     NULL,
    ScreenSessionDays                INT              NOT NULL DEFAULT 30,
    ScreenTokenRotation              BIT              NOT NULL DEFAULT 1,
    AdminSessionIdleMinutes          INT              NOT NULL DEFAULT 30,
    AdminSessionAbsoluteHours        INT              NOT NULL DEFAULT 12,
    AllowScreenPinLogin              BIT              NOT NULL DEFAULT 1,
    LoginLockoutCount                INT              NOT NULL DEFAULT 5,
    LoginLockoutMinutes              INT              NOT NULL DEFAULT 15,
    PasswordMinLength                INT              NOT NULL DEFAULT 8,
    PasswordRequireComplex           BIT              NOT NULL DEFAULT 1,
    StaffSource                      NVARCHAR(24)     NULL,
    PosRoleMapJson                   NVARCHAR(MAX)    NULL,
    HqUploadEnabled                  BIT              NOT NULL DEFAULT 0,
    HqUploadScope                    NVARCHAR(32)     NOT NULL DEFAULT N'StatOnly',
    HqEndpoint                       NVARCHAR(500)    NULL,
    HqApiVersion                     INT              NOT NULL DEFAULT 1,
    HqInsecureTransportAllowed       BIT              NOT NULL DEFAULT 0,
    RowVersion                       rowversion       NOT NULL,
    CreatedAt                        datetimeoffset   NOT NULL CONSTRAINT DF_KdsStoreConfig_CreatedAt DEFAULT SYSUTCDATETIME(),
    UpdatedAt                        datetimeoffset   NOT NULL CONSTRAINT DF_KdsStoreConfig_UpdatedAt DEFAULT SYSUTCDATETIME()
);
ALTER TABLE dbo.KdsStoreConfig ADD CONSTRAINT PK_KdsStoreConfig PRIMARY KEY (StoreCode);
CREATE INDEX IX_KdsStoreConfig_Template ON dbo.KdsStoreConfig (TemplateId);
END
GO

-- ----------------------------------------------------------------------------
-- 3. KdsTerminalConfig 屏幕级配置（一店一屏一行；联合主键 (StoreCode, TerminalCode)）
--    TerminalCode 是云端对一块屏的唯一标识（与云端现有设备台账表同键；不使用门店本地 Uid）
--    本表无模板继承：逐字段 LWW（云端接收时间），StoreConfigVersion 统一版本号见 KdsConfigPush
-- ----------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.KdsTerminalConfig', N'U') IS NULL
BEGIN
CREATE TABLE dbo.KdsTerminalConfig (
    StoreCode                        nvarchar(64)     NOT NULL,
    TerminalCode                     nvarchar(64)     NOT NULL,
    LastChangeStoreConfigVersion     int              NULL,
    SnapshotAt                       datetimeoffset   NULL,
    FieldMetaJson                    nvarchar(max)    NULL,
    TerminalName                     NVARCHAR(200)    NOT NULL,
    TerminalType                     NVARCHAR(32)     NOT NULL DEFAULT N'Station',
    Role                             NVARCHAR(16)     NULL,
    VisibleStages                    NVARCHAR(50)     NULL,
    BaseGroupMode                    NVARCHAR(32)     NOT NULL DEFAULT N'TableMode',
    DefaultView                      NVARCHAR(32)     NOT NULL DEFAULT N'BaseGroupView',
    ItemView_DetailMode              NVARCHAR(32)     NOT NULL DEFAULT N'SinglePortion',
    ItemView_SortMode                NVARCHAR(32)     NOT NULL DEFAULT N'TableFirst',
    SingleView_SortMode              NVARCHAR(32)     NOT NULL DEFAULT N'WaitDuration',
    SingleView_HideCancelled         BIT              NOT NULL DEFAULT 0,
    TableView_SortMode               NVARCHAR(32)     NOT NULL DEFAULT N'TableOrder',
    SearchBumpWholeTable             BIT              NOT NULL DEFAULT 0,
    FixDishPosition                  BIT              NOT NULL DEFAULT 0,
    CardSize                         NVARCHAR(4)      NOT NULL DEFAULT N'S',
    DishSortMode                     NVARCHAR(16)     NOT NULL DEFAULT N'OrderSeq',
    ShowCompleted                    BIT              NOT NULL DEFAULT 1,
    ConfirmWholeTable                BIT              NOT NULL DEFAULT 1,
    HoldFireCountdown                BIT              NOT NULL DEFAULT 0,
    CallRepeatCount                  INT              NOT NULL DEFAULT 1,
    PrintItemSlipOnBump              BIT              NOT NULL DEFAULT 0,
    EnableOperate                    BIT              NOT NULL DEFAULT 1,
    IsEnabled                        BIT              NOT NULL DEFAULT 1,
    EnableReprint                    BIT              NOT NULL DEFAULT 0,
    Merge_DiffOrder                  BIT              NOT NULL DEFAULT 1,
    Merge_DiffFlavor                 BIT              NOT NULL DEFAULT 1,
    Merge_DineInTakeaway             BIT              NOT NULL DEFAULT 1,
    Merge_ComboAndNormal             BIT              NOT NULL DEFAULT 1,
    Merge_Timeout                    BIT              NOT NULL DEFAULT 1,
    Merge_Rush                       BIT              NOT NULL DEFAULT 1,
    Merge_Hold                       BIT              NOT NULL DEFAULT 1,
    Merge_LinkedTable                BIT              NOT NULL DEFAULT 0,
    Merge_LinkedTable_CrossArea      BIT              NOT NULL DEFAULT 0,
    Merge_Topping_Prep               BIT              NOT NULL DEFAULT 0,
    Merge_Topping_Cook               BIT              NOT NULL DEFAULT 0,
    Merge_Topping_Expo               BIT              NOT NULL DEFAULT 1,
    MergeRuleByStageJson             NVARCHAR(MAX)    NULL,
    EnableVoice                      BIT              NOT NULL DEFAULT 1,
    EnableCall                       BIT              NOT NULL DEFAULT 1,
    EnableScreenWindowControls       BIT              NOT NULL DEFAULT 0,
    CurrentLang                      NVARCHAR(16)     NOT NULL DEFAULT N'zh-CN',
    RowVersion                       rowversion       NOT NULL,
    CreatedAt                        datetimeoffset   NOT NULL CONSTRAINT DF_KdsTerminalConfig_CreatedAt DEFAULT SYSUTCDATETIME(),
    UpdatedAt                        datetimeoffset   NOT NULL CONSTRAINT DF_KdsTerminalConfig_UpdatedAt DEFAULT SYSUTCDATETIME()
);
ALTER TABLE dbo.KdsTerminalConfig ADD CONSTRAINT PK_KdsTerminalConfig PRIMARY KEY (StoreCode, TerminalCode);
END
GO

-- ----------------------------------------------------------------------------
-- 4. KdsConfigPush 下发记录（门店 × 版本 一行 = 一个变更集；也是增量拉取的变更日志）
--    Master 按 BaseConfigVersion 拉取 ConfigVersion > Base 的行（ChangesJson 按序合并）
--    保留策略：默认 90 天或最近 1000 条/店；更旧则 Master 走 FullSnapshot
-- ----------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.KdsConfigPush', N'U') IS NULL
BEGIN
CREATE TABLE dbo.KdsConfigPush (
    PushId                           bigint IDENTITY(1,1) NOT NULL,
    StoreCode                        nvarchar(64)     NOT NULL,
    ConfigVersion                    int              NOT NULL,
    BaseConfigVersion                int              NOT NULL,
    Origin                           nvarchar(32)     NOT NULL,
    TriggeredBy                      nvarchar(64)     NULL,
    ChangeCount                      int              NOT NULL,
    ChangesJson                      nvarchar(max)    NOT NULL,
    Status                           nvarchar(16)     NOT NULL CONSTRAINT DF_KdsConfigPush_Status DEFAULT N'Pending',
    DeliveredAt                      datetimeoffset   NULL,
    DeliveredBaseVersion             int              NULL,
    AckAt                            datetimeoffset   NULL,
    AckedConfigVersion               int              NULL,
    FailedFieldsJson                 nvarchar(max)    NULL,
    CreatedAt                        datetimeoffset   NOT NULL CONSTRAINT DF_KdsConfigPush_CreatedAt DEFAULT SYSUTCDATETIME()
);
ALTER TABLE dbo.KdsConfigPush ADD CONSTRAINT PK_KdsConfigPush PRIMARY KEY (PushId);
ALTER TABLE dbo.KdsConfigPush ADD CONSTRAINT UQ_KdsConfigPush_StoreVersion UNIQUE (StoreCode, ConfigVersion);
CREATE INDEX IX_KdsConfigPush_Status ON dbo.KdsConfigPush (StoreCode, Status, ConfigVersion);
END
GO

-- ----------------------------------------------------------------------------
-- 5. KdsConfigReport 上行上报记录（幂等去重 + 仲裁结果 + 冲突留痕）
--    ReportMessageId = 请求头 X-Batch-Id；重复到达直接回放 Result*
--    ReceivedAt 是 LWW 的唯一时间依据（云端接收时间；绝不用门店本地时钟）
-- ----------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.KdsConfigReport', N'U') IS NULL
BEGIN
CREATE TABLE dbo.KdsConfigReport (
    ReportMessageId                  uniqueidentifier NOT NULL,
    StoreCode                        nvarchar(64)     NOT NULL,
    BaseConfigVersion                int              NOT NULL,
    LocalChangeSeq                   bigint           NULL,
    Snapshot                         bit              NOT NULL CONSTRAINT DF_KdsConfigReport_Snapshot DEFAULT 0,
    ReportedAt                       datetimeoffset   NOT NULL,
    ReceivedAt                       datetimeoffset   NOT NULL CONSTRAINT DF_KdsConfigReport_ReceivedAt DEFAULT SYSUTCDATETIME(),
    ChangeCount                      int              NOT NULL,
    ChangesJson                      nvarchar(max)    NOT NULL,
    AcceptedCount                    int              NOT NULL,
    RejectedJson                     nvarchar(max)    NULL,
    OverwrittenJson                  nvarchar(max)    NULL,
    ConflictsJson                    nvarchar(max)    NULL,
    HasConflict                      bit              NOT NULL CONSTRAINT DF_KdsConfigReport_HasConflict DEFAULT 0,
    ResultantConfigVersion           int              NULL,
    CreatedAt                        datetimeoffset   NOT NULL CONSTRAINT DF_KdsConfigReport_CreatedAt DEFAULT SYSUTCDATETIME()
);
ALTER TABLE dbo.KdsConfigReport ADD CONSTRAINT PK_KdsConfigReport PRIMARY KEY (ReportMessageId);
CREATE INDEX IX_KdsConfigReport_Store ON dbo.KdsConfigReport (StoreCode, ReceivedAt);
CREATE INDEX IX_KdsConfigReport_Conflict ON dbo.KdsConfigReport (StoreCode, HasConflict) WHERE HasConflict = 1;
END
GO

-- ============================================================================
-- 回滚（仅限本脚本创建的表；若已有业务数据请先备份）
-- DROP TABLE dbo.KdsConfigReport;
-- DROP TABLE dbo.KdsConfigPush;
-- DROP TABLE dbo.KdsTerminalConfig;
-- DROP TABLE dbo.KdsStoreConfig;
-- DROP TABLE dbo.KdsConfigTemplate;
-- ============================================================================
