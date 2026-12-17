using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ReplaySanitizer.Core;

public sealed class ByteArrayComparer : IEqualityComparer<byte[]>
{
    public static readonly ByteArrayComparer Instance = new();

    public bool Equals(byte[]? x, byte[]? y)
    {
        if (ReferenceEquals(x, y))
            return true;
        if (x == null || y == null)
            return false;
        return x.AsSpan().SequenceEqual(y);
    }

    public int GetHashCode(byte[] obj)
    {
        var hash = new HashCode();
        hash.AddBytes(obj);
        return hash.ToHashCode();
    }
}

public sealed record OpcodeOverrides(
    ushort? Spawn = null,
    ushort? Party = null,
    ushort? Banner = null,
    ushort? Equip = null);

public sealed record DetectedPlayer(
    ulong Cid,
    ulong AccountId,
    byte[] Name,
    uint EntityId,
    byte Job,
    ushort HomeWorld,
    ushort CurrentWorld,
    byte[] Customize,
    byte[] MainWeapon,
    byte[] OffWeapon,
    byte[] Armor,
    byte[] Dye2);

public sealed record PartyLayout(
    ushort Opcode,
    int Length,
    int Stride,
    int Slots,
    int NameOff,
    int CidOff,
    int? WorldOff,
    int? PartyIdOff)
{
    public IEnumerable<int> SlotBases()
    {
        for (var i = 0; i < this.Slots; i++)
            yield return i * this.Stride;
    }
}

public sealed record WorldPacketLayout(
    ushort Opcode,
    int Length,
    int CidOff,
    int NameOff,
    int? WorldOff,
    int? AccountOff = null);

public sealed record DetectedLayout(
    ushort SpawnOp,
    DetectedPlayer[] Players,
    PartyLayout? Party,
    ushort? BannerOp,
    ushort? EquipOp,
    WorldPacketLayout[] WorldPackets)
{
    public Dictionary<ulong, DetectedPlayer> ByCid() => this.Players.ToDictionary(p => p.Cid);

    public Dictionary<uint, DetectedPlayer> ByOid() => this.Players.ToDictionary(p => p.EntityId);

    public HashSet<ushort> KnownOps()
    {
        var ops = new HashSet<ushort> { this.SpawnOp };
        if (this.Party != null)
            ops.Add(this.Party.Opcode);
        if (this.BannerOp.HasValue)
            ops.Add(this.BannerOp.Value);
        if (this.EquipOp.HasValue)
            ops.Add(this.EquipOp.Value);
        foreach (var wp in this.WorldPackets)
            ops.Add(wp.Opcode);
        return ops;
    }
}

/// <summary>
/// 8 人本封包自动探测：PlayerSpawn / PartyList / Banner / ModelEquip / 单人身份事件包（如 Countdown）。
/// 与 sanitizer/detect.py（含全部 P0/P1 修复）保持严格一致。
/// </summary>
public static class ReplayDetector
{
    public const int PartyMinStride = 48;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string FmtOp(ushort? op) => op.HasValue ? $"0x{op.Value:X4}" : "未找到";

    public static bool IsValidName(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 2 || raw.Length > ReplayFormat.NameField - 1)
            return false;
        string text;
        try
        {
            text = StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (text != text.Trim())
            return false;
        foreach (var rune in text.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
        }

        return true;
    }

    public static Dictionary<ushort, List<ReplaySegment>> GroupSegments(ParsedReplay replay)
    {
        var groups = new Dictionary<ushort, List<ReplaySegment>>();
        foreach (var seg in replay.Segments)
        {
            if (!groups.TryGetValue(seg.Opcode, out var list))
            {
                list = new List<ReplaySegment>();
                groups[seg.Opcode] = list;
            }

            list.Add(seg);
        }

        return groups;
    }

    public static DetectedLayout DetectLayout(ReadOnlySpan<byte> buf, ParsedReplay replay, OpcodeOverrides? overrides = null)
    {
        overrides ??= new OpcodeOverrides();
        var groups = GroupSegments(replay);
        var (spawnOp, players) = DetectSpawn(buf, replay, groups, overrides.Spawn);
        var byCid = players.ToDictionary(p => p.Cid);
        var party = DetectParty(buf, groups, spawnOp, byCid, overrides.Party);
        var skip = new HashSet<ushort> { spawnOp };
        if (party != null)
            skip.Add(party.Opcode);
        var bannerOp = DetectBanner(buf, groups, skip, byCid, overrides.Banner);
        if (bannerOp.HasValue)
            skip.Add(bannerOp.Value);
        var equipOp = DetectEquip(buf, groups, skip, players.ToDictionary(p => p.EntityId), overrides.Equip);
        if (equipOp.HasValue)
            skip.Add(equipOp.Value);
        var actors = CollectKnownActors(buf, groups, players, party);
        AddCountdownShapedActors(buf, groups, skip, actors);
        var worldPackets = DetectWorldPackets(buf, groups, skip, actors);
        return new DetectedLayout(spawnOp, players, party, bannerOp, equipOp, worldPackets);
    }

    // ---------- PlayerSpawn ----------

    private static DetectedPlayer? ParseSpawn(ReadOnlySpan<byte> buf, ReplaySegment seg, HashSet<byte> headerJobs)
    {
        if (seg.Length < ReplayFormat.SpawnMinLen)
            return null;
        var b = seg.Offset;
        var cid = ReplayFormat.U64(buf, b + ReplayFormat.SpawnCid);
        var name = ReplayFormat.ReadCStr(buf, b + ReplayFormat.SpawnName);
        var job = buf[b + ReplayFormat.SpawnJob];
        if (cid == 0 || name == null || !IsValidName(name) || job == 0 || (headerJobs.Count > 0 && !headerJobs.Contains(job)))
            return null;
        return new DetectedPlayer(
            cid,
            ReplayFormat.U64(buf, b + ReplayFormat.SpawnAccount),
            name,
            seg.Oid,
            job,
            ReplayFormat.U16(buf, b + ReplayFormat.SpawnHomeWorld),
            ReplayFormat.U16(buf, b + ReplayFormat.SpawnCurrentWorld),
            buf.Slice(b + ReplayFormat.SpawnCustomize, ReplayFormat.CustomizeLen).ToArray(),
            buf.Slice(b + ReplayFormat.SpawnWeaponMain, 8).ToArray(),
            buf.Slice(b + ReplayFormat.SpawnWeaponOff, 8).ToArray(),
            buf.Slice(b + ReplayFormat.SpawnArmor, ReplayFormat.ArmorLen).ToArray(),
            buf.Slice(b + ReplayFormat.SpawnDye2, ReplayFormat.Dye2Len).ToArray());
    }

    private static DetectedPlayer[] UniquePlayers(List<DetectedPlayer> parsed)
    {
        var ordered = new List<DetectedPlayer>();
        var byCid = new Dictionary<ulong, DetectedPlayer>();
        var nameOwner = new Dictionary<byte[], ulong>(ByteArrayComparer.Instance);
        var oidOwner = new Dictionary<uint, ulong>();
        foreach (var p in parsed)
        {
            if (!byCid.TryGetValue(p.Cid, out var first))
            {
                byCid[p.Cid] = p;
                ordered.Add(p);
                first = p;
            }
            else if (!ByteArrayComparer.Instance.Equals(first.Name, p.Name)
                     || first.AccountId != p.AccountId
                     || first.Job != p.Job)
            {
                throw new ReplayException(ReplayErrorKind.Detect, "PlayerSpawn 自相矛盾：同一 ContentId 的姓名 / AccountId / ClassJob 不一致");
            }

            if (nameOwner.TryGetValue(p.Name, out var existingNameCid))
            {
                if (existingNameCid != p.Cid)
                    throw new ReplayException(ReplayErrorKind.Detect, "PlayerSpawn 自相矛盾：同一姓名对应多个 ContentId");
            }
            else
            {
                nameOwner[p.Name] = p.Cid;
            }

            if (oidOwner.TryGetValue(p.EntityId, out var existingOidCid))
            {
                if (existingOidCid != p.Cid)
                    throw new ReplayException(ReplayErrorKind.Detect, "PlayerSpawn 自相矛盾：同一 EntityId 对应多个 ContentId");
            }
            else
            {
                oidOwner[p.EntityId] = p.Cid;
            }
        }

        return ordered.ToArray();
    }

    private static (ushort Opcode, DetectedPlayer[] Players) DetectSpawn(
        ReadOnlySpan<byte> buf,
        ParsedReplay replay,
        Dictionary<ushort, List<ReplaySegment>> groups,
        ushort? overrideOp)
    {
        var jobs = new HashSet<byte>(replay.Header.Jobs.Where(j => j != 0));

        static List<DetectedPlayer>? Evaluate(
            ReadOnlySpan<byte> data,
            Dictionary<ushort, List<ReplaySegment>> segGroups,
            HashSet<byte> headerJobs,
            ushort op)
        {
            if (!segGroups.TryGetValue(op, out var segs) || segs.Count == 0)
                return null;
            var result = new List<DetectedPlayer>(segs.Count);
            foreach (var seg in segs)
            {
                var p = ParseSpawn(data, seg, headerJobs);
                if (p == null)
                    return null;
                result.Add(p);
            }

            return result;
        }

        if (overrideOp.HasValue)
        {
            var parsed = Evaluate(buf, groups, jobs, overrideOp.Value)
                ?? throw new ReplayException(ReplayErrorKind.Detect, $"--spawn-op {FmtOp(overrideOp)} 的 segment 不符合 PlayerSpawn 布局");
            return (overrideOp.Value, UniquePlayers(parsed));
        }

        var cands = new Dictionary<ushort, List<DetectedPlayer>>();
        foreach (var (op, segs) in groups)
        {
            if (segs.All(s => s.Length >= ReplayFormat.SpawnMinLen))
            {
                var parsed = Evaluate(buf, groups, jobs, op);
                if (parsed != null)
                    cands[op] = parsed;
            }
        }

        if (cands.Count == 0)
            throw new ReplayException(ReplayErrorKind.Detect, "未识别到 PlayerSpawn，无法确定玩家身份；可用 --spawn-op 指定");
        if (cands.Count > 1)
        {
            var ops = string.Join(", ", cands.Keys.OrderBy(x => x).Select(x => FmtOp(x)));
            throw new ReplayException(ReplayErrorKind.Detect, $"PlayerSpawn 探测冲突：{ops}；请用 --spawn-op 指定");
        }

        var kv = cands.First();
        return (kv.Key, UniquePlayers(kv.Value));
    }

    // ---------- PartyList ----------

    private sealed record PartyProbe(int Length, int Stride, int CidOff, int NameOff, HashSet<int> WorldCands);

    private static HashSet<int> IntersectAll(IEnumerable<HashSet<int>> sets)
    {
        HashSet<int>? acc = null;
        foreach (var s in sets)
        {
            if (acc == null)
                acc = new HashSet<int>(s);
            else
                acc.IntersectWith(s);
        }

        return acc ?? new HashSet<int>();
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
            (a, b) = (b, a % b);
        return a;
    }

    /// <summary>按已知 ContentId 命中位置推槽位布局；forcedStride 省略时取命中间距的最大公约数，给定时须整除该值。</summary>
    private static PartyProbe? ProbeParty(ReadOnlySpan<byte> buf, ReplaySegment seg, Dictionary<ulong, DetectedPlayer> byCid, int? forcedStride = null)
    {
        var body = buf.Slice(seg.Offset, seg.Length);
        var hits = new List<(int Pos, ulong Cid)>();
        foreach (var cid in byCid.Keys)
        {
            foreach (var pos in ReplayFormat.FindAll(body, ReplayFormat.Q8(cid)))
                hits.Add((pos, cid));
        }

        if (hits.Count < 2)
            return null;
        hits.Sort((a, b) => a.Pos != b.Pos ? a.Pos.CompareTo(b.Pos) : a.Cid.CompareTo(b.Cid));

        var step = 0;
        for (var i = 0; i < hits.Count - 1; i++)
            step = Gcd(step, hits[i + 1].Pos - hits[i].Pos);

        var stride = forcedStride ?? step;
        if (stride < PartyMinStride || step % stride != 0)
            return null;

        var cidOff = hits[0].Pos % stride;
        var slots = seg.Length / stride;
        if (cidOff + 8 > stride || hits[^1].Pos + 8 > slots * stride)
            return null;

        var nameSets = new List<HashSet<int>>(hits.Count);
        foreach (var (pos, cid) in hits)
        {
            var baseOff = pos - cidOff;
            var name = byCid[cid].Name;
            var needle = new byte[name.Length + 1];
            name.CopyTo(needle, 0);
            var set = new HashSet<int>();
            foreach (var p in ReplayFormat.FindAll(body, needle, baseOff, baseOff + stride))
            {
                if (p - baseOff + ReplayFormat.NameField <= stride)
                    set.Add(p - baseOff);
            }

            nameSets.Add(set);
        }

        var names = IntersectAll(nameSets);
        if (names.Count == 0)
            return null;
        var nameOff = names.Min();

        var reserved = new HashSet<int>();
        for (var i = nameOff; i < nameOff + ReplayFormat.NameField; i++)
            reserved.Add(i);
        for (var i = cidOff; i < cidOff + 8; i++)
            reserved.Add(i);

        var worldSets = new List<HashSet<int>>(hits.Count);
        foreach (var (pos, cid) in hits)
        {
            var p = byCid[cid];
            var baseOff = pos - cidOff;
            var set = new HashSet<int>();
            for (var o = 0; o < stride - 1; o++)
            {
                if (reserved.Contains(o) || reserved.Contains(o + 1))
                    continue;
                var v = ReplayFormat.U16(body, baseOff + o);
                if (v == p.HomeWorld || v == p.CurrentWorld)
                    set.Add(o);
            }

            worldSets.Add(set);
        }

        return new PartyProbe(seg.Length, stride, cidOff, nameOff, IntersectAll(worldSets));
    }

    private static List<PartyProbe> ProbePartyAll(
        ReadOnlySpan<byte> buf, List<ReplaySegment> segs, Dictionary<ulong, DetectedPlayer> byCid, int? stride)
    {
        var probes = new List<PartyProbe>();
        foreach (var seg in segs)
        {
            var pr = ProbeParty(buf, seg, byCid, stride);
            if (pr != null)
                probes.Add(pr);
        }

        return probes;
    }

    /// <summary>按更细的 stride 切槽：所有 ContentId 非零的槽都必须带合法姓名，且至少有一个这样的槽不在 coarse 网格上。</summary>
    private static bool FinerPartySlotsFound(
        ReadOnlySpan<byte> buf, List<ReplaySegment> segs, int stride, int cidOff, int nameOff, int coarse)
    {
        var found = false;
        foreach (var seg in segs)
        {
            for (var k = 0; k < seg.Length / stride; k++)
            {
                var s = seg.Offset + (k * stride);
                if (ReplayFormat.U64(buf, s + cidOff) == 0)
                    continue;
                var name = ReplayFormat.ReadCStr(buf, s + nameOff);
                if (name == null || name.Length == 0 || !IsValidName(name))
                    return false;
                found |= (k * stride) % coarse != 0;
            }
        }

        return found;
    }

    /// <summary>
    /// 已知队员恰好隔槽排列时，命中间距是真实槽距的整数倍，中间的陌生队员槽会被跳过。
    /// 先把各段统一到槽距的最大公约数，再逐级尝试更细的约数：只有新增出来的槽里确有合法 ContentId + 姓名、
    /// 且所有非空槽都自洽时才采用。
    /// </summary>
    private static List<PartyProbe> RefinePartyStride(
        ReadOnlySpan<byte> buf, List<ReplaySegment> segs, Dictionary<ulong, DetectedPlayer> byCid, List<PartyProbe> probes)
    {
        var stride = probes.Select(pr => pr.Stride).Aggregate(Gcd);
        if (probes.Any(pr => pr.Stride != stride))
        {
            var regrid = ProbePartyAll(buf, segs, byCid, stride);
            if (regrid.Count != probes.Count)
                return probes; // 统一不了就保留原结果，交给后续一致性检查 fail-closed
            probes = regrid;
        }

        while (true)
        {
            var refined = false;
            for (var finer = stride / 2; finer >= PartyMinStride; finer--)
            {
                if (stride % finer != 0)
                    continue;
                var cand = ProbePartyAll(buf, segs, byCid, finer);
                var offs = cand.Select(pr => (pr.CidOff, pr.NameOff)).Distinct().ToList();
                if (cand.Count != probes.Count || offs.Count != 1)
                    continue;
                if (FinerPartySlotsFound(buf, segs, finer, offs[0].CidOff, offs[0].NameOff, stride))
                {
                    probes = cand;
                    stride = finer;
                    refined = true;
                    break;
                }
            }

            if (!refined)
                return probes;
        }
    }

    private static PartyLayout? DetectParty(
        ReadOnlySpan<byte> buf,
        Dictionary<ushort, List<ReplaySegment>> groups,
        ushort spawnOp,
        Dictionary<ulong, DetectedPlayer> byCid,
        ushort? overrideOp)
    {
        var ops = overrideOp.HasValue
            ? new[] { overrideOp.Value }
            : groups.Keys.Where(op => op != spawnOp).ToArray();
        var cands = new Dictionary<ushort, List<PartyProbe>>();
        foreach (var op in ops)
        {
            if (!groups.TryGetValue(op, out var allSegs))
                continue;
            var segs = allSegs.Where(seg => seg.Length >= 2 * PartyMinStride).ToList();
            var probes = ProbePartyAll(buf, segs, byCid, null);
            if (probes.Count > 0)
                cands[op] = RefinePartyStride(buf, segs, byCid, probes);
        }

        if (overrideOp.HasValue && cands.Count == 0)
            throw new ReplayException(ReplayErrorKind.Detect, $"--party-op {FmtOp(overrideOp)} 中找不到含已知 ContentId / 姓名的固定步长槽位");
        if (cands.Count == 0)
            return null;
        if (cands.Count > 1)
        {
            var opList = string.Join(", ", cands.Keys.OrderBy(x => x).Select(x => FmtOp(x)));
            throw new ReplayException(ReplayErrorKind.Detect, $"PartyList 探测冲突：{opList}；请用 --party-op 指定");
        }

        var (partyOp, partyProbes) = cands.First();
        var shapes = partyProbes.Select(pr => (pr.Length, pr.Stride, pr.CidOff, pr.NameOff)).Distinct().ToList();
        if (shapes.Count != 1)
            throw new ReplayException(ReplayErrorKind.Detect, $"PartyList {FmtOp(partyOp)} 的槽位布局在不同 segment 间不一致");
        var (length, stride, cidOff, nameOff) = shapes[0];
        if (groups[partyOp].Any(s => s.Length != length))
            throw new ReplayException(ReplayErrorKind.Detect, $"PartyList {FmtOp(partyOp)} 存在长度不是 {length} 的 segment，无法安全处理");

        var worlds = IntersectAll(partyProbes.Select(pr => pr.WorldCands));
        int? worldOff = worlds.Contains(ReplayFormat.PartyDefaultWorld)
            ? ReplayFormat.PartyDefaultWorld
            : worlds.Count == 1 ? worlds.First() : null;
        var slots = length / stride;
        var tail = length - (slots * stride);
        return new PartyLayout(partyOp, length, stride, slots, nameOff, cidOff, worldOff,
            tail >= ReplayFormat.PartyIdLen ? slots * stride : null);
    }

    // ---------- Banner ----------

    private static int BannerMatches(ReadOnlySpan<byte> buf, ReplaySegment seg, Dictionary<ulong, DetectedPlayer> byCid)
    {
        var hits = 0;
        for (var k = 0; k < ReplayFormat.BannerSlots; k++)
        {
            var s = seg.Offset + (k * ReplayFormat.BannerSlot);
            var cid = ReplayFormat.U64(buf, s + ReplayFormat.BannerCid);
            if (byCid.TryGetValue(cid, out var p)
                && ReplayFormat.U64(buf, s + ReplayFormat.BannerAccount) == p.AccountId
                && buf.Slice(s + ReplayFormat.BannerCustomize, ReplayFormat.CustomizeLen).SequenceEqual(p.Customize))
                hits++;
        }

        return hits;
    }

    private static ushort? DetectBanner(
        ReadOnlySpan<byte> buf,
        Dictionary<ushort, List<ReplaySegment>> groups,
        HashSet<ushort> skip,
        Dictionary<ulong, DetectedPlayer> byCid,
        ushort? overrideOp)
    {
        if (overrideOp.HasValue)
        {
            if (!groups.TryGetValue(overrideOp.Value, out var segs) || segs.Count == 0 || segs.Any(s => s.Length != ReplayFormat.BannerLen))
                throw new ReplayException(ReplayErrorKind.Detect, $"--banner-op {FmtOp(overrideOp)} 的 segment 长度不是 {ReplayFormat.BannerLen}");
            var best = 0;
            foreach (var seg in segs)
                best = Math.Max(best, BannerMatches(buf, seg, byCid));
            if (best < 1)
                throw new ReplayException(ReplayErrorKind.Detect, $"--banner-op {FmtOp(overrideOp)} 中未命中任何已知玩家，不像 Banner");
            return overrideOp.Value;
        }

        var need = Math.Min(2, byCid.Count);
        var cands = new List<ushort>();
        foreach (var (op, segs) in groups)
        {
            if (skip.Contains(op) || segs.Any(s => s.Length != ReplayFormat.BannerLen))
                continue;
            var best = 0;
            foreach (var seg in segs)
                best = Math.Max(best, BannerMatches(buf, seg, byCid));
            if (best >= need)
                cands.Add(op);
        }

        if (cands.Count > 1)
        {
            cands.Sort();
            throw new ReplayException(ReplayErrorKind.Detect, $"Banner 探测冲突：{string.Join(", ", cands.Select(x => FmtOp(x)))}；请用 --banner-op 指定");
        }

        return cands.Count == 1 ? cands[0] : null;
    }

    // ---------- ModelEquip ----------

    private static (int Good, int Bad) EquipJobVotes(
        ReadOnlySpan<byte> buf,
        List<ReplaySegment> segs,
        Dictionary<uint, DetectedPlayer> byOid)
    {
        var good = 0;
        var bad = 0;
        foreach (var s in segs)
        {
            if (byOid.TryGetValue(s.Oid, out var p))
            {
                if (buf[s.Offset + ReplayFormat.EquipJob] == p.Job)
                    good++;
                else
                    bad++;
            }
        }

        return (good, bad);
    }

    private static ushort? DetectEquip(
        ReadOnlySpan<byte> buf,
        Dictionary<ushort, List<ReplaySegment>> groups,
        HashSet<ushort> skip,
        Dictionary<uint, DetectedPlayer> byOid,
        ushort? overrideOp)
    {
        if (overrideOp.HasValue)
        {
            if (!groups.TryGetValue(overrideOp.Value, out var segs) || segs.Count == 0 || segs.Any(s => s.Length != ReplayFormat.EquipLen))
                throw new ReplayException(ReplayErrorKind.Detect, $"--equip-op {FmtOp(overrideOp)} 的 segment 长度不是 {ReplayFormat.EquipLen}");
            var (good, bad) = EquipJobVotes(buf, segs, byOid);
            if (bad > 0 || good == 0)
                throw new ReplayException(ReplayErrorKind.Detect, $"--equip-op {FmtOp(overrideOp)} 未命中有效玩家或 ClassJob 不一致，不像 ModelEquip");
            return overrideOp.Value;
        }

        var cands = new List<ushort>();
        foreach (var (op, segs) in groups)
        {
            if (skip.Contains(op) || segs.Any(s => s.Length != ReplayFormat.EquipLen))
                continue;
            var (good, bad) = EquipJobVotes(buf, segs, byOid);
            if (good > 0 && bad == 0)
                cands.Add(op);
        }

        if (cands.Count > 1)
        {
            cands.Sort();
            throw new ReplayException(ReplayErrorKind.Detect, $"ModelEquip 探测冲突：{string.Join(", ", cands.Select(x => FmtOp(x)))}；请用 --equip-op 指定");
        }

        return cands.Count == 1 ? cands[0] : null;
    }

    // ---------- 单人身份事件包（如 Countdown / CountdownCancel） ----------

    private sealed record KnownActor(ulong Cid, byte[] Name, ulong AccountId, uint EntityId, HashSet<ushort> Worlds);
    private sealed record WorldPacketProbe(int Length, int CidOff, int NameOff, HashSet<int> AccountOffs, HashSet<int> WorldCands);

    private static Dictionary<ulong, KnownActor> CollectKnownActors(
        ReadOnlySpan<byte> buf,
        Dictionary<ushort, List<ReplaySegment>> groups,
        DetectedPlayer[] players,
        PartyLayout? party)
    {
        var actors = new Dictionary<ulong, KnownActor>();
        foreach (var p in players)
        {
            var worlds = new HashSet<ushort>();
            if (p.HomeWorld != 0)
                worlds.Add(p.HomeWorld);
            if (p.CurrentWorld != 0)
                worlds.Add(p.CurrentWorld);
            actors[p.Cid] = new KnownActor(p.Cid, p.Name, p.AccountId, p.EntityId, worlds);
        }

        if (party == null || !groups.TryGetValue(party.Opcode, out var partySegs))
            return actors;
        foreach (var seg in partySegs)
        {
            foreach (var baseOff in party.SlotBases())
            {
                var s = seg.Offset + baseOff;
                var cid = ReplayFormat.U64(buf, s + party.CidOff);
                if (cid == 0 || actors.ContainsKey(cid))
                    continue;
                var name = ReplayFormat.ReadCStr(buf, s + party.NameOff);
                if (name == null || !IsValidName(name))
                    continue;
                var worlds = new HashSet<ushort>();
                if (party.WorldOff.HasValue)
                {
                    var w = ReplayFormat.U16(buf, s + party.WorldOff.Value);
                    if (w != 0)
                        worlds.Add(w);
                }

                actors[cid] = new KnownActor(cid, name, 0, 0, worlds);
            }
        }

        return actors;
    }

    /// <summary>
    /// 补充只出现在单人事件包里的陌生发起者：段内按默认 Countdown 布局同时具备非零 AccountId、非零 ContentId、
    /// 玩家 EntityId 与合法姓名时，视为已知角色，让后续探测能识别并脱敏该 opcode。
    /// ContentId 须超过 32 位（真实值形如 0x0040_xxxx_xxxx_xxxx），避免把小整数误当身份全局替换。
    /// </summary>
    private static void AddCountdownShapedActors(
        ReadOnlySpan<byte> buf,
        Dictionary<ushort, List<ReplaySegment>> groups,
        HashSet<ushort> skip,
        Dictionary<ulong, KnownActor> actors)
    {
        foreach (var op in groups.Keys.OrderBy(x => x))
        {
            if (skip.Contains(op))
                continue;
            foreach (var seg in groups[op])
            {
                if (seg.Length < ReplayFormat.CountdownDefaultName + 3)
                    continue;
                var b = seg.Offset;
                var acc = ReplayFormat.U64(buf, b + ReplayFormat.CountdownDefaultAccount);
                var cid = ReplayFormat.U64(buf, b + ReplayFormat.CountdownDefaultCid);
                var oid = ReplayFormat.U32(buf, b + ReplayFormat.CountdownDefaultEntity);
                if (acc == 0 || cid <= 0xFFFFFFFFUL || actors.ContainsKey(cid)
                    || oid < ReplayFormat.PlayerOidMin || oid >= ReplayFormat.PlayerOidMax)
                    continue;
                var name = ReplayFormat.ReadCStr(buf, b + ReplayFormat.CountdownDefaultName,
                    Math.Min(ReplayFormat.NameField, seg.Length - ReplayFormat.CountdownDefaultName));
                if (name == null || name.Length == 0 || !IsValidName(name))
                    continue;
                var worlds = new HashSet<ushort>();
                var world = ReplayFormat.U16(buf, b + ReplayFormat.CountdownDefaultWorld);
                if (world != 0)
                    worlds.Add(world);
                actors[cid] = new KnownActor(cid, name, acc, oid, worlds);
            }
        }
    }

    private static WorldPacketProbe? ProbeWorldPacket(ReadOnlySpan<byte> buf, ReplaySegment seg, Dictionary<ulong, KnownActor> actors)
    {
        if (seg.Length < 32)
            return null;
        var body = buf.Slice(seg.Offset, seg.Length);
        var hits = new List<(int Pos, ulong Cid)>();
        foreach (var cid in actors.Keys)
        {
            foreach (var pos in ReplayFormat.FindAll(body, ReplayFormat.Q8(cid)))
                hits.Add((pos, cid));
        }

        if (hits.Count != 1)
            return null;
        var (cidOff, hitCid) = hits[0];
        var actor = actors[hitCid];

        var cidSpan = new HashSet<int>();
        for (var i = cidOff; i < cidOff + 8; i++)
            cidSpan.Add(i);

        var needle = new byte[actor.Name.Length + 1];
        actor.Name.CopyTo(needle, 0);
        var nameOff = -1;
        foreach (var pos in ReplayFormat.FindAll(body, needle))
        {
            var overlap = false;
            for (var i = pos; i < pos + needle.Length; i++)
            {
                if (cidSpan.Contains(i))
                {
                    overlap = true;
                    break;
                }
            }

            if (!overlap)
            {
                nameOff = pos;
                break;
            }
        }

        if (nameOff < 0)
            return null;

        var occupied = new HashSet<int>(cidSpan);
        for (var i = nameOff; i < Math.Min(body.Length, nameOff + ReplayFormat.NameField); i++)
            occupied.Add(i);

        var accOffs = new HashSet<int>();
        if (actor.AccountId != 0)
        {
            foreach (var pos in ReplayFormat.FindAll(body, ReplayFormat.Q8(actor.AccountId)))
            {
                if (!Overlaps(occupied, pos, 8))
                    accOffs.Add(pos);
            }
        }

        var oidOffs = new HashSet<int>();
        if (actor.EntityId != 0)
        {
            foreach (var pos in ReplayFormat.FindAll(body, ReplayFormat.D4(actor.EntityId)))
            {
                if (pos % 4 == 0 && !Overlaps(occupied, pos, 4))
                    oidOffs.Add(pos);
            }
        }

        if (accOffs.Count == 0 && oidOffs.Count == 0)
        {
            var hasCountdownHdr = cidOff == ReplayFormat.CountdownDefaultCid
                && ReplayFormat.U64(body, ReplayFormat.CountdownDefaultAccount) != 0;
            if (!hasCountdownHdr)
                return null;
            accOffs.Add(ReplayFormat.CountdownDefaultAccount);
        }

        var reserved = new HashSet<int>(occupied);
        foreach (var pos in accOffs)
        {
            for (var i = pos; i < pos + 8; i++)
                reserved.Add(i);
        }

        foreach (var pos in oidOffs)
        {
            for (var i = pos; i < pos + 4; i++)
                reserved.Add(i);
        }

        var worlds = new HashSet<int>();
        if (actor.Worlds.Count > 0)
        {
            for (var o = 0; o < body.Length - 1; o += 2)
            {
                if (reserved.Contains(o) || reserved.Contains(o + 1))
                    continue;
                if (actor.Worlds.Contains(ReplayFormat.U16(body, o)))
                    worlds.Add(o);
            }
        }

        return new WorldPacketProbe(seg.Length, cidOff, nameOff, accOffs, worlds);
    }

    private static bool Overlaps(HashSet<int> occupied, int start, int length)
    {
        for (var i = start; i < start + length; i++)
        {
            if (occupied.Contains(i))
                return true;
        }

        return false;
    }

    private static WorldPacketLayout[] DetectWorldPackets(
        ReadOnlySpan<byte> buf,
        Dictionary<ushort, List<ReplaySegment>> groups,
        HashSet<ushort> skip,
        Dictionary<ulong, KnownActor> actors)
    {
        var found = new List<WorldPacketLayout>();
        foreach (var op in groups.Keys.OrderBy(x => x))
        {
            if (skip.Contains(op))
                continue;
            var segs = groups[op];
            var probes = new List<WorldPacketProbe>();
            foreach (var seg in segs)
            {
                var pr = ProbeWorldPacket(buf, seg, actors);
                if (pr != null)
                    probes.Add(pr);
            }

            if (probes.Count == 0)
                continue;

            var shapes = probes.Select(pr => (pr.Length, pr.CidOff, pr.NameOff)).Distinct().ToList();
            if (shapes.Count != 1)
                throw new ReplayException(ReplayErrorKind.Detect, $"事件封包 {FmtOp(op)} 的身份字段布局在不同 segment 间不一致");
            var (length, cidOff, nameOff) = shapes[0];
            if (segs.Any(s => s.Length != length))
                throw new ReplayException(ReplayErrorKind.Detect, $"事件封包 {FmtOp(op)} 存在长度不是 {length} 的 segment，无法安全处理");

            var accSets = probes.Where(pr => pr.AccountOffs.Count > 0).Select(pr => pr.AccountOffs).ToList();
            var accCommon = accSets.Count > 0 ? IntersectAll(accSets) : new HashSet<int>();
            int? accountOff = accCommon.Contains(ReplayFormat.CountdownDefaultAccount) && cidOff == ReplayFormat.CountdownDefaultCid
                ? ReplayFormat.CountdownDefaultAccount
                : accCommon.Count == 1 ? accCommon.First() : null;

            var anyWorldHit = probes.Any(pr => pr.WorldCands.Count > 0);
            var isCountdownShape = cidOff == ReplayFormat.CountdownDefaultCid && accountOff == ReplayFormat.CountdownDefaultAccount;
            var worlds = IntersectAll(probes.Select(pr => pr.WorldCands));
            int? worldOff;
            if (worlds.Count == 0)
            {
                if (!anyWorldHit && !isCountdownShape)
                    continue;
                worldOff = null;
            }
            else if (cidOff == ReplayFormat.CountdownDefaultCid && worlds.Contains(ReplayFormat.CountdownDefaultWorld))
            {
                worldOff = ReplayFormat.CountdownDefaultWorld;
            }
            else if (worlds.Count == 1)
            {
                worldOff = worlds.First();
            }
            else
            {
                worldOff = null;
            }

            found.Add(new WorldPacketLayout(op, length, cidOff, nameOff, worldOff, accountOff));
        }

        return found.ToArray();
    }
}
