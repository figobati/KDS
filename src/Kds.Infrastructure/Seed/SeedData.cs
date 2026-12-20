namespace Kds.Infrastructure.Seed;

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 门店初始化种子（PRD 07 §8.6.2 第 8 项 / 10 §13.10.1「建库 → 迁移 → 种子」）。
/// <para>
/// <b>幂等</b>：每类数据按**业务键**判存在（不按 Uid 盲插、不用 <c>HasData</c>），连跑两次不产生重复行。
/// </para>
/// <para>
/// <b>范围</b>：门店跑起来所需的最小数据——门店配置、品类/品项、档口、桌台（含厅面）、屏配置、
/// 品类级工序流程、账号，以及 PRD 规定的语音模板 5 条 / 打印模板 3 条。
/// 演示口径取 <c>docs/Prd/prototype/v2/app.html</c> / <c>admin.html</c>（思乐餐厅朝阳店、张师傅、ka001~ 桌台、演示菜品）。
/// </para>
/// </summary>
public static class SeedData
{
    /// <summary>种子写入的默认语言（与 <c>StoreConfig.DefaultLang</c> 一致）。</summary>
    private const string DefaultLang = "zh-CN";

    /// <summary>默认工序流程（切配 → 制作 → 传菜）。</summary>
    private const string DefaultStagePath = "Prep,Cook,Expo";

    /// <summary>默认阶段标准工时 JSON（仅瓶颈分析用，不参与超时判定，PRD 07 §9.5）。</summary>
    private const string DefaultStageStandardSeconds = """{"Prep":180,"Cook":300,"Expo":60}""";

    /// <summary>LocalizedText 序列化选项：中文按原样落库（不做 \u 转义），HTML 敏感字符仍转义。</summary>
    private static readonly JsonSerializerOptions LocalizedTextJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>把门店初始化所需的最小种子写入数据库（幂等）。</summary>
    /// <param name="db">门店运行库上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次实际写入行数与是否已在种子态。</returns>
    public static Task<SeedResult> SeedAsync(KdsDbContext db, CancellationToken cancellationToken = default)
        => SeedAsync(db, SeedIdentifiers.StoreId, cancellationToken);

    /// <summary>按指定门店标识把门店初始化所需的最小种子写入数据库（幂等）。</summary>
    /// <param name="db">门店运行库上下文。</param>
    /// <param name="storeId">门店标识（来自部署配置 / 初始化的 <c>StoreId</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次实际写入行数与是否已在种子态。</returns>
    public static async Task<SeedResult> SeedAsync(KdsDbContext db, string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);

        var timestamp = TruncateToSeconds(DateTimeOffset.Now);
        var (storeIdResolved, storeConfigInserted) = await EnsureStoreConfigAsync(db, storeId, timestamp, cancellationToken);
        var seeded = storeConfigInserted ? 1 : 0;

        seeded += await SeedDishTypesAsync(db, storeIdResolved, timestamp, cancellationToken);
        seeded += await SeedDishItemsAsync(db, storeIdResolved, timestamp, cancellationToken);
        seeded += await SeedStationsAsync(db, storeIdResolved, timestamp, cancellationToken);
        seeded += await SeedDiningTablesAsync(db, storeIdResolved, timestamp, cancellationToken);
        seeded += await SeedWorkflowsAsync(db, storeIdResolved, timestamp, cancellationToken);
        seeded += await SeedTerminalConfigsAsync(db, storeIdResolved, timestamp, cancellationToken);
        seeded += await SeedVoiceTemplatesAsync(db, storeIdResolved, timestamp, cancellationToken);
        seeded += await SeedPrintTemplatesAsync(db, storeIdResolved, timestamp, cancellationToken);
        seeded += await SeedUserAccountsAsync(db, storeIdResolved, timestamp, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);

        return new SeedResult(seeded, seeded == 0);
    }

    /// <summary>写库时间统一秒级精度（AGENTS.md 双引擎约定：接口 ISO 8601 带时区、写库秒级）。</summary>
    /// <param name="value">时间。</param>
    /// <returns>截断到秒的时间。</returns>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    /// <summary>门店配置：单行表，已存在则沿用其 <c>StoreId</c>（保证其余种子行挂在同一门店下）。</summary>
    /// <param name="db">门店运行库上下文。</param>
    /// <param name="storeId">门店标识（首装写入 <c>StoreConfig.StoreId</c>）。</param>
    /// <param name="timestamp">写库时间。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>门店 <c>StoreId</c> 与本次是否真的插入了门店配置行（供种子行数统计）。</returns>
    private static async Task<(string StoreId, bool Inserted)> EnsureStoreConfigAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        var existing = await db.StoreConfigs.OrderBy(x => x.Uid).FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            return (existing.StoreId, false);
        }

        db.StoreConfigs.Add(new StoreConfig
        {
            Uid = SeedIdentifiers.Create("store-config"),
            StoreId = storeId,
            StoreCode = SeedIdentifiers.StoreCode,
            StoreName = SeedIdentifiers.StoreName,

            // 流转（PRD D2：总开关 + FlowMode，V1 恒 Auto）
            EnableWorkflowState = true,
            FlowMode = FlowMode.Auto,
            DefaultTotalTimeoutSeconds = 1200,
            WarnRatio = 0.8m,
            TreatPlacedAsFired = true,

            // 退菜 / 撤销（PRD D14 / §2.19.7）
            SoldOutMode = "PosConfirm",
            EnableUndo = true,
            UndoWindowSeconds = 120,
            UndoScope = UndoScope.PerDetail,

            // 多语言与营业日（PRD §11 / §2.13）
            DefaultLang = DefaultLang,
            MainLang = DefaultLang,
            BusinessDayStartHour = 6,
            CrossDayHandleMode = "MarkOnly",

            // 数据保留（PRD §13.6）
            LocalHistoryMode = "MoveToArchive",
            LogLevel = "Information",
            SqlServerRecoveryMode = "SIMPLE",

            // 员工来源 / 上云（PRD §13.11.11 / §14.2.7）
            StaffSource = "Local",
            HqUploadScope = "StatOnly",

            CreatedAt = timestamp,
            CreatedBy = "SeedData",
            UpdatedAt = timestamp,
            UpdatedBy = "SeedData",
        });

        return (storeId, true);
    }

    /// <summary>品类（5 个）：默认工序流程切配 → 制作 → 传菜。</summary>
    private static async Task<int> SeedDishTypesAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        (string Code, string Zh, string En)[] types =
        [
            ("HT", "热菜", "Hot dishes"),
            ("LC", "凉菜", "Cold dishes"),
            ("TP", "汤品", "Soups"),
            ("YP", "饮品", "Drinks"),
            ("XS", "小食", "Snacks"),
        ];

        var added = 0;
        for (var i = 0; i < types.Length; i++)
        {
            var (code, zh, en) = types[i];
            if (await db.DishTypes.AnyAsync(x => x.StoreId == storeId && x.TypeCode == code, cancellationToken))
            {
                continue;
            }

            db.DishTypes.Add(new DishType
            {
                Uid = SeedIdentifiers.DishType(code),
                StoreId = storeId,
                TypeCode = code,
                TypeName = Localized(DefaultLang, zh, "en-US", en),
                SortOrder = i,
                DefaultStagePath = DefaultStagePath,
                DefaultStageStandardSeconds = DefaultStageStandardSeconds,
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>品项（演示菜单，口径同原型 <c>app.html</c>）。</summary>
    private static async Task<int> SeedDishItemsAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        (string Code, string TypeCode, string Zh, string En, string Unit)[] items =
        [
            ("d_kungpao", "HT", "宫保鸡丁", "Kung Pao Chicken", "份"),
            ("d_waterfish", "HT", "水煮鱼", "Boiled Fish in Chili Oil", "份"),
            ("d_cauliflower", "HT", "干锅花菜", "Dry-pot Cauliflower", "份"),
            ("d_steambass", "HT", "清蒸鲈鱼", "Steamed Sea Bass", "条"),
            ("d_cucumber", "LC", "拍黄瓜", "Smashed Cucumber", "份"),
            ("d_woodear", "LC", "凉拌木耳", "Wood Ear Salad", "份"),
            ("d_beef", "LC", "酱牛肉", "Braised Beef", "份"),
            ("d_soup", "TP", "例汤", "Soup of the Day", "例"),
            ("d_buddha", "TP", "佛跳墙", "Buddha Jumps the Wall", "盅"),
            ("d_coke", "YP", "可乐", "Cola", "听"),
            ("d_juice", "YP", "鲜榨橙汁", "Fresh Orange Juice", "杯"),
            ("d_rice", "XS", "米饭", "Steamed Rice", "碗"),
        ];

        var added = 0;
        for (var i = 0; i < items.Length; i++)
        {
            var (code, typeCode, zh, en, unit) = items[i];
            if (await db.DishItems.AnyAsync(x => x.StoreId == storeId && x.ItemCode == code, cancellationToken))
            {
                continue;
            }

            db.DishItems.Add(new DishItem
            {
                Uid = SeedIdentifiers.DishItem(code),
                StoreId = storeId,
                ItemCode = code,
                ItemName = Localized(DefaultLang, zh, "en-US", en),
                DishTypeId = SeedIdentifiers.DishType(typeCode),
                SaleMode = SaleMode.ByPiece,
                QtyStep = 1m,
                Unit = unit,
                StageStandardSeconds = DefaultStageStandardSeconds,
                IsEnabled = true,
                SortOrder = i,
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>
    /// 档口（7 个）：口径同原型 <c>admin.html</c>。
    /// 反选字段按 D1 规范格式 <c>,g1,g2,</c> 写类型白名单（三类全空会导致该档口不接任何品项）。
    /// </summary>
    private static async Task<int> SeedStationsAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        (string Code, string Zh, string En, string[] TypeCodes)[] stations =
        [
            ("ST-HTP01", "热菜切配1", "Hot Prep 1", ["HT"]),
            ("ST-HTC01", "热菜制作1", "Hot Line 1", ["HT"]),
            ("ST-HTC02", "热菜制作2", "Hot Line 2", ["HT"]),
            ("ST-LC01", "凉菜制作", "Cold Line", ["LC", "TP"]),
            ("ST-EXPO01", "总传菜", "Main Pass", ["HT", "LC", "TP", "YP", "XS"]),
            ("ST-BAR01", "吧台", "Bar", ["YP", "XS"]),
            ("ST-LCEXPO", "凉菜传菜", "Cold Pass", ["LC"]),
        ];

        var added = 0;
        for (var i = 0; i < stations.Length; i++)
        {
            var (code, zh, en, typeCodes) = stations[i];
            if (await db.Stations.AnyAsync(x => x.StoreId == storeId && x.StationCode == code, cancellationToken))
            {
                continue;
            }

            db.Stations.Add(new Station
            {
                Uid = SeedIdentifiers.Station(code),
                StoreId = storeId,
                StationCode = code,
                Name = Localized(DefaultLang, zh, "en-US", en),
                SortOrder = i,
                IncludeTypeIds = GuidList(typeCodes.Select(SeedIdentifiers.DishType)),
                IsEnabled = true,
                EnableVoice = true,
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>桌台（12 张，三个厅面）：一楼大厅 ka001~ka006、二楼包间 ka007~ka010、露台 ka011~ka012。</summary>
    private static async Task<int> SeedDiningTablesAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        (string Code, string Area, string Zh, string En, int Seats)[] tables =
        [
            ("ka001", SeedIdentifiers.AreaFirstFloorHall, "A 区 1 号桌", "Table A1", 4),
            ("ka002", SeedIdentifiers.AreaFirstFloorHall, "A 区 2 号桌", "Table A2", 4),
            ("ka003", SeedIdentifiers.AreaFirstFloorHall, "A 区 3 号桌", "Table A3", 4),
            ("ka004", SeedIdentifiers.AreaFirstFloorHall, "A 区 4 号桌", "Table A4", 6),
            ("ka005", SeedIdentifiers.AreaFirstFloorHall, "A 区 5 号桌", "Table A5", 6),
            ("ka006", SeedIdentifiers.AreaFirstFloorHall, "A 区 6 号桌", "Table A6", 8),
            ("ka007", SeedIdentifiers.AreaSecondFloorRoom, "包间 1", "Private room 1", 10),
            ("ka008", SeedIdentifiers.AreaSecondFloorRoom, "包间 2", "Private room 2", 10),
            ("ka009", SeedIdentifiers.AreaSecondFloorRoom, "包间 3", "Private room 3", 12),
            ("ka010", SeedIdentifiers.AreaSecondFloorRoom, "包间 4", "Private room 4", 12),
            ("ka011", SeedIdentifiers.AreaTerrace, "露台 1", "Terrace 1", 4),
            ("ka012", SeedIdentifiers.AreaTerrace, "露台 2", "Terrace 2", 4),
        ];

        var added = 0;
        for (var i = 0; i < tables.Length; i++)
        {
            var (code, area, zh, en, seats) = tables[i];
            if (await db.DiningTables.AnyAsync(x => x.StoreId == storeId && x.TableCode == code, cancellationToken))
            {
                continue;
            }

            db.DiningTables.Add(new DiningTable
            {
                Uid = SeedIdentifiers.DiningTable(code),
                StoreId = storeId,
                TableCode = code,
                TableName = Localized(DefaultLang, zh, "en-US", en),
                AreaName = area,
                SeatCount = seats,
                SortOrder = i,
                IsEnabled = true,
                IsAutoCreated = false,
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>
    /// 工序流程（<c>Workflow</c> 表，品类级 Scope = <c>Type</c>）：每个品类一行「切配 → 制作 → 传菜」。
    /// <para>DDL 的 <c>Workflow.Scope</c> 只有 <c>Item</c> / <c>Type</c> 两个取值，没有门店级行；门店默认口径由品类行承载。</para>
    /// </summary>
    private static async Task<int> SeedWorkflowsAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        string[] typeCodes = ["HT", "LC", "TP", "YP", "XS"];

        var added = 0;
        foreach (var typeCode in typeCodes)
        {
            var scopeId = SeedIdentifiers.DishType(typeCode);
            if (await db.Workflows.AnyAsync(
                    x => x.StoreId == storeId && x.Scope == "Type" && x.ScopeId == scopeId,
                    cancellationToken))
            {
                continue;
            }

            db.Workflows.Add(new Workflow
            {
                Uid = SeedIdentifiers.WorkflowForType(typeCode),
                StoreId = storeId,
                Scope = "Type",
                ScopeId = scopeId,
                StagePath = DefaultStagePath,
                StageStandardSeconds = DefaultStageStandardSeconds,
                IsEnabled = true,
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>
    /// 屏配置（5 块）：三道单工序屏 + 一块综合屏（全工序）+ 吧台屏。
    /// 综合屏按厅面限定（<c>TableAreaIds</c>），合并条件 7 项沿用 DDL 默认全开。
    /// </summary>
    private static async Task<int> SeedTerminalConfigsAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        (string Code, string Zh, string En, TerminalType Type, Stage? Role, string Stages, string? StationCodes, string? Areas)[] screens =
        [
            ("SCR-PREP-01", "切配屏1", "Prep Screen 1", TerminalType.Station, Stage.Prep, "Prep", "ST-HTP01,ST-LC01", null),
            ("SCR-COOK-01", "制作屏1", "Cook Screen 1", TerminalType.Station, Stage.Cook, "Cook", "ST-HTC01,ST-HTC02,ST-BAR01", null),
            ("SCR-EXPO-01", "传菜屏1", "Pass Screen 1", TerminalType.Station, Stage.Expo, "Expo", "ST-EXPO01,ST-LCEXPO", null),
            ("SCR-ALL-01", "大厅综合屏", "Hall Composite", TerminalType.Composite, null, DefaultStagePath, null, SeedIdentifiers.AreaFirstFloorHall),
            ("SCR-BAR-01", "吧台屏", "Bar Screen", TerminalType.Station, Stage.Cook, "Cook,Expo", "ST-BAR01", null),
        ];

        var added = 0;
        for (var i = 0; i < screens.Length; i++)
        {
            var (code, zh, en, type, role, stages, stationCodes, areas) = screens[i];
            if (await db.TerminalConfigs.AnyAsync(
                    x => x.StoreId == storeId && x.TerminalCode == code,
                    cancellationToken))
            {
                continue;
            }

            db.TerminalConfigs.Add(new TerminalConfig
            {
                Uid = SeedIdentifiers.TerminalConfig(code),
                StoreId = storeId,
                TerminalCode = code,
                TerminalName = Localized(DefaultLang, zh, "en-US", en),
                TerminalType = type,
                Role = role,
                VisibleStages = stages,
                StationIds = stationCodes is null ? null : GuidList(stationCodes.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(SeedIdentifiers.Station)),
                TableIds = null, // 空 = 该维不限（PRD v7.9）
                TableAreaIds = areas,
                BaseGroupMode = "TableMode",
                DefaultView = "BaseGroupView",
                CurrentLang = DefaultLang,
                PageSize = 20,

                // 合并条件①–⑦ 默认全开（PRD §2.3.2）
                Merge_DiffOrder = true,
                Merge_DiffFlavor = true,
                Merge_DineInTakeaway = true,
                Merge_ComboAndNormal = true,
                Merge_Timeout = true,
                Merge_Rush = true,
                Merge_Hold = true,

                // 每工序配菜合并（PRD v7.5）：待切配/待制作 分开，待传菜 合并
                Merge_Topping_Prep = false,
                Merge_Topping_Cook = false,
                Merge_Topping_Expo = true,

                EnableOperate = true,
                IsEnabled = true,
                EnableScreenWindowControls = false, // 默认关 = kiosk 固定屏（屏级独立开关）
                CardRows = 0, // 每卡行数：0 = 自动（默认）/ 1~4 = 固定行数
                PaneLayout = "Single", // V1 恒 Single（PRD §9.21）
                ConfigVersion = 1,
                AppliedConfigVersion = 0,
                StaffName = i < 3 ? "张师傅" : null,
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>语音播报模板（5 条，默认文案取自 PRD 04 §3.5.4）。</summary>
    private static async Task<int> SeedVoiceTemplatesAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        (string Kind, string Body, string Variables)[] templates =
        [
            ("Call", "{TableNo}桌，菜品已好", "{TableNo},{TableNos},{TableName},{DishNames},{DishCount},{GuestCount},{StoreName}"),
            ("AllDone", "{TableNo}桌，菜品已全部上齐", "{TableNo},{TableNos},{TableName},{DishCount},{GuestCount},{StoreName}"),
            ("Timeout", "{TableNo}桌，{DishName}已超时", "{TableNo},{TableNos},{TableName},{DishName},{DishNames},{GuestCount},{StoreName}"),
            ("Remind", "{TableNo}桌，请注意催菜", "{TableNo},{TableNos},{TableName},{DishNames},{GuestCount},{StoreName}"),
            ("SoldOut", "{DishName}已售完", "{DishName},{StoreName}"),
        ];

        var added = 0;
        foreach (var (kind, body, variables) in templates)
        {
            if (await db.VoiceTemplates.AnyAsync(
                    x => x.StoreId == storeId && x.TemplateKind == kind && x.Lang == DefaultLang,
                    cancellationToken))
            {
                continue;
            }

            db.VoiceTemplates.Add(new VoiceTemplate
            {
                Uid = SeedIdentifiers.VoiceTemplate(kind, DefaultLang),
                StoreId = storeId,
                TemplateKind = kind,
                Lang = DefaultLang,
                Body = body,
                Variables = variables,
                Version = 1,
                IsEnabled = true,
                CreatedAt = timestamp,
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>打印模板（3 条，变量取自 PRD 12 §16.5 三类模板的必用变量）。</summary>
    private static async Task<int> SeedPrintTemplatesAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        (string Kind, string Name, string BodyHtml, string Variables)[] templates =
        [
            (
                "ItemSlip",
                "划菜单（单条明细）",
                "<div class=\"slip\"><div class=\"table\">{{TableName}} · {{PosOrderNo}}</div><div class=\"dish\">{{DishNameWithTaste}} ×{{Qty}}{{Unit}}</div><div class=\"combo\">{{ComboLabel}}</div><div class=\"foot\">{{OperatorName}} {{PrintTime}} 第{{PrintIndex}}次</div></div>",
                "TableName,PosOrderNo,DishNameWithTaste,Qty,Unit,ComboLabel,OperatorName,PrintTime,PrintIndex"),
            (
                "ItemSummary",
                "品项汇总单",
                "<div class=\"summary\"><div class=\"dish\">{{DishName}} ({{TotalQty}})</div>{{Items}}<div class=\"foot\">{{ItemCount}} 个 · {{PrintTime}}</div></div>",
                "DishName,TotalQty,Items,ItemCount,PrintTime"),
            (
                "OrderSummary",
                "整单汇总单",
                "<div class=\"summary\"><div class=\"table\">{{TableName}} · {{PosOrderNo}}</div>{{Items}}<div class=\"foot\">{{ItemCount}} 个 · {{PrintTime}}</div></div>",
                "TableName,PosOrderNo,Items,ItemCount,PrintTime"),
        ];

        var added = 0;
        foreach (var (kind, name, bodyHtml, variables) in templates)
        {
            if (await db.PrintTemplates.AnyAsync(
                    x => x.StoreId == storeId && x.TemplateKind == kind && x.Lang == DefaultLang,
                    cancellationToken))
            {
                continue;
            }

            db.PrintTemplates.Add(new PrintTemplate
            {
                Uid = SeedIdentifiers.PrintTemplate(kind, DefaultLang),
                StoreId = storeId,
                TemplateName = name,
                TemplateKind = kind,
                TasteLayout = "OwnLine",
                Lang = DefaultLang,
                BodyHtml = bodyHtml,
                Variables = variables,
                Version = 1,
                IsDefault = true,
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>
    /// 账号：店长管理员 1 个（首装由初始化向导设密码，PRD §13.11.8 禁止默认口令）+ 操作员示例 1 个。
    /// 种子**不写任何口令哈希**——口令只由登录/向导流程按 PBKDF2/Argon2 写入，避免在数据层造密码。
    /// </summary>
    private static async Task<int> SeedUserAccountsAsync(
        KdsDbContext db,
        string storeId,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        var added = 0;

        if (!await db.UserAccounts.AnyAsync(
                x => x.StoreId == storeId && x.UserName == SeedIdentifiers.AdminUserName,
                cancellationToken))
        {
            db.UserAccounts.Add(new UserAccount
            {
                Uid = SeedIdentifiers.UserAccount(SeedIdentifiers.AdminUserName),
                StoreId = storeId,
                UserName = SeedIdentifiers.AdminUserName,
                DisplayName = "管理员",
                AccountType = "Admin",
                Role = "Owner",
                PasswordHash = null,
                PasswordSalt = null,
                PasswordIterations = null,
                MustChangePassword = true,
                IsEnabled = true,
                IsRosterVisible = false,
                Remark = "首装初始化向导设置密码（PRD §13.11.8）",
                Source = "Local",
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        if (!await db.UserAccounts.AnyAsync(
                x => x.StoreId == storeId && x.UserName == SeedIdentifiers.OperatorUserName,
                cancellationToken))
        {
            db.UserAccounts.Add(new UserAccount
            {
                Uid = SeedIdentifiers.UserAccount(SeedIdentifiers.OperatorUserName),
                StoreId = storeId,
                UserName = SeedIdentifiers.OperatorUserName,
                DisplayName = "张师傅",
                AccountType = "Operator",
                Role = null,
                MustChangePassword = false,
                IsEnabled = true,
                IsRosterVisible = true,
                Position = "切配",
                Remark = "演示操作员账号",
                Source = "Local",
                CreatedAt = timestamp,
                CreatedBy = "SeedData",
                UpdatedAt = timestamp,
                UpdatedBy = "SeedData",
            });

            added++;
        }

        return added;
    }

    /// <summary>构造 LocalizedText JSON（PRD 07 §9.16：<c>{"zh-CN":"宫保鸡丁","en-US":"…"}</c>，中文按原样 UTF-8 落库不做 \u 转义）。</summary>
    private static string Localized(string lang, string text, string secondLang, string secondText)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            [lang] = text,
            [secondLang] = secondText,
        };

        return JsonSerializer.Serialize(map, LocalizedTextJsonOptions);
    }

    /// <summary>构造 Id 列表（PRD 07 §9.9 / §9.10 规范格式 <c>,g1,g2,</c>）。</summary>
    private static string GuidList(IEnumerable<Guid> ids)
    {
        var builder = new System.Text.StringBuilder(",");
        foreach (var id in ids)
        {
            builder.Append(id.ToString("D", CultureInfo.InvariantCulture)).Append(',');
        }

        return builder.ToString();
    }
}

/// <summary>种子执行结果。</summary>
/// <param name="InsertedRows">本次实际新增的行数（0 = 已是种子态）。</param>
/// <param name="AlreadySeeded">是否无需写入（幂等命中）。</param>
public sealed record SeedResult(int InsertedRows, bool AlreadySeeded);
