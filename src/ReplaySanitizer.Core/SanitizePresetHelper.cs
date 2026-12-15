using System;

namespace ReplaySanitizer.Core;

/// <summary>脱敏档位标识校验与选项映射。</summary>
public static class SanitizePresetHelper
{
    public const string Share = "share";
    public const string Anon = "anon";
    public const string IdOnly = "idonly";

    public static string Normalize(string? preset) =>
        preset?.Trim().ToLowerInvariant() switch
        {
            Share => Share,
            Anon => Anon,
            IdOnly => IdOnly,
            _ => Share,
        };

    public static bool UsesJobLook(string preset) => Normalize(preset) != IdOnly;

    public static bool KeepsRace(string preset) => Normalize(preset) == Share;
}
