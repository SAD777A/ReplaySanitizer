using System;
using Dalamud.Configuration;
using ReplaySanitizer.Core;

namespace ReplaySanitizer;

/// <summary>持久化配置。危险排错开关（keep-*）故意不保存，每次切录像或重开窗口均关闭。</summary>
[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>share / anon / idonly</summary>
    public string Preset { get; set; } = "share";

    public bool OutputToFolder { get; set; }

    public string TargetFolder { get; set; } = string.Empty;

    /// <summary>左栏列表视图：0 原始录像 / 1 已脱敏 / 2 全部。</summary>
    public int ListView { get; set; }

    /// <summary>左栏时间筛选：0 全部 / 1 今天 / 2 近 7 天。</summary>
    public int TimeFilter { get; set; }

    /// <summary>批量档位：只允许 share / anon。</summary>
    public string BatchPreset { get; set; } = SanitizePresetHelper.Share;

    /// <summary>手动指定的录像根目录（replay 文件夹或含 FFXIV_CHR* 的上级目录）；留空时自动探测。</summary>
    public string ReplayRootOverride { get; set; } = string.Empty;

    public void Normalize()
    {
        this.Preset = SanitizePresetHelper.Normalize(this.Preset);
        this.BatchPreset = SanitizePresetHelper.Normalize(this.BatchPreset);
        if (!ReplayBatch.IsSupportedPreset(this.BatchPreset))
            this.BatchPreset = SanitizePresetHelper.Share;
        this.ListView = Math.Clamp(this.ListView, 0, 2);
        this.TimeFilter = Math.Clamp(this.TimeFilter, 0, 2);
        this.TargetFolder ??= string.Empty;
        this.ReplayRootOverride ??= string.Empty;
    }
}
