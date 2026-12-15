using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace ReplaySanitizer.Core;

public sealed record JobGear(
    byte[] MainWeapon, // 8B
    byte[] OffWeapon,  // 8B
    byte[] Armor,      // 40B
    byte[] Dye2,       // 10B
    byte[] Glasses);   // 2B

public readonly record struct DyeSpec(byte Id, string Name, uint PreviewRgb);

/// <summary>
/// 22 个战斗职业（ClassJob 19..42）校服 + 武器模板、职业缩写、同职业高对比分色与外貌匿名化。
/// 与 sanitizer/job_looks.py 保持字节级一致。
/// </summary>
public static class JobLooks
{
    public const int KeepRaceBytes = 5;

    public static readonly IReadOnlyDictionary<int, string> JobAbbr = new Dictionary<int, string>
    {
        [19] = "PLD", [20] = "MNK", [21] = "WAR", [22] = "DRG", [23] = "BRD", [24] = "WHM", [25] = "BLM",
        [27] = "SMN", [28] = "SCH", [30] = "NIN", [31] = "MCH", [32] = "DRK", [33] = "AST", [34] = "SAM",
        [35] = "RDM", [36] = "BLU", [37] = "GNB", [38] = "DNC", [39] = "RPR", [40] = "SGE", [41] = "VPR",
        [42] = "PCT",
    };

    public static readonly DyeSpec[] SameJobDyes =
    {
        new(0, "原色", 0x000000),
        new(86, "宝石红", 0xE40011),
        new(88, "金丝雀黄", 0xFEF964),
        new(91, "松石青", 0x04AFCD),
        new(87, "樱花粉", 0xF5379B),
        new(26, "南瓜橙", 0xC57424),
        new(101, "纯白", 0xF9F9F4),
        new(102, "煤玉黑", 0x1E1E1E),
    };

    private static readonly IReadOnlyDictionary<int, (uint[] Armor, ulong MainWeapon, ulong OffWeapon)> Templates =
        new Dictionary<int, (uint[], ulong, ulong)>
        {
            [19] = (Repeat5(65854), 4301127881UL, 4299227237UL),
            [20] = (Repeat5(65855), 4295034438UL, 74342UL),
            [21] = (Repeat5(65856), 4299096465UL, 0UL),
            [22] = (Repeat5(65857), 4299162101UL, 0UL),
            [23] = (Repeat5(65858), 4295033449UL, 4298834618UL),
            [24] = (Repeat5(65859), 4295033642UL, 0UL),
            [25] = (Repeat5(65860), 4295033843UL, 0UL),
            [27] = (Repeat5(65861), 4295034560UL, 0UL),
            [28] = (Repeat5(65862), 4295034562UL, 0UL),
            [30] = (Repeat5(65863), 4298966793UL, 4298966843UL),
            [31] = (Repeat5(65865), 4297525201UL, 4295034931UL),
            [32] = (Repeat5(65864), 4298900957UL, 0UL),
            [33] = (Repeat5(65866), 4295034941UL, 352187386007UL),
            [34] = (Repeat5(65913), 4295755929UL, 4295035086UL),
            [35] = (Repeat5(65914), 4295035133UL, 4295035183UL),
            [36] = (Repeat5(66347), 4295297377UL, 0UL),
            [37] = (Repeat5(66078), 4295035337UL, 0UL),
            [38] = (Repeat5(66079), 4295035433UL, 4295035483UL),
            [39] = (new uint[] { 458958, 196911, 7143447, 196911, 459014 }, 12884970229UL, 0UL),
            [40] = (new uint[] { 3014676, 393505, 196950, 589944, 196950 }, 12885166734UL, 0UL),
            [41] = (new uint[] { 197099, 327968, 327968, 327968, 524550 }, 4295363613UL, 4295363663UL),
            [42] = (new uint[] { 197203, 196980, 393506, 196923, 393506 }, 4295101269UL, 4295101319UL),
        };

    public static readonly byte[] NeutralCustomizeTail =
    {
        1, 1, 0, 1, 1, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 50, 0, 50, 0, 0,
    };

    public static readonly byte[] UniformCustomize = BuildUniformCustomize();

    public static bool HasTemplate(int job) => Templates.ContainsKey(job);

    public static DyeSpec SameJobDye(int rank)
    {
        if (rank < 1)
            throw new ReplayException(ReplayErrorKind.InvalidArgs, $"同职业序号非法：{rank}");
        return SameJobDyes[(rank - 1) % SameJobDyes.Length];
    }

    public static JobGear GetJobGear(int job, byte dye = 0)
    {
        if (!Templates.TryGetValue(job, out var tpl))
            throw new ReplayException(ReplayErrorKind.JobTemplate, $"ClassJob {job} 没有外观模板，未写出任何文件");
        var armorBytes = new byte[ReplayFormat.ArmorLen];
        var dye2Bytes = new byte[ReplayFormat.Dye2Len];
        for (var i = 0; i < 5; i++)
        {
            var packed = ((uint)dye << 24) | (tpl.Armor[i] & 0xFFFFFFU);
            BinaryPrimitives.WriteUInt32LittleEndian(armorBytes.AsSpan(i * 4, 4), packed);
            dye2Bytes[i] = dye;
        }

        return new JobGear(
            PackWeapon(tpl.MainWeapon, dye),
            PackWeapon(tpl.OffWeapon, dye),
            armorBytes,
            dye2Bytes,
            new byte[2]);
    }

    public static byte[] AnonymizeCustomize(ReadOnlySpan<byte> raw, bool keepRace = false)
    {
        if (raw.Length != ReplayFormat.CustomizeLen)
            throw new ReplayException(ReplayErrorKind.Error, $"CustomizeData 长度应为 {ReplayFormat.CustomizeLen}，实际 {raw.Length}");
        if (!keepRace)
            return UniformCustomize.AsSpan().ToArray();
        var dst = new byte[ReplayFormat.CustomizeLen];
        raw[..KeepRaceBytes].CopyTo(dst);
        NeutralCustomizeTail.CopyTo(dst.AsSpan(KeepRaceBytes));
        return dst;
    }

    private static uint[] Repeat5(uint v) => new[] { v, v, v, v, v };

    private static byte[] PackWeapon(ulong model, byte dye)
    {
        var baseVal = model & 0xFFFFFFFFFFFFUL;
        if (baseVal != 0 && dye != 0)
            baseVal |= ((ulong)dye << 48) | ((ulong)dye << 56);
        var buf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, baseVal);
        return buf;
    }

    private static byte[] BuildUniformCustomize()
    {
        var dst = new byte[ReplayFormat.CustomizeLen];
        dst[0] = 1;
        dst[1] = 0;
        dst[2] = 1;
        dst[3] = 50;
        dst[4] = 1;
        NeutralCustomizeTail.CopyTo(dst.AsSpan(5));
        return dst;
    }
}
