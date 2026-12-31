import { randomUUID } from 'node:crypto';
import { APIRequestContext, Page, expect } from '@playwright/test';
import { HOST_BASE_URL } from '../../support/env';
import { DISH, STORE_ID, TABLES, TERMINAL_ID } from './ids';

/** POST /api/Pos/Events · Order.Create 的一条明细（套餐子项字段按需要带，普通行不带）。 */
export interface OrderLine {
  ItemCode: string;
  DishName: string;
  Qty: number;
  IsComboItem?: boolean;
  ComboNo?: string;
  ComboName?: string;
  ComboSeq?: number;
  ComboItemTotal?: number;
}

/** Order.Create 的响应（只取用例关心的字段）。 */
export interface CreatedOrder {
  posOrderNo: string;
  orderId: string;
  detailIds: string[];
}

/** ActiveItems 的一行（只取用例关心的字段）。 */
export interface ActiveDetail {
  DetailId: string;
  OrderId: string;
  TableId: string;
  TableNo: string;
  DishName: string;
  Qty: number;
  RemainingQty: number;
  Stage: string;
  Version: number;
  SaleMode?: string | null;
  IsComboItem?: boolean;
  ComboNo?: string | null;
  ComboName?: string | null;
  ComboSeq?: number | null;
  MergeKey?: string;
}

let orderSeq = 0;

/** 用例用 DiningTable.Sync 自建的测试桌台（TableCode → TableId）；不动种子 6 张桌，避免 spec 间互相干扰。 */
const syncedTables: Record<string, string> = {};

/** 经 DiningTable.Sync 在「一楼大厅」建一张测试桌台（大厅综合屏可见）；返回 TableId。
 *  sortOrder = 桌台排序号（DiningTable.SortOrder，默认 90；排序用例可传 1/3/5 等）；
 *  tableName = 桌台展示名（DiningTable.TableName，默认 `测试桌 ${tableCode}`；「按桌台名」用例传不同名）。 */
export async function syncTable(
  request: APIRequestContext,
  tableCode: string,
  areaName = '一楼大厅',
  sortOrder = 90,
  tableName = `测试桌 ${tableCode}`,
): Promise<string> {
  const tableId = randomUUID();
  const now = isoWithOffset();
  const event = {
    EventId: randomUUID(),
    EventType: 'DiningTable.Sync',
    PosSource: 'SelfPos01',
    StoreId: STORE_ID,
    Timestamp: now,
    ProtocolVersion: '1.0',
    Payload: {
      Tables: [
        {
          TableId: tableId,
          ExternalTableId: `EXT-${tableCode}`,
          TableCode: tableCode,
          TableName: { 'zh-CN': tableName },
          AreaName: areaName,
          SeatCount: 4,
          SortOrder: sortOrder,
          IsEnabled: true,
        },
      ],
    },
  };
  const response = await request.post(`${HOST_BASE_URL}/api/Pos/Events`, { data: event });
  const body = (await response.json()) as { ErrorCode?: string; ErrorMessage?: string };
  expect(response.status(), `DiningTable.Sync 失败：${JSON.stringify(body)}`).toBe(200);
  expect(body.ErrorCode, `DiningTable.Sync 失败：${JSON.stringify(body)}`).toBe('OK');
  syncedTables[tableCode] = tableId;
  return tableId;
}

/** 经 Menu.Sync 建 / 改一个测试品项（称重菜 SaleMode=ByWeight + 步长）。 */
export async function syncDish(
  request: APIRequestContext,
  dish: { ItemCode: string; DishName: string; SaleMode?: 'ByPiece' | 'ByWeight'; QtyStep?: number; Unit?: string },
): Promise<void> {
  const now = isoWithOffset();
  const item: Record<string, unknown> = {
    ItemCode: dish.ItemCode,
    ItemName: { 'zh-CN': dish.DishName },
    TypeCode: 'HT',
    IsEnabled: true,
  };
  if (dish.SaleMode) item.SaleMode = dish.SaleMode;
  if (dish.QtyStep !== undefined) item.QtyStep = dish.QtyStep;
  if (dish.Unit) item.Unit = dish.Unit;
  const event = {
    EventId: randomUUID(),
    EventType: 'Menu.Sync',
    PosSource: 'SelfPos01',
    StoreId: STORE_ID,
    Timestamp: now,
    ProtocolVersion: '1.0',
    Payload: { Items: [item] },
  };
  const response = await request.post(`${HOST_BASE_URL}/api/Pos/Events`, { data: event });
  const body = (await response.json()) as { ErrorCode?: string; ErrorMessage?: string };
  expect(response.status(), `Menu.Sync 失败：${JSON.stringify(body)}`).toBe(200);
  expect(body.ErrorCode, `Menu.Sync 失败：${JSON.stringify(body)}`).toBe('OK');
}

/** 带本地时区偏移的 ISO 8601（接口层要求带时区；OrderCreateTime 须落在接收时刻 96h 内）。 */
export function isoWithOffset(date: Date = new Date()): string {
  const pad = (n: number): string => String(Math.abs(n)).padStart(2, '0');
  const offsetMin = -date.getTimezoneOffset();
  const sign = offsetMin >= 0 ? '+' : '-';
  const hh = pad(Math.floor(Math.abs(offsetMin) / 60));
  const mm = pad(Math.abs(offsetMin) % 60);
  return (
    `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}` +
    `T${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}${sign}${hh}:${mm}`
  );
}

/**
 * 用真接口造一张有明细的桌台：POST /api/Pos/Events · Order.Create。
 * 一行 = 一个 POS LineNo（不合并同品项多行），全部落在初始工序 Prep。
 */
export async function createOrder(
  request: APIRequestContext,
  tableCode: string,
  lines: OrderLine[],
): Promise<CreatedOrder> {
  const tableId = syncedTables[tableCode] ?? (TABLES as Record<string, string>)[tableCode];
  if (!tableId) {
    throw new Error(`未知桌台 ${tableCode}`);
  }
  const posOrderNo = `WEB-${tableCode}-${Date.now()}-${++orderSeq}`;
  const now = isoWithOffset();
  const event = {
    EventId: randomUUID(),
    EventType: 'Order.Create',
    PosSource: 'SelfPos01',
    StoreId: STORE_ID,
    Timestamp: now,
    ProtocolVersion: '1.0',
    Payload: {
      PosOrderNo: posOrderNo,
      OrderType: 'DineIn',
      GuestCount: 4,
      OrderCreateTime: now,
      IsSharedTable: false,
      Tables: [{ TableId: tableId, TableCode: tableCode, SortOrder: 1, AreaName: '一楼大厅' }],
      Lines: lines.map((line, index) => {
        const item: Record<string, unknown> = {
          LineNo: index + 1,
          ItemCode: line.ItemCode,
          DishName: line.DishName,
          Qty: line.Qty,
        };
        if (line.IsComboItem !== undefined) item.IsComboItem = line.IsComboItem;
        if (line.ComboNo !== undefined) item.ComboNo = line.ComboNo;
        if (line.ComboName !== undefined) item.ComboName = line.ComboName;
        if (line.ComboSeq !== undefined) item.ComboSeq = line.ComboSeq;
        if (line.ComboItemTotal !== undefined) item.ComboItemTotal = line.ComboItemTotal;
        return item;
      }),
    },
  };

  const response = await request.post(`${HOST_BASE_URL}/api/Pos/Events`, { data: event });
  const body = (await response.json()) as {
    ErrorCode?: string;
    ErrorMessage?: string;
    OrderId?: string;
    PosOrderNo?: string;
    DetailIds?: string[];
    DetailCount?: number;
  };
  expect(response.status(), `Order.Create 失败：${JSON.stringify(body)}`).toBe(200);
  expect(body.ErrorCode, `Order.Create 失败：${JSON.stringify(body)}`).toBe('OK');
  expect(body.DetailCount).toBe(lines.length);
  expect(body.DetailIds).toHaveLength(lines.length);
  return { posOrderNo, orderId: body.OrderId!, detailIds: body.DetailIds! };
}

/** 读大堂综合屏的 ActiveItems 投影。 */
export async function fetchActiveDetails(request: APIRequestContext): Promise<ActiveDetail[]> {
  const response = await request.get(`/api/Terminal/${TERMINAL_ID}/ActiveItems`);
  const body = (await response.json()) as { ErrorCode?: string; Details?: ActiveDetail[] };
  expect(response.status()).toBe(200);
  expect(body.ErrorCode).toBe('OK');
  return body.Details ?? [];
}

/** 按桌号 + 菜名在 ActiveItems 里定位 DetailId（用于点右栏特定行）。 */
export async function findDetailId(
  request: APIRequestContext,
  tableNo: string,
  dishName: string,
): Promise<string> {
  const details = await fetchActiveDetails(request);
  const row = details.find((d) => d.TableNo === tableNo && d.DishName === dishName);
  if (!row) {
    throw new Error(`ActiveItems 里找不到 ${tableNo} / ${dishName}（现有：${details.map((d) => `${d.TableNo}:${d.DishName}`).join(', ')}）`);
  }
  return row.DetailId;
}

/** 打开作业屏并等首批数据落地（`.kds-boot` 占位消失 = 首次 /ActiveItems 已应用）。
 *  第二参：工序页签（缺省由 pickBusiestStage 自动挑「待处理行最多」的工序，跨用例会被推进后的行带偏）；
 *  以 `/` 开头时视为完整 URL（如 `/app.html?poll=600000`）。 */
export async function openBoard(page: Page, stageOrUrl?: string): Promise<void> {
  const url = !stageOrUrl
    ? '/app.html'
    : stageOrUrl.startsWith('/')
      ? stageOrUrl
      : `/app.html?stage=${encodeURIComponent(stageOrUrl)}`;
  await page.goto(url);
  await expect(page.locator('.wk-top')).toBeVisible();
  await expect(page.locator('.kds-boot')).toHaveCount(0, { timeout: 30_000 });
  await expect(page.locator('.wk-kbdock .wk-q')).toBeVisible();
}

/** 在底座搜索框里输入关键字（走真实键盘事件；重绘后焦点回到搜索框、值保留）。 */
export async function setSearch(page: Page, text: string): Promise<void> {
  const input = page.locator('.wk-kbdock .wk-q');
  await expect(input).toBeVisible();
  await input.click();
  await page.keyboard.press('Control+A');
  await page.keyboard.press('Backspace');
  if (text.length > 0) {
    await page.keyboard.insertText(text);
  }
  await expect(page.locator('.wk-kbdock .wk-q')).toHaveValue(text);
}

/** 桌台卡定位器。 */
export function tableCard(page: Page, tableNo: string) {
  return page.locator(`#cards .wk-card.v2card[data-v="${tableNo}"]`);
}

/** 点桌台卡卡头选中该桌，等右栏头显示桌号。 */
export async function selectTable(page: Page, tableNo: string): Promise<void> {
  const card = tableCard(page, tableNo);
  await expect(card).toBeVisible();
  await card.locator('.wk-card-hd').click();
  await expect(page.locator('.wk-detail .wk-detail-hd .no')).toHaveText(tableNo);
  await expect(card).toHaveClass(/\bsel\b/);
}

export { DISH };
