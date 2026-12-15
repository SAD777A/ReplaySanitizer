using System.Collections.Generic;
using System.Numerics;
using ReplaySanitizer.Core;

namespace ReplaySanitizer.Ui;

/// <summary>职业职能色与同职业 8 组高对比染色预览色。</summary>
public static class JobUiPalette
{
    private static readonly HashSet<int> Tanks = [19, 21, 32, 37];
    private static readonly HashSet<int> Healers = [24, 28, 33, 40];

    public static string Name(int job) => JobLooks.JobAbbr.TryGetValue(job, out var abbr) ? abbr : $"#{job}";

    public static Vector4 RoleColor(int job) =>
        Tanks.Contains(job) ? Theme.Hex(0x4A78C2)
        : Healers.Contains(job) ? Theme.Hex(0x4E9E5B)
        : Theme.Hex(0xB24B4B);

    /// <summary>StainId -> 预览色。0 表示职业校服原色，界面上画斜纹。</summary>
    public static readonly IReadOnlyDictionary<byte, Vector4> DyeColors = new Dictionary<byte, Vector4>
    {
        [86] = Theme.Hex(0xE40011),
        [88] = Theme.Hex(0xFEF964),
        [91] = Theme.Hex(0x04AFCD),
        [87] = Theme.Hex(0xF5379B),
        [26] = Theme.Hex(0xC57424),
        [101] = Theme.Hex(0xF9F9F4),
        [102] = Theme.Hex(0x1E1E1E),
    };
}
