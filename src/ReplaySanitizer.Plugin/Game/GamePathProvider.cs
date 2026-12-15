using System;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace ReplaySanitizer.Game;

/// <summary>
/// 薄原生适配层：仅在游戏主线程读取当前客户端的 UserPathString（统一兼容国服与国际服录像目录），
/// 不挂任何 Hook，不读写任何游戏状态。
/// </summary>
public sealed class GamePathProvider
{
    public string? GameUserPath { get; }

    public GamePathProvider()
    {
        this.GameUserPath = ReadUserPathSafe();
    }

    private static unsafe string? ReadUserPathSafe()
    {
        try
        {
            var fw = Framework.Instance();
            if (fw == null)
                return null;
            var path = fw->UserPathString;
            return string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        }
        catch
        {
            return null;
        }
    }
}
