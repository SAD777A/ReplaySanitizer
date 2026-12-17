using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ReplaySanitizer.Core;

/// <summary>
/// 录像文件种类。以文件头为准：本工具写出的文件头 localCID 恒为 0、录制时间恒为统一值（默认 2026-01-01 UTC）；
/// ARR 自动录制的原件 localCID 也是 0，但录制时间是真实时间。文件名只用于辅助区分排错输出。
/// </summary>
public enum ReplayFileKind
{
    /// <summary>原始录像。</summary>
    Original,

    /// <summary>已脱敏输出（文件头 localCID = 0 且录制时间为统一默认值）。</summary>
    Sanitized,

    /// <summary>排错输出（已脱敏特征 + 文件名以 _debug.dat 结尾），可能仍含真实信息。</summary>
    DebugOutput,

    /// <summary>文件名像脱敏输出（sanitized_ 前缀），但文件头显示是原件。</summary>
    MisleadingName,

    /// <summary>文件头不是 FFXIVREPLAY。</summary>
    NotReplay,
}

public sealed record ReplayFileEntry(
    string FullPath,
    string NormalizedPath,
    string Name,
    string FolderLabel,
    long Size,
    DateTime Modified,
    ReplayFileKind Kind,
    bool Busy,
    bool HasSidecarJson,
    ushort ContentId = 0,
    DateTime ModifiedUtc = default)
{
    /// <summary>界面显示用文件名：遮蔽录像槽文件名中的 16 位 CID（FFXIV_&lt;CID&gt;_00N.dat）。</summary>
    public string DisplayName { get; } = ReplayLibrary.MaskPath(Name);

    /// <summary>扫描时看到的文件身份（大小 + 修改时间），用于发现勾选后被新录像覆盖的情况。</summary>
    public ReplayFileStamp Stamp => new(this.Size, this.ModifiedUtc == default ? this.Modified.ToUniversalTime() : this.ModifiedUtc);

    /// <summary>可进入脱敏队列：原始录像（含文件名误导的原件）且未被占用。</summary>
    public bool IsProcessable => !this.Busy && this.Kind is ReplayFileKind.Original or ReplayFileKind.MisleadingName;
}

public sealed record ReplayScanResult(ReplayFileEntry[] Files, string[] Roots, string[] Warnings);

/// <summary>文件身份：大小 + 最后写入时间（UTC）。录像槽被新录像覆盖时两者至少有一个会变。</summary>
public readonly record struct ReplayFileStamp(long Size, DateTime ModifiedUtc);

public sealed record ReplaySnapshot(
    string Path, byte[] Bytes, string Sha256Hex, string Hash8, bool HasSidecarJson, ReplayFileStamp Stamp = default);

/// <summary>
/// 录像目录发现、路径打码、不可变快照读取与原子独占写出。
/// 支持国服（游戏目录\game\My Games\...\replay）与国际服（Documents\My Games\...\replay）。
/// </summary>
public static partial class ReplayLibrary
{
    public const string AllFolders = "全部目录";
    public const string FolderRoot = "replay/";
    public const string FolderAutoRenamed = "replay/autorenamed/";
    public const string FolderManual = "手动添加";

    [GeneratedRegex(@"FFXIV_(CHR)?[0-9A-Fa-f]{16}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CharacterIdRegex();

    /// <summary>完整遮蔽路径或文件名中的 16 位 CID：角色目录 FFXIV_CHR&lt;CID&gt; 与录像槽文件 FFXIV_&lt;CID&gt;_00N.dat，不留任何尾号。</summary>
    public static string MaskPath(string path) =>
        string.IsNullOrEmpty(path)
            ? string.Empty
            : CharacterIdRegex().Replace(path, m => m.Groups[1].Success ? "FFXIV_CHR****************" : "FFXIV_****************");

    public static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return path.Trim();
        }
    }

    public const string OutputPrefix = "sanitized_";
    private const string DebugSuffix = "_debug.dat";
    private const int MaxDutyLabelLength = 48;

    /// <summary>仅按文件名推测种类（不可作为安全判断依据，列表与批量一律以文件头为准）。</summary>
    public static ReplayFileKind ClassifyFileName(string fileName)
    {
        if (!fileName.StartsWith(OutputPrefix, StringComparison.OrdinalIgnoreCase))
            return ReplayFileKind.Original;
        return fileName.EndsWith(DebugSuffix, StringComparison.OrdinalIgnoreCase)
            ? ReplayFileKind.DebugOutput
            : ReplayFileKind.Sanitized;
    }

    /// <summary>
    /// 按文件头判定种类：magic 不符为非录像；localCID = 0 且录制时间等于排错专用值时为排错输出；
    /// localCID = 0 且录制时间等于统一默认值时为本工具输出（文件名以 _debug.dat 结尾时仍按排错输出处理，
    /// 兼容旧版写出的排错文件）；其余为原件，带 sanitized_ 前缀时标为文件名误导。
    /// 注意 ARR 自动录制会把原件的 localCID 写成 0，因此不能只看 localCID。
    /// 这只是文件头推断，不等于逐字节复核过隐私字段。
    /// </summary>
    public static ReplayFileKind Classify(string fileName, ReadOnlySpan<byte> head)
    {
        if (head.Length < ReplayFormat.HeaderSize || !head[..ReplayFormat.Magic.Length].SequenceEqual(ReplayFormat.Magic))
            return ReplayFileKind.NotReplay;

        var localCid = BinaryPrimitives.ReadUInt64LittleEndian(head[ReplayFormat.HdrLocalCid..]);
        var timestamp = BinaryPrimitives.ReadUInt32LittleEndian(head[ReplayFormat.HdrTimestamp..]);
        if (localCid == 0 && timestamp == ReplaySanitizerEngine.DebugTimestamp)
            return ReplayFileKind.DebugOutput;

        if (localCid != 0 || timestamp != ReplaySanitizerEngine.DefaultTimestamp)
        {
            return fileName.StartsWith(OutputPrefix, StringComparison.OrdinalIgnoreCase)
                ? ReplayFileKind.MisleadingName
                : ReplayFileKind.Original;
        }

        return fileName.EndsWith(DebugSuffix, StringComparison.OrdinalIgnoreCase)
            ? ReplayFileKind.DebugOutput
            : ReplayFileKind.Sanitized;
    }

    /// <summary>文件头中的 ContentFinderCondition 行号；不是录像时返回 0。</summary>
    public static ushort ReadContentId(ReadOnlySpan<byte> head) =>
        head.Length >= ReplayFormat.HeaderSize && head[..ReplayFormat.Magic.Length].SequenceEqual(ReplayFormat.Magic)
            ? BinaryPrimitives.ReadUInt16LittleEndian(head[0x20..])
            : (ushort)0;

    /// <summary>只读取文件头（0x68 字节），允许与正在写入的进程共享；失败返回 null。</summary>
    public static byte[]? TryReadHead(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[ReplayFormat.HeaderSize];
            var read = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return read == head.Length ? head : head[..read];
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 按优先级定位录像根目录：
    /// 1. 用户手动指定的目录；
    /// 2. 当前运行客户端的 Framework.Instance()->UserPathString 下的 replay（自动适配国服与国际服）；
    /// 3. 回退搜索“文档\My Games\FINAL FANTASY XIV - A Realm Reborn\replay”及角色子目录。
    /// </summary>
    public static List<string> FindReplayRoots(string? overrideRoot, string? gameUserPath = null)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddDir(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;
            var norm = NormalizePath(candidate);
            if (Directory.Exists(norm) && seen.Add(norm))
                roots.Add(norm);
        }

        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            var dir = overrideRoot.Trim().Trim('"');
            var replaySub = Path.Combine(dir, "replay");
            TryAddDir(Directory.Exists(replaySub) ? replaySub : dir);
            return roots;
        }

        if (!string.IsNullOrWhiteSpace(gameUserPath))
        {
            var userDir = gameUserPath.Trim();
            TryAddDir(Path.Combine(userDir, "replay"));
            foreach (var chr in SafeDirs(userDir, "FFXIV_CHR*"))
                TryAddDir(Path.Combine(chr, "replay"));
        }

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(docs))
        {
            var docGame = Path.Combine(docs, "My Games", "FINAL FANTASY XIV - A Realm Reborn");
            TryAddDir(Path.Combine(docGame, "replay"));
            foreach (var chr in SafeDirs(docGame, "FFXIV_CHR*"))
                TryAddDir(Path.Combine(chr, "replay"));
        }

        return roots;
    }

    public static ReplayScanResult Scan(IEnumerable<string> roots)
    {
        var rootList = roots.ToList();
        var files = new List<ReplayFileEntry>();
        var warnings = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in rootList)
        {
            foreach (var (dir, label) in new[] { (root, FolderRoot), (Path.Combine(root, "autorenamed"), FolderAutoRenamed) })
            {
                if (!Directory.Exists(dir))
                    continue;
                string[] paths;
                try
                {
                    paths = Directory.GetFiles(dir, "*.dat");
                }
                catch (UnauthorizedAccessException)
                {
                    warnings.Add($"目录无读取权限：{label}");
                    continue;
                }
                catch (IOException)
                {
                    warnings.Add($"目录读取失败：{label}");
                    continue;
                }

                foreach (var path in paths)
                {
                    var norm = NormalizePath(path);
                    if (!seen.Add(norm))
                        continue;
                    var entry = BuildEntry(norm, label);
                    if (entry != null)
                        files.Add(entry);
                }
            }
        }

        return new ReplayScanResult(files.OrderByDescending(f => f.Modified).ToArray(), rootList.ToArray(), warnings.ToArray());
    }

    public static ReplayFileEntry? FromManualPath(string rawPath)
    {
        var trimmed = rawPath.Trim().Trim('"');
        if (string.IsNullOrEmpty(trimmed) || !trimmed.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
            return null;
        var norm = NormalizePath(trimmed);
        return File.Exists(norm) ? BuildEntry(norm, FolderManual) : null;
    }

    private static ReplayFileEntry? BuildEntry(string norm, string label)
    {
        try
        {
            var info = new FileInfo(norm);
            if (!info.Exists)
                return null;
            var head = TryReadHead(norm);
            // 读不到文件头时保守按原件处理，绝不仅凭文件名标为已脱敏
            var kind = head == null ? ReplayFileKind.Original : Classify(info.Name, head);
            return new ReplayFileEntry(
                norm,
                norm,
                info.Name,
                label,
                info.Length,
                info.LastWriteTime,
                kind,
                IsBusy(norm),
                File.Exists(norm + ".json"),
                head == null ? (ushort)0 : ReadContentId(head),
                info.LastWriteTimeUtc);
        }
        catch (Exception)
        {
            // 单文件消失或不可访问时跳过，不影响其余文件
            return null;
        }
    }

    /// <summary>读取文件当前的身份（大小 + 修改时间）；文件不存在或不可访问时返回 null。</summary>
    public static ReplayFileStamp? TryGetStamp(string path)
    {
        try
        {
            var info = new FileInfo(NormalizePath(path));
            return info.Exists ? new ReplayFileStamp(info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static ReplaySnapshot ReadSnapshot(string path)
    {
        try
        {
            var norm = NormalizePath(path);
            byte[] bytes;
            DateTime modified;
            using (var fs = new FileStream(norm, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (fs.Length > 512L * 1024 * 1024)
                    throw new ReplayException(ReplayErrorKind.NotReplay, "文件过大（超过 512 MB），不像 8 人本录像");
                modified = File.GetLastWriteTimeUtc(norm);
                bytes = new byte[fs.Length];
                fs.ReadExactly(bytes);
            }

            if (File.GetLastWriteTimeUtc(norm) != modified)
                throw new ReplayException(ReplayErrorKind.Io, "读取期间录像文件被改动（可能正在写入），请稍后重试");
            var shaHex = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return new ReplaySnapshot(norm, bytes, shaHex, shaHex[..8], File.Exists(norm + ".json"),
                new ReplayFileStamp(bytes.Length, modified));
        }
        catch (ReplayException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            throw new ReplayException(ReplayErrorKind.Io, "找不到指定的录像文件");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ReplayException(ReplayErrorKind.Io, "没有读取该录像文件的权限");
        }
        catch (IOException)
        {
            throw new ReplayException(ReplayErrorKind.Io, "无法读取录像文件（可能正在被游戏写入或占用）");
        }
    }

    /// <summary>
    /// 输出文件名：sanitized_&lt;副本名&gt;_&lt;档位&gt;_&lt;原件 SHA-256 前 8 位&gt;[_debug].dat。
    /// 副本 ID 本就在文件头里，写进文件名不新增泄露；不写录制时间、原文件名与职业配置。
    /// </summary>
    public static string OutputName(string hash8, string preset, bool debug, string? dutyLabel = null)
    {
        var duty = SanitizeFileLabel(dutyLabel);
        var dutyPart = duty.Length > 0 ? duty + "_" : string.Empty;
        return $"{OutputPrefix}{dutyPart}{preset}_{hash8}{(debug ? "_debug" : string.Empty)}.dat";
    }

    /// <summary>0.2.0.0 及更早版本的输出文件名，仅用于判断“已存在同名输出”。</summary>
    public static string LegacyOutputName(string hash8, string preset, bool debug) =>
        $"{OutputPrefix}{hash8}_{preset}{(debug ? "_debug" : string.Empty)}.dat";

    /// <summary>文件名里的副本段：优先副本名，查不到时用 cfc&lt;ID&gt;，ID 为 0 时为空。</summary>
    public static string DutyLabel(ushort contentId, string? dutyName)
    {
        var clean = SanitizeFileLabel(dutyName);
        if (clean.Length > 0)
            return clean;
        return contentId == 0 ? string.Empty : $"cfc{contentId.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>把任意文本收敛成安全的文件名片段：去掉非法与控制字符、合并空白、去首尾点与空格，按字素截断。</summary>
    public static string SanitizeFileLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(raw.Length);
        var lastSpace = false;
        foreach (var ch in raw)
        {
            var c = char.IsWhiteSpace(ch) ? ' ' : char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0 ? '_' : ch;
            if (c == ' ')
            {
                if (!lastSpace)
                    sb.Append(' ');
                lastSpace = true;
                continue;
            }

            lastSpace = false;
            sb.Append(c);
        }

        var text = sb.ToString().Trim(' ', '.', '_');
        var info = new StringInfo(text);
        if (info.LengthInTextElements > MaxDutyLabelLength)
            text = info.SubstringByTextElements(0, MaxDutyLabelLength).TrimEnd(' ', '.', '_');
        return text;
    }

    /// <summary>目标文件夹里是否已有这一档的输出（同时检查旧版命名）。</summary>
    public static bool OutputExists(string folder, string hash8, string preset, bool debug, string? dutyLabel)
    {
        try
        {
            return File.Exists(Path.Combine(folder, OutputName(hash8, preset, debug, dutyLabel)))
                   || File.Exists(Path.Combine(folder, LegacyOutputName(hash8, preset, debug)));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 事务性独占写出：同目录临时文件写满并刷盘，再原子提交到目标路径，绝不覆盖已有文件，异常自动清理临时文件。
    /// </summary>
    public static void WriteExclusiveAtomic(string dstPath, byte[] content)
    {
        var normDst = NormalizePath(dstPath);
        var dir = Path.GetDirectoryName(normDst);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            throw new ReplayException(ReplayErrorKind.Io, "输出目录不存在");
        if (File.Exists(normDst))
            throw new ReplayException(ReplayErrorKind.Exists, "目标输出文件已存在，已拒绝覆盖");

        var tmpPath = Path.Combine(dir, $".rsan_tmp_{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(content, 0, content.Length);
                fs.Flush(flushToDisk: true);
            }

            CommitExclusive(tmpPath, normDst);
            tmpPath = null!;
        }
        catch (ReplayException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw new ReplayException(ReplayErrorKind.Io, "输出目录无写入权限");
        }
        catch (IOException)
        {
            throw new ReplayException(ReplayErrorKind.Io, "写入输出文件失败（请检查磁盘空间与目录权限）");
        }
        finally
        {
            if (tmpPath != null)
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch (Exception)
                {
                    // best effort cleanup
                }
            }
        }
    }

    private static void CommitExclusive(string tmpPath, string dstPath)
    {
        if (OperatingSystem.IsWindows())
        {
            if (CreateHardLinkW(dstPath, tmpPath, IntPtr.Zero))
            {
                try { File.Delete(tmpPath); } catch (Exception) { }
                return;
            }

            var err = Marshal.GetLastWin32Error();
            if (err is 80 or 183) // ERROR_FILE_EXISTS / ERROR_ALREADY_EXISTS
                throw new ReplayException(ReplayErrorKind.Exists, "目标输出文件已存在，已拒绝覆盖");
        }

        if (File.Exists(dstPath))
            throw new ReplayException(ReplayErrorKind.Exists, "目标输出文件已存在，已拒绝覆盖");
        File.Move(tmpPath, dstPath, overwrite: false);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    internal static bool IsBusy(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static IEnumerable<string> SafeDirs(string dir, string pattern)
    {
        if (!Directory.Exists(dir))
            return Array.Empty<string>();
        try { return Directory.GetDirectories(dir, pattern); }
        catch (Exception) { return Array.Empty<string>(); }
    }
}
