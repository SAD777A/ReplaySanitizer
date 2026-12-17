using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReplaySanitizer.Core;

public sealed record SanitizeOptions(
    bool JobLook = false,
    bool KeepRace = false,
    bool KeepWorld = false,
    bool KeepCid = false,
    bool KeepAccount = false,
    bool KeepBanner = false,
    ushort World = ReplaySanitizerEngine.DefaultWorld,
    uint Timestamp = ReplaySanitizerEngine.DefaultTimestamp,
    OpcodeOverrides? Overrides = null)
{
    public bool AnyDebugKeep => this.KeepWorld || this.KeepCid || this.KeepAccount || this.KeepBanner;

    /// <summary>实际写入文件头的时间：排错输出沿用默认时间时改用 <see cref="ReplaySanitizerEngine.DebugTimestamp"/>。</summary>
    public uint HeaderTimestamp =>
        this.AnyDebugKeep && this.Timestamp == ReplaySanitizerEngine.DefaultTimestamp
            ? ReplaySanitizerEngine.DebugTimestamp
            : this.Timestamp;
}

public sealed record SameJobEntry(string Label, byte? DyeId, string? DyeName);

public sealed record SanitizeReport(
    DetectedLayout Layout,
    int Names,
    int[] NameHits,
    int BareNameHits,
    int[]? CidHits,
    int[]? AccountHits,
    int[] PartyIdHits,
    int? WorldFields,
    int SpawnSegments,
    int? BannerSlots,
    int EquipSegments,
    int WorldPacketSegments,
    int NpcSegments,
    int LeftoverLatin,
    SameJobEntry[] SameJobEntries);

/// <summary>
/// 脱敏管线：探测 -> 收集身份 -> 按值替换 -> 结构化原地覆写 -> fail-closed 多层回扫。
/// 与 Python 参考实现 sanitizer/core.py（含全部 P0/P1 修复）保持字节级一致。
/// </summary>
public static partial class ReplaySanitizerEngine
{
    public const ulong FakeCidBase = 0x0040000000000000UL | 0xF000UL;
    public const ulong FakeAccountBase = 0x00AA00000000F000UL;
    public static readonly ulong[] FakePartyIds = { 0x0001000000000001UL, 0x0001000000000002UL };
    public const ushort DefaultWorld = 40;
    public const uint DefaultTimestamp = 1767225600U; // 2026-01-01 00:00:00 UTC

    /// <summary>排错输出（保留任一真实信息）使用默认时间时改写为此值，便于仅凭文件头把它和可分享输出区分开。</summary>
    public const uint DebugTimestamp = DefaultTimestamp + 1;

    [GeneratedRegex(@"(?<![A-Za-z'\-])[A-Z][a-z'\-]{1,14} [A-Z][a-z'\-]{1,14}(?=\x00)", RegexOptions.CultureInvariant)]
    private static partial Regex LatinNameRegex();

    public static List<string> FakeNameCandidates(int index, int? job = null, int? jobRank = null)
    {
        var list = new List<string>();
        if (job.HasValue && JobLooks.JobAbbr.TryGetValue(job.Value, out var abbr))
        {
            if (jobRank.HasValue)
            {
                list.Add($"{abbr} {jobRank.Value}");
                list.Add($"{abbr}{jobRank.Value}");
                list.Add($"{abbr[0]}{jobRank.Value}");
            }
            else
            {
                list.Add(abbr);
            }
        }

        if (index < 26)
        {
            var letter = (char)('A' + index);
            var lower3 = new string(char.ToLowerInvariant(letter), 3);
            list.Add($"Player {letter}{lower3}");
            list.Add($"Player {letter}");
            list.Add($"P {letter}");
            list.Add($"P{index + 1:D2}");
            list.Add(letter.ToString());
            return list;
        }

        var tag = $"P{index + 1:D2}";
        list.Add($"Player {tag}");
        list.Add($"P {index + 1:D2}");
        list.Add(tag);
        if (index < 26 * 26)
            list.Add($"{(char)('A' + (index / 26))}{(char)('a' + (index % 26))}");
        return list;
    }

    public static byte[] FakeName(
        int index,
        int maxLen,
        IReadOnlyList<byte[]> avoid,
        int? job = null,
        int? jobRank = null,
        HashSet<byte[]>? used = null)
    {
        foreach (var cand in FakeNameCandidates(index, job, jobRank))
        {
            var raw = Encoding.ASCII.GetBytes(cand);
            if (raw.Length > maxLen)
                continue;
            if (used != null && used.Contains(raw))
                continue;
            var hitOrig = false;
            foreach (var orig in avoid)
            {
                if (orig.Length > 0 && raw.AsSpan().IndexOf(orig) >= 0)
                {
                    hitOrig = true;
                    break;
                }
            }

            if (!hitOrig)
                return raw;
        }

        throw new ReplayException(ReplayErrorKind.Error, $"第 {index + 1} 个姓名过短（{maxLen} B），无法生成假名");
    }

    internal static Dictionary<ulong, int?> ComputeSameJobRanks(DetectedPlayer[] players)
    {
        var counts = new Dictionary<byte, int>();
        foreach (var p in players)
            counts[p.Job] = counts.GetValueOrDefault(p.Job) + 1;
        var seen = new Dictionary<byte, int>();
        var ranks = new Dictionary<ulong, int?>();
        foreach (var p in players)
        {
            if (counts[p.Job] > 1)
            {
                seen[p.Job] = seen.GetValueOrDefault(p.Job) + 1;
                ranks[p.Cid] = seen[p.Job];
            }
            else
            {
                ranks[p.Cid] = null;
            }
        }

        return ranks;
    }

    internal sealed class Identities
    {
        public List<byte[]> Names { get; } = new();
        public List<ulong> Cids { get; } = new();
        public List<ulong> Accounts { get; } = new();
        public List<(ulong Value, int Slot)> PartyIds { get; } = new();
    }

    internal static Identities CollectIdentities(ReadOnlySpan<byte> buf, ParsedReplay replay, DetectedLayout layout)
    {
        var ids = new Identities();
        var nameSet = new HashSet<byte[]>(ByteArrayComparer.Instance);
        var cidSet = new HashSet<ulong>();
        var accSet = new HashSet<ulong>();
        var pidSet = new HashSet<ulong>();
        var nameOwner = new Dictionary<byte[], ulong>(ByteArrayComparer.Instance);
        var byCid = layout.ByCid();

        void AddName(byte[] n)
        {
            if (n.Length > 0 && nameSet.Add(n))
                ids.Names.Add(n);
        }

        void AddCid(ulong c)
        {
            if (c != 0 && cidSet.Add(c))
                ids.Cids.Add(c);
        }

        void AddAcc(ulong a)
        {
            if (a != 0 && accSet.Add(a))
                ids.Accounts.Add(a);
        }

        void AddPerson(ulong cid, byte[]? name, string where)
        {
            if (name == null || (name.Length > 0 && !ReplayDetector.IsValidName(name)))
                throw new ReplayException(ReplayErrorKind.Detect, $"{where} 中的姓名字段不合法，中止");
            if (name.Length > 0 && cid != 0)
            {
                if (nameOwner.TryGetValue(name, out var existing))
                {
                    if (existing != cid)
                        throw new ReplayException(ReplayErrorKind.Detect, $"{where} 自相矛盾：同一姓名对应多个 ContentId");
                }
                else
                {
                    nameOwner[name] = cid;
                }
            }

            AddName(name);
            AddCid(cid);
        }

        if (replay.Header.LocalCid != 0)
            AddCid(replay.Header.LocalCid);

        foreach (var p in layout.Players)
        {
            AddPerson(p.Cid, p.Name, "PlayerSpawn");
            AddAcc(p.AccountId);
        }

        if (layout.Party is { } party)
        {
            foreach (var seg in SegmentsOf(replay, party.Opcode))
            {
                foreach (var baseOff in party.SlotBases())
                {
                    var s = seg.Offset + baseOff;
                    AddPerson(ReplayFormat.U64(buf, s + party.CidOff), ReplayFormat.ReadCStr(buf, s + party.NameOff), "PartyList");
                }

                if (party.PartyIdOff.HasValue)
                {
                    for (var k = 0; k < 2; k++)
                    {
                        var pid = ReplayFormat.U64(buf, seg.Offset + party.PartyIdOff.Value + (8 * k));
                        if (pid != 0 && pidSet.Add(pid))
                            ids.PartyIds.Add((pid, k));
                    }
                }
            }
        }

        if (layout.BannerOp.HasValue)
        {
            foreach (var seg in SegmentsOf(replay, layout.BannerOp.Value))
            {
                for (var k = 0; k < ReplayFormat.BannerSlots; k++)
                {
                    var s = seg.Offset + (k * ReplayFormat.BannerSlot);
                    var cid = ReplayFormat.U64(buf, s + ReplayFormat.BannerCid);
                    if (cid != 0)
                    {
                        AddCid(cid);
                        AddAcc(ReplayFormat.U64(buf, s + ReplayFormat.BannerAccount));
                    }
                }
            }
        }

        foreach (var wp in layout.WorldPackets)
        {
            var where = $"事件封包 {ReplayDetector.FmtOp(wp.Opcode)}";
            var nameCap = Math.Min(ReplayFormat.NameField, wp.Length - wp.NameOff);
            foreach (var seg in SegmentsOf(replay, wp.Opcode))
            {
                var cid = ReplayFormat.U64(buf, seg.Offset + wp.CidOff);
                var name = ReplayFormat.ReadCStr(buf, seg.Offset + wp.NameOff, nameCap);
                if (cid == 0 && name is { Length: 0 })
                    continue;
                if (cid == 0 || name == null || name.Length == 0)
                    throw new ReplayException(ReplayErrorKind.Detect, $"{where} 存在无法确认的身份字段，中止");
                AddPerson(cid, name, where);
                if (wp.AccountOff.HasValue)
                {
                    var acc = ReplayFormat.U64(buf, seg.Offset + wp.AccountOff.Value);
                    if (byCid.TryGetValue(cid, out var known) && known.AccountId != 0 && acc != 0 && acc != known.AccountId)
                        throw new ReplayException(ReplayErrorKind.Detect, $"{where} 自相矛盾：同一 ContentId 的 AccountId 不一致");
                    AddAcc(acc);
                }
            }
        }

        return ids;
    }

    internal static Dictionary<byte[], byte[]> PlanFakeNames(
        Identities ids,
        DetectedLayout layout,
        Dictionary<ulong, int?> ranks)
    {
        var playerByName = new Dictionary<byte[], DetectedPlayer>(ByteArrayComparer.Instance);
        foreach (var p in layout.Players)
            playerByName[p.Name] = p;

        var fakes = new Dictionary<byte[], byte[]>(ByteArrayComparer.Instance);
        var used = new HashSet<byte[]>(ByteArrayComparer.Instance);
        for (var i = 0; i < ids.Names.Count; i++)
        {
            var name = ids.Names[i];
            int? job = null;
            int? rank = null;
            if (playerByName.TryGetValue(name, out var p))
            {
                job = p.Job;
                rank = ranks[p.Cid];
            }

            var fake = FakeName(i, name.Length, ids.Names, job, rank, used);
            fakes[name] = fake;
            used.Add(fake);
        }

        return fakes;
    }

    public static (byte[] Output, SanitizeReport Report) Sanitize(ReadOnlySpan<byte> data, SanitizeOptions? options = null)
    {
        options ??= new SanitizeOptions();
        if (options.KeepRace && !options.JobLook)
            throw new ReplayException(ReplayErrorKind.InvalidArgs, "--keep-race 需要配合 --job-look 使用");

        var replay = ReplayFormat.ParseReplay(data);
        var layout = ReplayDetector.DetectLayout(data, replay, options.Overrides);
        if (layout.Party != null && !layout.Party.WorldOff.HasValue && !options.KeepWorld)
            throw new ReplayException(ReplayErrorKind.Detect, $"PartyList {ReplayDetector.FmtOp(layout.Party.Opcode)} 中无法交叉核对 World 偏移；可用 --keep-world 排错");

        var unresolvedWps = layout.WorldPackets.Where(wp => !wp.WorldOff.HasValue).ToArray();
        if (unresolvedWps.Length > 0 && !options.KeepWorld)
        {
            var ops = string.Join(", ", unresolvedWps.Select(wp => ReplayDetector.FmtOp(wp.Opcode)));
            throw new ReplayException(ReplayErrorKind.Detect, $"事件封包 {ops} 中存在多个或冲突的 World 偏移无法唯一确定；可用 --keep-world 排错");
        }

        var ids = CollectIdentities(data, replay, layout);
        var byOid = layout.ByOid();
        var ranks = ComputeSameJobRanks(layout.Players);

        var targets = new Dictionary<ulong, byte[]>();
        var gears = new Dictionary<ulong, JobGear>();
        if (options.JobLook)
        {
            foreach (var p in layout.Players)
            {
                var rank = ranks[p.Cid];
                var dye = rank.HasValue ? JobLooks.SameJobDye(rank.Value).Id : (byte)0;
                gears[p.Cid] = JobLooks.GetJobGear(p.Job, dye);
                targets[p.Cid] = JobLooks.AnonymizeCustomize(p.Customize, options.KeepRace);
            }
        }

        var (npcEdits, npcSegments) = options.JobLook
            ? PlanNpcEdits(data, replay, layout, targets, gears)
            : (new Dictionary<int, byte[]>(), 0);

        var output = data.ToArray();
        var ds = ReplayFormat.DataStart;
        var de = replay.DataEnd;

        // 1. 按值替换：姓名（长度降序，先 name\0 再裸名）、ContentId、AccountId、PartyId
        var fakes = PlanFakeNames(ids, layout, ranks);
        var ordered = ids.Names
            .Select((name, idx) => (Index: idx, Name: name))
            .OrderByDescending(item => item.Name.Length)
            .ThenBy(item => item.Index)
            .ToArray();

        var hitMap = new Dictionary<byte[], int>(ByteArrayComparer.Instance);
        foreach (var (_, name) in ordered)
        {
            var oldZ = new byte[name.Length + 1];
            name.CopyTo(oldZ, 0);
            var newZ = new byte[name.Length + 1];
            fakes[name].CopyTo(newZ, 0);
            hitMap[name] = ReplaceAll(output, oldZ, newZ, ds, de);
        }

        var nameHits = ids.Names.Select(n => hitMap[n]).ToArray();
        var bareNameHits = 0;
        foreach (var (_, name) in ordered)
        {
            var padded = new byte[name.Length];
            Array.Fill(padded, (byte)' ');
            fakes[name].CopyTo(padded, 0);
            bareNameHits += ReplaceAll(output, name, padded, ds, de);
        }

        int[]? cidHits = null;
        if (!options.KeepCid)
        {
            cidHits = new int[ids.Cids.Count];
            for (var i = 0; i < ids.Cids.Count; i++)
                cidHits[i] = ReplaceAll(output, ReplayFormat.Q8(ids.Cids[i]), ReplayFormat.Q8(FreshFake(FakeCidBase, i, ids.Cids)), ds, de);
        }

        int[]? accountHits = null;
        if (!options.KeepAccount)
        {
            accountHits = new int[ids.Accounts.Count];
            for (var i = 0; i < ids.Accounts.Count; i++)
                accountHits[i] = ReplaceAll(output, ReplayFormat.Q8(ids.Accounts[i]), ReplayFormat.Q8(FreshFake(FakeAccountBase, i, ids.Accounts)), ds, de);
        }

        var partyIdHits = new int[ids.PartyIds.Count];
        for (var i = 0; i < ids.PartyIds.Count; i++)
        {
            var (pid, slot) = ids.PartyIds[i];
            partyIdHits[i] = ReplaceAll(output, ReplayFormat.Q8(pid), ReplayFormat.Q8(FakePartyIds[slot]), ds, de);
        }

        // 2. PlayerSpawn 原地覆写
        var worldBytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(worldBytes, options.World);
        var worldFields = 0;
        var spawnSegs = SegmentsOf(replay, layout.SpawnOp);
        foreach (var seg in spawnSegs)
        {
            var b = seg.Offset;
            var cid = ReplayFormat.U64(data, b + ReplayFormat.SpawnCid);
            if (!options.KeepWorld)
            {
                worldBytes.CopyTo(output, b + ReplayFormat.SpawnCurrentWorld);
                worldBytes.CopyTo(output, b + ReplayFormat.SpawnHomeWorld);
                worldFields += 2;
            }

            output[b + ReplayFormat.SpawnTitle] = 0;
            output[b + ReplayFormat.SpawnTitle + 1] = 0;
            output[b + ReplayFormat.SpawnGc] = 0;
            output[b + ReplayFormat.SpawnGcRank] = 0;
            output[b + ReplayFormat.SpawnOnlineStatus] = ReplayFormat.OnlineStatusInDuty;
            output[b + ReplayFormat.SpawnGlasses] = 0;
            output[b + ReplayFormat.SpawnGlasses + 1] = 0;
            if (options.JobLook)
            {
                WriteGear(output, b, gears[cid], ReplayFormat.SpawnWeaponMain, ReplayFormat.SpawnWeaponOff,
                    ReplayFormat.SpawnArmor, ReplayFormat.SpawnDye2, ReplayFormat.SpawnGlasses);
                targets[cid].CopyTo(output, b + ReplayFormat.SpawnCustomize);
            }
        }

        // 3. PartyList 槽位 World & 单人身份事件包 World
        if (layout.Party is { WorldOff: { } partyWorldOff } party && !options.KeepWorld)
        {
            foreach (var seg in SegmentsOf(replay, party.Opcode))
            {
                foreach (var baseOff in party.SlotBases())
                {
                    var s = seg.Offset + baseOff;
                    if (ReplayFormat.U64(data, s + party.CidOff) != 0)
                    {
                        worldBytes.CopyTo(output, s + partyWorldOff);
                        worldFields++;
                    }
                }
            }
        }

        var wpSegments = 0;
        if (!options.KeepWorld)
        {
            foreach (var wp in layout.WorldPackets)
            {
                if (!wp.WorldOff.HasValue)
                    continue;
                foreach (var seg in SegmentsOf(replay, wp.Opcode))
                {
                    if (ReplayFormat.U64(data, seg.Offset + wp.CidOff) != 0)
                    {
                        worldBytes.CopyTo(output, seg.Offset + wp.WorldOff.Value);
                        worldFields++;
                        wpSegments++;
                    }
                }
            }
        }

        // 4. Banner
        var bannerSlots = 0;
        if (layout.BannerOp.HasValue)
        {
            foreach (var seg in SegmentsOf(replay, layout.BannerOp.Value))
            {
                for (var k = 0; k < ReplayFormat.BannerSlots; k++)
                {
                    var s = seg.Offset + (k * ReplayFormat.BannerSlot);
                    var cid = ReplayFormat.U64(data, s + ReplayFormat.BannerCid);
                    if (!options.KeepBanner)
                    {
                        output[s + ReplayFormat.BannerFlags] = (byte)(output[s + ReplayFormat.BannerFlags] & ~ReplayFormat.BannerFlagCustom);
                        Array.Clear(output, s + ReplayFormat.BannerPortraitStart, ReplayFormat.BannerPortraitEnd - ReplayFormat.BannerPortraitStart);
                        Array.Clear(output, s + ReplayFormat.BannerItemsStart, ReplayFormat.BannerItemsEnd - ReplayFormat.BannerItemsStart);
                        Array.Clear(output, s + ReplayFormat.BannerPadStart, ReplayFormat.BannerPadEnd - ReplayFormat.BannerPadStart);
                        Array.Clear(output, s + ReplayFormat.BannerTailStart, ReplayFormat.BannerTailEnd - ReplayFormat.BannerTailStart);
                        if (cid != 0)
                            bannerSlots++;
                    }

                    if (options.JobLook && cid != 0)
                    {
                        var face = targets.TryGetValue(cid, out var t)
                            ? t
                            : JobLooks.AnonymizeCustomize(data.Slice(s + ReplayFormat.BannerCustomize, ReplayFormat.CustomizeLen), options.KeepRace);
                        face.CopyTo(output, s + ReplayFormat.BannerCustomize);
                    }
                }
            }
        }

        // 5. ModelEquip
        var equipCount = 0;
        if (layout.EquipOp.HasValue)
        {
            foreach (var seg in SegmentsOf(replay, layout.EquipOp.Value))
            {
                if (EquipJob(data, seg, byOid) == null)
                    continue;
                output[seg.Offset + ReplayFormat.EquipGlasses] = 0;
                output[seg.Offset + ReplayFormat.EquipGlasses + 1] = 0;
                if (options.JobLook)
                {
                    var gear = GearForEquip(data, seg, byOid, gears);
                    WriteGear(output, seg.Offset, gear, ReplayFormat.EquipWeaponMain, ReplayFormat.EquipWeaponOff,
                        ReplayFormat.EquipArmor, ReplayFormat.EquipDye2, ReplayFormat.EquipGlasses);
                }

                equipCount++;
            }
        }

        // 6. 玩家衍生 NPC
        foreach (var (pos, replacement) in npcEdits)
            replacement.CopyTo(output, pos);

        // 7. 文件头
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(ReplayFormat.HdrTimestamp, 4), options.HeaderTimestamp);
        BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(ReplayFormat.HdrLocalCid, 8), 0UL);

        // 8. fail-closed 多层回扫
        var problems = Verify(data, output, replay, layout, ids, options, targets, gears);
        if (problems.Count > 0)
            throw new ReplayException(ReplayErrorKind.Verify, "回扫校验失败，未写出任何文件：" + string.Join("；", problems));

        var sameJobList = new List<SameJobEntry>();
        foreach (var p in layout.Players)
        {
            if (ranks[p.Cid] is { } r)
            {
                var label = Encoding.ASCII.GetString(fakes[p.Name]);
                if (options.JobLook)
                {
                    var dye = JobLooks.SameJobDye(r);
                    sameJobList.Add(new SameJobEntry(label, dye.Id, dye.Name));
                }
                else
                {
                    sameJobList.Add(new SameJobEntry(label, null, null));
                }
            }
        }

        var fakeStrings = new HashSet<string>(fakes.Values.Select(v => Encoding.ASCII.GetString(v)), StringComparer.Ordinal);
        var latinSlice = Encoding.Latin1.GetString(output, ds, de - ds);
        var leftoverLatin = LatinNameRegex().Matches(latinSlice).Select(m => m.Value).Distinct().Count(s => !fakeStrings.Contains(s));

        var report = new SanitizeReport(
            layout,
            ids.Names.Count,
            nameHits,
            bareNameHits,
            cidHits,
            accountHits,
            partyIdHits,
            options.KeepWorld ? null : worldFields,
            spawnSegs.Count,
            options.KeepBanner ? null : bannerSlots,
            equipCount,
            wpSegments,
            npcSegments,
            leftoverLatin,
            sameJobList.ToArray());
        return (output, report);
    }

    private static List<string> Verify(
        ReadOnlySpan<byte> orig,
        byte[] whole,
        ParsedReplay replay,
        DetectedLayout layout,
        Identities ids,
        SanitizeOptions options,
        Dictionary<ulong, byte[]> targets,
        Dictionary<ulong, JobGear> gears)
    {
        var problems = new List<string>();
        if (whole.Length != orig.Length)
        {
            problems.Add($"输出长度 {whole.Length} != 输入 {orig.Length}");
            return problems;
        }

        ParsedReplay newReplay;
        try
        {
            newReplay = ReplayFormat.ParseReplay(whole);
        }
        catch (ReplayException ex)
        {
            problems.Add($"输出 segment 链损坏：{ex.Message}");
            return problems;
        }

        if (newReplay.Segments.Length != replay.Segments.Length)
        {
            problems.Add("输出 segment 头与输入不一致");
        }
        else
        {
            for (var i = 0; i < replay.Segments.Length; i++)
            {
                if (newReplay.Segments[i] != replay.Segments[i])
                {
                    problems.Add("输出 segment 头与输入不一致");
                    break;
                }
            }
        }

        if (!whole.AsSpan(0, ReplayFormat.Magic.Length).SequenceEqual(ReplayFormat.Magic)
            || ReplayFormat.U64(whole, ReplayFormat.HdrLocalCid) != 0
            || ReplayFormat.U32(whole, ReplayFormat.HdrTimestamp) != options.HeaderTimestamp)
        {
            problems.Add("文件头 localCID / timestamp 未按预期改写");
        }

        void Scan(string label, IEnumerable<byte[]> needles)
        {
            var left = 0;
            var span = whole.AsSpan();
            foreach (var needle in needles)
            {
                if (needle.Length > 0 && span.IndexOf(needle) >= 0)
                    left++;
            }

            if (left > 0)
                problems.Add($"全文件仍检出 {left} 个原始{label}");
        }

        Scan("姓名", ids.Names);
        if (!options.KeepCid)
            Scan(" ContentId", ids.Cids.Select(ReplayFormat.Q8));
        if (!options.KeepAccount)
            Scan(" AccountId", ids.Accounts.Select(ReplayFormat.Q8));
        Scan(" PartyId", ids.PartyIds.Select(x => ReplayFormat.Q8(x.Value)));

        var badSpawn = 0;
        foreach (var seg in replay.Segments)
        {
            if (seg.Opcode != layout.SpawnOp)
                continue;
            var b = seg.Offset;
            var cid = ReplayFormat.U64(orig, b + ReplayFormat.SpawnCid);
            var ok = ReplayFormat.U16(whole, b + ReplayFormat.SpawnTitle) == 0
                     && whole[b + ReplayFormat.SpawnGc] == 0
                     && whole[b + ReplayFormat.SpawnGcRank] == 0
                     && ReplayFormat.U16(whole, b + ReplayFormat.SpawnGlasses) == 0
                     && whole[b + ReplayFormat.SpawnOnlineStatus] == ReplayFormat.OnlineStatusInDuty;
            if (!options.KeepWorld)
            {
                ok &= ReplayFormat.U16(whole, b + ReplayFormat.SpawnCurrentWorld) == options.World
                      && ReplayFormat.U16(whole, b + ReplayFormat.SpawnHomeWorld) == options.World;
            }

            if (options.JobLook)
            {
                ok &= GearMatches(whole, b, gears[cid], ReplayFormat.SpawnWeaponMain, ReplayFormat.SpawnWeaponOff,
                    ReplayFormat.SpawnArmor, ReplayFormat.SpawnDye2);
                ok &= whole.AsSpan(b + ReplayFormat.SpawnCustomize, ReplayFormat.CustomizeLen).SequenceEqual(targets[cid]);
            }

            if (!ok)
                badSpawn++;
        }

        if (badSpawn > 0)
            problems.Add($"{badSpawn} 个 PlayerSpawn 的 World/Title/GC/眼镜/在线状态/外观未按预期改写");

        if (layout.Party is { WorldOff: { } partyWorldOff } party && !options.KeepWorld)
        {
            var bad = 0;
            foreach (var seg in replay.Segments)
            {
                if (seg.Opcode != party.Opcode)
                    continue;
                foreach (var baseOff in party.SlotBases())
                {
                    if (ReplayFormat.U64(whole, seg.Offset + baseOff + party.CidOff) != 0
                        && ReplayFormat.U16(whole, seg.Offset + baseOff + partyWorldOff) != options.World)
                        bad++;
                }
            }

            if (bad > 0)
                problems.Add($"{bad} 个 PartyList 槽位 World 未更新");
        }

        if (!options.KeepWorld)
        {
            foreach (var wp in layout.WorldPackets)
            {
                if (!wp.WorldOff.HasValue)
                    continue;
                var bad = 0;
                foreach (var seg in replay.Segments)
                {
                    if (seg.Opcode != wp.Opcode)
                        continue;
                    if (ReplayFormat.U64(orig, seg.Offset + wp.CidOff) != 0
                        && ReplayFormat.U16(whole, seg.Offset + wp.WorldOff.Value) != options.World)
                        bad++;
                }

                if (bad > 0)
                    problems.Add($"事件封包 {ReplayDetector.FmtOp(wp.Opcode)} 有 {bad} 个段 World 未更新");
            }
        }

        if (layout.BannerOp.HasValue && !options.KeepBanner)
        {
            var bad = 0;
            foreach (var seg in replay.Segments)
            {
                if (seg.Opcode != layout.BannerOp.Value)
                    continue;
                for (var k = 0; k < ReplayFormat.BannerSlots; k++)
                {
                    var s = seg.Offset + (k * ReplayFormat.BannerSlot);
                    var hasPortrait = AnyNonZero(whole.AsSpan(s + ReplayFormat.BannerPortraitStart, ReplayFormat.BannerPortraitEnd - ReplayFormat.BannerPortraitStart));
                    var hasFlag = (whole[s + ReplayFormat.BannerFlags] & ReplayFormat.BannerFlagCustom) != 0;
                    if (hasPortrait || hasFlag)
                        bad++;
                }
            }

            if (bad > 0)
                problems.Add($"{bad} 个 Banner 槽位自定义铭牌未清零");
        }

        if (layout.EquipOp.HasValue)
        {
            var byOid = layout.ByOid();
            var bad = 0;
            foreach (var seg in replay.Segments)
            {
                if (seg.Opcode != layout.EquipOp.Value || EquipJob(orig, seg, byOid) == null)
                    continue;
                var ok = ReplayFormat.U16(whole, seg.Offset + ReplayFormat.EquipGlasses) == 0;
                if (options.JobLook)
                {
                    ok &= GearMatches(whole, seg.Offset, GearForEquip(orig, seg, byOid, gears),
                        ReplayFormat.EquipWeaponMain, ReplayFormat.EquipWeaponOff, ReplayFormat.EquipArmor, ReplayFormat.EquipDye2);
                }

                if (!ok)
                    bad++;
            }

            if (bad > 0)
                problems.Add($"{bad} 个 ModelEquip 未按职业模板覆写");
        }

        if (options.JobLook)
        {
            var written = new HashSet<byte[]>(targets.Values, ByteArrayComparer.Instance);
            var origCustomizes = new HashSet<byte[]>(layout.Players.Select(p => p.Customize), ByteArrayComparer.Instance);
            origCustomizes.ExceptWith(written);
            Scan(" CustomizeData", origCustomizes);
        }

        return problems;
    }

    private static (Dictionary<int, byte[]> Edits, int Touched) PlanNpcEdits(
        ReadOnlySpan<byte> buf,
        ParsedReplay replay,
        DetectedLayout layout,
        Dictionary<ulong, byte[]> targets,
        Dictionary<ulong, JobGear> gears)
    {
        var byCustomize = new Dictionary<byte[], List<DetectedPlayer>>(ByteArrayComparer.Instance);
        foreach (var p in layout.Players)
        {
            if (!byCustomize.TryGetValue(p.Customize, out var group))
            {
                group = new List<DetectedPlayer>();
                byCustomize[p.Customize] = group;
            }

            group.Add(p);
        }

        var skip = layout.KnownOps();
        var edits = new Dictionary<int, byte[]>();
        var touched = 0;
        foreach (var seg in replay.Segments)
        {
            if (skip.Contains(seg.Opcode) || seg.Length < ReplayFormat.CustomizeLen)
                continue;
            var body = buf.Slice(seg.Offset, seg.Length);
            var owners = new Dictionary<ulong, DetectedPlayer>();
            foreach (var (cust, group) in byCustomize)
            {
                foreach (var pos in ReplayFormat.FindAll(body, cust))
                {
                    var owner = ResolveNpcOwner(group, body);
                    owners[owner.Cid] = owner;
                    edits[seg.Offset + pos] = targets[owner.Cid];
                }
            }

            foreach (var owner in owners.Values)
            {
                var gear = gears[owner.Cid];
                if (AnyNonZero(owner.Armor))
                {
                    foreach (var pos in ReplayFormat.FindAll(body, owner.Armor))
                    {
                        edits[seg.Offset + pos] = gear.Armor;
                        if (pos + ReplayFormat.ArmorLen + ReplayFormat.Dye2Len <= body.Length
                            && body.Slice(pos + ReplayFormat.ArmorLen, ReplayFormat.Dye2Len).SequenceEqual(owner.Dye2))
                            edits[seg.Offset + pos + ReplayFormat.ArmorLen] = gear.Dye2;
                    }
                }

                if (AnyNonZero(owner.MainWeapon))
                {
                    foreach (var pos in ReplayFormat.FindAll(body, owner.MainWeapon))
                        edits[seg.Offset + pos] = gear.MainWeapon;
                }

                if (AnyNonZero(owner.OffWeapon))
                {
                    foreach (var pos in ReplayFormat.FindAll(body, owner.OffWeapon))
                        edits[seg.Offset + pos] = gear.OffWeapon;
                }
            }

            if (owners.Count > 0)
                touched++;
        }

        return (edits, touched);
    }

    private static DetectedPlayer ResolveNpcOwner(List<DetectedPlayer> owners, ReadOnlySpan<byte> body)
    {
        if (owners.Count == 1)
            return owners[0];
        var best = -1;
        var tops = new List<DetectedPlayer>();
        foreach (var p in owners)
        {
            var score = 0;
            if (AnyNonZero(p.Armor) && body.IndexOf(p.Armor) >= 0)
                score++;
            if (AnyNonZero(p.MainWeapon) && body.IndexOf(p.MainWeapon) >= 0)
                score++;
            if (score > best)
            {
                best = score;
                tops.Clear();
                tops.Add(p);
            }
            else if (score == best)
            {
                tops.Add(p);
            }
        }

        if (tops.Select(p => p.Job).Distinct().Count() > 1)
            throw new ReplayException(ReplayErrorKind.Verify, "玩家衍生 NPC 的外貌同时匹配多名不同职业玩家，无法确定归属，中止");
        return tops[0];
    }

    private static int ReplaceAll(byte[] buf, ReadOnlySpan<byte> oldBytes, ReadOnlySpan<byte> newBytes, int start, int end)
    {
        if (oldBytes.Length != newBytes.Length)
            throw new ReplayException(ReplayErrorKind.Error, "内部错误：替换前后长度不一致");
        var hits = ReplayFormat.FindAll(buf, oldBytes, start, end);
        foreach (var pos in hits)
            newBytes.CopyTo(buf.AsSpan(pos, newBytes.Length));
        return hits.Count;
    }

    private static ulong FreshFake(ulong baseVal, int index, List<ulong> originals)
    {
        var value = baseVal + (ulong)index;
        while (originals.Contains(value))
            value += 0x10000UL;
        return value;
    }

    private static List<ReplaySegment> SegmentsOf(ParsedReplay replay, ushort op)
    {
        var list = new List<ReplaySegment>();
        foreach (var seg in replay.Segments)
        {
            if (seg.Opcode == op)
                list.Add(seg);
        }

        return list;
    }

    private static bool IsPlayerOid(uint oid) => oid >= ReplayFormat.PlayerOidMin && oid < ReplayFormat.PlayerOidMax;

    private static int? EquipJob(ReadOnlySpan<byte> buf, ReplaySegment seg, Dictionary<uint, DetectedPlayer> byOid)
    {
        if (byOid.TryGetValue(seg.Oid, out var p))
            return p.Job;
        return IsPlayerOid(seg.Oid) ? buf[seg.Offset + ReplayFormat.EquipJob] : null;
    }

    private static JobGear GearForEquip(
        ReadOnlySpan<byte> buf,
        ReplaySegment seg,
        Dictionary<uint, DetectedPlayer> byOid,
        Dictionary<ulong, JobGear> gears)
    {
        if (byOid.TryGetValue(seg.Oid, out var p) && gears.TryGetValue(p.Cid, out var g))
            return g;
        return JobLooks.GetJobGear(EquipJob(buf, seg, byOid) ?? 0);
    }

    private static void WriteGear(byte[] output, int baseOff, JobGear gear, int main, int off, int armor, int dye2, int glasses)
    {
        gear.MainWeapon.CopyTo(output, baseOff + main);
        gear.OffWeapon.CopyTo(output, baseOff + off);
        gear.Armor.CopyTo(output, baseOff + armor);
        gear.Dye2.CopyTo(output, baseOff + dye2);
        gear.Glasses.CopyTo(output, baseOff + glasses);
    }

    private static bool GearMatches(ReadOnlySpan<byte> buf, int baseOff, JobGear gear, int main, int off, int armor, int dye2) =>
        buf.Slice(baseOff + main, 8).SequenceEqual(gear.MainWeapon)
        && buf.Slice(baseOff + off, 8).SequenceEqual(gear.OffWeapon)
        && buf.Slice(baseOff + armor, ReplayFormat.ArmorLen).SequenceEqual(gear.Armor)
        && buf.Slice(baseOff + dye2, ReplayFormat.Dye2Len).SequenceEqual(gear.Dye2);

    private static bool AnyNonZero(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] != 0)
                return true;
        }

        return false;
    }
}
