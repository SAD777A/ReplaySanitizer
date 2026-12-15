using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ReplaySanitizer.Core;

public enum ReplayFileKind
{
    Original,
    Sanitized,
    DebugOutput,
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
    bool HasSidecarJson);

public sealed record ReplayScanResult(ReplayFileEntry[] Files, string[] Roots, string[] Warnings);

public sealed record ReplaySnapshot(string Path, byte[] Bytes, string Sha256Hex, string Hash8, bool HasSidecarJson);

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

    [GeneratedRegex(@"FFXIV_CHR[0-9A-Fa-f]{16}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CharacterFolderRegex();

    /// <summary>完整遮蔽路径中的 FFXIV_CHR&lt;16位CID&gt;，不留任何尾号。</summary>
    public static string MaskPath(string path) =>
        string.IsNullOrEmpty(path) ? string.Empty : CharacterFolderRegex().Replace(path, "FFXIV_CHR****************");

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

    public static ReplayFileKind ClassifyFileName(string fileName)
    {
        if (!fileName.StartsWith("sanitized_", StringComparison.OrdinalIgnoreCase))
            return ReplayFileKind.Original;
        return fileName.EndsWith("_debug.dat", StringComparison.OrdinalIgnoreCase)
            ? ReplayFileKind.DebugOutput
            : ReplayFileKind.Sanitized;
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
                    try
                    {
                        var info = new FileInfo(norm);
                        if (!info.Exists)
                            continue;
                        files.Add(new ReplayFileEntry(
                            norm,
                            norm,
                            info.Name,
                            label,
                            info.Length,
                            info.LastWriteTime,
                            ClassifyFileName(info.Name),
                            IsBusy(norm),
                            File.Exists(norm + ".json")));
                    }
                    catch (Exception)
                    {
                        // 单文件消失或不可访问时跳过，不影响其余文件
                    }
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
        if (!File.Exists(norm))
            return null;
        try
        {
            var info = new FileInfo(norm);
            return new ReplayFileEntry(
                norm,
                norm,
                info.Name,
                FolderManual,
                info.Length,
                info.LastWriteTime,
                ClassifyFileName(info.Name),
                IsBusy(norm),
                File.Exists(norm + ".json"));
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
            using (var fs = new FileStream(norm, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (fs.Length > 512L * 1024 * 1024)
                    throw new ReplayException(ReplayErrorKind.NotReplay, "文件过大（超过 512 MB），不像 8 人本录像");
                bytes = new byte[fs.Length];
                fs.ReadExactly(bytes);
            }

            var shaHex = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return new ReplaySnapshot(norm, bytes, shaHex, shaHex[..8], File.Exists(norm + ".json"));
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

    public static string OutputName(string hash8, string preset, bool debug) =>
        $"sanitized_{hash8}_{preset}{(debug ? "_debug" : string.Empty)}.dat";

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

    private static bool IsBusy(string path)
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
