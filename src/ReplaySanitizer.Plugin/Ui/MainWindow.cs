using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using ReplaySanitizer.Core;

namespace ReplaySanitizer.Ui;

/// <summary>
/// 主窗口：左栏选录像（点行预览、勾选入批量队列），右栏单份为 ② 隐私体检 → ③ 脱敏程度 → ④ 输出位置，
/// 勾选后切到批量面板（见 MainWindow.Batch.cs），底部状态操作栏放预检、开始脱敏或批量操作。
/// 纯 C# 托管引擎，全部文件 I/O、扫盘、体检、目标路径探测与脱敏均在后台线程执行，ImGui Draw 严格零 I/O。
/// </summary>
public sealed partial class MainWindow : Window, IDisposable
{
    private static readonly (string Tag, string Name, string Desc)[] Presets =
    [
        (SanitizePresetHelper.Share, "推荐分享", "换成职业校服，保留种族和体型，观感最接近原录像"),
        (SanitizePresetHelper.Anon, "极致匿名", "换成职业校服，统一成中原族男性的脸和体型"),
        (SanitizePresetHelper.IdOnly, "仅脱身份", "保留原外观和幻化，只清身份、服务器、称号、铭牌"),
    ];

    private sealed record InspectOutcome(
        string Path,
        OpcodeOverrides Opcodes,
        ReplaySnapshot? Snapshot,
        CheckupResult? Checkup,
        string? ErrorKind,
        string? ErrorMessage);

    private sealed record OutputProbeState(
        string Key,
        string? DestinationPath,
        bool DirectoryExists,
        bool OutputExists,
        string? Reason);

    private sealed record RunOutcome(
        bool Ok,
        bool DryRun,
        bool Debug,
        string Preset,
        string? DestinationPath,
        bool OutputExists,
        bool SourceHasSidecarJson,
        SanitizeReport? Report,
        ChecklistItem[]? Checklist,
        string? ErrorKind,
        string? ErrorMessage);

    private readonly Plugin plugin;
    private readonly FileDialogManager fileDialog = new();
    private readonly CancellationTokenSource lifetimeCts = new();
    private readonly List<ReplayFileEntry> manualFiles = [];

    private int styleVars;
    private bool disposed;

    // 左栏：目录扫描与文件列表（全部由后台任务更新）
    private ReplayFileEntry[] scannedFiles = [];
    private string[] scanRoots = [];
    private string[] scanWarnings = [];
    private Task<ReplayScanResult>? scanTask;
    private CancellationTokenSource? scanCts;
    private bool scanning;

    private string search = string.Empty;
    private string folderFilter = ReplayLibrary.AllFolders;
    private string manualPath = string.Empty;
    private string? manualError;
    private Task<ReplayFileEntry?[]>? manualAddTask;
    private bool manualAddAutoCheck;
    private ReplayFileEntry? selected;

    // 批量勾选集合：键为规范化路径（忽略大小写），切换筛选不清空
    private readonly HashSet<string> checkedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ReplayFileStamp> checkedStamps = new(StringComparer.OrdinalIgnoreCase);

    // 选中录像的单一不可变快照与体检结果
    private CancellationTokenSource? inspectCts;
    private Task<InspectOutcome>? inspectTask;
    private ReplaySnapshot? loadedSnapshot;
    private CheckupResult? checkup;
    private string? checkupErrorKind;
    private string? checkupError;
    private OpcodeOverrides? inspectedOpcodes;

    // 后台异步探测输出目录/输出文件存在状态
    private CancellationTokenSource? probeCts;
    private Task<OutputProbeState>? probeTask;
    private OutputProbeState? probeState;
    private string? requestedProbeKey;

    // 临时排错与高级设置（排错开关永不持久化）
    private bool keepWorld;
    private bool keepCid;
    private bool keepAccount;
    private bool keepBanner;
    private int world = ReplaySanitizerEngine.DefaultWorld;
    private string timestampText = ReplaySanitizerEngine.DefaultTimestamp.ToString(CultureInfo.InvariantCulture);
    private string spawnOp = string.Empty;
    private string partyOp = string.Empty;
    private string bannerOp = string.Empty;
    private string equipOp = string.Empty;

    // 脱敏 / 预检任务与结果页状态
    private CancellationTokenSource? runCts;
    private Task<RunOutcome>? runTask;
    private bool runIsDry;
    private float runStarted;
    private RunOutcome? result;

    public MainWindow(Plugin plugin)
        : base("ReplaySanitizer · ARR 录像隐私脱敏###ReplaySanitizerMain", ImGuiWindowFlags.NoScrollbar)
    {
        this.plugin = plugin;
        this.Size = new Vector2(1020, 690);
        this.SizeCondition = ImGuiCond.FirstUseEver;
        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(840, 580),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    private Configuration Config => this.plugin.Config;

    private string CurrentPreset => SanitizePresetHelper.Normalize(this.Config.Preset);

    private bool JobLook => SanitizePresetHelper.UsesJobLook(this.CurrentPreset);

    private bool KeepRace => SanitizePresetHelper.KeepsRace(this.CurrentPreset);

    private bool AnyDebug => this.keepWorld || this.keepCid || this.keepAccount || this.keepBanner;

    private bool IsRunning => this.runTask is { IsCompleted: false };

    public override void OnOpen()
    {
        this.ResetDebugFlags();
        this.StartScan();
        if (this.selected != null)
            this.StartInspect(this.selected);
    }

    public override void OnClose()
    {
        this.ResetDebugFlags();
        CancelAndDispose(ref this.scanCts);
        CancelAndDispose(ref this.inspectCts);
        CancelAndDispose(ref this.probeCts);
        this.scanning = false;
    }

    public override void PreDraw() => this.styleVars = Theme.PushWindowStyle();

    public override void PostDraw() => Theme.PopWindowStyle(this.styleVars);

    public override void Update()
    {
        this.CollectScan();
        this.CollectManualAdd();
        this.CollectInspect();
        this.CollectProbe();
        this.CollectRun();
        this.CollectBatch();
        this.EnsureOutputProbeUpToDate();
    }

    public void Dispose()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        CancelAndDispose(ref this.scanCts);
        CancelAndDispose(ref this.inspectCts);
        CancelAndDispose(ref this.probeCts);
        CancelAndDispose(ref this.runCts);
        this.DisposeBatch();
        this.lifetimeCts.Cancel();
        this.lifetimeCts.Dispose();
    }

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var avail = ImGui.GetContentRegionAvail();
        var leftWidth = MathF.Max(310 * scale, avail.X * 0.36f);

        using (var left = ImRaii.Child("##left", new Vector2(leftWidth, 0), true))
        {
            if (left)
                this.DrawLeft();
        }

        ImGui.SameLine(0, 8 * scale);
        ImGui.BeginGroup();
        var barHeight = ImGui.GetFrameHeight() + (16 * scale);
        using (var right = ImRaii.Child("##right", new Vector2(0, -(barHeight + (8 * scale))), true))
        {
            if (right)
            {
                if (this.ShowBatchPanel)
                    this.DrawBatchPanel();
                else if (this.result != null)
                    this.DrawResult();
                else
                    this.DrawSettings();
            }
        }

        using (var bar = ImRaii.Child("##bar", new Vector2(0, barHeight), true, ImGuiWindowFlags.NoScrollbar))
        {
            if (bar)
            {
                if (this.ShowBatchPanel)
                    this.DrawBatchActionBar();
                else
                    this.DrawActionBar();
            }
        }

        ImGui.EndGroup();
        this.DrawBatchConfirmPopup();
        this.fileDialog.Draw();
    }

    // ------------------------------------------------------------------ 后台任务调度

    private void StartScan()
    {
        CancelAndDispose(ref this.scanCts);
        this.scanCts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetimeCts.Token);
        var ct = this.scanCts.Token;
        var overrideRoot = this.Config.ReplayRootOverride;
        var gameUserPath = this.plugin.GamePaths.GameUserPath;
        this.scanning = true;

        this.scanTask = Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var roots = ReplayLibrary.FindReplayRoots(overrideRoot, gameUserPath);
            ct.ThrowIfCancellationRequested();
            return ReplayLibrary.Scan(roots);
        }, ct);
    }

    private void CollectScan()
    {
        if (this.scanTask is not { IsCompleted: true } task)
            return;
        this.scanTask = null;
        this.scanning = false;

        if (task.IsCanceled)
            return;
        if (task.IsFaulted)
        {
            this.scanWarnings = ["录像目录扫描失败，请检查目录权限或手动指定录像路径。"];
            return;
        }

        var res = task.Result;
        this.scannedFiles = res.Files;
        this.scanRoots = res.Roots;
        this.scanWarnings = res.Warnings;
        this.PruneCheckedPaths();

        if (this.selected != null)
        {
            var refreshed = this.scannedFiles.FirstOrDefault(f =>
                string.Equals(f.NormalizedPath, this.selected.NormalizedPath, StringComparison.OrdinalIgnoreCase));
            if (refreshed != null)
                this.selected = refreshed;
        }
    }

    private bool ManualAddPending => this.manualAddTask is { IsCompleted: false };

    /// <summary>后台解析一个或多个手动路径；一次只允许一个任务在跑，避免互相覆盖。</summary>
    private void StartManualAdd(IReadOnlyList<string> rawPaths, bool autoCheck)
    {
        if (this.ManualAddPending)
            return;
        var trimmed = rawPaths
            .Select(r => r.Trim().Trim('"'))
            .Where(r => r.Length > 0)
            .ToArray();
        if (trimmed.Length == 0)
            return;
        this.manualError = null;
        this.manualAddAutoCheck = autoCheck;
        this.manualAddTask = Task.Run(() => trimmed.Select(ReplayLibrary.FromManualPath).ToArray());
    }

    private void CollectManualAdd()
    {
        if (this.manualAddTask is not { IsCompleted: true } task)
            return;
        this.manualAddTask = null;
        if (task.IsCanceled || task.IsFaulted)
        {
            this.manualError = "无法读取所选 .dat 文件";
            return;
        }

        var results = task.Result;
        var added = new List<ReplayFileEntry>(results.Length);
        foreach (var entry in results)
        {
            if (entry == null)
                continue;
            this.manualFiles.RemoveAll(f =>
                string.Equals(f.NormalizedPath, entry.NormalizedPath, StringComparison.OrdinalIgnoreCase));
            this.manualFiles.Add(entry);
            added.Add(entry);
        }

        var invalid = results.Length - added.Count;
        this.manualError = invalid == 0
            ? null
            : results.Length == 1 ? "找不到有效的 .dat 文件" : $"{invalid} 个路径不是有效的 .dat 文件，已忽略";
        if (added.Count == 0)
            return;

        this.manualPath = string.Empty;
        if (added.Count == 1 && !this.manualAddAutoCheck)
        {
            this.Select(added[0]);
            return;
        }

        // 多选导入：可处理的直接勾选进批量队列
        if (this.IsBatchRunning)
            return;
        foreach (var e in added.Where(e => e.IsProcessable))
            this.CheckEntry(e);
        if (this.checkedPaths.Count > 0)
            this.OpenBatchPanel();
    }

    private void StartInspect(ReplayFileEntry file)
    {
        CancelAndDispose(ref this.inspectCts);
        this.loadedSnapshot = null;
        this.checkup = null;
        this.checkupErrorKind = null;
        this.checkupError = null;
        this.inspectedOpcodes = null;
        this.InvalidateProbe();

        if (file.Busy)
            return;

        if (!this.TryBuildOpcodeOverrides(out var ops))
        {
            this.checkupErrorKind = "invalid_args";
            this.checkupError = "手动指定的 opcode 格式不对，请使用 0x 开头的十六进制。";
            return;
        }

        this.inspectCts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetimeCts.Token);
        var ct = this.inspectCts.Token;
        var path = file.FullPath;

        this.inspectTask = Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var snapshot = ReplayLibrary.ReadSnapshot(path);
                ct.ThrowIfCancellationRequested();
                var res = ReplayCheckup.Analyze(snapshot.Bytes, ops);
                ct.ThrowIfCancellationRequested();
                return new InspectOutcome(path, ops, snapshot, res, null, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ReplayException ex)
            {
                return new InspectOutcome(path, ops, null, null, ex.KindCode, ex.Message);
            }
            catch (Exception)
            {
                return new InspectOutcome(path, ops, null, null, "internal", "体检过程发生内部异常。");
            }
        }, ct);
    }

    private void CollectInspect()
    {
        if (this.inspectTask is not { IsCompleted: true } task)
            return;
        this.inspectTask = null;

        if (task.IsCanceled)
            return;
        if (task.IsFaulted)
        {
            this.checkupErrorKind = "internal";
            this.checkupError = "体检任务异常中止。";
            return;
        }

        var outcome = task.Result;
        if (this.selected == null ||
            !string.Equals(outcome.Path, this.selected.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        this.loadedSnapshot = outcome.Snapshot;
        this.checkup = outcome.Checkup;
        this.checkupErrorKind = outcome.ErrorKind;
        this.checkupError = outcome.ErrorMessage;
        this.inspectedOpcodes = outcome.Opcodes;
        this.InvalidateProbe();
    }

    private void InvalidateProbe()
    {
        CancelAndDispose(ref this.probeCts);
        this.probeTask = null;
        this.probeState = null;
        this.requestedProbeKey = null;
    }

    private string? ComputeProbeKey()
    {
        if (this.selected == null || this.loadedSnapshot == null)
            return null;
        var folder = this.Config.OutputToFolder
            ? this.Config.TargetFolder.Trim()
            : Path.GetDirectoryName(this.selected.FullPath) ?? string.Empty;
        var contentId = this.checkup?.Header.ContentId ?? 0;
        return $"{this.loadedSnapshot.Hash8}|{contentId}|{this.CurrentPreset}|{this.AnyDebug}|{this.Config.OutputToFolder}|{folder}";
    }

    private void EnsureOutputProbeUpToDate()
    {
        var key = this.ComputeProbeKey();
        if (key == null)
        {
            if (this.probeState != null || this.probeTask != null)
                this.InvalidateProbe();
            return;
        }

        if (string.Equals(key, this.requestedProbeKey, StringComparison.Ordinal))
            return;

        this.requestedProbeKey = key;
        this.probeState = null;
        CancelAndDispose(ref this.probeCts);
        this.probeCts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetimeCts.Token);
        var ct = this.probeCts.Token;

        var hash8 = this.loadedSnapshot!.Hash8;
        var preset = this.CurrentPreset;
        var debug = this.AnyDebug;
        var contentId = this.checkup?.Header.ContentId ?? 0;
        var duties = this.plugin.DutyNames;
        var folder = this.Config.OutputToFolder
            ? this.Config.TargetFolder.Trim()
            : Path.GetDirectoryName(this.selected!.FullPath) ?? string.Empty;

        this.probeTask = Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folder))
                return new OutputProbeState(key, null, false, false, "请先选择输出文件夹");

            var dirExists = false;
            try
            {
                dirExists = Directory.Exists(folder);
            }
            catch (Exception)
            {
                dirExists = false;
            }

            if (!dirExists)
                return new OutputProbeState(key, null, false, false, "输出文件夹不存在");

            var label = ReplayLibrary.DutyLabel(contentId, duties.Get(contentId));
            var dst = Path.Combine(folder, ReplayLibrary.OutputName(hash8, preset, debug, label));
            var exists = ReplayLibrary.OutputExists(folder, hash8, preset, debug, label);
            return new OutputProbeState(key, dst, true, exists, null);
        }, ct);
    }

    private void CollectProbe()
    {
        if (this.probeTask is not { IsCompleted: true } task)
            return;
        this.probeTask = null;
        if (task.IsCanceled || task.IsFaulted)
            return;
        var state = task.Result;
        if (string.Equals(state.Key, this.requestedProbeKey, StringComparison.Ordinal))
            this.probeState = state;
    }

    private void StartRun(bool dryRun)
    {
        if (this.IsRunning || this.IsBatchRunning || this.selected == null || this.loadedSnapshot == null || this.probeState?.DestinationPath == null)
            return;
        if (!this.TryBuildOpcodeOverrides(out var ops) || !this.TryParseTimestamp(out var ts))
            return;

        var snapshot = this.loadedSnapshot;
        var dstPath = this.probeState.DestinationPath;
        var preset = this.CurrentPreset;
        var options = new SanitizeOptions(
            JobLook: this.JobLook,
            KeepRace: this.KeepRace,
            KeepWorld: this.keepWorld,
            KeepCid: this.keepCid,
            KeepAccount: this.keepAccount,
            KeepBanner: this.keepBanner,
            World: (ushort)Math.Clamp(this.world, 0, ushort.MaxValue),
            Timestamp: ts,
            Overrides: ops);

        this.result = null;
        this.runIsDry = dryRun;
        this.runStarted = (float)ImGui.GetTime();

        CancelAndDispose(ref this.runCts);
        this.runCts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetimeCts.Token);
        var ct = this.runCts.Token;

        this.runTask = Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // 载入后录像槽可能被新录像覆盖：不导出已经不是磁盘上那份的旧快照
                if (ReplayLibrary.TryGetStamp(snapshot.Path) != snapshot.Stamp)
                    throw new ReplayException(ReplayErrorKind.Io, "录像在载入后被改动（可能被新录像覆盖），已停止。请刷新列表后重新选择该文件。");
                var (outBytes, report) = ReplaySanitizerEngine.Sanitize(snapshot.Bytes, options);
                ct.ThrowIfCancellationRequested();

                var checklist = ReplayCheckup.BuildChecklist(report, options);
                var outputExists = false;
                if (dryRun)
                {
                    try { outputExists = File.Exists(dstPath); } catch (Exception) { outputExists = false; }
                }
                else
                {
                    ReplayLibrary.WriteExclusiveAtomic(dstPath, outBytes);
                }

                return new RunOutcome(
                    Ok: true,
                    DryRun: dryRun,
                    Debug: options.AnyDebugKeep,
                    Preset: preset,
                    DestinationPath: dstPath,
                    OutputExists: outputExists,
                    SourceHasSidecarJson: snapshot.HasSidecarJson,
                    Report: report,
                    Checklist: checklist,
                    ErrorKind: null,
                    ErrorMessage: null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ReplayException ex)
            {
                return new RunOutcome(
                    Ok: false,
                    DryRun: dryRun,
                    Debug: options.AnyDebugKeep,
                    Preset: preset,
                    DestinationPath: dstPath,
                    OutputExists: ex.Kind == ReplayErrorKind.Exists,
                    SourceHasSidecarJson: snapshot.HasSidecarJson,
                    Report: null,
                    Checklist: null,
                    ErrorKind: ex.KindCode,
                    ErrorMessage: ex.Message);
            }
            catch (Exception)
            {
                return new RunOutcome(
                    Ok: false,
                    DryRun: dryRun,
                    Debug: options.AnyDebugKeep,
                    Preset: preset,
                    DestinationPath: dstPath,
                    OutputExists: false,
                    SourceHasSidecarJson: snapshot.HasSidecarJson,
                    Report: null,
                    Checklist: null,
                    ErrorKind: "internal",
                    ErrorMessage: "脱敏过程发生内部异常，未写出任何文件。");
            }
        }, ct);
    }

    private void CollectRun()
    {
        if (this.runTask is not { IsCompleted: true } task)
            return;
        this.runTask = null;

        if (task.IsCanceled)
            return;
        if (task.IsFaulted)
        {
            this.result = new RunOutcome(
                Ok: false,
                DryRun: this.runIsDry,
                Debug: this.AnyDebug,
                Preset: this.CurrentPreset,
                DestinationPath: this.probeState?.DestinationPath,
                OutputExists: false,
                SourceHasSidecarJson: this.loadedSnapshot?.HasSidecarJson ?? false,
                Report: null,
                Checklist: null,
                ErrorKind: "internal",
                ErrorMessage: "脱敏任务异常中止，未写出任何文件。");
            return;
        }

        this.result = task.Result;
        this.InvalidateProbe();
        if (this.result.Ok && !this.result.DryRun)
            this.StartScan();
    }

    // ------------------------------------------------------------------ 左栏

    private static readonly string[] ListViews = ["原始录像", "已脱敏", "全部"];
    private static readonly string[] TimeFilters = ["全部时间", "今天", "近 7 天"];

    /// <summary>自动扫描与手动添加的全部条目（未去重）。</summary>
    private IEnumerable<ReplayFileEntry> AllEntries() => this.scannedFiles.Concat(this.manualFiles);

    private bool MatchesView(ReplayFileEntry f) => this.Config.ListView switch
    {
        0 => f.Kind is ReplayFileKind.Original or ReplayFileKind.MisleadingName,
        1 => f.Kind is ReplayFileKind.Sanitized or ReplayFileKind.DebugOutput,
        _ => true,
    };

    private bool MatchesTime(ReplayFileEntry f)
    {
        var today = DateTime.Today;
        return this.Config.TimeFilter switch
        {
            1 => f.Modified >= today,
            2 => f.Modified >= today.AddDays(-6),
            _ => true,
        };
    }

    /// <summary>先按视图、来源、时间、文件名筛选，再按规范化路径去重，避免自动扫描条目挡住「手动添加」筛选。</summary>
    private List<ReplayFileEntry> BuildVisibleFiles()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<ReplayFileEntry>(this.scannedFiles.Length + this.manualFiles.Count);
        foreach (var f in this.AllEntries())
        {
            if (!this.MatchesView(f) || !this.MatchesTime(f))
                continue;
            if (this.folderFilter != ReplayLibrary.AllFolders && f.FolderLabel != this.folderFilter)
                continue;
            if (this.search.Length > 0 && !f.DisplayName.Contains(this.search, StringComparison.OrdinalIgnoreCase))
                continue;
            if (seen.Add(f.NormalizedPath))
                list.Add(f);
        }

        list.Sort((a, b) => b.Modified.CompareTo(a.Modified));
        return list;
    }

    private void DrawListViewTabs(float scale)
    {
        var width = (ImGui.GetContentRegionAvail().X - (8 * scale)) / ListViews.Length;
        for (var i = 0; i < ListViews.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine(0, 4 * scale);
            var active = this.Config.ListView == i;
            using (ImRaii.PushColor(ImGuiCol.Button, active ? Theme.Selected : Theme.CardBg)
                       .Push(ImGuiCol.ButtonHovered, active ? Theme.Selected : Theme.HeaderHovered)
                       .Push(ImGuiCol.Text, active ? Theme.Accent : Theme.Text))
            {
                if (ImGui.Button(ListViews[i] + "##view" + i, new Vector2(width, 0)) && !active)
                {
                    this.Config.ListView = i;
                    this.plugin.SaveConfig();
                }
            }
        }
    }

    private void DrawLeft()
    {
        Section("① 选择录像");
        var scale = ImGuiHelpers.GlobalScale;
        var refreshLabel = this.scanning ? "扫描中…" : "刷新";

        ImGui.SetNextItemWidth(-(ImGui.CalcTextSize("扫描中…").X + (24 * scale)));
        using (var combo = ImRaii.Combo("##folder", this.folderFilter))
        {
            if (combo)
            {
                foreach (var f in new[]
                         {
                             ReplayLibrary.AllFolders,
                             ReplayLibrary.FolderRoot,
                             ReplayLibrary.FolderAutoRenamed,
                             ReplayLibrary.FolderManual,
                         })
                {
                    if (ImGui.Selectable(f, f == this.folderFilter))
                        this.folderFilter = f;
                }
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(this.scanning))
        {
            if (ImGui.SmallButton(refreshLabel))
                this.StartScan();
        }

        this.DrawListViewTabs(scale);

        var timeWidth = ImGui.CalcTextSize("全部时间").X + ImGui.GetFrameHeight() + (16 * scale);
        ImGui.SetNextItemWidth(-(timeWidth + (8 * scale)));
        ImGui.InputTextWithHint("##search", "搜索文件名", ref this.search, 128);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(timeWidth);
        using (var timeCombo = ImRaii.Combo("##time", TimeFilters[this.Config.TimeFilter]))
        {
            if (timeCombo)
            {
                for (var i = 0; i < TimeFilters.Length; i++)
                {
                    if (ImGui.Selectable(TimeFilters[i], i == this.Config.TimeFilter) && i != this.Config.TimeFilter)
                    {
                        this.Config.TimeFilter = i;
                        this.plugin.SaveConfig();
                    }
                }
            }
        }

        if (ImGui.TreeNode("录像根目录设置（国服/国际服自动探测）"))
        {
            var overrideDir = this.Config.ReplayRootOverride;
            ImGui.SetNextItemWidth(-(ImGui.CalcTextSize("浏览…").X + ImGui.CalcTextSize("自动").X + (44 * scale)));
            if (ImGui.InputTextWithHint("##rootOverride", "留空自动探测", ref overrideDir, 1024))
            {
                this.Config.ReplayRootOverride = overrideDir;
                this.plugin.SaveConfig();
                this.StartScan();
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("浏览…##rootBrowse"))
            {
                var startDir = string.IsNullOrWhiteSpace(this.Config.ReplayRootOverride)
                    ? this.scanRoots.FirstOrDefault()
                    : this.Config.ReplayRootOverride;
                this.fileDialog.OpenFolderDialog("选择录像根目录（replay 或上级目录）", (ok, path) =>
                {
                    if (!ok)
                        return;
                    this.Config.ReplayRootOverride = path;
                    this.plugin.SaveConfig();
                    this.StartScan();
                }, startDir);
            }

            ImGui.SameLine();
            using (ImRaii.Disabled(string.IsNullOrWhiteSpace(this.Config.ReplayRootOverride)))
            {
                if (ImGui.SmallButton("自动##rootReset"))
                {
                    this.Config.ReplayRootOverride = string.Empty;
                    this.plugin.SaveConfig();
                    this.StartScan();
                }
            }

            if (this.scanRoots.Length > 0)
            {
                ImGui.TextColored(Theme.TextMuted, $"当前已扫到 {this.scanRoots.Length} 个录像目录：");
                foreach (var r in this.scanRoots)
                    ImGui.TextWrapped(ReplayLibrary.MaskPath(r));
            }
            else
            {
                ImGui.TextColored(Theme.Warn, "当前未自动发现录像目录，可点「浏览…」指定。");
            }

            ImGui.TreePop();
        }

        if (this.scanWarnings.Length > 0)
        {
            foreach (var w in this.scanWarnings)
                ImGui.TextColored(Theme.Warn, w);
        }

        var visible = this.BuildVisibleFiles();
        var listHeight = ImGui.GetContentRegionAvail().Y - (ImGui.GetFrameHeightWithSpacing() * 3) - (165 * scale);
        using (var listChild = ImRaii.Child("##files", new Vector2(0, MathF.Max(listHeight, 110 * scale)), true))
        {
            if (listChild)
                this.DrawFileList(visible, scale);
        }

        this.DrawSelectionBar(visible);

        var addBtnWidth = ImGui.CalcTextSize("添加").X + ImGui.CalcTextSize("浏览…").X + (44 * scale);
        using (ImRaii.Disabled(this.ManualAddPending))
        {
            ImGui.SetNextItemWidth(-addBtnWidth);
            if (ImGui.InputTextWithHint("##manual", "粘贴 .dat 完整路径", ref this.manualPath, 1024, ImGuiInputTextFlags.EnterReturnsTrue))
                this.StartManualAdd([this.manualPath], autoCheck: false);
            ImGui.SameLine();
            if (ImGui.Button("添加"))
                this.StartManualAdd([this.manualPath], autoCheck: false);
            ImGui.SameLine();
            if (ImGui.Button("浏览…##manualBrowse"))
            {
                var startDir = this.scanRoots.FirstOrDefault();
                this.fileDialog.OpenFileDialog("选择 ARR 录像文件（可多选）", ".dat", (ok, paths) =>
                {
                    if (!ok || paths.Count == 0)
                        return;
                    this.StartManualAdd(paths, autoCheck: paths.Count > 1);
                }, 0, startDir);
            }
        }

        if (this.manualError != null)
            ImGui.TextColored(Theme.Bad, this.manualError);

        this.DrawFileInfo();
    }

    private void DrawFileList(List<ReplayFileEntry> visible, float scale)
    {
        if (visible.Count == 0)
        {
            var emptyText = this.scanning
                ? "正在扫描录像目录…"
                : this.scannedFiles.Length == 0 && this.manualFiles.Count == 0
                    ? "没有找到录像目录。可在上方展开目录设置，或在下方选择 .dat 文件。"
                    : "没有符合当前筛选条件的录像。";
            ImGui.TextColored(Theme.TextDim, emptyText);
            return;
        }

        var clipper = new ImGuiListClipper();
        clipper.Begin(visible.Count);
        try
        {
            while (clipper.Step())
            {
                for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                {
                    var f = visible[i];
                    var isSel = this.selected != null &&
                                string.Equals(this.selected.NormalizedPath, f.NormalizedPath, StringComparison.OrdinalIgnoreCase);

                    using (ImRaii.PushId(f.NormalizedPath))
                    {
                        // 只有可处理的原始录像能勾选进批量队列
                        var isChecked = this.checkedPaths.Contains(f.NormalizedPath);
                        using (ImRaii.Disabled(!f.IsProcessable || this.IsBatchRunning))
                        {
                            if (ImGui.Checkbox("##chk", ref isChecked))
                                this.SetChecked(f, isChecked);
                        }

                        ImGui.SameLine();
                        if (ImGui.Selectable(f.DisplayName, isSel))
                            this.Select(f);
                        if (ImGui.IsItemHovered())
                            this.DrawEntryTooltip(f);

                        var badgeWidth = 96 * scale;
                        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - badgeWidth));
                        DrawKindBadge(f);
                    }
                }
            }
        }
        finally
        {
            clipper.End();
        }
    }

    private static void DrawKindBadge(ReplayFileEntry f)
    {
        if (f.Busy)
            ImGui.TextColored(Theme.Warn, "录制中");
        else
        {
            switch (f.Kind)
            {
                case ReplayFileKind.DebugOutput:
                    ImGui.TextColored(Theme.Bad, "含真信息");
                    break;
                case ReplayFileKind.MisleadingName:
                    ImGui.TextColored(Theme.Bad, "疑似原件");
                    break;
                case ReplayFileKind.Sanitized:
                    ImGui.TextColored(Theme.Ok, "已脱敏");
                    break;
                case ReplayFileKind.NotReplay:
                    ImGui.TextColored(Theme.TextMuted, "非录像");
                    break;
                default:
                    ImGui.TextColored(Theme.TextMuted, f.Modified.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
                    break;
            }
        }
    }

    private void DrawEntryTooltip(ReplayFileEntry f)
    {
        var duty = f.ContentId == 0 ? null : this.plugin.DutyNames.Get(f.ContentId);
        using var tip = ImRaii.Tooltip();
        if (duty != null)
            ImGui.TextUnformatted(duty);
        ImGui.TextColored(Theme.TextDim, $"{f.Modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} · {FormatSize(f.Size)} · {f.FolderLabel}");
        var hint = f.Kind switch
        {
            ReplayFileKind.MisleadingName => "文件名像脱敏输出，但文件头显示这是原始录像，切勿直接分享。",
            ReplayFileKind.DebugOutput => "排错输出，可能仍含真实信息，不能加入批量。",
            ReplayFileKind.Sanitized => "文件头显示这是本工具的分享版输出（仅按文件头判断，未逐字节复核）。",
            ReplayFileKind.NotReplay => "文件头不是 ARR 录像。",
            _ => f.Busy ? "正在写入或被占用，录完再来。" : null,
        };
        if (hint != null)
            ImGui.TextColored(f.Kind is ReplayFileKind.MisleadingName or ReplayFileKind.DebugOutput ? Theme.Bad : Theme.TextDim, hint);
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{(bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)} MB"
            : $"{(bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture)} KB";

    private void Select(ReplayFileEntry file)
    {
        if (this.IsRunning || this.IsBatchRunning)
            return;
        this.CloseBatchPanel();
        this.selected = file;
        this.result = null;
        this.ResetDebugFlags();
        this.StartInspect(file);
    }

    private void ResetDebugFlags()
    {
        var hadAny = this.AnyDebug;
        this.keepWorld = false;
        this.keepCid = false;
        this.keepAccount = false;
        this.keepBanner = false;
        if (hadAny)
            this.InvalidateProbe();
    }

    private void DrawFileInfo()
    {
        ImGui.Spacing();
        ImGui.Separator();
        if (this.selected == null)
        {
            ImGui.TextColored(Theme.TextDim, "选一份录像开始。");
            return;
        }

        ImGui.TextColored(Theme.TextDim, "路径");
        ImGui.SameLine();
        ImGui.TextWrapped(ReplayLibrary.MaskPath(this.selected.FullPath));

        if (this.checkup != null)
        {
            var h = this.checkup.Header;
            ImGui.TextColored(Theme.TextDim, "Build");
            ImGui.SameLine();
            ImGui.TextUnformatted(h.Build.Build.ToString(CultureInfo.InvariantCulture));
            ImGui.SameLine();
            if (h.Build.Verified)
                ImGui.TextColored(Theme.Ok, $"{h.Build.Label} · 已验证布局");
            else
                ImGui.TextColored(Theme.Warn, "未验证 build · 结果以回扫为准");

            ImGui.TextColored(Theme.TextDim, "时长");
            ImGui.SameLine();
            ImGui.TextUnformatted(FormatDuration(h.TotalMs));
            ImGui.SameLine();
            ImGui.TextColored(Theme.TextDim, "副本");
            ImGui.SameLine();
            var duty = this.plugin.DutyNames.Get(h.ContentId);
            ImGui.TextUnformatted(duty == null
                ? h.ContentId.ToString(CultureInfo.InvariantCulture)
                : $"{duty}（{h.ContentId.ToString(CultureInfo.InvariantCulture)}）");

            ImGui.TextColored(Theme.TextDim, "职业");
            ImGui.SameLine();
            ImGui.TextWrapped(string.Join(" ", h.Jobs.Where(j => j != 0).Select(j => JobUiPalette.Name(j))));
        }
        else if (this.selected.Busy)
        {
            ImGui.TextColored(Theme.Warn, "这份录像正在被占用或录制中，录完再来。");
        }
    }

    private static string FormatDuration(uint totalMs)
    {
        var ts = TimeSpan.FromMilliseconds(totalMs);
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    // ------------------------------------------------------------------ 右栏：设置

    private bool OpcodesStale()
    {
        if (this.inspectedOpcodes == null)
            return false;
        if (!this.TryBuildOpcodeOverrides(out var current))
            return true;
        return current != this.inspectedOpcodes;
    }

    private void DrawSettings()
    {
        if (this.selected == null)
        {
            Section("② 隐私体检");
            ImGui.TextColored(Theme.TextDim, "在左边选一份录像，这里会显示它带了哪些个人信息。");
            return;
        }

        this.DrawCheckup();
        ImGui.Spacing();
        this.DrawPresets();
        ImGui.Spacing();
        this.DrawAdvanced();
        ImGui.Spacing();
        this.DrawOutput();
    }

    private void DrawCheckup()
    {
        Section("② 隐私体检");
        if (this.selected!.Busy)
        {
            ImGui.TextColored(Theme.Warn, "录像还在写入，暂时不能体检。");
            return;
        }

        if (this.inspectTask is { IsCompleted: false })
        {
            ImGui.TextColored(Theme.Accent, "正在读取录像并自动探测封包结构…");
            return;
        }

        if (this.checkupError != null)
        {
            DrawCheckupError(this.checkupErrorKind, this.checkupError);
            return;
        }

        var c = this.checkup;
        if (c == null)
        {
            ImGui.TextColored(Theme.TextDim, "等待体检结果…");
            return;
        }

        if (this.OpcodesStale())
            Note(Theme.Warn, Theme.WarnBg, "高级区的手动 opcode 已改动，请点击「用这些 opcode 重新体检」后再执行预检或脱敏。");

        if (this.selected.Kind == ReplayFileKind.DebugOutput)
            Note(Theme.Bad, Theme.BadBg, "注意：这是一份排错输出（文件头或 _debug 标记显示），可能仍保留真实隐私信息，切勿直接分享。");
        else if (this.selected.Kind == ReplayFileKind.MisleadingName)
            Note(Theme.Bad, Theme.BadBg, "注意：文件名像脱敏输出，但文件头显示这是原始录像，切勿直接分享。");
        else if (this.selected.Kind == ReplayFileKind.Sanitized)
            Note(Theme.Info, Theme.InfoBg, "文件头显示这是本工具的分享版输出，一般无需再次处理。这只是文件头判断，没有逐字节复核。");

        ImGui.TextColored(Theme.TextDim, "下面是这份录像里会被处理的内容。原名只显示遮罩，界面里不会出现原文。");
        var r = c.Risks;
        using (var riskTable = ImRaii.Table("##risks", 4, ImGuiTableFlags.SizingStretchSame))
        {
            if (riskTable)
            {
                Risk("角色名", r.Names);
                Risk("ContentId", r.ContentIds);
                Risk("AccountId", r.AccountIds);
                Risk("PartyId", r.PartyIds);
                Risk("服务器 World 字段", r.WorldFields);
                Risk("事件包（倒计时等）", r.CountdownSegments);
                Risk("称号", r.Titles);
                Risk("大国防联军", r.GrandCompany);
                Risk("眼镜", r.Glasses);
                Risk("在线状态", r.OnlineStatus);
                Risk("自定义铭牌", r.BannerCustomSlots);
                Risk("文件头时间 / 本机 CID", (r.HeaderTimestamp ? 1 : 0) + (r.HeaderLocalCid ? 1 : 0));
            }
        }

        if (r.HasUnresolvedWorld)
            Note(Theme.Warn, Theme.WarnBg, "检测到携带玩家身份的事件包里存在无法跨段对齐的服务器 World 字段；脱敏阶段会主动拦截防止泄露服务器名。");

        using (var playerTable = ImRaii.Table("##players", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            if (playerTable)
            {
                ImGui.TableSetupColumn("原名（遮罩）");
                ImGui.TableSetupColumn("职业");
                ImGui.TableSetupColumn("导出后");
                ImGui.TableSetupColumn("同职业分色");
                ImGui.TableHeadersRow();
                foreach (var p in c.Players)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(p.MaskedName);
                    ImGui.TableNextColumn();
                    ImGui.TextColored(JobUiPalette.RoleColor(p.Job), p.JobAbbr ?? JobUiPalette.Name(p.Job));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(p.FakeName);
                    ImGui.TableNextColumn();
                    if (!p.SameJobRank.HasValue)
                        ImGui.TextColored(Theme.TextMuted, "—");
                    else if (!this.JobLook)
                        ImGui.TextColored(Theme.TextDim, "只编号");
                    else
                        DyeSwatch(p.DyeId ?? 0, p.DyeName ?? string.Empty);
                }
            }
        }

        if (!c.HasSameJob)
            ImGui.TextColored(Theme.TextDim, "本录像没有同职业，不编号、不分色。");
        else if (!this.JobLook)
            ImGui.TextColored(Theme.TextDim, "未开启职业校服：同职业只编号，不分色。");

        if (c.PartyOnlyFakeNames.Length > 0)
            ImGui.TextColored(Theme.TextDim, $"另有 {c.PartyOnlyFakeNames.Length} 名只出现在小队列表里的队员，会改成 {string.Join("、", c.PartyOnlyFakeNames)}。");
    }

    private static void DrawCheckupError(string? kind, string message)
    {
        var k = kind ?? "error";
        var title = k switch
        {
            "detect" => "未能识别录像中的核心封包布局。",
            "not_replay" => "这不是一份可读取的 ARR 录像。",
            "io" => "无法读取这个文件。",
            "invalid_args" => "高级区 opcode 格式不正确。",
            _ => "体检失败。",
        };
        Note(Theme.Bad, Theme.BadBg, title);
        ImGui.TextWrapped(k == "detect"
            ? "这份录像可能还在录制中、被截断，或者封包布局与已知版本不同。原文件没有被改动。可在“高级 / 排错”里手动指定 opcode。"
            : message);
        if (k == "detect")
            ImGui.TextColored(Theme.TextMuted, message);
    }

    private void DrawPresets()
    {
        Section("③ 脱敏程度");
        var scale = ImGuiHelpers.GlobalScale;
        var width = MathF.Max(80 * scale, (ImGui.GetContentRegionAvail().X - (16 * scale)) / 3f);
        var current = this.CurrentPreset;

        for (var i = 0; i < Presets.Length; i++)
        {
            var (tag, name, desc) = Presets[i];
            if (i > 0)
                ImGui.SameLine();
            var active = current == tag;
            using (ImRaii.PushColor(ImGuiCol.Button, active ? Theme.Selected : Theme.CardBg)
                       .Push(ImGuiCol.ButtonHovered, active ? Theme.Selected : Theme.HeaderHovered)
                       .Push(ImGuiCol.Text, active ? Theme.Accent : Theme.Text))
            {
                if (ImGui.Button(name + "##preset_" + tag, new Vector2(width, ImGui.GetFrameHeight() * 1.4f)))
                    this.SetPreset(tag);
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(desc);
        }

        var presetInfo = Presets.First(p => p.Tag == current);
        ImGui.TextColored(Theme.TextDim, presetInfo.Desc);

        var jobLook = this.JobLook;
        if (ImGui.Checkbox("职业校服（外观、武器、防具、染色换成职业模板）", ref jobLook))
            this.SetPreset(jobLook ? SanitizePresetHelper.Share : SanitizePresetHelper.IdOnly);

        var keepRace = this.KeepRace;
        using (ImRaii.Disabled(!this.JobLook))
        {
            if (ImGui.Checkbox("保留种族和体型", ref keepRace))
                this.SetPreset(keepRace ? SanitizePresetHelper.Share : SanitizePresetHelper.Anon);
        }

        if (!this.JobLook)
            ImGui.TextColored(Theme.TextMuted, "需要先开启职业校服。");

        if (this.checkup is { JobLookSupported: false } && this.JobLook)
            Note(Theme.Warn, Theme.WarnBg, "这份录像里有职业没有校服模板（例如未转职基础职业），只能用「仅脱身份」。");
    }

    private void SetPreset(string tag)
    {
        var norm = SanitizePresetHelper.Normalize(tag);
        if (this.Config.Preset == norm)
            return;
        this.Config.Preset = norm;
        this.plugin.SaveConfig();
        this.InvalidateProbe();
    }

    private void DrawAdvanced()
    {
        bool open;
        using (ImRaii.PushColor(ImGuiCol.Header, Theme.BadBg)
                   .Push(ImGuiCol.HeaderHovered, Theme.Lerp(Theme.BadBg, Theme.Bad, 0.25f)))
        {
            open = ImGui.CollapsingHeader("高级 / 排错");
        }

        if (!open)
            return;

        Note(Theme.Bad, Theme.BadBg, "这里的保留开关会把真实信息留在输出里，仅供本地排错使用，切勿分享！这些开关永不保存，切录像或关窗会自动复位。");

        var debugChanged = false;
        debugChanged |= ImGui.Checkbox("保留 World ID", ref this.keepWorld);
        ImGui.SameLine();
        debugChanged |= ImGui.Checkbox("保留 ContentId", ref this.keepCid);
        debugChanged |= ImGui.Checkbox("保留 AccountId", ref this.keepAccount);
        ImGui.SameLine();
        debugChanged |= ImGui.Checkbox("不清理冒险者铭牌", ref this.keepBanner);
        if (debugChanged)
            this.InvalidateProbe();

        var scale = ImGuiHelpers.GlobalScale;
        using (ImRaii.Disabled(this.keepWorld))
        {
            ImGui.SetNextItemWidth(120 * scale);
            if (ImGui.InputInt("统一写入的 World ID", ref this.world))
                this.world = Math.Clamp(this.world, 0, ushort.MaxValue);
        }

        ImGui.SetNextItemWidth(160 * scale);
        ImGui.InputText("文件头时间（Unix 秒）", ref this.timestampText, 12, ImGuiInputTextFlags.CharsDecimal);
        if (!this.TryParseTimestamp(out var tsValue))
            ImGui.TextColored(Theme.Bad, "时间需在 0 到 4294967295 之间");
        else if (tsValue != ReplaySanitizerEngine.DefaultTimestamp)
            ImGui.TextColored(Theme.Warn, "改成非默认时间后，列表将无法把输出识别为「已脱敏」");

        ImGui.TextColored(Theme.TextDim, "手动指定 opcode（留空自动探测，只接受 0x 开头的十六进制）");
        var layout = this.checkup?.Layout;
        OpcodeInput("PlayerSpawn", ref this.spawnOp, layout?.SpawnOp, scale);
        ImGui.SameLine();
        OpcodeInput("PartyList", ref this.partyOp, layout?.PartyOp, scale);
        OpcodeInput("Banner", ref this.bannerOp, layout?.BannerOp, scale);
        ImGui.SameLine();
        OpcodeInput("ModelEquip", ref this.equipOp, layout?.EquipOp, scale);

        if (layout is { WorldPacketOps.Length: > 0 })
            ImGui.TextColored(Theme.TextMuted, $"自动探测到的事件 World 包：{string.Join(", ", layout.WorldPacketOps)}");

        var validOps = this.TryBuildOpcodeOverrides(out _);
        if (!validOps)
            ImGui.TextColored(Theme.Bad, "opcode 格式不对，例如 0x017C");

        using (ImRaii.Disabled(!validOps || this.selected == null || this.IsRunning))
        {
            if (ImGui.SmallButton("用这些 opcode 重新体检") && this.selected != null)
                this.StartInspect(this.selected);
        }
    }

    private static void OpcodeInput(string label, ref string value, string? detected, float scale)
    {
        ImGui.SetNextItemWidth(110 * scale);
        var hint = string.IsNullOrEmpty(detected) || detected == "-" ? "自动" : detected;
        ImGui.InputTextWithHint(label, hint, ref value, 8);
    }

    private bool TryBuildOpcodeOverrides(out OpcodeOverrides overrides)
    {
        overrides = default!;
        if (!TryParseOptionalOp(this.spawnOp, out var s) ||
            !TryParseOptionalOp(this.partyOp, out var p) ||
            !TryParseOptionalOp(this.bannerOp, out var b) ||
            !TryParseOptionalOp(this.equipOp, out var e))
        {
            return false;
        }

        overrides = new OpcodeOverrides(s, p, b, e);
        return true;
    }

    private static bool TryParseOptionalOp(string raw, out ushort? value)
    {
        value = null;
        var s = raw.Trim();
        if (s.Length == 0)
            return true;
        if (!s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || s.Length <= 2)
            return false;
        if (!ushort.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
            return false;
        value = parsed;
        return true;
    }

    private bool TryParseTimestamp(out uint value) =>
        uint.TryParse(this.timestampText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private void DrawOutput()
    {
        Section("④ 输出位置");
        this.DrawOutputTarget();
        this.DrawOutputFile();
    }

    /// <summary>输出到源文件夹 / 指定文件夹（单份与批量共用）。</summary>
    private void DrawOutputTarget()
    {
        var toFolder = this.Config.OutputToFolder;
        if (ImGui.RadioButton("源文件夹", !toFolder))
            this.SetOutputToFolder(false);
        ImGui.SameLine();
        if (ImGui.RadioButton("指定文件夹", toFolder))
            this.SetOutputToFolder(true);

        if (toFolder)
        {
            var scale = ImGuiHelpers.GlobalScale;
            var folder = this.Config.TargetFolder;
            ImGui.SetNextItemWidth(-(ImGui.CalcTextSize("浏览…").X + (28 * scale)));
            if (ImGui.InputTextWithHint("##outdir", "选择或粘贴文件夹", ref folder, 1024))
            {
                this.Config.TargetFolder = folder;
                this.plugin.SaveConfig();
                this.InvalidateProbe();
            }

            ImGui.SameLine();
            if (ImGui.Button("浏览…##outBrowse"))
            {
                this.fileDialog.OpenFolderDialog("选择输出文件夹", (ok, path) =>
                {
                    if (!ok)
                        return;
                    this.Config.TargetFolder = path;
                    this.plugin.SaveConfig();
                    this.InvalidateProbe();
                }, string.IsNullOrWhiteSpace(this.Config.TargetFolder) ? null : this.Config.TargetFolder);
            }
        }
    }

    private void DrawOutputFile()
    {
        ImGui.TextColored(Theme.TextDim, "输出文件");
        ImGui.SameLine();
        var probe = this.probeState;
        if (probe == null)
        {
            ImGui.TextColored(Theme.TextMuted, this.loadedSnapshot == null ? "等待快照读取…" : "检查输出目录…");
        }
        else if (probe.DestinationPath == null)
        {
            ImGui.TextColored(Theme.Warn, probe.Reason ?? "请先选择输出文件夹");
        }
        else
        {
            ImGui.TextUnformatted(Path.GetFileName(probe.DestinationPath));
            ImGui.SameLine();
            if (probe.OutputExists)
                ImGui.TextColored(Theme.Bad, "已有同名输出");
            else
                ImGui.TextColored(Theme.Ok, "可写入");
            ImGui.TextColored(Theme.TextMuted, ReplayLibrary.MaskPath(probe.DestinationPath));
        }

        ImGui.TextColored(
            Theme.TextMuted,
            "文件名为 sanitized_副本名_档位_原录像 SHA-256 前 8 位（开排错开关再加 _debug），不含录制日期。原文件永不修改，已存在文件永不覆盖。");
    }

    private void SetOutputToFolder(bool value)
    {
        if (this.Config.OutputToFolder == value)
            return;
        this.Config.OutputToFolder = value;
        this.plugin.SaveConfig();
        this.InvalidateProbe();
    }

    // ------------------------------------------------------------------ 底部状态与操作栏

    private (Vector4 Dot, string Message, bool CanDry, bool CanRun) ComputeStatus()
    {
        if (this.IsRunning)
            return (Theme.Accent, this.runIsDry ? "正在预检… 探测 → 替换 → 回扫" : "正在脱敏… 探测 → 替换 → 原子写入", false, false);
        if (this.selected == null)
            return (Theme.TextMuted, "请先选择一份录像", false, false);
        if (this.selected.Busy)
            return (Theme.Warn, "录像还在写入，录完再来", false, false);
        if (this.inspectTask is { IsCompleted: false })
            return (Theme.Accent, "正在读取录像并体检…", false, false);
        if (this.checkup == null || this.loadedSnapshot == null)
            return (Theme.Bad, "体检未通过，无法继续", false, false);
        if (this.OpcodesStale())
            return (Theme.Warn, "opcode 已改动，请先点击“用这些 opcode 重新体检”", false, false);
        if (this.JobLook && !this.checkup.JobLookSupported)
            return (Theme.Warn, "有职业没有校服模板，请改用「仅脱身份」", false, false);
        if (!this.TryParseTimestamp(out _) || !this.TryBuildOpcodeOverrides(out _))
            return (Theme.Bad, "高级区存在格式错误", false, false);
        if (this.probeState == null)
            return (Theme.Accent, "正在检查输出目录…", false, false);
        if (this.probeState.DestinationPath == null)
            return (Theme.Warn, this.probeState.Reason ?? "请选择输出文件夹", false, false);

        var presetName = Presets.First(p => p.Tag == this.CurrentPreset).Name;
        var where = this.Config.OutputToFolder ? "输出到指定文件夹" : "输出到源文件夹";
        if (this.probeState.OutputExists)
            return (Theme.Warn, "这一档已导出过，开始脱敏会被拒绝", true, false);
        if (this.AnyDebug)
            return (Theme.Warn, "已开启排错开关：输出含真实信息，勿分享", true, true);
        return (Theme.Ok, $"就绪 · {presetName} · {where}", true, true);
    }

    private void DrawActionBar()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var (dot, message, canDry, canRun) = this.ComputeStatus();
        var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        var pos = ImGui.GetCursorScreenPos();
        var r = 4.5f * scale;
        ImGui.GetWindowDrawList().AddCircleFilled(pos + new Vector2(r + 2, ImGui.GetFrameHeight() / 2f), r, Theme.U32(dot));
        ImGui.Dummy(new Vector2((r * 2) + 6, ImGui.GetFrameHeight()));
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(message);

        if (this.IsRunning)
        {
            ImGui.SameLine();
            var t = (float)ImGui.GetTime() - this.runStarted;
            ImGui.ProgressBar(-1f * t, new Vector2(120 * scale, ImGui.GetFrameHeight() * 0.6f), string.Empty);
        }

        var buttons = ImGui.CalcTextSize("预检（不写入）").X + ImGui.CalcTextSize("开始脱敏").X + (48 * scale);
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + (8 * scale), right - buttons));

        using (ImRaii.Disabled(!canDry))
        {
            if (ImGui.Button("预检（不写入）"))
                this.StartRun(dryRun: true);
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(!canRun))
        using (Theme.PushPrimaryButton())
        {
            if (ImGui.Button("开始脱敏"))
                this.StartRun(dryRun: false);
        }
    }

    // ------------------------------------------------------------------ 结果页

    private void DrawResult()
    {
        var res = this.result!;
        if (!res.Ok)
        {
            this.DrawFailure(res);
            return;
        }

        var presetName = Presets.First(p => p.Tag == SanitizePresetHelper.Normalize(res.Preset)).Name;
        if (res.DryRun)
        {
            Section("预检结果");
            Note(Theme.Ok, Theme.OkBg, "预检通过，未写入磁盘。");
        }
        else
        {
            Section("脱敏完成");
            Note(Theme.Ok, Theme.OkBg, $"已按「{presetName}」原子写出新文件，原录像未被改动。");
        }

        if (res.Debug)
            Note(Theme.Bad, Theme.BadBg, "含真实信息 · 勿分享：本次开启了排错保留开关。");

        ImGui.TextColored(Theme.TextDim, "回扫清单");
        if (res.Checklist != null)
        {
            foreach (var row in res.Checklist)
            {
                switch (row.Status)
                {
                    case ChecklistStatus.Ok:
                        Icon(FontAwesomeIcon.Check, Theme.Ok);
                        ImGui.SameLine();
                        ImGui.TextUnformatted(row.Label);
                        break;
                    case ChecklistStatus.Kept:
                        Icon(FontAwesomeIcon.ExclamationTriangle, Theme.Warn);
                        ImGui.SameLine();
                        ImGui.TextColored(Theme.Warn, row.Label);
                        break;
                    case ChecklistStatus.NotFound:
                    case ChecklistStatus.Skipped:
                        Icon(FontAwesomeIcon.Minus, Theme.TextMuted);
                        ImGui.SameLine();
                        ImGui.TextColored(Theme.TextDim, row.Label);
                        break;
                }
            }
        }

        if (res.Report is { SameJobEntries.Length: > 0 })
        {
            ImGui.Spacing();
            ImGui.TextColored(Theme.TextDim, "同职业区分");
            foreach (var s in res.Report.SameJobEntries)
            {
                ImGui.TextUnformatted(s.Label);
                if (s.DyeId.HasValue)
                {
                    ImGui.SameLine();
                    DyeSwatch(s.DyeId.Value, s.DyeName ?? string.Empty);
                }
            }
        }

        ImGui.Spacing();
        ImGui.TextColored(Theme.TextDim, "输出文件");
        ImGui.TextWrapped(ReplayLibrary.MaskPath(res.DestinationPath ?? string.Empty));

        if (!res.DryRun && res.SourceHasSidecarJson)
            Note(Theme.Info, Theme.InfoBg, "原录像旁边存在同名 .dat.json，分享时请只发脱敏后的 .dat，不要连同 .dat.json 一起发送。");

        if (res.DryRun)
        {
            if (res.OutputExists)
                Note(Theme.Warn, Theme.WarnBg, "这一档已经导出过，正式脱敏会被拒绝。可先移走旧文件或改为输出到其他文件夹。");

            var (_, _, _, canRun) = this.ComputeStatus();
            using (ImRaii.Disabled(res.OutputExists || !canRun))
            using (Theme.PushPrimaryButton())
            {
                if (ImGui.Button("确认无误，开始脱敏"))
                    this.StartRun(dryRun: false);
            }

            ImGui.SameLine();
        }
        else if (res.DestinationPath != null)
        {
            if (ImGui.Button("复制输出路径"))
                ImGui.SetClipboardText(res.DestinationPath);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("复制完整路径（可能含本机角色目录），仅供本机 ARR 加载使用。");

            ImGui.SameLine();
            if (ImGui.Button("打开所在目录"))
                OpenInExplorerAsync(res.DestinationPath);
            ImGui.SameLine();
        }

        if (ImGui.Button("返回设置"))
            this.result = null;
    }

    private void DrawFailure(RunOutcome res)
    {
        var kind = res.ErrorKind ?? "error";
        var presetName = Presets.First(p => p.Tag == SanitizePresetHelper.Normalize(res.Preset)).Name;

        if (kind == "exists")
        {
            Section("未写出（已拒绝覆盖）");
            Note(Theme.Warn, Theme.WarnBg, $"这份录像已经用「{presetName}」导出过，已拒绝覆盖。");
            ImGui.TextWrapped("同一份录像、同一档位的输出文件名固定。若需重新导出，请先移走旧文件或写到其他文件夹。");
            if (res.DestinationPath != null && ImGui.Button("打开已有文件所在目录"))
                OpenInExplorerAsync(res.DestinationPath);
            ImGui.SameLine();
            if (ImGui.Button("改为写到指定文件夹"))
            {
                this.SetOutputToFolder(true);
                this.result = null;
            }

            ImGui.SameLine();
            if (ImGui.Button("返回设置"))
                this.result = null;
            return;
        }

        Section("已安全中止，没有写出任何文件");
        var explain = kind switch
        {
            "verify" => "回扫发现输出中仍有原始身份信息残留，已立即中止。这通常说明录像中存在尚未支持的封包结构。",
            "detect" => "未能识别录像中的核心玩家封包。可在“高级 / 排错”中手动指定 opcode 后重新体检。",
            "job_template" => "存在未覆盖校服模板的职业，请改用「仅脱身份」。",
            "not_replay" => "这不是一份可读取的 ARR 录像。",
            "io" => "读写文件失败，请检查文件是否被占用或目录是否有写入权限。",
            _ => "处理过程中发生错误。",
        };

        Note(Theme.Warn, Theme.WarnBg, explain);
        ImGui.TextColored(Theme.TextDim, "安全诊断信息（不含原始姓名、ID 或本地路径）");
        var safeMsg = res.ErrorMessage ?? "未知错误";
        ImGui.TextWrapped(safeMsg);

        if (ImGui.Button("复制报错"))
            ImGui.SetClipboardText($"[{kind}] {safeMsg}");
        ImGui.SameLine();
        if (ImGui.Button("返回设置"))
            this.result = null;
    }

    // ------------------------------------------------------------------ 小部件与工具

    private static void Section(string title)
    {
        ImGui.TextColored(Theme.Accent, title);
        ImGui.Separator();
    }

    private static void Note(Vector4 fg, Vector4 bg, string text)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var width = MathF.Max(60 * scale, ImGui.GetContentRegionAvail().X);
        var pad = new Vector2(8, 6) * scale;
        var size = ImGui.CalcTextSize(text, false, MathF.Max(20 * scale, width - (pad.X * 2)));
        var start = ImGui.GetCursorScreenPos();
        var end = start + new Vector2(width, size.Y + (pad.Y * 2));
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(start, end, Theme.U32(bg), 3 * scale);
        dl.AddRect(start, end, Theme.U32(Theme.Lerp(bg, fg, 0.35f)), 3 * scale);

        ImGui.SetCursorScreenPos(start + pad);
        using (ImRaii.PushColor(ImGuiCol.Text, fg))
        using (ImRaii.TextWrapPos(ImGui.GetCursorPosX() + MathF.Max(20 * scale, width - (pad.X * 2))))
        {
            ImGui.TextUnformatted(text);
        }

        ImGui.SetCursorScreenPos(new Vector2(start.X, end.Y + (6 * scale)));
        ImGui.Dummy(Vector2.Zero);
    }

    private static void Risk(string label, int count)
    {
        ImGui.TableNextColumn();
        ImGui.TextColored(Theme.TextDim, label);
        ImGui.SameLine();
        ImGui.TextColored(count > 0 ? Theme.Warn : Theme.TextMuted, count.ToString(CultureInfo.InvariantCulture));
    }

    private static void DyeSwatch(byte dyeId, string name)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(14, 14) * scale;
        var pos = ImGui.GetCursorScreenPos() + new Vector2(0, (ImGui.GetTextLineHeight() - size.Y) / 2f);
        var dl = ImGui.GetWindowDrawList();

        if (JobUiPalette.DyeColors.TryGetValue(dyeId, out var color))
        {
            dl.AddRectFilled(pos, pos + size, Theme.U32(color), 2 * scale);
        }
        else
        {
            dl.AddRectFilled(pos, pos + size, Theme.U32(Theme.CardBg), 2 * scale);
            for (var x = -size.Y; x < size.X; x += 4 * scale)
            {
                var a = new Vector2(MathF.Max(x, 0), MathF.Max(-x, 0));
                var b = new Vector2(MathF.Min(x + size.Y, size.X), MathF.Min(size.X - x, size.Y));
                dl.AddLine(pos + a, pos + b, Theme.U32(Theme.TextMuted), 1f);
            }
        }

        dl.AddRect(pos, pos + size, Theme.U32(Theme.Border), 2 * scale);
        ImGui.Dummy(new Vector2(size.X, ImGui.GetTextLineHeight()));
        ImGui.SameLine();
        ImGui.TextUnformatted(name);
    }

    private static void Icon(FontAwesomeIcon icon, Vector4 color)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextColored(color, icon.ToIconString());
    }

    private static void OpenInExplorerAsync(string filePath)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var args = File.Exists(filePath)
                    ? $"/select,\"{filePath}\""
                    : $"\"{Path.GetDirectoryName(filePath)}\"";
                Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
            }
            catch (Exception)
            {
                // 日志绝不打印原始路径
                Plugin.Log.Warning("打开资源管理器失败（目标目录可能不存在或无权限）。");
            }
        });
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        if (cts == null)
            return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
        cts = null;
    }
}
