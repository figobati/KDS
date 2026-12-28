/**
 * 种子数据确定性 GUID（与 src/Kds.Infrastructure/Seed/SeedIdentifiers.cs 同算法：
 * SHA-256("kds.seed.v1:" + businessKey) → RFC 4122 v5 形态 Guid）。
 *
 * 用例只用「大厅综合屏 SCR-ALL-01」可见的桌台：一楼大厅 ka001–ka006（终端 TableAreaIds 限定）。
 * 每个 spec 独占桌台，避免同一张桌被两个 Order.Create 占用后出现 "ka00X#2" 卡。
 */
export const STORE_ID = '123';

/** 大厅综合屏 SCR-ALL-01（app.html ?terminal= 缺省值）。 */
export const TERMINAL_ID = '2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a';

/** 一楼大厅桌台（TerminalConfig SCR-ALL-01 的 TableAreaIds）。 */
export const TABLES = {
  ka001: 'e35f5f2b-48ef-5cb0-bc3b-a3db7b2b5f27',
  ka002: '78e97f36-078e-51af-b3a4-96b067e3cb47',
  ka003: 'ca4e570b-5da8-5f4b-941a-7f38d11af395',
  ka004: '6631b32f-beba-55eb-9016-9441e24c9c76',
  ka005: '08fe3e88-e112-53f1-a12a-4cab08e8b351',
  ka006: '76a480d3-ba7e-593a-811a-6a0d1097a00b',
} as const;

export type TableCode = keyof typeof TABLES;

/** 种子品项编码（Order.Create 的 ItemCode 命中基础资料才有 DishItemId / 步长）。 */
export const DISH = {
  kungpao: { ItemCode: 'd_kungpao', DishName: '宫保鸡丁' },
  waterfish: { ItemCode: 'd_waterfish', DishName: '水煮鱼' },
  cauliflower: { ItemCode: 'd_cauliflower', DishName: '干锅花菜' },
  steambass: { ItemCode: 'd_steambass', DishName: '清蒸鲈鱼' },
} as const;
