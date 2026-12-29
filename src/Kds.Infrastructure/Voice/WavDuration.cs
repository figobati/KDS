namespace Kds.Infrastructure.Voice;

using System.Buffers.Binary;

/// <summary>
/// WAV（RIFF/WAVE）头校验与时长解析（设计 <c>docs/Design/voice-screen-playback.md</c> §4.2 实现口径 2–3 / §1.1 #14）。
/// </summary>
/// <remarks>
/// SAPI5（<c>System.Speech</c> 10.0.x）输出实测 <c>fmt </c> 块 <b>size=18</b>（PCM=1 / 单声道 / 22050 Hz / byteRate=44100 / 16 bit），
/// <c>data</c> 起始偏移 46 而非 44 —— 因此<b>必须按 chunk 遍历</b>，禁止写死偏移 44。
/// 口径：<c>fmt </c> 读 <c>nAvgBytesPerSec</c>，<c>data</c> 读 chunkSize → <c>DurationMs = round(dataSize / avgBytesPerSec × 1000)</c>；解析失败 → 0。
/// </remarks>
internal static class WavDuration
{
    private const int RiffHeaderLength = 12;

    /// <summary>校验前 4 字节 <c>RIFF</c>、偏移 8 的 4 字节 <c>WAVE</c>。</summary>
    /// <param name="bytes">待校验字节。</param>
    /// <returns>是合法 RIFF/WAVE 头返回 <see langword="true"/>。</returns>
    public static bool HasRiffWaveHeader(ReadOnlySpan<byte> bytes)
        => bytes.Length >= RiffHeaderLength
            && bytes[0] == (byte)'R'
            && bytes[1] == (byte)'I'
            && bytes[2] == (byte)'F'
            && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W'
            && bytes[9] == (byte)'A'
            && bytes[10] == (byte)'V'
            && bytes[11] == (byte)'E';

    /// <summary>按 chunk 遍历解析时长（毫秒）。</summary>
    /// <param name="bytes">完整 WAV 字节。</param>
    /// <returns>时长（毫秒）；非 RIFF/WAVE、缺 <c>fmt </c>/<c>data</c> 块、<c>nAvgBytesPerSec</c> 或 data 长度为 0、块被截断 → <see langword="null"/>。</returns>
    public static int? TryReadDurationMs(ReadOnlySpan<byte> bytes)
    {
        if (!HasRiffWaveHeader(bytes))
        {
            return null;
        }

        long? avgBytesPerSec = null;
        long? dataSize = null;
        var pos = RiffHeaderLength;

        while (pos + 8 <= bytes.Length)
        {
            var chunkId = bytes.Slice(pos, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4));
            var dataStart = pos + 8;
            var remaining = (long)bytes.Length - dataStart;

            if (chunkId.SequenceEqual("fmt "u8))
            {
                // fmt 块：audioFormat(2) channels(2) sampleRate(4) byteRate(4) blockAlign(2) bitsPerSample(2) [cbSize(2)]
                // nAvgBytesPerSec 在块内偏移 8（16 字节与 18 字节两种 fmt 都成立）
                if (chunkSize < 16 || remaining < 16)
                {
                    return null; // fmt 被截断 → 畸形
                }

                avgBytesPerSec = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(dataStart + 8, 4));
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                // data 块长度：以块头声明为准，但不得超出现有缓冲区（畸形文件按剩余字节算，防越界/溢出）
                dataSize = Math.Min((long)chunkSize, remaining);
                break;
            }

            // 下一块：8 字节块头 + chunkSize + RIFF 规范奇数长度补 1 字节
            var advance = (long)chunkSize + (chunkSize & 1);
            var next = dataStart + advance;
            if (next > bytes.Length || next <= pos)
            {
                break; // 块被截断 → 不再前进
            }

            pos = (int)next;
        }

        if (avgBytesPerSec is null or <= 0 || dataSize is null or <= 0)
        {
            return null;
        }

        return (int)Math.Round((double)dataSize.Value / avgBytesPerSec.Value * 1000);
    }

    /// <summary>解析时长；失败（解析不到）返回 0（设计：解析失败 → 0）。</summary>
    /// <param name="bytes">完整 WAV 字节。</param>
    /// <returns>时长（毫秒）或 0。</returns>
    public static int ReadDurationMs(ReadOnlySpan<byte> bytes) => TryReadDurationMs(bytes) ?? 0;
}
