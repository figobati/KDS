# 契约测试样例（fixtures）

> 本目录是 POS ↔ KDS 契约的**验收样例数据包**（对应确认清单 C4）。
> 权威 schema 在上一级目录（`common/inbound/outbound.schema.json`），本目录样例与 schema 冲突时以 schema 为准。

## 目录结构

```
fixtures/
├── inbound/
│   ├── valid/    入站合法样例（POS → KDS，19 事件各 1+ 例）
│   └── invalid/  入站非法样例（应被 KDS 拒收 4xx）
└── outbound/
    ├── valid/    出站合法样例（KDS → POS，9 事件各 1+ 例）
    └── invalid/  出站非法样例
```

## 如何验证

用 ajv-cli（Node）或 jsonschema（Python）校验。以 Node ajv 为例：

```bash
# 入站合法样例应全部通过
npx ajv-cli validate -s ../inbound.schema.json -r ../common.schema.json -d "inbound/valid/*.json" --spec=draft2020

# 入站非法样例应全部被拒（退出码非 0）
npx ajv-cli validate -s ../inbound.schema.json -r ../common.schema.json -d "inbound/invalid/*.json" --spec=draft2020
```

> 校验结果：入站合法 20/20 通过、非法 9/9 被拒；出站合法 10/10 通过、非法 3/3 被拒（jsonschema 4.26 实测）。

## 样例约定（统一值）

| 字段 | 样例值 |
|---|---|
| `StoreId` | `"123"`（门店唯一标识，**JSON string**） |
| `PosSource` | `"SelfPos01"` |
| `PosOrderNo` | `"T20261216001"` |
| 桌台 | `TableId=a1b2c3d4-0000-...`，`TableCode=ka001` |
| 菜品 | `ItemCode=d_kungpao`（宫保鸡丁）、`d_fish`（清蒸鲈鱼） |
| 时间 | `2026-12-16T10:30:00+08:00`（ISO 8601 带时区） |

## 入站样例清单（valid/）

| 文件 | 事件 | 覆盖点 |
|---|---|---|
| `order.create.json` | Order.Create | 堂食 + 双行明细 + 桌台 |
| `order.create.notable.json` | Order.Create | **无桌台**（`Tables:[]`，外卖） |
| `order.update.json` | Order.Update | 加菜（新 LineNo） |
| `order.cancel.json` | Order.Cancel | 整单取消 |
| `order.split.json` | Order.Split | 拆单 + Moves 换桌 |
| `item.remove.json` | Item.Remove | 退菜按份 |
| `item.rename.json` | Item.Rename | 临时菜改名 |
| `item.notify.json` | Item.Notify | 通知状态（NotifyState=30 等叫） |
| `item.void.json` | Item.Void | 报损 |
| `item.soldout.json` | Item.SoldOut | 沽清结果回执 |
| `order.remind.json` | Order.Remind | 催菜 |
| `order.rush.json` | Order.Rush | 加急 |
| `order.hold.json` | Order.Hold | 等叫 |
| `order.release.json` | Order.Release | 起菜 |
| `menu.sync.json` | Menu.Sync | 品项同步 |
| `diningtable.sync.json` | DiningTable.Sync | 桌台同步 |
| `station.sync.json` | Station.Sync | 档口同步 |
| `staff.sync.json` | Staff.Sync | 员工同步 |
| `item.notice.json` | Item.Notice | 通用单品通知（自定义 NoticeName） |
| `order.notice.json` | Order.Notice | 通用整桌通知（自定义 NoticeName） |

## 出站样例清单（valid/）

| 文件 | 事件 | 覆盖点 |
|---|---|---|
| `item.complete.json` | Item.Complete | 部分完成（`IsFullComplete=false`） |
| `item.complete.full.json` | Item.Complete | 整行完成（`RemainingQty=0`） |
| `item.cancelled.json` | Item.Cancelled | 退菜回执 |
| `item.undo.json` | Item.Undo | 撤销划单 |
| `item.void.json` | Item.Void | 报损回执 |
| `order.done.json` | Order.Done | 整单完成 |
| `item.unabletocook.json` | Item.UnableToCook | 沽清申请 |
| `item.soldoutrequest.json` | Item.SoldOutRequest | 沽清申请/通知 |
| `heartbeat.json` | Heartbeat | 心跳 |
| `error.json` | Error | 处理失败 |

## 非法样例清单（inbound/invalid/）

| 文件 | 违反的约束 |
|---|---|
| `missing.eventid.json` | 缺必填 `EventId` |
| `missing.eventtype.json` | 缺必填 `EventType` |
| `missing.payload.json` | 缺必填 `Payload` |
| `storeid.empty.json` | `StoreId` 空串（minLength 1） |
| `storeid.number.json` | `StoreId` 是 JSON 数字（必须 string） |
| `storeid.toolong.json` | `StoreId` 超 32 字符 |
| `extra.payload.field.json` | Payload 多余字段（`additionalProperties:false`） |
| `invalid.ordertype.json` | `OrderType` 非法枚举值 |
| `missing.line.required.json` | `Lines[].Qty` 缺失（required） |
| `line.qty.negative.json` | `Lines[].Qty` 负数（minimum 0） |

## 关键口径提醒（POS 端务必注意）

1. **`StoreId` 是 JSON string**：`"123"` 正确，`123`（数字）被拒。
2. **入站严格**：Payload 里多任何 schema 没写的字段 → 4xx 拒收（`additionalProperties:false`）。
3. **出站简版结构**：KDS 回执 body 是 `{EventType, IdempotencyKey, Payload}`，不是完整 Envelope。
4. **`NotifyState` 未知号段不拒收**：schema 刻意不写 enum，未知号段（如 35）由 KDS 业务层「忽略并告警」，不会 4xx。
5. **`Qty` 允许 0**：`DishLine.Qty` 的 schema 是 `minimum:0`（0 合法）；但「本次完成/退/报损份数」用 `PositiveQty`（必须 >0）。
6. **时间带时区**：ISO 8601 必须带 `+08:00` 偏移，禁止无偏移本地时间。
