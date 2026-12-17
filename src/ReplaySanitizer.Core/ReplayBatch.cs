using System;
using System.IO;
using System.Threading;

namespace ReplaySanitizer.Core;

public enum BatchItemStatus
{
    /// <summary>已写出脱敏文件。</summary>
    Done,

    /// <summary>按规则跳过（已是脱敏输出、同名输出已存在、正在录制）。</summary>
    Skipped,

    /// <summary>识别、脱敏、回扫或写出失败，没有写出任何文件。</summary>
    Failed,

    /// <summary>取消时尚未处理或尚未写出。</summary>
    Cancelled,
}

/// <summary>
/// 单份批量结果。Code / Message 只含安全文案，不含原始姓名、ID 或路径；
/// OutputPath 只留在内存里供“打开所在目录”使用，界面与复制内容只用 OutputFileName。
/// </summary>
public sealed record BatchItemResult(
    BatchItemStatus Status,
    string Code,
    string Message,
    string? OutputFileName = null,
    string? OutputPath = null);

/// <summary>
/// 批量脱敏的单份管线：读不可变快照 → 独立识别与脱敏 → 回扫 → 独占原子写出。
/// 与单份脱敏共用同一套引擎，但不复用界面上的快照、输出探测、手动 opcode 或排错开关。
/// </summary>
public static class ReplayBatch
{
    /// <summary>批量只开放会替换外观的两档，不提供保留原幻化或保留真实身份的选项。</summary>
    public static bool IsSupportedPreset(string preset) =>
        preset is SanitizePresetHelper.Share or SanitizePresetHelper.Anon;

    public static SanitizeOptions OptionsFor(string preset)
    {
        if (!IsSupportedPreset(preset))
            throw new ReplayException(ReplayErrorKind.InvalidArgs, "批量脱敏只支持「推荐分享」和「极致匿名」");
        return new SanitizeOptions(JobLook: true, KeepRace: SanitizePresetHelper.KeepsRace(preset));
    }

    /// <param name="sourcePath">原录像路径。</param>
    /// <param name="preset">share / anon。</param>
    /// <param name="outputFolder">输出文件夹；null 表示写到原录像所在文件夹。</param>
    /// <param name="dutyNameOf">按 ContentFinderCondition 行号取副本名，可为 null。</param>
    /// <param name="ct">取消令牌：写出前最后检查一次，开始写出后不再中断。</param>
    /// <param name="expected">勾选时看到的文件身份；给定且与实际读到的不一致时跳过，不导出未经确认的新录像。</param>
    public static BatchItemResult ProcessOne(
        string sourcePath,
        string preset,
        string? outputFolder,
        Func<ushort, string?>? dutyNameOf,
        CancellationToken ct,
        ReplayFileStamp? expected = null)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var options = OptionsFor(preset);
            var fileName = Path.GetFileName(sourcePath);

            var head = ReplayLibrary.TryReadHead(sourcePath);
            if (head == null)
                return Fail("io", "无法读取这个文件");
            var skip = SkipByKind(ReplayLibrary.Classify(fileName, head));
            if (skip != null)
                return skip;
            if (ReplayLibrary.IsBusy(sourcePath))
                return new BatchItemResult(BatchItemStatus.Skipped, "busy", "录像正在写入或被占用，已跳过");

            var snapshot = ReplayLibrary.ReadSnapshot(sourcePath);
            ct.ThrowIfCancellationRequested();

            // 录像槽可能在勾选后被新录像覆盖：只处理用户勾选时看到的那一份
            if (expected is { } stamp && snapshot.Stamp != stamp)
                return new BatchItemResult(BatchItemStatus.Skipped, "changed", "文件在勾选后有变动（可能被新录像覆盖），已跳过，请刷新后重新确认");

            // 以快照字节为准再判一次，防止读取间隙文件被替换
            skip = SkipByKind(ReplayLibrary.Classify(fileName, snapshot.Bytes));
            if (skip != null)
                return skip;

            var header = ReplayFormat.ParseHeader(snapshot.Bytes);
            var folder = outputFolder ?? Path.GetDirectoryName(snapshot.Path);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return Fail("io", "输出文件夹不存在");

            var label = ReplayLibrary.DutyLabel(header.ContentId, dutyNameOf?.Invoke(header.ContentId));
            var outName = ReplayLibrary.OutputName(snapshot.Hash8, preset, debug: false, label);
            if (ReplayLibrary.OutputExists(folder, snapshot.Hash8, preset, debug: false, label))
                return new BatchItemResult(BatchItemStatus.Skipped, "exists", "目标文件夹已有同名输出，已跳过（不覆盖）", outName);

            var (output, _) = ReplaySanitizerEngine.Sanitize(snapshot.Bytes, options);

            // 写出前最后一次检查取消；开始写出后保证写完或整体失败
            ct.ThrowIfCancellationRequested();
            var dst = Path.Combine(folder, outName);
            ReplayLibrary.WriteExclusiveAtomic(dst, output);
            return new BatchItemResult(BatchItemStatus.Done, "ok", "已写出", outName, dst);
        }
        catch (OperationCanceledException)
        {
            return new BatchItemResult(BatchItemStatus.Cancelled, "cancelled", "已取消，未写出");
        }
        catch (ReplayException ex) when (ex.Kind == ReplayErrorKind.Exists)
        {
            return new BatchItemResult(BatchItemStatus.Skipped, "exists", "目标文件夹已有同名输出，已跳过（不覆盖）");
        }
        catch (ReplayException ex)
        {
            return Fail(ex.KindCode, ex.Message);
        }
        catch (Exception)
        {
            return Fail("internal", "处理过程中发生内部异常，未写出任何文件");
        }
    }

    private static BatchItemResult? SkipByKind(ReplayFileKind kind) => kind switch
    {
        ReplayFileKind.Sanitized => new BatchItemResult(BatchItemStatus.Skipped, "already_sanitized", "文件头显示这已是脱敏输出，已跳过"),
        ReplayFileKind.DebugOutput => new BatchItemResult(BatchItemStatus.Skipped, "debug_output", "这是排错输出（含真实信息），不参与批量"),
        ReplayFileKind.NotReplay => Fail("not_replay", "不是可读取的 ARR 录像"),
        _ => null,
    };

    private static BatchItemResult Fail(string code, string message) =>
        new(BatchItemStatus.Failed, code, message);
}
