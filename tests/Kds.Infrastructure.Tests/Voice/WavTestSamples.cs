namespace Kds.Infrastructure.Tests.Voice;

using System.Buffers.Binary;
using System.Text;

/// <summary>
/// WAV 样本构造器（设计 <c>docs/Design/voice-screen-playback.md</c> §1.1 #14 实测数据）：
/// SAPI5 输出 <c>fmt </c> 块 size=18（PCM=1 / 单声道 / 22050 Hz / byteRate=44100 / 16 bit），
/// 9 字中文 → <c>data</c> 140400 B、整文件 140446 B。
/// </summary>
internal static class WavTestSamples
{
    public const int MeasuredByteRate = 44100;
    public const int MeasuredDataSize = 140400;
    public const int MeasuredTotalSize = 140446; // 12(RIFF) + 8 + 18(fmt) + 8 + 140400(data)
    public const int MeasuredExpectedDurationMs = 3184; // round(140400 / 44100 * 1000) = 3183.67 → 3184

    /// <summary>按 §1.1 #14 实测布局构造的 WAV（fmt 块 size=18，data 起始偏移 46）。</summary>
    public static byte[] MeasuredSapiWave() => BuildWave(
        byteRate: MeasuredByteRate,
        dataSize: MeasuredDataSize,
        fmtChunkSize: 18);

    public static byte[] BuildWave(
        int byteRate = MeasuredByteRate,
        int dataSize = MeasuredDataSize,
        int fmtChunkSize = 18,
        int sampleRate = 22050,
        short channels = 1,
        short bitsPerSample = 16,
        short audioFormat = 1,
        IReadOnlyList<(string Id, byte[] Payload)>? chunksBeforeFmt = null,
        IReadOnlyList<(string Id, byte[] Payload)>? chunksBeforeData = null,
        bool includeFmtChunk = true,
        bool includeDataChunk = true,
        byte[]? dataPayload = null,
        int? declaredDataSize = null)
    {
        var body = new MemoryStream();

        if (chunksBeforeFmt is not null)
        {
            foreach (var (id, payload) in chunksBeforeFmt)
            {
                AppendChunk(body, id, payload);
            }
        }

        if (includeFmtChunk)
        {
            var fmtPayload = new byte[fmtChunkSize];
            if (fmtChunkSize >= 16)
            {
                BinaryPrimitives.WriteInt16LittleEndian(fmtPayload.AsSpan(0, 2), audioFormat);
                BinaryPrimitives.WriteInt16LittleEndian(fmtPayload.AsSpan(2, 2), channels);
                BinaryPrimitives.WriteInt32LittleEndian(fmtPayload.AsSpan(4, 4), sampleRate);
                BinaryPrimitives.WriteInt32LittleEndian(fmtPayload.AsSpan(8, 4), byteRate);
                BinaryPrimitives.WriteInt16LittleEndian(fmtPayload.AsSpan(12, 2), (short)(channels * bitsPerSample / 8));
                BinaryPrimitives.WriteInt16LittleEndian(fmtPayload.AsSpan(14, 2), bitsPerSample);
            }

            // fmtChunkSize == 18 时尾部 2 字节为 cbSize=0（实测 SAPI5 输出）
            AppendChunk(body, "fmt ", fmtPayload);
        }

        if (chunksBeforeData is not null)
        {
            foreach (var (id, payload) in chunksBeforeData)
            {
                AppendChunk(body, id, payload);
            }
        }

        if (includeDataChunk)
        {
            var payload = dataPayload ?? new byte[dataSize];
            if (declaredDataSize is { } declared && declared != payload.Length)
            {
                // 显式声明 chunkSize 与 payload 不同的畸形样本
                AppendChunkHeader(body, "data", (uint)declared);
                body.Write(payload);
            }
            else
            {
                AppendChunk(body, "data", payload);
            }
        }

        var bodyBytes = body.ToArray();
        var result = new byte[12 + bodyBytes.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)(result.Length - 8));
        Encoding.ASCII.GetBytes("WAVE").CopyTo(result, 8);
        bodyBytes.CopyTo(result, 12);
        return result;
    }

    private static void AppendChunk(Stream stream, string id, byte[] payload)
    {
        AppendChunkHeader(stream, id, (uint)payload.Length);
        stream.Write(payload);
        if ((payload.Length & 1) == 1)
        {
            stream.WriteByte(0); // RIFF 规范：奇数长度 chunk 补 1 字节
        }
    }

    private static void AppendChunkHeader(Stream stream, string id, uint size)
    {
        Span<byte> header = stackalloc byte[8];
        Encoding.ASCII.GetBytes(id).CopyTo(header[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], size);
        stream.Write(header);
    }
}
