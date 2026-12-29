import * as crypto from 'node:crypto';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { APIRequestContext, Page, expect } from '@playwright/test';
import { DatabaseSync } from 'node:sqlite';
import { DATA_ROOT } from '../../support/env';
import { TERMINAL_ID } from './ids';

/** 隔离宿主 SQLite（tests/web/.tmp/data/kds.db；由 global-setup 启动的 Kds.Api 使用）。 */
export const DB_PATH = path.join(DATA_ROOT, 'kds.db');
export const STORE_ID = '123';

/** 与 EF Core SQLite 写入格式一致的时间文本（yyyy-MM-dd HH:mm:ss+08:00）。 */
export function dbNow(date: Date = new Date()): string {
  const pad = (n: number): string => String(Math.abs(n)).padStart(2, '0');
  const off = -date.getTimezoneOffset();
  const sign = off >= 0 ? '+' : '-';
  return (
    `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ` +
    `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}` +
    `${sign}${pad(Math.floor(Math.abs(off) / 60))}:${pad(Math.abs(off) % 60)}`
  );
}

function withDb<T>(fn: (db: DatabaseSync) => T): T {
  const db = new DatabaseSync(DB_PATH);
  db.exec('PRAGMA busy_timeout = 8000');
  try {
    return fn(db);
  } finally {
    db.close();
  }
}

export function dbRun(sql: string, params: Array<string | number | null> = []): void {
  withDb((db) => {
    db.prepare(sql).run(...params);
  });
}

export function dbAll<T = Record<string, unknown>>(
  sql: string,
  params: Array<string | number | null> = [],
): T[] {
  return withDb((db) => db.prepare(sql).all(...params) as unknown as T[]);
}

export function dbGet<T = Record<string, unknown>>(
  sql: string,
  params: Array<string | number | null> = [],
): T | undefined {
  return dbAll<T>(sql, params)[0];
}

/** 本地营业日：BusinessDayStartHour=6（种子口径）。 */
export function businessToday(): string {
  const d = new Date();
  const pad = (n: number): string => String(n).padStart(2, '0');
  const b = new Date(d);
  if (d.getHours() < 6) {
    b.setDate(b.getDate() - 1);
  }
  return `${b.getFullYear()}-${pad(b.getMonth() + 1)}-${pad(b.getDate())}`;
}

export function shiftDate(ymd: string, days: number): string {
  const [y, m, d] = ymd.split('-').map(Number);
  const dt = new Date(y, m - 1, d + days);
  const pad = (n: number): string => String(n).padStart(2, '0');
  return `${dt.getFullYear()}-${pad(dt.getMonth() + 1)}-${pad(dt.getDate())}`;
}

/**
 * 建 / 改管理端账号（与 Kds.Core.Auth.PasswordHasher 同算法：PBKDF2-HMAC-SHA256 / 210000 次 / 32 字节）。
 * 种子 admin 首装无口令（MustChangePassword=true），E2E 直接写入测试库让真实登录端点可用。
 */
export function ensureAdminAccount(userName: string, password: string, role: string, displayName: string): void {
  const salt = crypto.randomBytes(16);
  const derived = crypto.pbkdf2Sync(password, salt, 210_000, 32, 'sha256');
  const hash = 'pbkdf2-sha256$' + derived.toString('base64');
  const saltB64 = salt.toString('base64');
  const now = dbNow();
  const existing = dbGet<{ Uid: string }>(
    'SELECT Uid FROM UserAccount WHERE StoreId = ? AND UserName = ?',
    [STORE_ID, userName],
  );
  if (existing) {
    dbRun(
      'UPDATE UserAccount SET DisplayName=?, AccountType=?, Role=?, PasswordHash=?, PasswordSalt=?, PasswordIterations=?, MustChangePassword=0, IsEnabled=1, IsDeleted=0, UpdatedAt=? WHERE Uid=?',
      [displayName, 'Admin', role, hash, saltB64, 210_000, now, existing.Uid],
    );
    return;
  }
  dbRun(
    `INSERT INTO UserAccount (Uid,StoreId,UserName,DisplayName,AccountType,Role,PasswordHash,PasswordSalt,PasswordIterations,
      MustChangePassword,IsEnabled,IsRosterVisible,Source,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted)
     VALUES (?,?,?,?,?,?,?,?,?,0,1,0,'Local',?,?,?,?,0)`,
    [
      crypto.randomUUID().toUpperCase(),
      STORE_ID,
      userName,
      displayName,
      'Admin',
      role,
      hash,
      saltB64,
      210_000,
      now,
      'e2e',
      now,
      'e2e',
    ],
  );
}

/** 管理端登录（真实 POST /api/Auth/Login）；等待外壳导航出现。 */
export async function adminLogin(page: Page, userName: string, password: string): Promise<void> {
  await page.goto('/admin.html');
  await expect(page.locator('#lgUser')).toBeVisible();
  await page.locator('#lgUser').fill(userName);
  await page.locator('#lgPass').fill(password);
  await page.locator('[data-act="login"]').click();
  await expect(page.locator('.adm-side')).toBeVisible({ timeout: 15_000 });
  await expect(page.locator('.adm-nav-item').first()).toBeVisible();
}

/** 点侧栏导航到指定页面。 */
export async function navTo(page: Page, view: string): Promise<void> {
  const item = page.locator(`.adm-side [data-act="nav"][data-v="${view}"]`);
  await expect(item).toBeVisible();
  await item.click();
}

export interface CreatedPosOrder {
  eventId: string;
  posOrderNo: string;
  orderId: string;
  detailIds: string[];
}

let seq = 0;

/** 在任意桌台造一张真订单（POST /api/Pos/Events · Order.Create），返回事件与明细 Id。 */
export async function createOrderOnTable(
  request: APIRequestContext,
  tableCode: string,
  tableUid: string,
  lines: Array<{ ItemCode: string; DishName: string; Qty: number }>,
): Promise<CreatedPosOrder> {
  const now = new Date();
  const pad = (n: number): string => String(Math.abs(n)).padStart(2, '0');
  const off = -now.getTimezoneOffset();
  const sign = off >= 0 ? '+' : '-';
  const iso =
    `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}` +
    `T${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}` +
    `${sign}${pad(Math.floor(Math.abs(off) / 60))}:${pad(Math.abs(off) % 60)}`;
  const eventId = crypto.randomUUID();
  const posOrderNo = `ADM-${tableCode}-${Date.now()}-${++seq}`;
  const event = {
    EventId: eventId,
    EventType: 'Order.Create',
    PosSource: 'SelfPos01',
    StoreId: STORE_ID,
    Timestamp: iso,
    ProtocolVersion: '1.0',
    Payload: {
      PosOrderNo: posOrderNo,
      OrderType: 'DineIn',
      GuestCount: 4,
      OrderCreateTime: iso,
      IsSharedTable: false,
      Tables: [{ TableId: tableUid, TableCode: tableCode, SortOrder: 1, AreaName: '二楼包间' }],
      Lines: lines.map((line, index) => ({
        LineNo: index + 1,
        ItemCode: line.ItemCode,
        DishName: line.DishName,
        Qty: line.Qty,
      })),
    },
  };
  const res = await request.post('/api/Pos/Events', { data: event });
  const body = (await res.json()) as {
    ErrorCode?: string;
    OrderId?: string;
    DetailIds?: string[];
    DetailCount?: number;
  };
  expect(res.status(), `Order.Create 失败：${JSON.stringify(body)}`).toBe(200);
  expect(body.ErrorCode, `Order.Create 失败：${JSON.stringify(body)}`).toBe('OK');
  return { eventId, posOrderNo, orderId: body.OrderId!, detailIds: body.DetailIds! };
}

/** 取桌台 Uid（任意厅面；ka007–ka012 不在大厅综合屏 TableAreaIds 内，不会污染作业屏用例）。 */
export function tableUidOf(tableCode: string): string {
  const row = dbGet<{ Uid: string }>(
    'SELECT Uid FROM DiningTable WHERE StoreId = ? AND TableCode = ?',
    [STORE_ID, tableCode],
  );
  if (!row) {
    throw new Error(`找不到桌台 ${tableCode}`);
  }
  return row.Uid;
}

/**
 * 删掉一张测试订单的主库行（明细 + 头），避免影响后续用例。
 * 注意：EF/Microsoft.Data.Sqlite 把 Guid 存成**大写** TEXT，接口 JSON 返回小写 Guid；
 * SQLite 文本比较区分大小写，这里统一转大写才命中。
 */
export function deleteOrderRows(orderId: string): void {
  const id = orderId.toUpperCase();
  // FK 约束（ON DELETE RESTRICT）：先删子表 OrderDetailStageLog → OrderDetail、OrderTableRel → OrderHeader
  dbRun(
    'DELETE FROM OrderDetailStageLog WHERE DetailId IN (SELECT DetailId FROM OrderDetail WHERE OrderId = ?)',
    [id],
  );
  dbRun('DELETE FROM OrderDetail WHERE OrderId = ?', [id]);
  dbRun('DELETE FROM OrderTableRel WHERE OrderId = ?', [id]);
  dbRun('DELETE FROM OrderHeader WHERE OrderId = ?', [id]);
}

/** 卷月内最后一个营业日（yyyy-MM-dd）。 */
export function monthLastDay(month: string): string {
  const [y, m] = month.split('-').map(Number);
  const d = new Date(y, m, 0);
  const pad = (n: number): string => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

export interface ArchiveScenario {
  month: string;
  from: string;
  to: string;
  volumePath: string;
}

/**
 * 造一卷真实可读的归档卷（模拟封卷完成）：
 *   ① 卷文件 `{数据根}/archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db`；
 *   ② 表结构取自「主库 sqlite_master 的 OrderHeader/OrderDetail/OperationLog DDL」+ 卷独有的 ArchiveMeta；
 *   ③ 把主库里 `sourceOrderId` 的头/明细整体复制进卷，营业日改成 `businessDate`（卷月内），
 *      可选从主库删掉该订单（模拟已 MOVE 走 → 只能从卷查）；
 *   ④ 写 ArchiveMeta（SchemaVersion=1、SealedAt）与主库 ArchiveVolume 行（Status=Sealed）。
 */
export function createArchiveVolumeWithOrder(
  month: string,
  sourceOrderId: string,
  businessDate: string,
  options: { removeFromMain?: boolean } = {},
): ArchiveScenario {
  const [yyyy] = month.split('-');
  const dir = path.join(DATA_ROOT, 'archive', yyyy, month);
  fs.mkdirSync(dir, { recursive: true });
  const volumePath = path.join(dir, `orders-${month}.db`);
  if (fs.existsSync(volumePath)) {
    fs.rmSync(volumePath);
  }

  const main = new DatabaseSync(DB_PATH);
  const vol = new DatabaseSync(volumePath);
  let detailCount = 0;
  try {
    main.exec('PRAGMA busy_timeout = 8000');
    const tables = ['OrderHeader', 'OrderDetail', 'OperationLog'];
    for (const table of tables) {
      const def = main
        .prepare("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = ?")
        .get(table) as { sql?: string } | undefined;
      if (!def?.sql) {
        throw new Error(`主库缺少表定义 ${table}`);
      }
      vol.exec(def.sql);
    }
    vol.exec(
      `CREATE TABLE ArchiveMeta (
         VolumeMonth TEXT NOT NULL PRIMARY KEY,
         SchemaVersion INTEGER NOT NULL,
         SealedAt TEXT,
         RowCountOrder INTEGER,
         RowCountDetail INTEGER,
         Checksum TEXT,
         KdsVersion TEXT)`,
    );

    const copyTable = (table: string, whereCol: string, key: string): number => {
      const colInfo = main.prepare(`PRAGMA table_info("${table}")`).all() as Array<{ name: string }>;
      const cols = colInfo.map((c) => c.name);
      // Guid 主键在 SQLite 里是大写 TEXT，接口返回小写 → 查询参数统一大写
      const keyParam = /^[0-9a-f-]{36}$/i.test(key) ? key.toUpperCase() : key;
      const rows = main.prepare(`SELECT * FROM "${table}" WHERE "${whereCol}" = ?`).all(keyParam) as Array<
        Record<string, string | number | null>
      >;
      const insert = vol.prepare(
        `INSERT INTO "${table}" (${cols.map((c) => `"${c}"`).join(', ')}) VALUES (${cols
          .map(() => '?')
          .join(', ')})`,
      );
      for (const row of rows) {
        row['BusinessDate'] = businessDate;
        insert.run(...cols.map((c) => (row[c] === undefined ? null : row[c])));
      }
      return rows.length;
    };

    const headerCount = copyTable('OrderHeader', 'OrderId', sourceOrderId);
    if (headerCount === 0) {
      throw new Error(`主库找不到订单 ${sourceOrderId}`);
    }
    detailCount = copyTable('OrderDetail', 'OrderId', sourceOrderId);
  } finally {
    vol.close();
    main.close();
  }

  const now = dbNow();
  const vol2 = new DatabaseSync(volumePath);
  try {
    vol2
      .prepare(
        'INSERT INTO ArchiveMeta (VolumeMonth, SchemaVersion, SealedAt, RowCountOrder, RowCountDetail, Checksum, KdsVersion) VALUES (?,?,?,?,?,?,?)',
      )
      .run(month, 1, now, 1, detailCount, 'a'.repeat(64), 'e2e');
  } finally {
    vol2.close();
  }

  const fileName = `orders-${month}.db`;
  const filePath = `archive/${yyyy}/${month}/${fileName}`;
  const sizeBytes = fs.statSync(volumePath).size;
  const from = `${month}-01`;
  const to = monthLastDay(month);
  dbRun(
    `INSERT INTO ArchiveVolume (Uid, StoreId, VolumeMonth, BusinessDateFrom, BusinessDateTo, FileName, FilePath,
       Engine, RowCount, SizeBytes, Checksum, Status, LastMovedBusinessDate, SealedAt, CreatedAt, UpdatedAt)
     VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)`,
    [
      crypto.randomUUID().toUpperCase(),
      STORE_ID,
      month,
      from,
      to,
      fileName,
      filePath,
      'Sqlite',
      detailCount,
      sizeBytes,
      'a'.repeat(64),
      'Sealed',
      businessDate,
      now,
      now,
      now,
    ],
  );

  if (options.removeFromMain !== false) {
    deleteOrderRows(sourceOrderId);
  }
  return { month, from, to, volumePath };
}

/** 某桌台上仍处于 Active 关联的订单号（用于 beforeAll 清理上次失败残留，避免 TABLE_OCCUPIED）。 */
export function activeOrderNoOnTable(tableCode: string): string | null {
  const row = dbGet<{ PosOrderNo: string }>(
    `SELECT h.PosOrderNo FROM OrderTableRel r
       JOIN OrderHeader h ON h.OrderId = r.OrderId
       JOIN DiningTable t ON t.Uid = r.TableId
      WHERE t.TableCode = ? AND r.Status = 'Active' AND r.IsDeleted = 0 AND t.IsDeleted = 0
      LIMIT 1`,
    [tableCode],
  );
  return row?.PosOrderNo ?? null;
}

/**
 * 通过 POS 事件 Order.Cancel 取消测试订单：走真接口，DB 与 Master 内存投影同步清零，
 * 后续用例可重新占用该桌台（直接删 DB 行会留下投影里的「进行中订单」→ TABLE_OCCUPIED）。
 */
export async function cancelOrderOnPos(request: APIRequestContext, posOrderNo: string): Promise<void> {
  const now = new Date();
  const pad = (n: number): string => String(Math.abs(n)).padStart(2, '0');
  const off = -now.getTimezoneOffset();
  const sign = off >= 0 ? '+' : '-';
  const iso =
    `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}` +
    `T${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}` +
    `${sign}${pad(Math.floor(Math.abs(off) / 60))}:${pad(Math.abs(off) % 60)}`;
  const res = await request.post('/api/Pos/Events', {
    data: {
      EventId: crypto.randomUUID(),
      EventType: 'Order.Cancel',
      PosSource: 'SelfPos01',
      StoreId: STORE_ID,
      Timestamp: iso,
      ProtocolVersion: '1.0',
      Payload: { PosOrderNo: posOrderNo },
    },
  });
  const body = (await res.json()) as { ErrorCode?: string };
  expect(res.status(), `Order.Cancel 失败：${JSON.stringify(body)}`).toBe(200);
  expect(body.ErrorCode, `Order.Cancel 失败：${JSON.stringify(body)}`).toBe('OK');
}

/**
 * 触发 Master 重载内存投影（把直接改 DB 的跨日标记刷进 ActiveItems）：
 * 复用屏端窄写 PUT /api/Terminal/{id}/CardRows（CardRows 1 → 0，值变化才重载；结束后恢复默认 0）。
 */
export async function reloadBoardProjection(request: APIRequestContext): Promise<void> {
  for (const cardRows of [1, 0]) {
    const res = await request.put(`/api/Terminal/${TERMINAL_ID}/CardRows`, { data: { CardRows: cardRows } });
    const body = (await res.json()) as { ErrorCode?: string; CardRows?: number };
    expect(res.status(), `重载投影失败：${JSON.stringify(body)}`).toBe(200);
    expect(body.ErrorCode).toBe('OK');
  }
}

/** 写一条「营业日已切换」OperationLog（触发 CrossDay SwitchPrompt 的条件之一）。 */
export function insertBusinessDaySwitchLog(businessDate: string, operatorName = 'System'): string {
  const now = dbNow();
  const uid = crypto.randomUUID().toUpperCase();
  dbRun(
    `INSERT INTO OperationLog (Uid, StoreId, OperatorName, Action, Result, AfterState, BusinessDate, OccurredAt, CreatedAt, IsUndoable)
     VALUES (?,?,?,?,?,?,?,?,?,0)`,
    [uid, STORE_ID, operatorName, 'BusinessDaySwitch', 'Success', `init:${businessDate}`, businessDate, now, now],
  );
  return uid;
}

