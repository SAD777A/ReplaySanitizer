using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ReplaySanitizer.Core;

namespace ReplaySanitizer.Ui;

/// <summary>
/// 批量脱敏：左栏勾选入队，右栏选档位与输出位置，确认框列出全部已选文件（含被筛选隐藏的）后才开始。
/// 开始时冻结路径、档位与输出目录，后台串行逐份调用 <see cref="ReplayBatch.ProcessOne"/>；
/// 一份失败不影响其余，取消时保留已完成，可只重试失败项或继续未处理项。
/// </summary>
public sealed partial class MainWindow
{
    private const string BatchConfirmPopupId = "确认批量脱敏###rsanBatchConfirm";

    private static readonly (string Tag, string Name, string Desc)[] BatchPresets =
    [
        (SanitizePresetHelper.Share, "推荐分享", "换成职业校服，保留种族和体型"),
        (SanitizePresetHelper.Anon, "极致匿名", "换成职业校服，统一成中原族男性的脸和体型"),
    ];

    private sealed record BatchSource(string Path, string Name, ReplayFileStamp Stamp);

    private sealed class BatchRun
    {
        public BatchRun(BatchSource[] items, string preset, string? outputFolder, CancellationTokenSource cts, float started)
        {
            this.Items = items;
            this.Results = new BatchItemResult?[items.Length];
            this.Preset = preset;
            this.OutputFolder = outputFolder;
            this.Cts = cts;
            this.Started = started;
        }

        public BatchSource[] Items { get; }

        public BatchItemResult?[] Results { get; }

        public string Preset { get; }

        public string? OutputFolder { get; }

        public CancellationTokenSource Cts { get; }

        public float Started { get; }

        public Task? Task { get; set; }

        public int Current = -1;

        public bool Collected { get; set; }

        public BatchItemResult? ResultAt(int i) => Volatile.Read(ref this.Results[i]);

        public int Count(BatchItemStatus status)
        {
            var n = 0;
            for (var i = 0; i < this.Results.Length; i++)
            {
                if (this.ResultAt(i)?.Status == status)
                    n++;
            }

            return n;
        }

        public int Finished
        {
            get
            {
                var n = 0;
                for (var i = 0; i < this.Results.Length; i++)
                {
                    if (this.ResultAt(i) != null)
                        n++;
                }

                return n;
            }
        }
    }

    private bool batchPanel;
    private bool batchConfirmRequested;
    private BatchRun? batch;

    private bool IsBatchRunning => this.batch?.Task is { IsCompleted: false };

    private bool ShowBatchPanel => this.batchPanel && (this.checkedPaths.Count > 0 || this.batch != null);

    private string BatchPreset => ReplayBatch.IsSupportedPreset(this.Config.BatchPreset) ? this.Config.BatchPreset : SanitizePresetHelper.Share;

    // ------------------------------------------------------------------ 勾选集合

    private void OpenBatchPanel()
    {
        if (this.IsRunning)
            return;
        this.batchPanel = true;
    }

    private void CloseBatchPanel()
    {
        if (!this.IsBatchRunning)
            this.batchPanel = false;
    }

    private void SetChecked(ReplayFileEntry f, bool value)
    {
        if (this.IsBatchRunning)
            return;
        if (value && f.IsProcessable)
        {
            this.CheckEntry(f);
            this.OpenBatchPanel();
        }
        else
        {
            this.checkedPaths.Remove(f.NormalizedPath);
        }
    }

    /// <summary>加入勾选并记下此刻看到的文件身份；处理时身份不符（被新录像覆盖）就跳过。</summary>
    private void CheckEntry(ReplayFileEntry f)
    {
        this.checkedPaths.Add(f.NormalizedPath);
        this.checkedStamps[f.NormalizedPath] = f.Stamp;
    }

    /// <summary>刷新后去掉已消失或不再可处理（如已在录制中）的勾选。</summary>
    private void PruneCheckedPaths()
    {
        if (this.checkedPaths.Count == 0 || this.IsBatchRunning)
            return;
        var processable = new HashSet<string>(
            this.AllEntries().Where(e => e.IsProcessable).Select(e => e.NormalizedPath),
            StringComparer.OrdinalIgnoreCase);
        this.checkedPaths.RemoveWhere(p => !processable.Contains(p));
    }

    /// <summary>当前勾选对应的条目（去重，按修改时间从新到旧）。</summary>
    private List<ReplayFileEntry> CheckedEntries()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return this.AllEntries()
            .Where(e => this.checkedPaths.Contains(e.NormalizedPath) && seen.Add(e.NormalizedPath))
            .OrderByDescending(e => e.Modified)
            .ToList();
    }

    private void DrawSelectionBar(List<ReplayFileEntry> visible)
    {
        var visibleProcessable = visible.Where(f => f.IsProcessable).ToList();
        var visibleSet = new HashSet<string>(visible.Select(v => v.NormalizedPath), StringComparer.OrdinalIgnoreCase);
        var hidden = this.checkedPaths.Count(p => !visibleSet.Contains(p));

        ImGui.AlignTextToFramePadding();
        if (this.checkedPaths.Count == 0)
            ImGui.TextColored(Theme.TextMuted, "勾选录像可批量脱敏");
        else if (hidden > 0)
            ImGui.TextColored(Theme.Warn, $"已选 {this.checkedPaths.Count} 份（{hidden} 份被筛选隐藏）");
        else
            ImGui.TextColored(Theme.Text, $"已选 {this.checkedPaths.Count} 份");

        using (ImRaii.Disabled(this.IsBatchRunning))
        {
            ImGui.SameLine();
            using (ImRaii.Disabled(visibleProcessable.Count == 0))
            {
                if (ImGui.SmallButton("全选当前筛选"))
                {
                    foreach (var f in visibleProcessable)
                        this.CheckEntry(f);
                    this.OpenBatchPanel();
                }
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("勾选当前筛选下全部可处理的原始录像（包括没滚动到的行）。");

            ImGui.SameLine();
            using (ImRaii.Disabled(this.checkedPaths.Count == 0))
            {
                if (ImGui.SmallButton("清空"))
                    this.checkedPaths.Clear();
            }
        }

        if (!this.ShowBatchPanel && (this.checkedPaths.Count > 0 || this.batch != null))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("批量面板 ›"))
                this.OpenBatchPanel();
        }
    }

    // ------------------------------------------------------------------ 右栏：批量面板

    private void DrawBatchPanel()
    {
        if (this.batch != null)
            this.DrawBatchProgress(this.batch);
        else
            this.DrawBatchSetup();
    }

    private void DrawBatchSetup()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var entries = this.CheckedEntries();
        Section($"批量脱敏 · 已选 {entries.Count} 份");
        ImGui.TextColored(Theme.TextDim, "逐份独立识别、脱敏、回扫后原子写出；一份失败不影响其余。点左侧文件名可回到单份预览。");

        ImGui.Spacing();
        Section("脱敏程度");
        var width = MathF.Max(80 * scale, (ImGui.GetContentRegionAvail().X - (8 * scale)) / 2f);
        for (var i = 0; i < BatchPresets.Length; i++)
        {
            var (tag, name, desc) = BatchPresets[i];
            if (i > 0)
                ImGui.SameLine();
            var active = this.BatchPreset == tag;
            using (ImRaii.PushColor(ImGuiCol.Button, active ? Theme.Selected : Theme.CardBg)
                       .Push(ImGuiCol.ButtonHovered, active ? Theme.Selected : Theme.HeaderHovered)
                       .Push(ImGuiCol.Text, active ? Theme.Accent : Theme.Text))
            {
                if (ImGui.Button(name + "##batchPreset_" + tag, new Vector2(width, ImGui.GetFrameHeight() * 1.4f)) && !active)
                {
                    this.Config.BatchPreset = tag;
                    this.plugin.SaveConfig();
                }
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(desc);
        }

        ImGui.TextColored(Theme.TextDim, BatchPresets.First(p => p.Tag == this.BatchPreset).Desc);
        ImGui.TextColored(Theme.TextMuted, "批量不提供「仅脱身份」和排错开关；需要时请单份处理。");

        ImGui.Spacing();
        Section("输出位置");
        this.DrawOutputTarget();
        ImGui.TextColored(Theme.TextMuted, "已有同名输出的会跳过，不覆盖；不会复制 .dat.json。");

        ImGui.Spacing();
        Section("已选录像");
        var visible = this.BuildVisibleFiles();
        var visibleSet = new HashSet<string>(visible.Select(v => v.NormalizedPath), StringComparer.OrdinalIgnoreCase);
        using (var list = ImRaii.Child("##batchList", new Vector2(0, MathF.Max(ImGui.GetContentRegionAvail().Y, 80 * scale)), true))
        {
            if (list)
            {
                string? remove = null;
                foreach (var e in entries)
                {
                    using (ImRaii.PushId(e.NormalizedPath))
                    {
                        if (ImGui.SmallButton("移除"))
                            remove = e.NormalizedPath;
                        ImGui.SameLine();
                        ImGui.TextUnformatted(e.DisplayName);
                        if (!visibleSet.Contains(e.NormalizedPath))
                        {
                            ImGui.SameLine();
                            ImGui.TextColored(Theme.Warn, "（被筛选隐藏）");
                        }

                        if (e.Kind == ReplayFileKind.MisleadingName)
                        {
                            ImGui.SameLine();
                            ImGui.TextColored(Theme.Bad, "疑似原件");
                        }
                    }
                }

                if (remove != null)
                    this.checkedPaths.Remove(remove);
            }
        }
    }

    private void DrawBatchProgress(BatchRun run)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var running = run.Task is { IsCompleted: false };
        var total = run.Items.Length;
        var finished = run.Finished;
        var presetName = BatchPresets.First(p => p.Tag == run.Preset).Name;

        Section(running ? $"批量脱敏中 · {presetName}" : $"批量完成 · {presetName}");
        ImGui.ProgressBar(total == 0 ? 1f : finished / (float)total, new Vector2(-1, 0), $"{finished} / {total}");

        var current = Volatile.Read(ref run.Current);
        if (running && current >= 0 && current < total)
            ImGui.TextColored(Theme.Accent, $"正在处理：{run.Items[current].Name}");

        var done = run.Count(BatchItemStatus.Done);
        var skipped = run.Count(BatchItemStatus.Skipped);
        var failed = run.Count(BatchItemStatus.Failed);
        var cancelled = run.Count(BatchItemStatus.Cancelled);
        ImGui.TextColored(Theme.Ok, $"已写出 {done}");
        ImGui.SameLine();
        ImGui.TextColored(Theme.TextDim, $"跳过 {skipped}");
        ImGui.SameLine();
        ImGui.TextColored(failed > 0 ? Theme.Bad : Theme.TextDim, $"失败 {failed}");
        if (cancelled > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(Theme.Warn, $"未处理 {cancelled}");
        }

        if (!running && done > 0)
            Note(Theme.Info, Theme.InfoBg, "分享时只发 sanitized_*.dat，不要连同原录像旁的 .dat.json 一起发送。");

        using var table = ImRaii.Table("##batchResults", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV, new Vector2(0, MathF.Max(ImGui.GetContentRegionAvail().Y, 80 * scale)));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("原录像", ImGuiTableColumnFlags.WidthStretch, 1.1f);
        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 60 * scale);
        ImGui.TableSetupColumn("输出文件 / 原因", ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableHeadersRow();

        for (var i = 0; i < total; i++)
        {
            var res = run.ResultAt(i);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(run.Items[i].Name);
            ImGui.TableNextColumn();
            if (res == null)
            {
                ImGui.TextColored(i == current ? Theme.Accent : Theme.TextMuted, i == current ? "处理中" : "等待");
                ImGui.TableNextColumn();
                continue;
            }

            var (color, label) = res.Status switch
            {
                BatchItemStatus.Done => (Theme.Ok, "已写出"),
                BatchItemStatus.Skipped => (Theme.TextDim, "跳过"),
                BatchItemStatus.Failed => (Theme.Bad, "失败"),
                _ => (Theme.Warn, "未处理"),
            };
            ImGui.TextColored(color, label);
            ImGui.TableNextColumn();
            if (res.Status == BatchItemStatus.Done)
                ImGui.TextUnformatted(res.OutputFileName ?? string.Empty);
            else
                ImGui.TextColored(color, res.OutputFileName == null ? res.Message : $"{res.Message}：{res.OutputFileName}");
        }
    }

    private void DrawBatchActionBar()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var run = this.batch;
        ImGui.AlignTextToFramePadding();

        if (run != null && run.Task is { IsCompleted: false })
        {
            var cancelling = run.Cts.IsCancellationRequested;
            ImGui.TextColored(Theme.Accent, cancelling ? "正在取消… 当前文件处理完后停止" : "批量脱敏中… 逐份读取 → 脱敏 → 回扫 → 原子写入");
            var w = ImGui.CalcTextSize("取消").X + (24 * scale);
            ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + (8 * scale), ImGui.GetWindowContentRegionMax().X - w));
            using (ImRaii.Disabled(cancelling))
            {
                if (ImGui.Button("取消"))
                    run.Cts.Cancel();
            }

            return;
        }

        if (run != null)
        {
            var failed = IndicesOf(run, BatchItemStatus.Failed);
            var pending = IndicesOf(run, BatchItemStatus.Cancelled);
            ImGui.TextColored(failed.Count > 0 ? Theme.Warn : Theme.Ok, failed.Count > 0 ? "已结束，部分文件失败（未写出）" : "已结束");

            var labels = new List<string>();
            if (failed.Count > 0)
                labels.Add($"重试失败（{failed.Count}）");
            if (pending.Count > 0)
                labels.Add($"继续未处理（{pending.Count}）");
            labels.Add("复制汇总");
            labels.Add("打开输出目录");
            labels.Add("完成");
            var width = labels.Sum(l => ImGui.CalcTextSize(l).X + (ImGui.GetStyle().FramePadding.X * 2)) + (ImGui.GetStyle().ItemSpacing.X * (labels.Count - 1));
            ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + (8 * scale), ImGui.GetWindowContentRegionMax().X - width));

            if (failed.Count > 0)
            {
                if (ImGui.Button($"重试失败（{failed.Count}）"))
                {
                    this.StartBatch(failed.Select(i => run.Items[i]).ToArray(), run.Preset, run.OutputFolder);
                    return;
                }

                ImGui.SameLine();
            }

            if (pending.Count > 0)
            {
                if (ImGui.Button($"继续未处理（{pending.Count}）"))
                {
                    this.StartBatch(pending.Select(i => run.Items[i]).ToArray(), run.Preset, run.OutputFolder);
                    return;
                }

                ImGui.SameLine();
            }

            if (ImGui.Button("复制汇总"))
                ImGui.SetClipboardText(BuildBatchSummary(run));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("只含序号、状态和脱敏后的文件名，不含原文件名与路径。");

            ImGui.SameLine();
            var firstOutput = Enumerable.Range(0, run.Items.Length)
                .Select(run.ResultAt)
                .FirstOrDefault(r => r?.OutputPath != null)?.OutputPath;
            using (ImRaii.Disabled(firstOutput == null))
            {
                if (ImGui.Button("打开输出目录") && firstOutput != null)
                    OpenInExplorerAsync(firstOutput);
            }

            ImGui.SameLine();
            if (ImGui.Button("完成"))
            {
                run.Cts.Dispose();
                this.batch = null;
                if (this.checkedPaths.Count == 0)
                    this.batchPanel = false;
            }

            return;
        }

        var count = this.checkedPaths.Count;
        var (ready, message) = this.BatchReadiness();
        ImGui.TextColored(ready ? Theme.Ok : Theme.Warn, message);
        var label = $"批量脱敏（{count} 份）";
        var bw = ImGui.CalcTextSize(label).X + ImGui.CalcTextSize("返回单份").X + (48 * scale);
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + (8 * scale), ImGui.GetWindowContentRegionMax().X - bw));
        if (ImGui.Button("返回单份"))
            this.batchPanel = false;
        ImGui.SameLine();
        using (ImRaii.Disabled(!ready))
        using (Theme.PushPrimaryButton())
        {
            if (ImGui.Button(label))
                this.batchConfirmRequested = true;
        }
    }

    private (bool Ready, string Message) BatchReadiness()
    {
        if (this.IsRunning)
            return (false, "单份任务进行中，稍后再开始批量");
        if (this.checkedPaths.Count == 0)
            return (false, "请先在左侧勾选录像");
        if (this.Config.OutputToFolder && string.IsNullOrWhiteSpace(this.Config.TargetFolder))
            return (false, "请先选择输出文件夹");
        var presetName = BatchPresets.First(p => p.Tag == this.BatchPreset).Name;
        var where = this.Config.OutputToFolder ? "输出到指定文件夹" : "输出到各自源文件夹";
        return (true, $"就绪 · {presetName} · {where}");
    }

    private void DrawBatchConfirmPopup()
    {
        if (this.batchConfirmRequested)
        {
            this.batchConfirmRequested = false;
            ImGui.OpenPopup(BatchConfirmPopupId);
        }

        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetNextWindowSize(new Vector2(560, 420) * scale, ImGuiCond.Appearing);
        using var popup = ImRaii.PopupModal(BatchConfirmPopupId);
        if (!popup)
            return;

        var entries = this.CheckedEntries();
        var visibleSet = new HashSet<string>(this.BuildVisibleFiles().Select(v => v.NormalizedPath), StringComparer.OrdinalIgnoreCase);
        var hidden = entries.Count(e => !visibleSet.Contains(e.NormalizedPath));
        var presetName = BatchPresets.First(p => p.Tag == this.BatchPreset).Name;

        ImGui.TextUnformatted($"将以「{presetName}」处理下面全部 {entries.Count} 份录像：");
        if (hidden > 0)
            ImGui.TextColored(Theme.Warn, $"其中 {hidden} 份当前被筛选隐藏，也会一并处理。");
        ImGui.TextColored(Theme.TextDim, this.Config.OutputToFolder ? "输出到指定文件夹。" : "输出到各自的源文件夹。");

        var listHeight = ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() - (8 * scale);
        using (var list = ImRaii.Child("##confirmList", new Vector2(0, MathF.Max(listHeight, 60 * scale)), true))
        {
            if (list)
            {
                foreach (var e in entries)
                {
                    ImGui.TextUnformatted(e.DisplayName);
                    if (!visibleSet.Contains(e.NormalizedPath))
                    {
                        ImGui.SameLine();
                        ImGui.TextColored(Theme.Warn, "（被筛选隐藏）");
                    }
                }
            }
        }

        var (ready, _) = this.BatchReadiness();
        using (ImRaii.Disabled(!ready || entries.Count == 0))
        using (Theme.PushPrimaryButton())
        {
            if (ImGui.Button("确认开始"))
            {
                var items = entries.Select(e => new BatchSource(
                    e.FullPath, e.DisplayName, this.checkedStamps.GetValueOrDefault(e.NormalizedPath, e.Stamp))).ToArray();
                var folder = this.Config.OutputToFolder ? this.Config.TargetFolder.Trim() : null;
                this.StartBatch(items, this.BatchPreset, folder);
                ImGui.CloseCurrentPopup();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("取消##confirmCancel"))
            ImGui.CloseCurrentPopup();
    }

    // ------------------------------------------------------------------ 后台执行

    private void StartBatch(BatchSource[] items, string preset, string? outputFolder)
    {
        if (this.IsBatchRunning || this.IsRunning || items.Length == 0 || !ReplayBatch.IsSupportedPreset(preset))
            return;

        this.batch?.Cts.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetimeCts.Token);
        var run = new BatchRun(items, preset, outputFolder, cts, (float)ImGui.GetTime());
        var ct = cts.Token;
        var duties = this.plugin.DutyNames;

        run.Task = Task.Run(() =>
        {
            for (var i = 0; i < run.Items.Length; i++)
            {
                Volatile.Write(ref run.Current, i);
                var res = ReplayBatch.ProcessOne(run.Items[i].Path, run.Preset, run.OutputFolder, duties.Get, ct, run.Items[i].Stamp);
                Volatile.Write(ref run.Results[i], res);
            }

            Volatile.Write(ref run.Current, -1);
        });

        this.batch = run;
        this.batchPanel = true;
        this.result = null;
    }

    private void CollectBatch()
    {
        var run = this.batch;
        if (run?.Task is not { IsCompleted: true } || run.Collected)
            return;
        run.Collected = true;

        if (run.Task.IsFaulted)
        {
            for (var i = 0; i < run.Results.Length; i++)
            {
                if (run.ResultAt(i) == null)
                    Volatile.Write(ref run.Results[i], new BatchItemResult(BatchItemStatus.Failed, "internal", "批量任务异常中止，未写出"));
            }
        }

        // 写出或按规则跳过的不再保留勾选，失败与未处理的留着方便重试
        for (var i = 0; i < run.Items.Length; i++)
        {
            if (run.ResultAt(i)?.Status is BatchItemStatus.Done or BatchItemStatus.Skipped)
                this.checkedPaths.Remove(ReplayLibrary.NormalizePath(run.Items[i].Path));
        }

        if (run.Count(BatchItemStatus.Done) > 0)
            this.StartScan();
    }

    private void DisposeBatch()
    {
        var run = this.batch;
        if (run == null)
            return;
        try { run.Cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static List<int> IndicesOf(BatchRun run, BatchItemStatus status) =>
        Enumerable.Range(0, run.Items.Length).Where(i => run.ResultAt(i)?.Status == status).ToList();

    /// <summary>汇总只含序号、状态、安全原因和脱敏后的文件名。</summary>
    private static string BuildBatchSummary(BatchRun run)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"ReplaySanitizer 批量脱敏 · {run.Preset} · 写出 {run.Count(BatchItemStatus.Done)} / 跳过 {run.Count(BatchItemStatus.Skipped)} / 失败 {run.Count(BatchItemStatus.Failed)} / 未处理 {run.Count(BatchItemStatus.Cancelled)}");
        sb.AppendLine();
        for (var i = 0; i < run.Items.Length; i++)
        {
            var res = run.ResultAt(i);
            var status = res?.Status switch
            {
                BatchItemStatus.Done => "写出",
                BatchItemStatus.Skipped => "跳过",
                BatchItemStatus.Failed => "失败",
                BatchItemStatus.Cancelled => "未处理",
                _ => "等待",
            };
            sb.Append(CultureInfo.InvariantCulture, $"#{i + 1} {status}");
            if (res?.OutputFileName != null)
                sb.Append(' ').Append(res.OutputFileName);
            if (res != null && res.Status != BatchItemStatus.Done)
                sb.Append(CultureInfo.InvariantCulture, $" [{res.Code}] {res.Message}");
            sb.AppendLine();
        }

        return sb.ToString();
    }
}
