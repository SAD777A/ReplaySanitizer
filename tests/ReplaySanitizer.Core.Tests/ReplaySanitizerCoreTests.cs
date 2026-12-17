using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using ReplaySanitizer.Core;
using Xunit;
using Xunit.Abstractions;

namespace ReplaySanitizer.Core.Tests;

public sealed class ReplaySanitizerCoreTests
{
    private readonly ITestOutputHelper output;

    public ReplaySanitizerCoreTests(ITestOutputHelper output) => this.output = output;
    private const ushort SpawnOp = 0x1234;
    private const ushort PartyOp = 0x0456;
    private const ushort BannerOp = 0x0789;
    private const ushort EquipOp = 0x0ABC;
    private const ushort CountdownOp = 0x0911;
    private const ushort CancelOp = 0x0912;
    private const ushort NpcOp = 0x0DEF;
    private const ushort CopyOp = 0x0333;
    private const ushort ChatOp = 0x0444;
    private const ushort BigDecoyOp = 0x0555;
    private const ushort SmallDecoyOp = 0x0666;
    private const uint NpcOid = 0x40000001;
    private static readonly ulong[] PartyIds = { 0x1122334455667788UL, 0x0102030405060708UL };
    private static readonly byte[] PartyTailInfo = { 8, 0, 0, 0, 1, 0, 0, 0 };
    private static readonly string[] DefaultNames =
        { "Alice Smith", "Bob Jones", "Carol Ward", "Dan Brown", "Eve Stone", "Frank Lowe", "Gina Holt", "Hank Moss" };
    private static readonly byte[] DefaultJobs = { 19, 24, 28, 30, 23, 25, 34, 38 };

    private sealed record FakePlayer(
        byte[] Name,
        ulong Cid,
        ulong Account,
        uint Oid,
        byte Job,
        ushort Home,
        ushort Current,
        byte[] Customize,
        byte[] Main,
        byte[] Off,
        byte[] Armor,
        byte[] Dye2);

    private static FakePlayer MakePlayer(int i, string name, byte job)
    {
        var cust = new byte[26];
        cust[0] = (byte)(1 + (i % 8));
        cust[1] = (byte)(i % 2);
        cust[2] = 1;
        cust[3] = (byte)(40 + i);
        cust[4] = (byte)(1 + (i % 2));
        for (var k = 0; k < 21; k++)
            cust[5 + k] = (byte)(((i * 7) + (k * 3)) % 200 + 2);

        var armor = new byte[40];
        for (var k = 0; k < 10; k++)
            BinaryPrimitives.WriteUInt32LittleEndian(armor.AsSpan(k * 4, 4), (uint)((0x01000000 * (i + 1)) + (0x1000 * i) + k + 1));

        var dye2 = new byte[10];
        for (var k = 0; k < 10; k++)
            dye2[k] = (byte)(i + 1 + k);

        return new FakePlayer(
            Encoding.UTF8.GetBytes(name),
            0x0040000010000000UL + (ulong)(i * 0x111) + 1UL,
            0x0011223300000000UL + (ulong)(i * 0x77) + 5UL,
            0x10000000U + (uint)(0x100 * i) + 1U,
            job,
            (ushort)(1042 + i),
            (ushort)(1100 + i),
            cust,
            ReplayFormat.Q8(0x0002000000000000UL + (ulong)(0x1000 * (i + 1)) + 1UL),
            ReplayFormat.Q8(0x0002000000000000UL + (ulong)(0x1000 * (i + 1)) + 2UL),
            armor,
            dye2);
    }

    private static FakePlayer[] MakePlayers(string[]? names = null, byte[]? jobs = null)
    {
        names ??= DefaultNames;
        jobs ??= DefaultJobs;
        return names.Select((n, i) => MakePlayer(i, n, jobs[i])).ToArray();
    }

    private static byte[] SpawnBody(FakePlayer p)
    {
        var b = new byte[664];
        ReplayFormat.Q8(p.Account).CopyTo(b, 0);
        ReplayFormat.Q8(p.Cid).CopyTo(b, 8);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x10, 2), 321);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x14, 2), p.Current);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x16, 2), p.Home);
        b[0x19] = 2;
        b[0x1A] = 7;
        p.Main.CopyTo(b, 0x30);
        p.Off.CopyTo(b, 0x38);
        b[0x96] = 90;
        b[0x97] = p.Job;
        b[0x9E] = 0x1E;
        p.Armor.CopyTo(b, 0x21C);
        p.Dye2.CopyTo(b, 0x244);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x24E, 2), 123);
        p.Name.CopyTo(b, 594);
        p.Customize.CopyTo(b, 626);
        return b;
    }

    private static byte[] PartyBody(FakePlayer[] members, Func<FakePlayer, ushort>? worldOf = null)
    {
        worldOf ??= p => p.Home;
        var b = new byte[(8 * 456) + 24];
        for (var k = 0; k < members.Length; k++)
        {
            var m = members[k];
            var s = k * 456;
            m.Name.CopyTo(b, s);
            ReplayFormat.Q8(m.Cid).CopyTo(b, s + 48);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(s + 0x50, 2), worldOf(m));
            b[s + 0x58] = m.Job;
        }

        ReplayFormat.Q8(PartyIds[0]).CopyTo(b, 3648);
        ReplayFormat.Q8(PartyIds[1]).CopyTo(b, 3656);
        PartyTailInfo.CopyTo(b, 3664);
        return b;
    }

    private static byte[] BannerBody(FakePlayer[] players)
    {
        var b = new byte[ReplayFormat.BannerLen];
        for (var k = 0; k < players.Length; k++)
        {
            var p = players[k];
            var s = k * ReplayFormat.BannerSlot;
            ReplayFormat.Q8(p.Account).CopyTo(b, s);
            ReplayFormat.Q8(p.Cid).CopyTo(b, s + 8);
            b[s + 16] = 0x03;
            b[s + 17] = p.Job;
            for (var i = 0; i < 54; i++)
                b[s + 18 + i] = (byte)(i + 1);
            for (var j = 0; j < 12; j++)
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(s + 72 + (j * 4), 4), (uint)(0x00010000 + (100 * k) + j));
            b[s + 120] = 9;
            b[s + 121] = 8;
            b[s + 122] = 7;
            b[s + 123] = 6;
            p.Customize.CopyTo(b, s + 124);
            Array.Fill(b, (byte)0xEE, s + 150, 26);
        }

        return b;
    }

    private static byte[] EquipBody(FakePlayer p)
    {
        var b = new byte[72];
        p.Main.CopyTo(b, 0);
        p.Off.CopyTo(b, 8);
        b[0x11] = p.Job;
        p.Armor.CopyTo(b, 20);
        p.Dye2.CopyTo(b, 60);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(70, 2), 123);
        return b;
    }

    private static byte[] CountdownBody(FakePlayer p, ushort secs = 10, ushort? world = null)
    {
        var b = new byte[64];
        ReplayFormat.Q8(p.Account).CopyTo(b, 0);
        ReplayFormat.Q8(p.Cid).CopyTo(b, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x10, 4), p.Oid);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x14, 2), world ?? p.Home);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x16, 2), secs);
        p.Name.CopyTo(b, 0x1B);
        return b;
    }

    private static byte[] NpcBody(FakePlayer p)
    {
        var b = new byte[320];
        b[0] = 5; b[1] = 6; b[2] = 7; b[3] = 8;
        p.Main.CopyTo(b, 40);
        p.Off.CopyTo(b, 48);
        p.Armor.CopyTo(b, 100);
        p.Dye2.CopyTo(b, 140);
        p.Customize.CopyTo(b, 200);
        return b;
    }

    private static byte[] MakeReplay(
        FakePlayer[] players,
        FakePlayer[]? partyMembers = null,
        Func<FakePlayer, ushort>? partyWorld = null,
        bool banner = true,
        bool equip = true,
        int? npcOwner = 3,
        IEnumerable<(ushort Opcode, uint Ms, uint Oid, byte[] Body)>? extra = null,
        ulong? localCid = null,
        byte[]? trailer = null)
    {
        var segs = new List<(ushort, uint, uint, byte[])>
        {
            (BigDecoyOp, 0, 0x40000010, new byte[700]),
            (SmallDecoyOp, 0, 0x40000011, new byte[72]),
        };
        for (var k = 0; k < players.Length; k++)
            segs.Add((SpawnOp, (uint)(100 + k), players[k].Oid, SpawnBody(players[k])));
        segs.Add((PartyOp, 200, players[0].Oid, PartyBody(partyMembers ?? players, partyWorld)));
        if (banner)
            segs.Add((BannerOp, 300, players[0].Oid, BannerBody(players)));
        if (equip)
        {
            for (var k = 0; k < Math.Min(4, players.Length); k++)
                segs.Add((EquipOp, (uint)(400 + k), players[k].Oid, EquipBody(players[k])));
        }

        if (npcOwner.HasValue)
            segs.Add((NpcOp, 500, NpcOid, NpcBody(players[npcOwner.Value])));
        var copy = new byte[16];
        ReplayFormat.Q8(players[0].Cid).CopyTo(copy, 0);
        ReplayFormat.Q8(players[0].Account).CopyTo(copy, 8);
        segs.Add((CopyOp, 600, players[0].Oid, copy));
        if (extra != null)
            segs.AddRange(extra);
        segs.Add((PartyOp, 700, players[0].Oid, PartyBody(partyMembers ?? players, partyWorld)));

        return ReplayFormat.BuildReplay(
            segs,
            jobs: players.Take(8).Select(p => p.Job).ToArray(),
            playerIndex: 0,
            timestamp: 1765000000,
            localCid: localCid ?? players[0].Cid,
            build: 14363711,
            contentId: 295,
            totalMs: 123456,
            chapters: new[] { (1, 0U, 0U), (2, 100U, 5000U) },
            trailer: trailer);
    }

    private static void AssertAbsent(byte[] haystack, params byte[][] needles)
    {
        foreach (var n in needles)
            Assert.True(haystack.AsSpan().IndexOf(n) < 0, "发现未清除的原始字节");
    }

    [Fact]
    public void Countdown_UnknownPlayer_IsAlsoSanitized_P0_1a()
    {
        var players = MakePlayers();
        var stranger = MakePlayer(9, "Mystery Guest", 33);
        var data = MakeReplay(players, extra: new[]
        {
            (CountdownOp, 1200U, players[0].Oid, CountdownBody(players[1], 10)),
            (CountdownOp, 2400U, players[0].Oid, CountdownBody(stranger, 15)),
        });

        var (output, report) = ReplaySanitizerEngine.Sanitize(data, new SanitizeOptions(World: 77));
        AssertAbsent(output, stranger.Name, ReplayFormat.Q8(stranger.Cid), ReplayFormat.Q8(stranger.Account));
        Assert.Equal(2, report.WorldPacketSegments);
        var cdSegs = ReplayFormat.ParseReplay(output).Segments.Where(s => s.Opcode == CountdownOp).ToArray();
        Assert.All(cdSegs, s => Assert.Equal((ushort)77, ReplayFormat.U16(output, s.Offset + 0x14)));
    }

    [Fact]
    public void Countdown_OnlyStrangerInitiator_IsDetectedAndSanitized()
    {
        // 倒数只由既不在 PlayerSpawn 也不在 PartyList 的陌生人发起时，仍须识别该 opcode 并脱敏其身份与 World
        var players = MakePlayers();
        var stranger = MakePlayer(9, "Lone Stranger", 33);
        var data = MakeReplay(players, extra: new[]
        {
            (CountdownOp, 1200U, players[0].Oid, CountdownBody(stranger, 10)),
        });

        var (output, report) = ReplaySanitizerEngine.Sanitize(data, new SanitizeOptions(World: 66));
        Assert.Equal(new[] { CountdownOp }, report.Layout.WorldPackets.Select(wp => wp.Opcode).ToArray());
        AssertAbsent(output, stranger.Name, ReplayFormat.Q8(stranger.Cid), ReplayFormat.Q8(stranger.Account));
        var cdSeg = ReplayFormat.ParseReplay(output).Segments.Single(s => s.Opcode == CountdownOp);
        Assert.Equal((ushort)66, ReplayFormat.U16(output, cdSeg.Offset + 0x14));
    }

    [Fact]
    public void Party_InterleavedStrangers_UseTrueStride()
    {
        // 已知队员恰好占偶数槽、陌生队员占奇数槽时，命中间距是真实槽距的 2 倍；不能因此漏掉奇数槽
        var known = MakePlayers().Take(4).ToArray();
        var strangers = new[] { "Ivy North", "Jack South", "Kim East", "Leo West" }
            .Select((n, k) => MakePlayer(10 + k, n, 33)).ToArray();
        var members = known.Zip(strangers, (a, b) => new[] { a, b }).SelectMany(x => x).ToArray();
        var data = MakeReplay(known, partyMembers: members);

        var layout = ReplayDetector.DetectLayout(data, ReplayFormat.ParseReplay(data));
        Assert.Equal((456, 8), (layout.Party!.Stride, layout.Party.Slots));
        var (output, report) = ReplaySanitizerEngine.Sanitize(data, new SanitizeOptions(World: 55));
        AssertAbsent(output, strangers.Select(s => s.Name).Concat(strangers.Select(s => ReplayFormat.Q8(s.Cid))).ToArray());
        Assert.Equal(8, report.Names);
        foreach (var seg in ReplayFormat.ParseReplay(output).Segments.Where(s => s.Opcode == PartyOp))
        {
            for (var k = 0; k < 8; k++)
                Assert.Equal((ushort)55, ReplayFormat.U16(output, seg.Offset + (k * 456) + 0x50));
        }
    }

    [Fact]
    public void Countdown_PartyOnlyInitiator_IsSanitized_P0_1b()
    {
        var players = MakePlayers();
        var ghost = MakePlayer(9, "Ghost Member", 33) with { Oid = 0x10009999U };
        var partyMembers = players.Take(7).Append(ghost).ToArray();
        var data = MakeReplay(players, partyMembers: partyMembers, extra: new[]
        {
            (CountdownOp, 1200U, players[0].Oid, CountdownBody(ghost, 10)),
        });

        var (output, report) = ReplaySanitizerEngine.Sanitize(data, new SanitizeOptions(World: 66));
        AssertAbsent(output, ghost.Name, ReplayFormat.Q8(ghost.Cid), ReplayFormat.Q8(ghost.Account));
        Assert.Equal(1, report.WorldPacketSegments);
        var cdSeg = ReplayFormat.ParseReplay(output).Segments.Single(s => s.Opcode == CountdownOp);
        Assert.Equal((ushort)66, ReplayFormat.U16(output, cdSeg.Offset + 0x14));
    }

    [Fact]
    public void Countdown_ConflictingWorld_FailsClosed_P0_2()
    {
        var players = MakePlayers();
        var data = MakeReplay(players, extra: new[]
        {
            (CountdownOp, 1200U, players[0].Oid, CountdownBody(players[0], 10)),
            (CountdownOp, 2400U, players[0].Oid, CountdownBody(players[1], 10, world: 2345)),
        });

        var ex = Assert.Throws<ReplayException>(() => ReplaySanitizerEngine.Sanitize(data));
        Assert.Equal(ReplayErrorKind.Detect, ex.Kind);

        var (kept, _) = ReplaySanitizerEngine.Sanitize(data, new SanitizeOptions(KeepWorld: true));
        Assert.Equal(data.Length, kept.Length);

        var checkup = ReplayCheckup.Analyze(data);
        Assert.True(checkup.Risks.HasUnresolvedWorld);
    }

    [Fact]
    public void HeaderLocalCid_ScrubbedInDataAreaAndVerified_P0_3()
    {
        var players = MakePlayers();
        const ulong extraCid = 0x00400000DEAD9999UL;
        var msg = Encoding.ASCII.GetBytes("hdr").Concat(ReplayFormat.Q8(extraCid)).Concat(Encoding.ASCII.GetBytes("end")).ToArray();
        var data = MakeReplay(players, extra: new[] { (ChatOp, 900U, NpcOid, msg) }, localCid: extraCid);

        var (output, _) = ReplaySanitizerEngine.Sanitize(data);
        AssertAbsent(output, ReplayFormat.Q8(extraCid));

        var leaky = MakeReplay(players, localCid: extraCid, trailer: ReplayFormat.Q8(extraCid));
        var ex = Assert.Throws<ReplayException>(() => ReplaySanitizerEngine.Sanitize(leaky));
        Assert.Equal(ReplayErrorKind.Verify, ex.Kind);
    }

    [Fact]
    public void Overrides_RejectDecoyBannerAndEquip_P1_4()
    {
        var players = MakePlayers();
        var data = MakeReplay(players, extra: new[] { ((ushort)0x0999, 500U, NpcOid, new byte[ReplayFormat.BannerLen]) });

        var ex1 = Assert.Throws<ReplayException>(() =>
            ReplaySanitizerEngine.Sanitize(data, new SanitizeOptions(Overrides: new OpcodeOverrides(Equip: SmallDecoyOp))));
        Assert.Equal(ReplayErrorKind.Detect, ex1.Kind);

        var ex2 = Assert.Throws<ReplayException>(() =>
            ReplaySanitizerEngine.Sanitize(data, new SanitizeOptions(Overrides: new OpcodeOverrides(Banner: 0x0999))));
        Assert.Equal(ReplayErrorKind.Detect, ex2.Kind);
    }

    [Fact]
    public void SameJob_NumberingAndEightDyes_WorksAndMatchesCheckup()
    {
        var cnNames = new[] { "测试甲", "测试乙", "测试丙", "测试丁", "测试戊一", "测试己二", "测试庚三", "测试辛四" };
        var players = MakePlayers(cnNames, Enumerable.Repeat((byte)36, 8).ToArray());
        var data = MakeReplay(players);

        var checkup = ReplayCheckup.Analyze(data);
        Assert.True(checkup.HasSameJob);
        Assert.True(checkup.JobLookSupported);
        Assert.Equal(8, checkup.Players.Length);
        Assert.Equal("BLU 1", checkup.Players[0].FakeName);
        Assert.Equal("BLU 8", checkup.Players[7].FakeName);

        var (output, report) = ReplaySanitizerEngine.Sanitize(data, new SanitizeOptions(JobLook: true, KeepRace: true));
        Assert.Equal(8, report.SameJobEntries.Length);
        Assert.Equal("原色", report.SameJobEntries[0].DyeName);
        Assert.Equal((byte)86, report.SameJobEntries[1].DyeId);
        Assert.Equal((byte)102, report.SameJobEntries[7].DyeId);

        var equips = ReplayFormat.ParseReplay(output).Segments.Where(s => s.Opcode == EquipOp).ToArray();
        Assert.Equal(JobLooks.GetJobGear(36, 0).Armor, output.AsSpan(equips[0].Offset + 20, 40).ToArray());
        Assert.Equal(JobLooks.GetJobGear(36, 86).Armor, output.AsSpan(equips[1].Offset + 20, 40).ToArray());
    }

    [Fact]
    public void MaskName_MaskPath_ClassifyAndAtomicWrite_P0_4_P1_5_P1_10()
    {
        Assert.Equal("* *", ReplayCheckup.MaskName("A B"u8));
        Assert.Equal("*", ReplayCheckup.MaskName(Encoding.UTF8.GetBytes("一")));
        Assert.Equal("A**** S****", ReplayCheckup.MaskName("Alice Smith"u8));

        Assert.Equal(
            @"C:\Games\FFXIV_CHR****************\replay\test.dat",
            ReplayLibrary.MaskPath(@"C:\Games\ffxiv_chr00400012dc0b2bbd\replay\test.dat"));
        Assert.Equal(
            @"C:\Games\FFXIV_CHR****************\replay\FFXIV_****************_001.dat",
            ReplayLibrary.MaskPath(@"C:\Games\FFXIV_CHR0040000002C47189\replay\FFXIV_0040000002C47189_001.dat"));

        Assert.Equal(ReplayFileKind.Original, ReplayLibrary.ClassifyFileName("O8S.dat"));
        Assert.Equal(ReplayFileKind.Sanitized, ReplayLibrary.ClassifyFileName("sanitized_12345678_share.dat"));
        Assert.Equal(ReplayFileKind.DebugOutput, ReplayLibrary.ClassifyFileName("sanitized_12345678_share_debug.dat"));

        var tmpDir = Path.Combine(Path.GetTempPath(), "rsan_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var dst = Path.Combine(tmpDir, "sanitized_deadbeef_share.dat");
            var payload = new byte[] { 1, 2, 3, 4, 5 };
            ReplayLibrary.WriteExclusiveAtomic(dst, payload);
            Assert.Equal(payload, File.ReadAllBytes(dst));
            Assert.Empty(Directory.GetFiles(tmpDir, ".rsan_tmp_*"));

            var ex = Assert.Throws<ReplayException>(() => ReplayLibrary.WriteExclusiveAtomic(dst, new byte[] { 9, 9 }));
            Assert.Equal(ReplayErrorKind.Exists, ex.Kind);
            Assert.Equal(payload, File.ReadAllBytes(dst));
            Assert.Empty(Directory.GetFiles(tmpDir, ".rsan_tmp_*"));

            // FindReplayRoots: 优先识别 gameUserPath\replay（国服/国际服标准结构）
            var userDir = Path.Combine(tmpDir, "My Games", "FINAL FANTASY XIV - A Realm Reborn");
            var replayDir = Path.Combine(userDir, "replay");
            Directory.CreateDirectory(replayDir);
            var roots = ReplayLibrary.FindReplayRoots(null, userDir);
            Assert.Contains(ReplayLibrary.NormalizePath(replayDir), roots);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, "mixed")]
    [InlineData(true, true, "mixed")]
    [InlineData(true, false, "mixed")]
    [InlineData(true, true, "eight_blu")]
    [InlineData(true, true, "dup_sch")]
    public void CrossLanguage_ByteExactParity_WithPythonReference(bool jobLook, bool keepRace, string scenario)
    {
        var repoRoot = FindRepoRoot();
        byte[] input;
        if (scenario == "eight_blu")
        {
            var names = new[] { "测试甲", "测试乙", "测试丙", "测试丁", "测试戊一", "测试己二", "测试庚三", "测试辛四" };
            var players = MakePlayers(names, Enumerable.Repeat((byte)36, 8).ToArray());
            input = MakeReplay(players, npcOwner: null, extra: new[]
            {
                (CountdownOp, 1500U, players[0].Oid, CountdownBody(players[3], 10)),
                (CountdownOp, 2500U, players[0].Oid, CountdownBody(players[5], 15)),
            });
        }
        else if (scenario == "dup_sch")
        {
            var players = MakePlayers(jobs: new byte[] { 19, 28, 28, 30, 23, 25, 34, 38 });
            input = MakeReplay(players, extra: new[]
            {
                (CountdownOp, 1500U, players[0].Oid, CountdownBody(players[2], 10)),
            });
        }
        else
        {
            var players = MakePlayers();
            input = MakeReplay(players, extra: new[]
            {
                (CountdownOp, 1500U, players[0].Oid, CountdownBody(players[1], 10)),
                (ChatOp, 1600U, NpcOid, Encoding.UTF8.GetBytes("<Carol Ward> pull")),
            });
        }

        var (csOut, _) = ReplaySanitizerEngine.Sanitize(input, new SanitizeOptions(JobLook: jobLook, KeepRace: keepRace));

        var tmpDir = Path.Combine(Path.GetTempPath(), "rsan_parity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var srcPath = Path.Combine(tmpDir, "in.dat");
            var pyDst = Path.Combine(tmpDir, "py_out.dat");
            File.WriteAllBytes(srcPath, input);

            var psi = new ProcessStartInfo("python")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-I");
            psi.ArgumentList.Add(Path.Combine(repoRoot, "replay_sanitize.py"));
            if (jobLook)
                psi.ArgumentList.Add("--job-look");
            if (keepRace)
                psi.ArgumentList.Add("--keep-race");
            psi.ArgumentList.Add(srcPath);
            psi.ArgumentList.Add(pyDst);

            using var proc = Process.Start(psi)!;
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(15000);
            Assert.True(proc.ExitCode == 0, $"Python 退出码 {proc.ExitCode}: {stderr}");

            var pyOut = File.ReadAllBytes(pyDst);
            Assert.Equal(pyOut.Length, csOut.Length);
            Assert.True(pyOut.AsSpan().SequenceEqual(csOut), $"C# 与 Python 输出字节不一致（scenario={scenario}, jobLook={jobLook}, keepRace={keepRace}）");
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void SanitizePresetHelper_NormalizesInvalidValues()
    {
        Assert.Equal("share", SanitizePresetHelper.Normalize(null));
        Assert.Equal("share", SanitizePresetHelper.Normalize(""));
        Assert.Equal("share", SanitizePresetHelper.Normalize("unknown_preset"));
        Assert.Equal("anon", SanitizePresetHelper.Normalize(" ANON "));
        Assert.Equal("idonly", SanitizePresetHelper.Normalize("IdOnly"));
        Assert.True(SanitizePresetHelper.UsesJobLook("share"));
        Assert.True(SanitizePresetHelper.KeepsRace("share"));
        Assert.True(SanitizePresetHelper.UsesJobLook("anon"));
        Assert.False(SanitizePresetHelper.KeepsRace("anon"));
        Assert.False(SanitizePresetHelper.UsesJobLook("idonly"));
    }

    [Fact]
    public void RealSample_ByteExactParity_IfPresent()
    {
        var samplePath = Environment.GetEnvironmentVariable("REPLAY_SANITIZER_SAMPLE");
        if (string.IsNullOrWhiteSpace(samplePath) || !File.Exists(samplePath))
            return;

        var repoRoot = FindRepoRoot();

        var input = File.ReadAllBytes(samplePath);
        var swChk = Stopwatch.StartNew();
        var checkup = ReplayCheckup.Analyze(input);
        swChk.Stop();
        Assert.Equal(8, checkup.Players.Length);
        Assert.True(checkup.HasSameJob);
        Assert.True(checkup.JobLookSupported);
        Assert.True(checkup.Risks.CountdownSegments > 0);
        this.output.WriteLine($"[checkup] size={input.Length} players={checkup.Players.Length} countdown={checkup.Risks.CountdownSegments} worldFields={checkup.Risks.WorldFields} elapsed={swChk.ElapsedMilliseconds}ms");

        var tmpDir = Path.Combine(Path.GetTempPath(), "rsan_real_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var cases = new[]
            {
                (Name: "idonly", JobLook: false, KeepRace: false),
                (Name: "anon", JobLook: true, KeepRace: false),
                (Name: "share", JobLook: true, KeepRace: true),
            };

            foreach (var c in cases)
            {
                var pyDst = Path.Combine(tmpDir, $"{c.Name}_py.dat");
                var psi = new ProcessStartInfo("python")
                {
                    WorkingDirectory = repoRoot,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-I");
                psi.ArgumentList.Add(Path.Combine(repoRoot, "replay_sanitize.py"));
                if (c.JobLook)
                    psi.ArgumentList.Add("--job-look");
                if (c.KeepRace)
                    psi.ArgumentList.Add("--keep-race");
                psi.ArgumentList.Add(samplePath);
                psi.ArgumentList.Add(pyDst);

                var swPy = Stopwatch.StartNew();
                using var proc = Process.Start(psi)!;
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(30000);
                swPy.Stop();
                Assert.True(proc.ExitCode == 0, $"Python 退出码 {proc.ExitCode}: {stderr}");

                var pyOut = File.ReadAllBytes(pyDst);
                var swCs = Stopwatch.StartNew();
                var (csOut, _) = ReplaySanitizerEngine.Sanitize(input, new SanitizeOptions(JobLook: c.JobLook, KeepRace: c.KeepRace));
                swCs.Stop();

                Assert.Equal(pyOut.Length, csOut.Length);
                Assert.True(pyOut.AsSpan().SequenceEqual(csOut), $"真实样本 C# 与 Python 输出字节不一致（{c.Name}）");
                this.output.WriteLine($"[{c.Name,-6}] bytes={csOut.Length} byteExact=True py={swPy.ElapsedMilliseconds}ms cs={swCs.ElapsedMilliseconds}ms");
            }
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void Classify_UsesHeaderLocalCid_NotJustFileName()
    {
        var players = MakePlayers();
        var original = MakeReplay(players);
        var (sanitized, _) = ReplaySanitizerEngine.Sanitize(original, new SanitizeOptions(JobLook: true, KeepRace: true));
        var (debugOut, _) = ReplaySanitizerEngine.Sanitize(original, new SanitizeOptions(KeepCid: true));

        Assert.Equal(ReplayFileKind.Original, ReplayLibrary.Classify("O8S 2026.12.13.dat", original));

        // ARR 自动录制的原件文件头 localCID 为 0，但录制时间是真实时间，仍应判为原件
        var arrOriginal = MakeReplay(players, localCid: 0UL);
        Assert.Equal(ReplayFileKind.Original, ReplayLibrary.Classify("O8S 2026.12.13.dat", arrOriginal));
        Assert.Equal(ReplayFileKind.MisleadingName, ReplayLibrary.Classify("sanitized_12345678_share.dat", arrOriginal));

        // 改了文件头时间的输出不再被识别为已脱敏（偏保守：只会被当作原件再处理一次）
        var (customTs, _) = ReplaySanitizerEngine.Sanitize(original, new SanitizeOptions(JobLook: true, KeepRace: true, Timestamp: 1700000000));
        Assert.Equal(ReplayFileKind.Original, ReplayLibrary.Classify("x.dat", customTs));
        Assert.Equal(ReplayFileKind.MisleadingName, ReplayLibrary.Classify("sanitized_12345678_share.dat", original));
        Assert.Equal(ReplayFileKind.Sanitized, ReplayLibrary.Classify("sanitized_12345678_share.dat", sanitized));
        Assert.Equal(ReplayFileKind.Sanitized, ReplayLibrary.Classify("renamed.dat", sanitized));
        Assert.Equal(ReplayFileKind.DebugOutput, ReplayLibrary.Classify("sanitized_12345678_share_debug.dat", debugOut));

        // 排错输出写入专用时间，即使被改名（或由旧版 CLI 写成 sanitized_<hash>.dat）也不会被标成已脱敏
        Assert.Equal(ReplaySanitizerEngine.DebugTimestamp, ReplayFormat.U32(debugOut, ReplayFormat.HdrTimestamp));
        Assert.Equal(ReplayFileKind.DebugOutput, ReplayLibrary.Classify("sanitized_12345678.dat", debugOut));
        var (debugCustomTs, _) = ReplaySanitizerEngine.Sanitize(original, new SanitizeOptions(KeepWorld: true, Timestamp: 1700000000));
        Assert.Equal(1700000000U, ReplayFormat.U32(debugCustomTs, ReplayFormat.HdrTimestamp));
        Assert.Equal(ReplayFileKind.Original, ReplayLibrary.Classify("x.dat", debugCustomTs));
        Assert.Equal(ReplayFileKind.NotReplay, ReplayLibrary.Classify("x.dat", new byte[ReplayFormat.HeaderSize]));
        Assert.Equal(ReplayFileKind.NotReplay, ReplayLibrary.Classify("x.dat", original.AsSpan(0, 16)));
        Assert.Equal((ushort)295, ReplayLibrary.ReadContentId(original));
        Assert.Equal((ushort)0, ReplayLibrary.ReadContentId(new byte[ReplayFormat.HeaderSize]));

        var tmpDir = Path.Combine(Path.GetTempPath(), "rsan_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllBytes(Path.Combine(tmpDir, "a.dat"), original);
            File.WriteAllBytes(Path.Combine(tmpDir, "sanitized_feedface_share.dat"), original);
            File.WriteAllBytes(Path.Combine(tmpDir, "b.dat"), sanitized);
            File.WriteAllBytes(Path.Combine(tmpDir, "junk.dat"), new byte[] { 1, 2, 3 });
            var files = ReplayLibrary.Scan([tmpDir]).Files.ToDictionary(f => f.Name);
            Assert.Equal(ReplayFileKind.Original, files["a.dat"].Kind);
            Assert.True(files["a.dat"].IsProcessable);
            Assert.Equal((ushort)295, files["a.dat"].ContentId);
            Assert.Equal(ReplayFileKind.MisleadingName, files["sanitized_feedface_share.dat"].Kind);
            Assert.True(files["sanitized_feedface_share.dat"].IsProcessable);
            Assert.Equal(ReplayFileKind.Sanitized, files["b.dat"].Kind);
            Assert.False(files["b.dat"].IsProcessable);
            Assert.Equal(ReplayFileKind.NotReplay, files["junk.dat"].Kind);
            Assert.False(files["junk.dat"].IsProcessable);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void OutputName_CarriesDutyLabel_AndSanitizesIt()
    {
        Assert.Equal(
            "sanitized_欧米茄零式时空狭缝 德尔塔幻境4_share_3fa91c07.dat",
            ReplayLibrary.OutputName("3fa91c07", "share", false, ReplayLibrary.DutyLabel(295, "欧米茄零式时空狭缝 德尔塔幻境4")));
        Assert.Equal("sanitized_cfc295_anon_3fa91c07_debug.dat", ReplayLibrary.OutputName("3fa91c07", "anon", true, ReplayLibrary.DutyLabel(295, null)));
        Assert.Equal("sanitized_share_3fa91c07.dat", ReplayLibrary.OutputName("3fa91c07", "share", false, ReplayLibrary.DutyLabel(0, "  ")));
        Assert.Equal("sanitized_3fa91c07_share.dat", ReplayLibrary.LegacyOutputName("3fa91c07", "share", false));

        Assert.Equal("a_b_c d", ReplayLibrary.SanitizeFileLabel("a:b/c\t  d"));
        Assert.Equal("Name", ReplayLibrary.SanitizeFileLabel(" ..Name.. "));
        Assert.Equal(48, ReplayLibrary.SanitizeFileLabel(new string('字', 80)).Length);
        foreach (var c in Path.GetInvalidFileNameChars())
            Assert.DoesNotContain(c, ReplayLibrary.OutputName("3fa91c07", "share", false, ReplayLibrary.DutyLabel(1, $"x{c}y")));
    }

    [Fact]
    public void Batch_ProcessOne_IsolatesFailures_SkipsExisting_AndHonorsCancel()
    {
        var players = MakePlayers();
        var original = MakeReplay(players);
        var (alreadySanitized, _) = ReplaySanitizerEngine.Sanitize(original, new SanitizeOptions(JobLook: true, KeepRace: true));

        var tmpDir = Path.Combine(Path.GetTempPath(), "rsan_test_" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(tmpDir, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            var good = Path.Combine(tmpDir, "good.dat");
            var broken = Path.Combine(tmpDir, "broken.dat");
            var done = Path.Combine(tmpDir, "done.dat");
            File.WriteAllBytes(good, original);
            File.WriteAllBytes(broken, original.AsSpan(0, ReplayFormat.HeaderSize + 4).ToArray());
            File.WriteAllBytes(done, alreadySanitized);

            string? Duty(ushort id) => id == 295 ? "测试副本" : null;
            var ct = System.Threading.CancellationToken.None;

            var ok = ReplayBatch.ProcessOne(good, "share", outDir, Duty, ct);
            Assert.Equal(BatchItemStatus.Done, ok.Status);
            Assert.StartsWith("sanitized_测试副本_share_", ok.OutputFileName);
            var written = File.ReadAllBytes(Path.Combine(outDir, ok.OutputFileName!));
            Assert.Equal(original.Length, written.Length);
            Assert.Equal(ReplayFileKind.Sanitized, ReplayLibrary.Classify(ok.OutputFileName!, written));
            foreach (var p in players)
                AssertAbsent(written, p.Name, ReplayFormat.Q8(p.Cid), ReplayFormat.Q8(p.Account));

            // 再跑一次：同名输出已存在 → 跳过且不覆盖
            var again = ReplayBatch.ProcessOne(good, "share", outDir, Duty, ct);
            Assert.Equal(BatchItemStatus.Skipped, again.Status);
            Assert.Equal("exists", again.Code);
            Assert.Equal(written, File.ReadAllBytes(Path.Combine(outDir, ok.OutputFileName!)));

            // 旧版命名的输出也视为已存在
            var hash8 = ReplayLibrary.ReadSnapshot(good).Hash8;
            File.WriteAllBytes(Path.Combine(outDir, ReplayLibrary.LegacyOutputName(hash8, "anon", false)), [1]);
            Assert.Equal("exists", ReplayBatch.ProcessOne(good, "anon", outDir, Duty, ct).Code);

            var bad = ReplayBatch.ProcessOne(broken, "share", outDir, Duty, ct);
            Assert.Equal(BatchItemStatus.Failed, bad.Status);
            Assert.Null(bad.OutputPath);

            var skip = ReplayBatch.ProcessOne(done, "share", outDir, Duty, ct);
            Assert.Equal(BatchItemStatus.Skipped, skip.Status);
            Assert.Equal("already_sanitized", skip.Code);

            // 勾选后录像槽被覆盖（身份戳不符）时跳过，不导出未经确认的新内容
            var seen = ReplayLibrary.TryGetStamp(good)!.Value;
            Assert.Equal(seen, ReplayLibrary.ReadSnapshot(good).Stamp);
            var stale = seen with { ModifiedUtc = seen.ModifiedUtc.AddMinutes(-5) };
            var changed = ReplayBatch.ProcessOne(good, "anon", outDir, Duty, ct, stale);
            Assert.Equal(BatchItemStatus.Skipped, changed.Status);
            Assert.Equal("changed", changed.Code);

            var idOnly = ReplayBatch.ProcessOne(good, "idonly", outDir, Duty, ct);
            Assert.Equal(BatchItemStatus.Failed, idOnly.Status);
            Assert.Equal("invalid_args", idOnly.Code);

            using var cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();
            var before = Directory.GetFiles(outDir).Length;
            var cancelled = ReplayBatch.ProcessOne(good, "anon", Path.Combine(tmpDir), Duty, cts.Token);
            Assert.Equal(BatchItemStatus.Cancelled, cancelled.Status);
            Assert.Equal(before, Directory.GetFiles(outDir).Length);
            Assert.Empty(Directory.GetFiles(tmpDir, "sanitized_*"));

            // 安全文案里不出现路径或原始姓名
            foreach (var r in new[] { ok, again, bad, skip, changed, idOnly, cancelled })
            {
                Assert.DoesNotContain(tmpDir, r.Message, StringComparison.OrdinalIgnoreCase);
                foreach (var p in players)
                    Assert.DoesNotContain(Encoding.UTF8.GetString(p.Name), r.Message, StringComparison.Ordinal);
            }

            Assert.Empty(Directory.GetFiles(outDir, ".rsan_tmp_*"));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "replay_sanitize.py")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("找不到 ReplaySanitizer 仓库根目录");
    }
}
