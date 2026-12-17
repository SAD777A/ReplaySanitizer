using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace ReplaySanitizer.Game;

/// <summary>
/// 按录像文件头的 ContentFinderCondition 行号取副本名（跟随客户端语言），用于输出文件名与界面显示。
/// 带锁缓存，可在后台线程调用；查不到时返回 null，由调用方回退为 cfc&lt;ID&gt;。
/// </summary>
public sealed class DutyNameResolver
{
    private readonly IDataManager data;
    private readonly Dictionary<ushort, string?> cache = [];
    private readonly object gate = new();

    public DutyNameResolver(IDataManager data) => this.data = data;

    public string? Get(ushort contentId)
    {
        if (contentId == 0)
            return null;

        lock (this.gate)
        {
            if (this.cache.TryGetValue(contentId, out var hit))
                return hit;

            string? name = null;
            try
            {
                var text = this.data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(contentId)?.Name.ExtractText();
                name = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
            catch (Exception)
            {
                name = null;
            }

            this.cache[contentId] = name;
            return name;
        }
    }
}
