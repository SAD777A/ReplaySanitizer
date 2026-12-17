using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace ReplaySanitizer.Core;

/// <summary>
/// .dat 录像容器格式：文件头（0x68）、ChapterArray（0x304）、DataSegment（0x36C+）与 8 人本封包字段偏移。
/// 布局与 Python 参考实现 sanitizer/format.py 保持字节级一致。
/// </summary>
public static class ReplayFormat
{
    public static readonly byte[] Magic = Encoding.ASCII.GetBytes("FFXIVREPLAY");

    public const int HeaderSize = 0x68;
    public const int ChapterOffset = HeaderSize;
    public const int ChapterArraySize = 0x304;
    public const int ChapterMax = 64;
    public const int ChapterEntrySize = 12; // <iII
    public const int DataStart = HeaderSize + ChapterArraySize; // 0x36C
    public const int SegmentHeaderSize = 12; // <HHII

    // 文件头字段偏移
    public const int HdrVersion = 0x0C;
    public const int HdrTimestamp = 0x14;
    public const int HdrInfo = 0x28;
    public const int HdrLocalCid = 0x30;
    public const int HdrJobs = 0x38;
    public const int HdrPlayerIndex = 0x40;
    public const int HdrReplayLength = 0x48;

    public const uint PlayerOidMin = 0x10000000;
    public const uint PlayerOidMax = 0x20000000;

    public const int NameField = 32;
    public const int CustomizeLen = 26;
    public const int ArmorLen = 40; // 10 x u32
    public const int Dye2Len = 10; // 10 x u8

    // PlayerSpawn（664B）
    public const int SpawnAccount = 0x00;
    public const int SpawnCid = 0x08;
    public const int SpawnTitle = 0x10;
    public const int SpawnCurrentWorld = 0x14;
    public const int SpawnHomeWorld = 0x16;
    public const int SpawnGc = 0x19;
    public const int SpawnGcRank = 0x1A;
    public const int SpawnWeaponMain = 0x30;
    public const int SpawnWeaponOff = 0x38;
    public const int SpawnLevel = 0x96;
    public const int SpawnJob = 0x97;
    public const int SpawnOnlineStatus = 0x9E;
    public const int SpawnArmor = 0x21C;
    public const int SpawnDye2 = 0x244;
    public const int SpawnGlasses = 0x24E;
    public const int SpawnName = 0x252; // 594
    public const int SpawnCustomize = 0x272; // 626
    public const int SpawnMinLen = SpawnCustomize + CustomizeLen; // 652
    public const byte OnlineStatusInDuty = 0x24;

    // PartyList（默认预期偏移，实际由探测确定）
    public const int PartyDefaultStride = 456;
    public const int PartyDefaultWorld = 0x50;
    public const int PartyIdLen = 16; // 尾部 PartyId + PartyId_2

    // Banner（8 x 176 = 1408B）
    public const int BannerSlot = 176;
    public const int BannerSlots = 8;
    public const int BannerLen = BannerSlot * BannerSlots;
    public const int BannerAccount = 0;
    public const int BannerCid = 8;
    public const int BannerFlags = 16;
    public const byte BannerFlagCustom = 0x02;
    public const int BannerJob = 17;
    public const int BannerPortraitStart = 18;
    public const int BannerPortraitEnd = 72;
    public const int BannerItemsStart = 72;
    public const int BannerItemsEnd = 120;
    public const int BannerPadStart = 120;
    public const int BannerPadEnd = 124;
    public const int BannerCustomize = 124;
    public const int BannerTailStart = 150;
    public const int BannerTailEnd = 176;

    // ModelEquip（72B）
    public const int EquipLen = 72;
    public const int EquipWeaponMain = 0;
    public const int EquipWeaponOff = 8;
    public const int EquipJob = 0x11;
    public const int EquipArmor = 20;
    public const int EquipDye2 = 60;
    public const int EquipGlasses = 70;

    // 单人身份事件包（如 Countdown：64B）
    public const int CountdownDefaultAccount = 0x00;
    public const int CountdownDefaultCid = 0x08;
    public const int CountdownDefaultWorld = 0x14;
    public const int CountdownDefaultEntity = 0x10;
    public const int CountdownDefaultName = 0x1B;

    public static ReplayHeader ParseHeader(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < DataStart)
            throw new ReplayException(ReplayErrorKind.NotReplay, $"文件过短（{buf.Length} B），不足文件头 + ChapterArray");
        if (!buf[..Magic.Length].SequenceEqual(Magic))
            throw new ReplayException(ReplayErrorKind.NotReplay, "不是 FFXIVREPLAY 录像文件");

        var version = BinaryPrimitives.ReadInt16LittleEndian(buf[0x0C..]);
        var osType = BinaryPrimitives.ReadInt16LittleEndian(buf[0x0E..]);
        var build = BinaryPrimitives.ReadInt32LittleEndian(buf[0x10..]);
        var timestamp = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x14..]);
        var totalMs = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x18..]);
        var displayedMs = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x1C..]);
        var contentId = BinaryPrimitives.ReadUInt16LittleEndian(buf[0x20..]);
        var replayLength = BinaryPrimitives.ReadInt32LittleEndian(buf[HdrReplayLength..]);
        if (replayLength < 0 || DataStart + (long)replayLength > buf.Length)
            throw new ReplayException(ReplayErrorKind.NotReplay, $"replayLength={replayLength} 超出文件范围（{buf.Length} B）");

        var jobs = new byte[8];
        buf.Slice(HdrJobs, 8).CopyTo(jobs);
        return new ReplayHeader(
            version,
            osType,
            build,
            timestamp,
            totalMs,
            displayedMs,
            contentId,
            buf[HdrInfo],
            BinaryPrimitives.ReadUInt64LittleEndian(buf[HdrLocalCid..]),
            jobs,
            buf[HdrPlayerIndex],
            replayLength);
    }

    public static ReplayChapter[] ParseChapters(ReadOnlySpan<byte> buf)
    {
        var count = BinaryPrimitives.ReadInt32LittleEndian(buf[ChapterOffset..]);
        if (count < 0 || count > ChapterMax)
            throw new ReplayException(ReplayErrorKind.NotReplay, $"ChapterArray 数量异常：{count}");
        var chapters = new ReplayChapter[count];
        var baseOff = ChapterOffset + 4;
        for (var i = 0; i < count; i++)
        {
            var off = baseOff + (i * ChapterEntrySize);
            chapters[i] = new ReplayChapter(
                BinaryPrimitives.ReadInt32LittleEndian(buf[off..]),
                BinaryPrimitives.ReadUInt32LittleEndian(buf[(off + 4)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(buf[(off + 8)..]));
        }

        return chapters;
    }

    public static ReplaySegment[] ParseSegments(ReadOnlySpan<byte> buf, int start, int end)
    {
        var list = new List<ReplaySegment>(1024);
        var off = start;
        while (off + SegmentHeaderSize <= end)
        {
            var op = BinaryPrimitives.ReadUInt16LittleEndian(buf[off..]);
            var len = BinaryPrimitives.ReadUInt16LittleEndian(buf[(off + 2)..]);
            var ms = BinaryPrimitives.ReadUInt32LittleEndian(buf[(off + 4)..]);
            var oid = BinaryPrimitives.ReadUInt32LittleEndian(buf[(off + 8)..]);
            var body = off + SegmentHeaderSize;
            if (body + len > end)
                throw new ReplayException(ReplayErrorKind.NotReplay, $"segment @0x{off:X} 长度 {len} 越过数据区末尾");
            list.Add(new ReplaySegment(op, len, ms, oid, body));
            off = body + len;
        }

        if (off != end)
            throw new ReplayException(ReplayErrorKind.NotReplay, $"segment 链在 0x{off:X} 结束，数据区末尾为 0x{end:X}");
        return list.ToArray();
    }

    public static ParsedReplay ParseReplay(ReadOnlySpan<byte> buf)
    {
        var header = ParseHeader(buf);
        var chapters = ParseChapters(buf);
        var segments = ParseSegments(buf, DataStart, DataStart + header.ReplayLength);
        return new ParsedReplay(header, chapters, segments);
    }

    public static byte[]? ReadCStr(ReadOnlySpan<byte> buf, int pos, int size = NameField)
    {
        if (pos < 0 || size < 0 || pos + size > buf.Length)
            return null;
        var slice = buf.Slice(pos, size);
        var end = slice.IndexOf((byte)0);
        return end < 0 ? null : slice[..end].ToArray();
    }

    public static ushort U16(ReadOnlySpan<byte> buf, int pos) => BinaryPrimitives.ReadUInt16LittleEndian(buf[pos..]);
    public static uint U32(ReadOnlySpan<byte> buf, int pos) => BinaryPrimitives.ReadUInt32LittleEndian(buf[pos..]);
    public static ulong U64(ReadOnlySpan<byte> buf, int pos) => BinaryPrimitives.ReadUInt64LittleEndian(buf[pos..]);

    public static byte[] D4(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        return b;
    }

    public static byte[] Q8(ulong value)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, value);
        return b;
    }

    /// <summary>在 [start, end) 中按不重叠顺序返回 needle 的全部出现位置。</summary>
    public static List<int> FindAll(ReadOnlySpan<byte> buf, ReadOnlySpan<byte> needle, int start = 0, int? end = null)
    {
        var result = new List<int>();
        if (needle.Length == 0)
            return result;
        var stop = end ?? buf.Length;
        var pos = start;
        while (pos + needle.Length <= stop)
        {
            var idx = buf.Slice(pos, stop - pos).IndexOf(needle);
            if (idx < 0)
                break;
            var hit = pos + idx;
            result.Add(hit);
            pos = hit + needle.Length;
        }

        return result;
    }

    public static byte[] BuildReplay(
        IEnumerable<(ushort Opcode, uint Ms, uint Oid, byte[] Body)> segments,
        byte[]? jobs = null,
        byte playerIndex = 0,
        uint timestamp = 0,
        ulong localCid = 0,
        int build = 0,
        ushort contentId = 0,
        uint totalMs = 0,
        IEnumerable<(int Type, uint Offset, uint Ms)>? chapters = null,
        short version = 5,
        short osType = 3,
        byte[]? trailer = null)
    {
        var data = new List<byte>();
        var segHdr = new byte[SegmentHeaderSize];
        foreach (var (op, ms, oid, body) in segments)
        {
            if (body.Length > 0xFFFF)
                throw new ReplayException(ReplayErrorKind.InvalidArgs, $"segment 正文过长：{body.Length}");
            BinaryPrimitives.WriteUInt16LittleEndian(segHdr.AsSpan(0, 2), op);
            BinaryPrimitives.WriteUInt16LittleEndian(segHdr.AsSpan(2, 2), (ushort)body.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(segHdr.AsSpan(4, 4), ms);
            BinaryPrimitives.WriteUInt32LittleEndian(segHdr.AsSpan(8, 4), oid);
            data.AddRange(segHdr);
            data.AddRange(body);
        }

        var jobBytes = jobs ?? Array.Empty<byte>();
        if (jobBytes.Length > 8)
            throw new ReplayException(ReplayErrorKind.InvalidArgs, "jobs 最多 8 个");
        var chapterList = chapters == null ? new List<(int, uint, uint)>() : new List<(int, uint, uint)>(chapters);
        if (chapterList.Count > ChapterMax)
            throw new ReplayException(ReplayErrorKind.InvalidArgs, "chapters 过多");

        var trailerBytes = trailer ?? Array.Empty<byte>();
        var output = new byte[DataStart + data.Count + trailerBytes.Length];
        var span = output.AsSpan();
        Magic.CopyTo(span);
        BinaryPrimitives.WriteInt16LittleEndian(span[0x0C..], version);
        BinaryPrimitives.WriteInt16LittleEndian(span[0x0E..], osType);
        BinaryPrimitives.WriteInt32LittleEndian(span[0x10..], build);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x14..], timestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x18..], totalMs);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x1C..], totalMs);
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x20..], contentId);
        BinaryPrimitives.WriteUInt64LittleEndian(span[HdrLocalCid..], localCid);
        jobBytes.CopyTo(span[HdrJobs..]);
        span[HdrPlayerIndex] = playerIndex;
        BinaryPrimitives.WriteInt32LittleEndian(span[HdrReplayLength..], data.Count);
        BinaryPrimitives.WriteInt32LittleEndian(span[ChapterOffset..], chapterList.Count);
        for (var i = 0; i < chapterList.Count; i++)
        {
            var off = ChapterOffset + 4 + (i * ChapterEntrySize);
            BinaryPrimitives.WriteInt32LittleEndian(span[off..], chapterList[i].Item1);
            BinaryPrimitives.WriteUInt32LittleEndian(span[(off + 4)..], chapterList[i].Item2);
            BinaryPrimitives.WriteUInt32LittleEndian(span[(off + 8)..], chapterList[i].Item3);
        }

        data.CopyTo(output, DataStart);
        if (trailerBytes.Length > 0)
            trailerBytes.CopyTo(output, DataStart + data.Count);
        return output;
    }
}

public sealed record ReplayHeader(
    short Version,
    short OsType,
    int Build,
    uint Timestamp,
    uint TotalMs,
    uint DisplayedMs,
    ushort ContentId,
    byte Info,
    ulong LocalCid,
    byte[] Jobs,
    byte PlayerIndex,
    int ReplayLength);

public readonly record struct ReplayChapter(int Type, uint Offset, uint Ms);

public readonly record struct ReplaySegment(ushort Opcode, ushort Length, uint Ms, uint Oid, int Offset)
{
    public int End => this.Offset + this.Length;
}

public sealed record ParsedReplay(ReplayHeader Header, ReplayChapter[] Chapters, ReplaySegment[] Segments)
{
    public int DataEnd => ReplayFormat.DataStart + this.Header.ReplayLength;
}
