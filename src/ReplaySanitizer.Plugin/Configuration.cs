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

    public bool ShowSanitizedFiles { get; set; }

    /// <summary>手动指定的录像根目录（replay 文件夹或含 FFXIV_CHR* 的上级目录）；留空时自动探测。</summary>
    public string ReplayRootOverride { get; set; } = string.Empty;

    public void Normalize()
    {
        this.Preset = SanitizePresetHelper.Normalize(this.Preset);
        this.TargetFolder ??= string.Empty;
        this.ReplayRootOverride ??= string.Empty;
    }
}
