# Golden 图目录（设计 §3.7）

固定快照 + 锁定 SkiaSharp 版本（`SkiaSharp` 3.119.1，写在 `src/Kds.Printing/Kds.Printing.csproj`，不浮动）
+ **仅随包 Noto 字体**（不依赖本机 Windows 字体，跨机器确定性）→ 断言 1bpp 字节的 SHA-256。

## 文件清单

| 文件 | 说明 |
|---|---|
| `<模板>-<纸张>.1bpp` | 原始 1bpp 字节（行优先、MSB first、bit=1 黑点；行字节 = WidthDots/8 = 48/60/72） |
| `<模板>-<纸张>.sha256` | 同一份 1bpp 字节的 SHA-256（小写十六进制 + 换行） |

当前用例（`tests/Kds.Printing.Tests/GoldenTests.cs`，固定快照：3 条明细含超长菜名 + 做法行 + 固定时间）：

- `OrderSummary-Mm58.1bpp`（种子树 `OrderSummary`，58mm/384 dots；高度 > 256 行覆盖 `GS v 0` 分带）
- `ItemSummary-Mm58.1bpp`（种子树 `ItemSummary`，58mm/384 dots）
- `ItemSlip-Mm58.1bpp`（种子树 `ItemSlip`，58mm/384 dots）

## 重新生成（升级 SkiaSharp 版本 / 改渲染算法或固定快照）

```bash
# 在仓库根目录
KDS_UPDATE_GOLDEN=1 dotnet test tests/Kds.Printing.Tests/Kds.Printing.Tests.csproj -c Release --filter "FullyQualifiedName~GoldenTests"

# 复核（不带环境变量，必须全绿）
dotnet test tests/Kds.Printing.Tests/Kds.Printing.Tests.csproj -c Release --filter "FullyQualifiedName~GoldenTests"
```

重新生成必须在 PR 说明里贴出差异原因（SkiaSharp 版本号 / 算法变更点 / 快照变更点）。
