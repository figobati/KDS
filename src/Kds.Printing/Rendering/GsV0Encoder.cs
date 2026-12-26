namespace Kds.Printing.Rendering;

/// <summary>
/// <c>GS v 0</c> 光栅位图编码器（设计 §3.2 / §7.3）：
/// 1bpp 位图 → 分带字节流，每带 ≤ <see cref="MaxRowsPerBand"/> 行，每带一个指令头
/// <c>1D 76 30 00 xL xH yL yH data</c>，整单末尾 <c>ESC d 4</c>（<c>1B 64 04</c>，走纸 4 行，不带切刀）。
/// <para>
/// <c>xL/xH</c> = 每行字节数（<c>RowBytes</c>，小端 uint16）；<c>yL/yH</c> = 本带行数（小端 uint16，≤256）。
/// 行内位序 MSB first、bit=1 黑点（由 <see cref="OneBppBitmap"/> 保证）。
/// </para>
/// </summary>
public static class GsV0Encoder
{
    /// <summary>单带最大行数（设计 §3.2：每带 ≤ 256 行）。</summary>
    public const int MaxRowsPerBand = 256;

    /// <summary><c>GS v 0</c> 指令固定前缀：<c>1D 76 30 00</c>（GS v 0 m）。</summary>
    public static readonly byte[] CommandPrefix = [0x1D, 0x76, 0x30, 0x00];

    /// <summary>整单末尾走纸指令 <c>ESC d 4</c>（<c>1B 64 04</c>；设计 §3.2 / §7.3，不带切刀）。</summary>
    public static readonly byte[] Feed4Bytes = [0x1B, 0x64, 0x04];

    /// <summary>编码完整字节流：所有分带 <c>GS v 0</c> + 末尾 <c>ESC d 4</c>。</summary>
    /// <param name="bitmap">1bpp 位图（高度为 0 时只输出末尾走纸指令）。</param>
    /// <returns>可直接写端口的指令字节流。</returns>
    public static byte[] Encode(OneBppBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ValidateRowBytes(bitmap);

        var bands = EncodeBands(bitmap);
        var result = new byte[bands.Length + Feed4Bytes.Length];
        Buffer.BlockCopy(bands, 0, result, 0, bands.Length);
        Buffer.BlockCopy(Feed4Bytes, 0, result, bands.Length, Feed4Bytes.Length);
        return result;
    }

    /// <summary>仅编码分带部分（每带一个 <c>GS v 0</c>，不含末尾 <c>ESC d 4</c>）。</summary>
    /// <param name="bitmap">1bpp 位图。</param>
    /// <returns>分带字节流；高度为 0 时返回空数组。</returns>
    public static byte[] EncodeBands(OneBppBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ValidateRowBytes(bitmap);

        if (bitmap.Height == 0)
            return [];

        var bandCount = (bitmap.Height + MaxRowsPerBand - 1) / MaxRowsPerBand;
        var stream = new byte[bitmap.Data.Length + (bandCount * 8)];
        var offset = 0;

        for (var startRow = 0; startRow < bitmap.Height; startRow += MaxRowsPerBand)
        {
            var rows = Math.Min(MaxRowsPerBand, bitmap.Height - startRow);
            var rowBytes = bitmap.RowBytes;

            // 头：1D 76 30 00 xL xH yL yH
            stream[offset++] = 0x1D;
            stream[offset++] = 0x76;
            stream[offset++] = 0x30;
            stream[offset++] = 0x00;
            stream[offset++] = (byte)(rowBytes & 0xFF);
            stream[offset++] = (byte)((rowBytes >> 8) & 0xFF);
            stream[offset++] = (byte)(rows & 0xFF);
            stream[offset++] = (byte)((rows >> 8) & 0xFF);

            // 数据：连续 rows 行（每行 RowBytes 字节）
            var dataLength = rows * rowBytes;
            Buffer.BlockCopy(bitmap.Data, startRow * rowBytes, stream, offset, dataLength);
            offset += dataLength;
        }

        return offset == stream.Length ? stream : stream[..offset];
    }

    private static void ValidateRowBytes(OneBppBitmap bitmap)
    {
        if (bitmap.RowBytes > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bitmap), bitmap.RowBytes, "行字节数超出 GS v 0 头 xL/xH 可表示范围（uint16）。");
        if (bitmap.Width > 0 && bitmap.RowBytes == 0)
            throw new ArgumentOutOfRangeException(nameof(bitmap), bitmap.Width, "位图宽非法。");
    }
}
