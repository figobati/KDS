# KDS 前端测试工程（tests/web）

Playwright + 本机 Edge（`channel: 'msedge'`，不下载浏览器）驱动 `docs/ProtoType/app.html`，
被测对象是**真 Kds.Api 实例**（隔离端口 + 隔离 SQLite，自动起停）。

## 环境要求

- Node 26（`node --version`）
- .NET 10 SDK（`dotnet --version`）
- 本机已安装 Microsoft Edge（`channel: 'msedge'` 走系统 Edge，`npx playwright install` **不需要**）

## 安装 / 运行

```bash
# 首次安装依赖（只装 @playwright/test，不下载浏览器）
npm install --prefix tests/web

# 跑全部前端用例（自动起停隔离宿主）
npm test --prefix tests/web

# 只跑某个用例文件 / 调试
npx --prefix tests/web playwright test e2e/split-button.spec.ts
npx --prefix tests/web playwright test --headed
npx --prefix tests/web playwright show-report
```

> **硬约束（AGENTS.md）：以后任何改动 `docs/ProtoType/app.html`（及 `app.css`）的卡，提交前必须跑
> `npm test --prefix tests/web` 且全绿。** 每个用例的「测试案例」写在卡面，用例名与 `e2e/*.spec.ts` 的
> `test.describe` / `test` 标题一一对应。

## 隔离宿主约定（不碰 :5000 与 data/kds.db）

`global-setup.ts` 负责起宿主，`global-teardown.ts` 负责停宿主：

| 项 | 约定 |
|---|---|
| 端口 | `5177`（可用 `KDS_WEB_PORT` 覆盖；起宿主前先探测端口必须空闲，被占用直接报错，不会误连别的实例） |
| 数据目录 | `tests/web/.tmp/data/`（每次运行**先清空重建**，全新 SQLite 自动迁移 + 种子；`.tmp/` 已 gitignore） |
| 数据库 | `tests/web/.tmp/data/kds.db`（**绝不读写** 仓库根 `data/kds.db`） |
| 日志 | `tests/web/.tmp/host.stdout.log`、`tests/web/.tmp/host.stderr.log` |
| 宿主参数 | `KDS_Kds__Port=5177`、`KDS_Kds__RuntimeProfile=Console`、`KDS_Kds__UseWindowsService=false`、`KDS_Kds__DataRoot=<.tmp/data>`、`KDS_Kds__DatabasePath=<.tmp/data/kds.db>`、`KDS_Kds__StaticRoot=<repo>/docs/ProtoType`、`KDS_Kds__SeedDemoOrders=false`（演示订单关闭，数据全由用例 `POST /api/Pos/Events` 造） |
| 可执行文件 | `src/Kds.Api/bin/Release/net10.0/Kds.Api.exe`；不存在或 `src/` 下有更新的 `.cs`/`.csproj` 时先 `dotnet build src/Kds.Api/Kds.Api.csproj -c Release`（`KDS_WEB_REBUILD=1` 强制重编） |
| 用例结束 | `global-teardown.ts` 结束 Kds.Api 进程并等待 :5177 释放；`.tmp/data` 保留供排查，下次运行开头清空 |
| 默认终端 | `?terminal=` 缺省用种子「大厅综合屏 SCR-ALL-01」`2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a`（可见一楼大厅 ka001–ka006，三道工序） |

## 用例数据约定（不依赖人工点）

- 所有订单都由用例调 `POST /api/Pos/Events` 造 `Order.Create`（`e2e/helpers/pos.ts` 的 `createOrder`），
  桌台 Id 用种子派生值（`e2e/helpers/ids.ts`，与 `Kds.Infrastructure.Seed.SeedIdentifiers` 同算法）。
- 每个 spec 独占桌台，互不干扰；`workers: 1` 串行执行：
  - `topbar-refresh.spec.ts` → ka001 / ka002（搜索过滤），刷新用例不造数
  - `rail-actions.spec.ts` → ka003（按钮与勾选态）、ka004（部分划弹窗 2 份 + 校验）
  - `split-button.spec.ts` → ka005（整桌划）、ka006（切回选中划只划勾中行）
- `npm test` 每次都是全新库，用例可重复跑；**不要**在已有脏数据的库上直接重跑（实现在 `global-setup` 已保证）。

## 目录

```
tests/web/
├─ playwright.config.ts    # headless / 1366×768 / msedge / baseURL=127.0.0.1:5177 / globalSetup+Teardown
├─ global-setup.ts         # 清 .tmp → 确保 Release 产物 → 起 Kds.Api → 等 /ActiveItems 就绪
├─ global-teardown.ts      # 停 Kds.Api 并等端口释放
├─ support/env.ts          # 端口 / 路径 / 默认终端 常量
├─ e2e/
│  ├─ helpers/ids.ts       # 种子桌台 / 品项 / 终端 GUID
│  ├─ helpers/pos.ts       # Order.Create 造数、打开作业屏、搜索/选桌等页面助手
│  ├─ helpers/fixtures.ts  # 断言无未捕获 pageerror 的 test 扩展
│  ├─ topbar-refresh.spec.ts   # A 顶栏刷新 / 搜索焦点（t_e67c15fa）
│  ├─ rail-actions.spec.ts     # B 右栏操作 / 部分划（t_46fd4433）
│  └─ split-button.spec.ts     # C 分裂按钮（t_5c34afdf）
└─ .tmp/                   # 运行时数据目录（gitignore）
```

## 已有用例（首批，覆盖 3 张已合入前端卡）

| 文件 | 卡 | 用例 |
|---|---|---|
| `topbar-refresh.spec.ts` | t_e67c15fa | 加载后 `document.activeElement` 是 `.wk-q`；输入关键字列表只剩匹配项（+ 无匹配空态）；点 `#wkRefreshBtn` 恰好发出一次 `GET /ActiveItems` |
| `rail-actions.spec.ts` | t_46fd4433 | 桌台右栏底部是 叫号 / 分裂按钮（选中划）/ 部分划、无「催菜」；点明细行进入选中态、勾 1 行部分划可点、勾 2 行禁用；部分划弹窗带数字键盘、清空/0/超剩余 → 确定禁用并提示、输 2 → 确定 → `POST /Bump` 且 Qty=2 → 该行 ×3 变 ×1 |
| `split-button.spec.ts` | t_5c34afdf | 默认文案「选中划」+ 未勾选禁用；箭头弹出菜单（选中划/整桌划，当前项 `aria-checked=true`）；ESC / 点菜单外关闭；选「整桌划」→ 文案与 `data-act` 变 `twhole`（不执行划单）→ 点主体发出整桌 3 次 `/Bump`（Qty=各行剩余）；换桌后切回「选中划」→ 只划勾中的 1 行 |

## 失败排查

- 失败用例的截图 / trace 在 `tests/web/test-results/`（已 gitignore）。
- 宿主日志：`tests/web/.tmp/host.stdout.log`（Kds.Api 控制台日志，GBK 编码）、`host.stderr.log`。
- 端口被占用：`netstat -ano | grep 5177`，多半是上一次宿主没停干净（`global-teardown` 会强杀兜底）。
