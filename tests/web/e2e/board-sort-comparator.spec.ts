import * as fs from 'node:fs';
import * as path from 'node:path';
import { test, expect } from '@playwright/test';
import { STATIC_ROOT } from '../support/env';

/**
 * 排序方式可配置 · 屏端比较器边界（t_435a3df0，docs/Design/sort-modes.md §3 / §7 E01–E24）。
 *
 * 本文件不起浏览器：直接从 docs/ProtoType/app.html 里**切出**屏端比较器那一段源码
 * （`var TABLE_SORTS = …` 到 `pickSort` 之前，即 §3.1 原语 + §3.2/§3.3/§3.4 三个比较器 + 归一），
 * 在 node 的 vm 里跑（只有 secOf 用与 app.html 同一实现的桩），对合成卡片对象断言全序与层级。
 *
 * 覆盖 §7 里 e2e 造不出来的那些（大厅综合屏按区域限定桌台范围 → 外卖行在本屏不可见、区域名全相同）：
 *   E01 同排序号不同桌号 / E02 自然序 / E03 同名兜底 / E04 空区域最后 / E05 外卖层最后（每个 mode）/
 *   E06 跨日层优先（含跨日外卖卡仍在跨日层）/ E07 锚桌 / E08 堂食+外卖混合合并卡 / E09 纯外卖合并卡 /
 *   E17 归一化 / E18 中文拼音序与数字自然 / E19 空桌台名 / E20 原始 tableNo（不是 #2 显示号）/ E22 右栏投影。
 * 另有若干源码断言（F7 搜索剔除、F9 下拉、F12 右栏控件已删、F15 六语齐、F21/F23 回第 1 页）。
 */

const HTML_PATH = path.join(STATIC_ROOT, 'app.html');
const SRC = fs.readFileSync(HTML_PATH, 'utf8');

const START = 'var TABLE_SORTS = ';
const END = '/* 顶栏排序下拉选中新值';
const startAt = SRC.indexOf(START);
const endAt = SRC.indexOf(END);
if (startAt < 0 || endAt < 0 || endAt <= startAt) {
  throw new Error('app.html 里找不到屏端比较器区（var TABLE_SORTS … / 顶栏排序下拉选中新值）');
}
const BLOCK = SRC.slice(startAt, endAt);

/** 把切出来的比较器区包进一个函数作用域求值（只需 secOf 桩，其余都是纯函数）。 */
const buildApi = new Function(
  'var secOf = function (w) { var p = String(w || \'0:0\').split(\':\'); return (+p[0] || 0) * 60 + (+p[1] || 0); };\n' +
    BLOCK +
    '\nreturn { TABLE_SORTS, ITEM_SORTS, SORT_LABELS, normSort, normTableSort, normItemSort,\n' +
    '  cmpSortOrder, normTxt, cmpNatural, cmpTxt, cmpWaitDesc, cmpOrd, isEmpty, tierOf,\n' +
    '  cmpTableCard, cmpRowTable, anchorKeyOf, cmpDishCard, cmpRailRow };',
) as () => Record<string, unknown>;

interface TableCard {
  no: string;
  orderType: 'dine' | 'take';
  tableNo: string;
  tableName: string;
  areaName: string;
  sortOrder: number | null;
  wait: string;
  crossDay?: boolean;
  orderId: string;
}
interface RailRow {
  tb: string;
  idx: number;
  type: 'dine' | 'take';
  tableNo: string;
  tableName: string;
  areaName: string;
  sortOrder: number | null;
  orderId: string;
  w: string;
}
interface MergeCard {
  key: string;
  d: string;
  dishName: string;
  maxWait: string;
  minNo: string;
  crossDay: boolean;
  anchor: RailRow | null;
  lines: RailRow[];
  mergeKey: string;
}
interface Api {
  TABLE_SORTS: string[];
  ITEM_SORTS: string[];
  SORT_LABELS: Record<string, string>;
  normSort(v: unknown, list: string[]): string;
  normTableSort(v: unknown): string;
  normItemSort(v: unknown): string;
  cmpSortOrder(a: unknown, b: unknown): number;
  normTxt(s: unknown): string;
  cmpNatural(a: unknown, b: unknown): number;
  cmpTxt(a: unknown, b: unknown): number;
  cmpWaitDesc(a: string, b: string): number;
  cmpOrd(a: unknown, b: unknown): number;
  isEmpty(v: unknown): boolean;
  tierOf(c: TableCard): number;
  cmpTableCard(a: TableCard, b: TableCard, mode: string): number;
  cmpRowTable(a: RailRow, b: RailRow, mode: string): number;
  anchorKeyOf(g: MergeCard, mode: string): RailRow | null;
  cmpDishCard(a: MergeCard, b: MergeCard, mode: string): number;
  cmpRailRow(a: RailRow, b: RailRow, mode: string): number;
}

const api = buildApi() as unknown as Api;

const TABLE_MODES = ['TableOrder', 'TableCode', 'TableName', 'Area', 'WaitDuration'];
const ITEM_MODES = [...TABLE_MODES, 'DishName'];

function card(p: Partial<TableCard> & { no: string }): TableCard {
  return {
    orderType: 'dine',
    tableNo: '',
    tableName: '',
    areaName: '',
    sortOrder: null,
    wait: '00:00',
    crossDay: false,
    orderId: 'ord-' + p.no,
    ...p,
  } as TableCard;
}

function railRow(p: Partial<RailRow> & { tb: string; idx: number; tableNo: string; sortOrder: number | null }): RailRow {
  return {
    type: 'dine',
    tableName: '',
    areaName: '',
    orderId: 'ord-' + p.tableNo,
    w: '00:00',
    ...p,
  } as RailRow;
}

function mergeCard(key: string, dishName: string, lines: RailRow[], extra: Partial<MergeCard> = {}): MergeCard {
  const g: MergeCard = {
    key,
    d: 'd_' + key,
    dishName,
    maxWait: '00:00',
    minNo: '',
    crossDay: false,
    anchor: null,
    lines,
    mergeKey: key,
    ...extra,
  };
  const secOf = (w: string): number => {
    const p = String(w || '0:0').split(':');
    return (+p[0] || 0) * 60 + (+p[1] || 0);
  };
  for (const l of lines) {
    if (g.minNo === '' || api.cmpNatural(l.tb, g.minNo) < 0) g.minNo = l.tb;
    if (secOf(l.w) > secOf(g.maxWait)) g.maxWait = l.w;
  }
  return g;
}

/** 每次都用未改动的比较器重算锚桌（mode 换一次就要重锚）。 */
function anchorAll(list: MergeCard[], mode: string): MergeCard[] {
  return list.map((g) => ({ ...g, anchor: api.anchorKeyOf(g, mode) }));
}

function sortCards(list: TableCard[], mode: string): TableCard[] {
  return [...list].sort((a, b) => api.cmpTableCard(a, b, mode));
}

function sortMerge(list: MergeCard[], mode: string): MergeCard[] {
  const anchored = anchorAll(list, mode);
  return [...anchored].sort((a, b) => api.cmpDishCard(a, b, mode));
}

function sortRail(list: RailRow[], mode: string): RailRow[] {
  return [...list].sort((a, b) => api.cmpRailRow(a, b, mode));
}

function sortTxt(list: string[]): string[] {
  return [...list].sort((a, b) => api.cmpTxt(a, b));
}

test.describe('排序方式可配置 · 屏端比较器（docs/Design/sort-modes.md §3 / §7）', () => {
  test('值域与归一：TableView 5 值 / ItemView 6 值；大小写空白归一；TableFirst 旧别名 → TableOrder；未知回落 TableOrder', () => {
    // E17 / §4.5
    expect(api.TABLE_SORTS).toEqual(TABLE_MODES);
    expect(api.ITEM_SORTS).toEqual(ITEM_MODES);
    expect(api.normTableSort('  tablecode ')).toBe('TableCode');
    expect(api.normItemSort('dishname  ')).toBe('DishName');
    expect(api.normItemSort('  TableFirst ')).toBe('TableOrder');
    expect(api.normTableSort('tablefirst')).toBe('TableOrder');
    expect(api.normTableSort('DishName')).toBe('TableOrder'); // TableView 不认 DishName
    expect(api.normItemSort('Bogus')).toBe('TableOrder');
    expect(api.normTableSort('')).toBe('TableOrder');
    expect(api.normTableSort(null)).toBe('TableOrder');
    expect(api.normItemSort(undefined)).toBe('TableOrder');
    // 选项文案映射（6 值）
    expect(Object.keys(api.SORT_LABELS).sort()).toEqual([...ITEM_MODES].sort());
    expect(api.SORT_LABELS.TableOrder).toBe('按桌台排序号');
    expect(api.SORT_LABELS.TableCode).toBe('按桌台号');
    expect(api.SORT_LABELS.TableName).toBe('按桌台名');
    expect(api.SORT_LABELS.Area).toBe('按区域');
    expect(api.SORT_LABELS.WaitDuration).toBe('按等待时长');
    expect(api.SORT_LABELS.DishName).toBe('按菜品名');
  });

  test('E01 同排序号不同桌号：TableOrder 落到 cmpNatural(tableNo) 兜底（p95a 在 p95m 前）', () => {
    const a = card({ no: 'p95a', tableNo: 'p95a', sortOrder: 3 });
    const m = card({ no: 'p95m', tableNo: 'p95m', sortOrder: 3 });
    for (const mode of TABLE_MODES) {
      const out = sortCards([m, a], mode);
      expect(out.map((c) => c.no), `E01 ${mode}：同键时 p95a 在 p95m 前`).toEqual(['p95a', 'p95m']);
    }
  });

  test('E02 自然序（★）：ka2 < ka10、A2 < A10（字典序 / localeCompare 会排反）', () => {
    expect(api.cmpNatural('ka2', 'ka10')).toBeLessThan(0);
    expect(api.cmpNatural('A2', 'A10')).toBeLessThan(0);
    expect(api.cmpNatural('p95a', 'p95m')).toBeLessThan(0);
    expect(api.cmpNatural('p95m', 'p95x')).toBeLessThan(0);
    // 数字相等的原始数字串也分全序：'5' < '05'
    expect(api.cmpNatural('A5', 'A05')).toBeLessThan(0);
    // 字符串比较的对照：字典序 / 不传 locale 的 localeCompare 会把 10 排在 2 前
    expect('ka10' < 'ka2').toBe(true);

    const cards = [
      card({ no: 'ka10', tableNo: 'ka10', sortOrder: 1 }),
      card({ no: 'ka2', tableNo: 'ka2', sortOrder: 2 }),
      card({ no: 'A10', tableNo: 'A10', sortOrder: 3 }),
      card({ no: 'A2', tableNo: 'A2', sortOrder: 4 }),
    ];
    expect(sortCards(cards, 'TableCode').map((c) => c.no)).toEqual(['A2', 'A10', 'ka2', 'ka10']);
  });

  test('E03 桌台名相同 → 第 ② 键 cmpNatural(tableNo)；E04 区域为空恒排最后（★ 不排最前）', () => {
    const a = card({ no: 'p95a', tableNo: 'p95a', tableName: '包间', sortOrder: 9 });
    const m = card({ no: 'p95m', tableNo: 'p95m', tableName: '包间', sortOrder: 1 });
    expect(sortCards([m, a], 'TableName').map((c) => c.no)).toEqual(['p95a', 'p95m']);

    // E04：有区域在前、空区域（'' / undefined / null）在后
    const withArea = card({ no: 'p95a', tableNo: 'p95a', areaName: '一楼大厅', sortOrder: 9 });
    const noArea = card({ no: 'p95m', tableNo: 'p95m', areaName: '', sortOrder: 1 });
    const undefArea = card({ no: 'p95x', tableNo: 'p95x', areaName: undefined as unknown as string, sortOrder: 2 });
    const out = sortCards([noArea, undefArea, withArea], 'Area').map((c) => c.no);
    expect(out, 'E04：有区域的 p95a 在前，空区域两张（空串与 undefined）按桌台号自然序排在最后').toEqual([
      'p95a',
      'p95m',
      'p95x',
    ]);
    expect(api.cmpTxt('', '一楼大厅')).toBeGreaterThan(0);
    expect(api.cmpTxt('一楼大厅', '')).toBeLessThan(0);
    expect(api.cmpTxt('', '')).toBe(0);
  });

  test('E05 无桌台外卖单在每个 mode 下都恒排最后一张（含跨日层之外的所有组合）', () => {
    const dine1 = card({ no: 'p95x', tableNo: 'p95x', tableName: 'M-桌', areaName: '一楼大厅', sortOrder: 1, wait: '01:00' });
    const dine2 = card({ no: 'p95a', tableNo: 'p95a', tableName: 'A-桌', areaName: '一楼大厅', sortOrder: 5, wait: '40:00' });
    const take = card({ no: '外卖#3821', orderType: 'take', tableNo: '', tableName: '', areaName: '', sortOrder: null, wait: '30:00' });
    for (const mode of TABLE_MODES) {
      const out = sortCards([take, dine1, dine2], mode).map((c) => c.no);
      expect(out[out.length - 1], `E05 ${mode}：外卖卡恒在最后`).toBe('外卖#3821');
      expect(out.slice(0, 2).sort(), `E05 ${mode}：外卖不改变堂食层内的两张卡`).toEqual(['p95a', 'p95x']);
    }
    // 堂食层内：TableOrder 按排序号（x=1 在 a=5 前）
    expect(sortCards([take, dine1, dine2], 'TableOrder').map((c) => c.no)).toEqual(['p95x', 'p95a', '外卖#3821']);
    // 外卖层内部：WaitDuration 按等待倒序，其余 mode 按显示单号自然序
    const t1 = card({ no: '外卖#3822', orderType: 'take', wait: '50:00' });
    const t2 = card({ no: '外卖#3821', orderType: 'take', wait: '01:00' });
    expect(sortCards([t1, t2], 'TableOrder').map((c) => c.no)).toEqual(['外卖#3821', '外卖#3822']);
    expect(sortCards([t1, t2], 'WaitDuration').map((c) => c.no)).toEqual(['外卖#3822', '外卖#3821']);
  });

  test('E06 层级优先（★）：跨日卡（只等 1 分钟）在 WaitDuration 下仍排在非跨日（等 40 分钟）之前；跨日外卖卡留在跨日层不在最后', () => {
    const longWait = card({ no: 'p95a', tableNo: 'p95a', sortOrder: 5, wait: '40:00' });
    const crossShort = card({ no: 'p95m', tableNo: 'p95m', sortOrder: 3, wait: '01:00', crossDay: true });
    const normal = card({ no: 'p95x', tableNo: 'p95x', sortOrder: 1, wait: '10:00' });
    for (const mode of TABLE_MODES) {
      const out = sortCards([longWait, normal, crossShort], mode).map((c) => c.no);
      expect(out[0], `E06 ${mode}：跨日卡恒在跨日层最前`).toBe('p95m');
    }

    // 跨日外卖卡：跨日层（0）优先于外卖层（2），排在所有非跨日堂食卡之前 —— 不能因为「外卖」被顶到最后
    const crossTake = card({ no: '外卖#9000', orderType: 'take', wait: '01:00', crossDay: true });
    for (const mode of TABLE_MODES) {
      const out = sortCards([longWait, normal, crossTake], mode).map((c) => c.no);
      expect(out[0], `E06 ${mode}：跨日外卖卡在跨日层 → 第 1 张`).toBe('外卖#9000');
      expect(out[out.length - 1], `E06 ${mode}：非跨日外卖没有，最后是堂食按 mode`).not.toBe('外卖#9000');
    }
    expect(api.tierOf(crossTake)).toBe(2);
    expect(api.tierOf(card({ no: 'x', tableNo: 'x' }))).toBe(1);
  });

  test('E07 锚桌（★）：合并卡按「该 mode 行键最小的堂食行」当锚桌 —— TableOrder 与 TableName 取得不是同一行', () => {
    // 宫保鸡丁在两桌：p95x(排序号 1, 名 M-桌) 与 p95a(排序号 5, 名 A-桌)；干锅花菜在 p95m(排序号 3, 名 B-桌)
    const kungpaoLines = [
      railRow({ tb: 'p95x', idx: 0, tableNo: 'p95x', tableName: 'M-桌', areaName: '一楼大厅', sortOrder: 1, w: '05:00' }),
      railRow({ tb: 'p95a', idx: 0, tableNo: 'p95a', tableName: 'A-桌', areaName: '一楼大厅', sortOrder: 5, w: '40:00' }),
    ];
    const cauliLines = [
      railRow({ tb: 'p95m', idx: 0, tableNo: 'p95m', tableName: 'B-桌', areaName: '一楼大厅', sortOrder: 3, w: '01:00' }),
    ];
    const kungpao = mergeCard('m#宫保鸡丁', '宫保鸡丁', kungpaoLines);
    const cauliflower = mergeCard('m#干锅花菜', '干锅花菜', cauliLines);

    // TableOrder：宫保鸡丁锚桌 p95x(1) < 干锅花菜 p95m(3) → 宫保鸡丁在前
    expect(sortMerge([cauliflower, kungpao], 'TableOrder').map((g) => g.dishName)).toEqual(['宫保鸡丁', '干锅花菜']);
    // TableName：宫保鸡丁锚桌换成 p95a(A-桌) < p95m(B-桌) → 宫保鸡丁仍在前；
    // 若实现拿 TableOrder 的锚桌(p95x = M-桌)去比 TableName，就会得出「干锅花菜在前」。
    const anchoredByName = anchorAll([kungpao], 'TableName')[0];
    expect(anchoredByName.anchor!.tableNo, 'TableName 模式的锚桌应是 p95a（A-桌），不是 p95x').toBe('p95a');
    expect(sortMerge([cauliflower, kungpao], 'TableName').map((g) => g.dishName), 'E07 TableName 必须用该 mode 的锚桌').toEqual([
      '宫保鸡丁',
      '干锅花菜',
    ]);
    // TableCode：宫保鸡丁锚桌 p95a < p95m → 宫保鸡丁在前
    expect(sortMerge([cauliflower, kungpao], 'TableCode').map((g) => g.dishName)).toEqual(['宫保鸡丁', '干锅花菜']);
    // WaitDuration：按 maxWait 倒序（宫保鸡丁 40 分 > 干锅花菜 1 分）
    expect(sortMerge([cauliflower, kungpao], 'WaitDuration').map((g) => g.dishName)).toEqual(['宫保鸡丁', '干锅花菜']);
    // DishName：菜名拼音 gan < gong → 干锅花菜在前（主键先于锚桌）
    expect(sortMerge([kungpao, cauliflower], 'DishName').map((g) => g.dishName)).toEqual(['干锅花菜', '宫保鸡丁']);
    // 锚桌恒取堂食行：take 行不参与取锚
    const withTake = mergeCard('m#加水', '加水', [
      railRow({ tb: '外卖#3821', idx: 1, type: 'take', tableNo: '', sortOrder: null }),
      railRow({ tb: 'p95a', idx: 0, tableNo: 'p95a', sortOrder: 5 }),
    ]);
    expect(anchorAll([withTake], 'TableOrder')[0].anchor!.tableNo, 'E08：混合卡的锚桌只从堂食行取').toBe('p95a');
  });

  test('E08/E09 纯外卖合并卡在第 2 层（最后）；混合卡视为堂食卡；纯外卖卡内按 minNo 自然序', () => {
    const dineCard = mergeCard('m#堂食', '堂食菜', [railRow({ tb: 'p95m', idx: 0, tableNo: 'p95m', sortOrder: 3 })]);
    const mixed = mergeCard('m#混合', '混合菜', [
      railRow({ tb: 'p95m', idx: 0, tableNo: 'p95m', sortOrder: 3 }),
      railRow({ tb: '外卖#3822', idx: 1, type: 'take', tableNo: '', sortOrder: null }),
    ]);
    const takeOnly = mergeCard('m#纯外卖', '外卖菜', [
      railRow({ tb: '外卖#3821', idx: 0, type: 'take', tableNo: '', sortOrder: null }),
    ]);
    const takeOnly2 = mergeCard('m#纯外卖2', '外卖菜二', [
      railRow({ tb: '外卖#3822', idx: 0, type: 'take', tableNo: '', sortOrder: null }),
    ]);
    expect(anchorAll([takeOnly], 'TableOrder')[0].anchor, '纯外卖卡无锚桌（anchor=null）').toBeNull();

    for (const mode of ITEM_MODES) {
      const out = sortMerge([takeOnly, dineCard, mixed, takeOnly2], mode).map((g) => g.dishName);
      const takeNames = ['外卖菜', '外卖菜二'];
      expect(takeNames, `E08/E09 ${mode}：混合卡当堂食卡，纯外卖卡排最后`).toContain(out[out.length - 1]);
      expect(takeNames).toContain(out[out.length - 2]);
      expect(out.slice(0, 2).sort(), `E08 ${mode}：堂食卡 + 混合卡占前两个位置`).toEqual(['堂食菜', '混合菜'].sort());
    }
    // 纯外卖卡之间：TableOrder/TableCode 按 minNo 自然序（3821 在 3822 前）；DishName 按菜名（外卖菜 < 外卖菜二 按码元）
    expect(sortMerge([takeOnly2, takeOnly], 'TableOrder').map((g) => g.minNo)).toEqual(['外卖#3821', '外卖#3822']);
  });

  test('E20 重桌（★）：同原始 tableNo 两卡（显示号 p95q / p95q#2）→ 主键同键后按等待倒序，不因 #2 后缀漂移', () => {
    const plain = card({ no: 'p95q', tableNo: 'p95q', sortOrder: 7, wait: '02:00', orderId: 'a' });
    const dup = card({ no: 'p95q#2', tableNo: 'p95q', sortOrder: 7, wait: '30:00', orderId: 'b' });
    for (const mode of TABLE_MODES) {
      const out = sortCards([plain, dup], mode).map((c) => c.no);
      expect(out, `E20 ${mode}：原始 tableNo 相同 → sortOrder 同 → wait↓：等 30 分钟的 p95q#2 在前`).toEqual(['p95q#2', 'p95q']);
    }
    // 对照：若按显示号比（旧实现 localeCompare(no)），'p95q' < 'p95q#2' 恒成立，与等待时长无关
    expect('p95q' < 'p95q#2').toBe(true);
    // 两者等待也相同时 → 落到 orderId 兜底（全序、与输入顺序无关）
    const same = { ...plain, wait: '02:00' };
    const sameDup = { ...dup, wait: '02:00' };
    expect(sortCards([sameDup, same], 'TableOrder').map((c) => c.no)).toEqual(['p95q', 'p95q#2']);
    expect(sortCards([same, sameDup], 'TableOrder').map((c) => c.no)).toEqual(['p95q', 'p95q#2']);
  });

  test('E19 桌台名缺失：cmpTxt 空串最后；rebuild() 已把 tableName 回落成原始桌台号（不误排最后）', () => {
    expect(api.cmpTxt('', 'A-桌')).toBeGreaterThan(0);
    expect(SRC, 'rebuild() 的 tableName 必须回落 tableNo').toContain(
      'tableName: normTxt(first.TableName) || String(first.TableNo || \'\')',
    );
    expect(SRC, 'DISH_LINES 行也要挂 tableName（同口径回落）').toContain(
      'tableName: normTxt(row.TableName) || String(row.TableNo || \'\')',
    );
  });

  test('E18 中文拼音序 + 数字自然：干锅花菜 < 宫保鸡丁；2号包间 < 10号包间 < 一楼大厅', () => {
    expect(api.cmpTxt('干锅花菜', '宫保鸡丁'), 'gan < gong').toBeLessThan(0);
    expect(api.cmpTxt('2号包间', '10号包间'), 'numeric:true → 2 < 10').toBeLessThan(0);
    expect(sortTxt(['一楼大厅', '10号包间', '2号包间'])).toEqual(['2号包间', '10号包间', '一楼大厅']);
    // NFKC + trim：全角 / 前后空白不改变比较结果
    expect(api.cmpTxt(' 干锅花菜 ', '干锅花菜')).toBe(0);
    expect(api.normTxt('  Ａ1 ')).toBe('A1');
    // 大小写不敏感（Collator sensitivity:'base'）→ 判等再用码元序兜成全序（'A' < 'a'，确定性）
    expect(api.cmpTxt('ABC', 'abc'), 'Collator 判等 → 码元序兜底（A < a）').toBeLessThan(0);
    expect(api.cmpTxt('abc', 'ABC')).toBeGreaterThan(0);
  });

  test('E22 右栏明细（表级投影）：外卖行最后；TableOrder / TableCode / TableName / Area / WaitDuration 各按自己的键', () => {
    const rows: RailRow[] = [
      railRow({ tb: 'p95x', idx: 0, tableNo: 'p95x', tableName: 'M-桌', areaName: '一楼大厅', sortOrder: 1, w: '05:00' }),
      railRow({ tb: 'p95a', idx: 0, tableNo: 'p95a', tableName: 'A-桌', areaName: '一楼大厅', sortOrder: 5, w: '40:00' }),
      railRow({ tb: 'p95m', idx: 0, tableNo: 'p95m', tableName: 'B-桌', areaName: '一楼大厅', sortOrder: 3, w: '20:00' }),
      railRow({ tb: '外卖#3821', idx: 0, type: 'take', tableNo: '', sortOrder: null, w: '50:00' }),
    ];
    const ids = (list: RailRow[]) => list.map((r) => r.tb);

    // TableOrder：排序号升序（null 最后）→ x(1) → m(3) → a(5) → 外卖
    expect(ids(sortRail(rows, 'TableOrder'))).toEqual(['p95x', 'p95m', 'p95a', '外卖#3821']);
    // TableCode：桌台号自然序 a < m < x → 外卖最后
    expect(ids(sortRail(rows, 'TableCode'))).toEqual(['p95a', 'p95m', 'p95x', '外卖#3821']);
    // TableName：A-桌(a) < B-桌(m) < M-桌(x) → 外卖最后
    expect(ids(sortRail(rows, 'TableName'))).toEqual(['p95a', 'p95m', 'p95x', '外卖#3821']);
    // Area：同区域 → 桌台号自然序（a < m < x）→ 外卖最后
    expect(ids(sortRail(rows, 'Area'))).toEqual(['p95a', 'p95m', 'p95x', '外卖#3821']);
    // WaitDuration：等待倒序（堂食内 a(40) 置顶），外卖行仍恒最后
    expect(ids(sortRail(rows, 'WaitDuration'))).toEqual(['p95a', 'p95m', 'p95x', '外卖#3821']);

    // DishName 必须回落 TableOrder（同一道菜的行比菜名无意义）—— mergeLinesOf 里显式回落
    expect(SRC, 'mergeLinesOf 必须把 DishName 回落成 TableOrder').toContain("m==='DishName'?'TableOrder':m");
    expect(SRC, 'mergeLinesOf 走 cmpRailRow(a,b,mode)，不再看 S.dsort').not.toContain('S.dsort');
    expect(SRC, '右栏排序控件 .mrd-sort 已删除').not.toContain('mrd-sort');
    expect(SRC, '右栏 msort 动作已删除').not.toContain("a==='msort'");
  });

  test('E10/E12/F7/F9/F15 源码断言：搜索剔除新增字段、顶栏是原生下拉、六语齐、切换回第 1 页', () => {
    // F7：filtered() 的搜索串剔除新增排序字段（只剔这几个，其余命中面不变）
    expect(SRC).toContain("(k==='tableNo'||k==='tableName'||k==='areaName'||k==='orderId'||k==='tname'||k==='area')?undefined:v");
    // F9：原生 select（容器保留 .wk-tsort，data-sel="tsort"，aria-label 走 appTr('排序')），无按钮 / 无升降序开关
    expect(SRC).toContain('data-sel="tsort"');
    expect(SRC).toContain('class="wk-sort-sel"');
    expect(SRC).toContain('aria-label="${esc(appTr(\'排序\'))}"');
    expect(SRC, '旧 tsort 动作已删').not.toContain("a==='tsort'");
    expect(SRC, '不再有旧的 wait/table 排序按钮').not.toContain('data-v="wait"');
    // F10：change 监听 data-sel==='tsort' → pickSort（乐观重排 + 回第 1 页）
    expect(SRC).toContain("else if(el.dataset.sel==='tsort'){pickSort(el.value)}");
    expect(SRC).toMatch(/function pickSort\(value\)\{[\s\S]*?S\.pg=1;[\s\S]*?renderBoard\(\);[\s\S]*?setSortMode\(view, val\)/);
    // F13/F14：两列都读 / 都落；pushSortMode 只带变更那一列
    expect(SRC).toContain('tableViewSortMode');
    expect(SRC).toContain('itemViewSortMode');
    expect(SRC).toContain('payload.ItemView_SortMode = val');
    expect(SRC).toContain('payload.TableView_SortMode = val');
    expect(SRC, '写失败回滚（applySortMode 从 uiConfig 最后确认值恢复）').toMatch(
      /function applySortMode\(view\)[\s\S]*?uiConfig\.itemViewSortMode[\s\S]*?uiConfig\.tableViewSortMode/,
    );
    // F15：六语 4 条新文案（每条都有 yue/en/de/ru/ar 五个译文）
    for (const key of ['按桌台排序号', '按桌台名', '按区域', '按菜品名']) {
      const m = SRC.match(new RegExp(`'${key}':\\{[^}]*\\}`));
      expect(m, `APP_I18N_EXTRA 缺 ${key}`).toBeTruthy();
      for (const lang of ['yue', 'en', 'de', 'ru', 'ar']) {
        expect(m![0], `${key} 缺 ${lang} 译文`).toContain(`${lang}:`);
      }
    }
    // 已有两条保留（语义改归 TableCode / 不变）
    expect(SRC).toContain("'按桌台号':{yue:'按檯號'");
    expect(SRC).toContain("'按等待时长':{yue:'按等候時間'");
    // F1：卡片挂的 tableNo 是原始 TableNo（不是显示号 no）
    expect(SRC).toContain('tableNo: String(first.TableNo || \'\')');
    expect(SRC).toContain('tableNo: String(row.TableNo || \'\')');
  });
});
