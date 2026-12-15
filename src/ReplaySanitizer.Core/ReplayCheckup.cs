using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ReplaySanitizer.Core;

public enum ChecklistStatus
{
    Ok,
    Kept,
    NotFound,
    Skipped,
}

public sealed record ChecklistItem(string Label, ChecklistStatus Status);

public sealed record BuildBadge(int Build, bool Verified, string? Label);

public sealed record CheckupHeaderInfo(
    short Version,
    short OsType,
    BuildBadge Build,
    uint Timestamp,
    uint TotalMs,
    uint DisplayedMs,
    ushort ContentId,
    byte[] Jobs,
    int SegmentCount,
    int Size);

public sealed record CheckupRisks(
    int Names,
    int ContentIds,
    int AccountIds,
    int PartyIds,
    int WorldFields,
    bool HasUnresolvedWorld,
    int Titles,
    int GrandCompany,
    int Glasses,
    int OnlineStatus,
    int BannerCustomSlots,
    int BannerItemSlots,
    int CountdownSegments,
    bool HeaderTimestamp,
    bool HeaderLocalCid);

public sealed record CheckupPlayerRow(
    string MaskedName,
    byte Job,
    string? JobAbbr,
    string FakeName,
    int? SameJobRank,
    byte? DyeId,
    string? DyeName);

public sealed record CheckupLayoutInfo(
    string SpawnOp,
    string PartyOp,
    string BannerOp,
    string EquipOp,
    string[] WorldPacketOps);

public sealed record CheckupResult(
    CheckupHeaderInfo Header,
    CheckupLayoutInfo Layout,
    CheckupRisks Risks,
    CheckupPlayerRow[] Players,
    string[] PartyOnlyFakeNames,
    bool JobLookSupported,
    bool HasSameJob);

/// <summary>只读隐私体检、姓名安全遮罩与脱敏结果清单构建（绝不暴露原始姓名、CID 或本地路径）。</summary>
public static class ReplayCheckup
{
    private static readonly IReadOnlyDictionary<int, string> VerifiedBuilds = new Dictionary<int, string>
    {
        [14155597] = "国际服 7.57h",
        [14363711] = "国服 7.58",
    };

    public static string MaskName(ReadOnlySpan<byte> raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        var parts = text.Split(' ');
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p.Length <= 1)
                parts[i] = "*";
            else
                parts[i] = p[..1] + new string('*', p.Length - 1);
        }

        return string.Join(' ', parts);
    }

    public static BuildBadge DescribeBuild(int build) =>
        VerifiedBuilds.TryGetValue(build, out var label)
            ? new BuildBadge(build, true, label)
            : new BuildBadge(build, false, null);

    public static CheckupResult Analyze(ReadOnlySpan<byte> data, OpcodeOverrides? overrides = null)
    {
        var replay = ReplayFormat.ParseReplay(data);
        var layout = ReplayDetector.DetectLayout(data, replay, overrides);
        var ids = ReplaySanitizerEngine.CollectIdentities(data, replay, layout);
        var ranks = ReplaySanitizerEngine.ComputeSameJobRanks(layout.Players);
        var fakes = ReplaySanitizerEngine.PlanFakeNames(ids, layout, ranks);

        var h = replay.Header;
        var headerInfo = new CheckupHeaderInfo(
            h.Version,
            h.OsType,
            DescribeBuild(h.Build),
            h.Timestamp,
            h.TotalMs,
            h.DisplayedMs,
            h.ContentId,
            h.Jobs.ToArray(),
            replay.Segments.Length,
            data.Length);

        var titles = 0;
        var gc = 0;
        var glasses = 0;
        var online = 0;
        var worldFields = 0;
        foreach (var seg in replay.Segments)
        {
            if (seg.Opcode == layout.SpawnOp)
            {
                var b = seg.Offset;
                worldFields += 2;
                if (ReplayFormat.U16(data, b + ReplayFormat.SpawnTitle) != 0)
                    titles++;
                if (data[b + ReplayFormat.SpawnGc] != 0 || data[b + ReplayFormat.SpawnGcRank] != 0)
                    gc++;
                if (ReplayFormat.U16(data, b + ReplayFormat.SpawnGlasses) != 0)
                    glasses++;
                if (data[b + ReplayFormat.SpawnOnlineStatus] != ReplayFormat.OnlineStatusInDuty)
                    online++;
            }
            else if (layout.EquipOp.HasValue && seg.Opcode == layout.EquipOp.Value)
            {
                if (ReplayFormat.U16(data, seg.Offset + ReplayFormat.EquipGlasses) != 0)
                    glasses++;
            }
        }

        var unresolvedWorld = false;
        if (layout.Party is { } party)
        {
            if (!party.WorldOff.HasValue)
            {
                unresolvedWorld = true;
            }
            else
            {
                foreach (var seg in replay.Segments)
                {
                    if (seg.Opcode != party.Opcode)
                        continue;
                    foreach (var baseOff in party.SlotBases())
                    {
                        if (ReplayFormat.U64(data, seg.Offset + baseOff + party.CidOff) != 0)
                            worldFields++;
                    }
                }
            }
        }

        var countdownSegs = 0;
        foreach (var wp in layout.WorldPackets)
        {
            if (!wp.WorldOff.HasValue)
            {
                unresolvedWorld = true;
                continue;
            }

            foreach (var seg in replay.Segments)
            {
                if (seg.Opcode == wp.Opcode && ReplayFormat.U64(data, seg.Offset + wp.CidOff) != 0)
                {
                    worldFields++;
                    countdownSegs++;
                }
            }
        }

        var bannerCustom = 0;
        var bannerItems = 0;
        if (layout.BannerOp.HasValue)
        {
            foreach (var seg in replay.Segments)
            {
                if (seg.Opcode != layout.BannerOp.Value)
                    continue;
                for (var k = 0; k < ReplayFormat.BannerSlots; k++)
                {
                    var s = seg.Offset + (k * ReplayFormat.BannerSlot);
                    if (ReplayFormat.U64(data, s + ReplayFormat.BannerCid) == 0)
                        continue;
                    if ((data[s + ReplayFormat.BannerFlags] & ReplayFormat.BannerFlagCustom) != 0
                        || AnyNonZero(data.Slice(s + ReplayFormat.BannerPortraitStart, ReplayFormat.BannerPortraitEnd - ReplayFormat.BannerPortraitStart)))
                        bannerCustom++;
                    if (AnyNonZero(data.Slice(s + ReplayFormat.BannerItemsStart, ReplayFormat.BannerItemsEnd - ReplayFormat.BannerItemsStart)))
                        bannerItems++;
                }
            }
        }

        var playerRows = new List<CheckupPlayerRow>(layout.Players.Length);
        var spawnNames = new HashSet<byte[]>(ByteArrayComparer.Instance);
        var jobLookSupported = true;
        foreach (var p in layout.Players)
        {
            spawnNames.Add(p.Name);
            if (!JobLooks.HasTemplate(p.Job))
                jobLookSupported = false;
            var rank = ranks[p.Cid];
            byte? dyeId = null;
            string? dyeName = null;
            if (rank.HasValue)
            {
                var dye = JobLooks.SameJobDye(rank.Value);
                dyeId = dye.Id;
                dyeName = dye.Name;
            }

            JobLooks.JobAbbr.TryGetValue(p.Job, out var abbr);
            playerRows.Add(new CheckupPlayerRow(
                MaskName(p.Name),
                p.Job,
                abbr,
                Encoding.ASCII.GetString(fakes[p.Name]),
                rank,
                dyeId,
                dyeName));
        }

        var partyOnly = new List<string>();
        foreach (var n in ids.Names)
        {
            if (!spawnNames.Contains(n))
                partyOnly.Add(Encoding.ASCII.GetString(fakes[n]));
        }

        var layoutInfo = new CheckupLayoutInfo(
            ReplayDetector.FmtOp(layout.SpawnOp),
            ReplayDetector.FmtOp(layout.Party?.Opcode),
            ReplayDetector.FmtOp(layout.BannerOp),
            ReplayDetector.FmtOp(layout.EquipOp),
            layout.WorldPackets.Select(wp => $"{ReplayDetector.FmtOp(wp.Opcode)}({wp.Length}B)").ToArray());

        var risks = new CheckupRisks(
            ids.Names.Count,
            ids.Cids.Count,
            ids.Accounts.Count,
            ids.PartyIds.Count,
            worldFields,
            unresolvedWorld,
            titles,
            gc,
            glasses,
            online,
            bannerCustom,
            bannerItems,
            countdownSegs,
            h.Timestamp != ReplaySanitizerEngine.DefaultTimestamp,
            h.LocalCid != 0);

        return new CheckupResult(
            headerInfo,
            layoutInfo,
            risks,
            playerRows.ToArray(),
            partyOnly.ToArray(),
            jobLookSupported,
            playerRows.Any(r => r.SameJobRank.HasValue));
    }

    public static ChecklistItem[] BuildChecklist(SanitizeReport report, SanitizeOptions options)
    {
        var items = new List<ChecklistItem>
        {
            new($"角色名（{report.Names} 人）已替换且全文件 0 残留", ChecklistStatus.Ok),
            options.KeepCid
                ? new("ContentId 已按排错开关保留（含真实信息）", ChecklistStatus.Kept)
                : new($"ContentId（{report.CidHits?.Length ?? 0} 个）已替换且全文件 0 残留", ChecklistStatus.Ok),
            options.KeepAccount
                ? new("AccountId 已按排错开关保留（含真实信息）", ChecklistStatus.Kept)
                : new($"AccountId（{report.AccountHits?.Length ?? 0} 个）已替换且全文件 0 残留", ChecklistStatus.Ok),
            report.PartyIdHits.Length > 0
                ? new($"PartyId（{report.PartyIdHits.Length} 个）已替换且 0 残留", ChecklistStatus.Ok)
                : new("PartyId：本录像未出现", ChecklistStatus.NotFound),
            options.KeepWorld
                ? new("服务器 World ID 已按排错开关保留（含真实信息）", ChecklistStatus.Kept)
                : new($"服务器 World 字段（共 {report.WorldFields ?? 0} 处，含事件包 {report.WorldPacketSegments} 处）已统一为 {options.World}", ChecklistStatus.Ok),
            new("称号、大国防联军、眼镜已清零，在线状态已统一", ChecklistStatus.Ok),
        };

        if (report.Layout.BannerOp.HasValue)
        {
            items.Add(options.KeepBanner
                ? new("冒险者铭牌已按排错开关保留（含真实信息）", ChecklistStatus.Kept)
                : new($"冒险者铭牌（{report.BannerSlots ?? 0} 个槽位）自定义参数与装备已清零", ChecklistStatus.Ok));
        }
        else
        {
            items.Add(new("冒险者铭牌：本录像未出现", ChecklistStatus.NotFound));
        }

        if (options.JobLook)
        {
            var faceDesc = options.KeepRace ? "保留种族和体型" : "统一为中性默认脸";
            items.Add(new($"外观、武器与防具已换成职业校服模板（{faceDesc}，ModelEquip {report.EquipSegments} 处，衍生 NPC {report.NpcSegments} 处）", ChecklistStatus.Ok));
        }
        else
        {
            items.Add(new("外观与装备：当前档位未启用职业校服替换", ChecklistStatus.Skipped));
        }

        items.Add(new("文件头本机 CID 已清零、时间戳已改写，segment 链与文件等长校验通过", ChecklistStatus.Ok));
        return items.ToArray();
    }

    private static bool AnyNonZero(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] != 0)
                return true;
        }

        return false;
    }
}
