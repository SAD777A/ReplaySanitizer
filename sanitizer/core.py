"""脱敏管线：探测 -> 收集身份 -> 按值替换 -> 结构化原地覆写 -> fail-closed 多层回扫。

所有修改保持字节长度不变；任何回扫失败都抛 ReplayError，由调用方保证不落盘。
"""
from __future__ import annotations

import re
import struct
from collections.abc import Iterable
from dataclasses import dataclass, field
from typing import TypeVar

from .detect import Layout, OpcodeOverrides, Player, detect_layout, fmt_op, is_valid_name
from .format import (
    ARMOR_LEN, BANNER_CID, BANNER_CUSTOMIZE, BANNER_FLAG_CUSTOM, BANNER_FLAGS, BANNER_ITEMS, BANNER_PAD,
    BANNER_PORTRAIT, BANNER_SLOT, BANNER_SLOTS, BANNER_TAIL, BANNER_ACCOUNT, CUSTOMIZE_LEN, DATA_START, DYE2_LEN,
    EQUIP_ARMOR, EQUIP_DYE2, EQUIP_GLASSES, EQUIP_JOB, EQUIP_WEAPON_MAIN, EQUIP_WEAPON_OFF, HDR_LOCAL_CID,
    HDR_TIMESTAMP, MAGIC, ONLINE_STATUS_IN_DUTY, PLAYER_OID_MAX, PLAYER_OID_MIN, SPAWN_ARMOR, SPAWN_CID, SPAWN_CURRENT_WORLD,
    SPAWN_CUSTOMIZE, SPAWN_DYE2, SPAWN_GC, SPAWN_GC_RANK, SPAWN_GLASSES, SPAWN_HOME_WORLD, SPAWN_ONLINE_STATUS,
    SPAWN_TITLE, SPAWN_WEAPON_MAIN, SPAWN_WEAPON_OFF, Replay, ReplayError, Segment, find_all, parse_replay, q8,
    read_cstr, u16, u64,
)
from .job_looks import JOB_ABBR, JobGear, anonymize_customize, job_gear, same_job_dye

FAKE_CID_BASE = 0x0040000000000000 | 0xF000
FAKE_ACCOUNT_BASE = 0x00AA00000000F000
FAKE_PARTY_IDS = (0x0001000000000001, 0x0001000000000002)
DEFAULT_WORLD = 40
DEFAULT_TIMESTAMP = 1767225600  # 2026-01-01 00:00:00 UTC
# 排错输出（保留任一真实信息）使用默认时间时改写为此值，便于仅凭文件头把它和可分享输出区分开
DEBUG_TIMESTAMP = DEFAULT_TIMESTAMP + 1
T = TypeVar("T")
LATIN_NAME_IN_DATA = re.compile(rb"(?<![A-Za-z'\-])[A-Z][a-z'\-]{1,14} [A-Z][a-z'\-]{1,14}(?=\x00)")


@dataclass(frozen=True)
class SanitizeOptions:
    job_look: bool = False
    keep_race: bool = False
    keep_world: bool = False
    keep_cid: bool = False
    keep_account: bool = False
    keep_banner: bool = False
    world: int = DEFAULT_WORLD
    timestamp: int = DEFAULT_TIMESTAMP
    overrides: OpcodeOverrides = field(default_factory=OpcodeOverrides)

    @property
    def any_debug_keep(self) -> bool:
        return self.keep_world or self.keep_cid or self.keep_account or self.keep_banner

    @property
    def header_timestamp(self) -> int:
        """实际写入文件头的时间：排错输出沿用默认时间时改用 DEBUG_TIMESTAMP。"""
        return DEBUG_TIMESTAMP if self.any_debug_keep and self.timestamp == DEFAULT_TIMESTAMP else self.timestamp


@dataclass
class SanitizeReport:
    layout: Layout
    names: int = 0
    name_hits: list[int] = field(default_factory=list)
    bare_name_hits: int = 0
    cid_hits: list[int] | None = None
    account_hits: list[int] | None = None
    party_id_hits: list[int] = field(default_factory=list)
    world_fields: int | None = None
    spawn_segments: int = 0
    banner_slots: int | None = None
    equip_segments: int = 0
    world_packet_segments: int = 0
    npc_segments: int = 0
    leftover_latin: int = 0
    same_job_labels: list[str] = field(default_factory=list)

    def lines(self) -> list[str]:
        lay = self.layout
        party = lay.party
        party_desc = "未找到" if party is None else (
            f"{fmt_op(party.opcode)}（{party.slots}x{party.stride}B+{party.length - party.slots * party.stride}B，"
            f"name+{party.name_off} cid+{party.cid_off} world+{'?' if party.world_off is None else hex(party.world_off)}）")
        wp_desc = "无" if not lay.world_packets else ", ".join(
            f"{fmt_op(wp.opcode)}({wp.length}B,world+{'?' if wp.world_off is None else hex(wp.world_off)})"
            for wp in lay.world_packets)
        out = [
            f"探测：PlayerSpawn={fmt_op(lay.spawn_op)} PartyList={party_desc} "
            f"Banner={fmt_op(lay.banner_op)} ModelEquip={fmt_op(lay.equip_op)} WorldPacket={wp_desc}",
            f"玩家={len(lay.players)} 姓名={self.names} 姓名命中={self.name_hits} 裸姓名命中={self.bare_name_hits}",
            f"ContentId 命中={'保留' if self.cid_hits is None else self.cid_hits} "
            f"AccountId 命中={'保留' if self.account_hits is None else self.account_hits} "
            f"PartyId 命中={self.party_id_hits}",
            f"World 字段={'保留' if self.world_fields is None else self.world_fields} "
            f"PlayerSpawn={self.spawn_segments} Banner 槽位={'保留' if self.banner_slots is None else self.banner_slots} "
            f"ModelEquip={self.equip_segments} 事件包={self.world_packet_segments} 玩家衍生 NPC={self.npc_segments}",
            f"残留的其他 'First Last' 形状字符串（多为 NPC/地名，仅供参考）：{self.leftover_latin}",
        ]
        if self.same_job_labels:
            out.append("同职业区分：" + ", ".join(self.same_job_labels))
        return out


def fake_name_candidates(index: int, job: int | None = None, job_rank: int | None = None) -> list[str]:
    out: list[str] = []
    if job is not None and (abbr := JOB_ABBR.get(job)) is not None:
        if job_rank is not None:
            out.extend([f"{abbr} {job_rank}", f"{abbr}{job_rank}", f"{abbr[0]}{job_rank}"])
        else:
            out.append(abbr)
    if index < 26:
        letter = chr(ord("A") + index)
        out.extend([f"Player {letter}{letter.lower() * 3}", f"Player {letter}", f"P {letter}", f"P{index + 1:02d}", letter])
        return out
    tag = f"P{index + 1:02d}"
    out.extend([f"Player {tag}", f"P {index + 1:02d}", tag])
    if index < 26 * 26:
        out.append(chr(ord("A") + index // 26) + chr(ord("a") + index % 26))
    return out


def fake_name(index: int, max_len: int, avoid: Iterable[bytes] = (), *,
              job: int | None = None, job_rank: int | None = None, used: Iterable[bytes] = ()) -> bytes:
    """按 UTF-8 字节长度 <= max_len 生成假名；已知职业优先用职业缩写（同职业自动带编号 1/2/3...）。"""
    avoid_list = list(avoid)
    used_set = set(used)
    for cand in fake_name_candidates(index, job=job, job_rank=job_rank):
        raw = cand.encode("ascii")
        if len(raw) <= max_len and raw not in used_set and not any(orig in raw for orig in avoid_list):
            return raw
    raise ReplayError(f"第 {index + 1} 个姓名过短（{max_len} B），无法生成假名")


def replace_all(buf: bytearray, old: bytes, new: bytes, start: int, end: int) -> int:
    if len(old) != len(new):
        raise ReplayError("内部错误：替换前后长度不一致")
    n = 0
    for pos in find_all(buf, old, start, end):
        buf[pos:pos + len(old)] = new
        n += 1
    return n


def _segments_of(replay: Replay, op: int | None) -> list[Segment]:
    return [] if op is None else [s for s in replay.segments if s.opcode == op]


def _is_player_oid(oid: int) -> bool:
    return PLAYER_OID_MIN <= oid < PLAYER_OID_MAX


@dataclass
class _Identities:
    names: list[bytes] = field(default_factory=list)
    cids: list[int] = field(default_factory=list)
    accounts: list[int] = field(default_factory=list)
    party_ids: list[tuple[int, int]] = field(default_factory=list)  # (原值, 槽位 0/1)


def _append_unique(items: list[T], value: T) -> None:
    if value and value not in items:
        items.append(value)


def _collect_identities(buf: bytes, replay: Replay, layout: Layout) -> _Identities:
    ids = _Identities()
    name_owner: dict[bytes, int] = {}
    by_cid = layout.by_cid()

    def add_person(cid: int, name: bytes | None, where: str) -> None:
        if name is None or (name and not is_valid_name(name)):
            raise ReplayError(f"{where} 中的姓名字段不合法，中止")
        if name and cid and name_owner.setdefault(name, cid) != cid:
            raise ReplayError(f"{where} 自相矛盾：同一姓名对应多个 ContentId")
        _append_unique(ids.names, name)
        _append_unique(ids.cids, cid)

    if replay.header.local_cid:
        _append_unique(ids.cids, replay.header.local_cid)
    for p in layout.players:
        add_person(p.cid, p.name, "PlayerSpawn")
        _append_unique(ids.accounts, p.account_id)
    party = layout.party
    for seg in _segments_of(replay, party.opcode) if party is not None else ():
        for base in party.slot_bases():
            s = seg.offset + base
            add_person(u64(buf, s + party.cid_off), read_cstr(buf, s + party.name_off), "PartyList")
        if party.party_id_off is not None:
            for k in range(2):
                pid = u64(buf, seg.offset + party.party_id_off + 8 * k)
                if pid and pid not in [v for v, _ in ids.party_ids]:
                    ids.party_ids.append((pid, k))
    for seg in _segments_of(replay, layout.banner_op):
        for k in range(BANNER_SLOTS):
            s = seg.offset + k * BANNER_SLOT
            cid = u64(buf, s + BANNER_CID)
            if cid:
                _append_unique(ids.cids, cid)
                _append_unique(ids.accounts, u64(buf, s + BANNER_ACCOUNT))
    for wp in layout.world_packets:
        where = f"事件封包 {fmt_op(wp.opcode)}"
        name_cap = min(32, wp.length - wp.name_off)
        for seg in _segments_of(replay, wp.opcode):
            cid = u64(buf, seg.offset + wp.cid_off)
            name = read_cstr(buf, seg.offset + wp.name_off, name_cap)
            if cid == 0 and name == b"":
                continue
            if cid == 0 or not name:
                raise ReplayError(f"{where} 存在无法确认的身份字段，中止")
            add_person(cid, name, where)
            if wp.account_off is not None:
                acc = u64(buf, seg.offset + wp.account_off)
                if (known := by_cid.get(cid)) is not None and known.account_id and acc and acc != known.account_id:
                    raise ReplayError(f"{where} 自相矛盾：同一 ContentId 的 AccountId 不一致")
                _append_unique(ids.accounts, acc)
    return ids


def _fresh_fake(base: int, index: int, originals: list[int]) -> int:
    value = base + index
    while value in originals:
        value += 0x10000
    return value


def _resolve_owner(owners: list[Player], body: bytes) -> Player:
    if len(owners) == 1:
        return owners[0]
    scored = [(sum(1 for blob in (p.armor, p.main_weapon) if any(blob) and blob in body), p) for p in owners]
    best = max(score for score, _ in scored)
    tops = [p for score, p in scored if score == best]
    if len({p.job for p in tops}) > 1:
        raise ReplayError("玩家衍生 NPC 的外貌同时匹配多名不同职业玩家，无法确定归属，中止")
    return tops[0]


def _plan_npc_edits(buf: bytes, replay: Replay, layout: Layout, targets: dict[int, bytes],
                    gears: dict[int, JobGear]) -> tuple[dict[int, bytes], int]:
    """定位携带玩家原始 CustomizeData 的其他封包（如忍者分身），只在该段内部覆写为归属玩家的模板。"""
    by_customize: dict[bytes, list[Player]] = {}
    for p in layout.players:
        by_customize.setdefault(p.customize, []).append(p)
    skip = layout.known_ops()
    edits: dict[int, bytes] = {}
    touched = 0
    for seg in replay.segments:
        if seg.opcode in skip or seg.length < CUSTOMIZE_LEN:
            continue
        body = bytes(buf[seg.offset:seg.end])
        owners: dict[int, Player] = {}
        for cust, group in by_customize.items():
            for pos in find_all(body, cust):
                owner = _resolve_owner(group, body)
                owners[owner.cid] = owner
                edits[seg.offset + pos] = targets[owner.cid]
        for owner in owners.values():
            gear = gears[owner.cid]
            if any(owner.armor):
                for pos in find_all(body, owner.armor):
                    edits[seg.offset + pos] = gear.armor
                    if body[pos + ARMOR_LEN:pos + ARMOR_LEN + DYE2_LEN] == owner.dye2:
                        edits[seg.offset + pos + ARMOR_LEN] = gear.dye2
            for old, new in ((owner.main_weapon, gear.main_weapon), (owner.off_weapon, gear.off_weapon)):
                if any(old):
                    for pos in find_all(body, old):
                        edits[seg.offset + pos] = new
        touched += bool(owners)
    return edits, touched


def _write_gear(out: bytearray, base: int, gear: JobGear, main: int, off: int, armor: int, dye2: int,
                glasses: int) -> None:
    out[base + main:base + main + 8] = gear.main_weapon
    out[base + off:base + off + 8] = gear.off_weapon
    out[base + armor:base + armor + ARMOR_LEN] = gear.armor
    out[base + dye2:base + dye2 + DYE2_LEN] = gear.dye2
    out[base + glasses:base + glasses + 2] = gear.glasses


def _gear_matches(buf: bytes, base: int, gear: JobGear, main: int, off: int, armor: int, dye2: int) -> bool:
    return (buf[base + main:base + main + 8] == gear.main_weapon and buf[base + off:base + off + 8] == gear.off_weapon
            and buf[base + armor:base + armor + ARMOR_LEN] == gear.armor
            and buf[base + dye2:base + dye2 + DYE2_LEN] == gear.dye2)


def _equip_job(buf: bytes, seg: Segment, by_oid: dict[int, Player]) -> int | None:
    if (p := by_oid.get(seg.oid)) is not None:
        return p.job
    return buf[seg.offset + EQUIP_JOB] if _is_player_oid(seg.oid) else None


def _gear_for_equip(buf: bytes, seg: Segment, by_oid: dict[int, Player], gears: dict[int, JobGear]) -> JobGear:
    if (p := by_oid.get(seg.oid)) is not None and p.cid in gears:
        return gears[p.cid]
    return job_gear(_equip_job(buf, seg, by_oid) or 0)


def _same_job_ranks(players: tuple[Player, ...]) -> dict[int, int | None]:
    """队内同职业 >=2 人时按出现顺序分配 1-based 序号，唯一职业为 None。"""
    counts: dict[int, int] = {}
    for p in players:
        counts[p.job] = counts.get(p.job, 0) + 1
    seen: dict[int, int] = {}
    ranks: dict[int, int | None] = {}
    for p in players:
        if counts[p.job] > 1:
            seen[p.job] = seen.get(p.job, 0) + 1
            ranks[p.cid] = seen[p.job]
        else:
            ranks[p.cid] = None
    return ranks


def sanitize(data: bytes, options: SanitizeOptions = SanitizeOptions()) -> tuple[bytes, SanitizeReport]:
    """返回 (脱敏后字节, 报告)。任何探测或回扫失败都抛 ReplayError。"""
    if not 0 <= options.world <= 0xFFFF:
        raise ReplayError("--world 超出 u16 范围")
    if not 0 <= options.timestamp <= 0xFFFFFFFF:
        raise ReplayError("--timestamp 超出 u32 范围")
    buf = bytes(data)
    replay = parse_replay(buf)
    layout = detect_layout(buf, replay, options.overrides)
    party = layout.party
    if party is not None and party.world_off is None and not options.keep_world:
        raise ReplayError(f"PartyList {fmt_op(party.opcode)} 中无法交叉核对 World 偏移；可用 --keep-world 排错")
    unresolved_wps = [wp for wp in layout.world_packets if wp.world_off is None]
    if unresolved_wps and not options.keep_world:
        ops = ", ".join(fmt_op(wp.opcode) for wp in unresolved_wps)
        raise ReplayError(f"事件封包 {ops} 中存在多个 World 偏移候选无法唯一确定；可用 --keep-world 排错")
    ids = _collect_identities(buf, replay, layout)
    by_cid, by_oid = layout.by_cid(), layout.by_oid()
    ranks = _same_job_ranks(layout.players)
    report = SanitizeReport(layout=layout, names=len(ids.names))

    targets: dict[int, bytes] = {}
    gears: dict[int, JobGear] = {}
    if options.job_look:
        for p in layout.players:
            rank = ranks[p.cid]
            dye_id = same_job_dye(rank)[0] if rank is not None else 0
            gears[p.cid] = job_gear(p.job, dye=dye_id)
            targets[p.cid] = anonymize_customize(p.customize, options.keep_race)
    npc_edits, report.npc_segments = (
        _plan_npc_edits(buf, replay, layout, targets, gears) if options.job_look else ({}, 0))

    out = bytearray(buf)
    ds, de = DATA_START, replay.data_end

    # 1. 按值替换：姓名（长度降序，先 name\0 再裸名）、ContentId、AccountId、PartyId
    ordered = sorted(enumerate(ids.names), key=lambda item: -len(item[1]))
    player_by_name = {p.name: p for p in layout.players}
    fakes: dict[bytes, bytes] = {}
    used_fakes: set[bytes] = set()
    for i, name in enumerate(ids.names):
        p = player_by_name.get(name)
        fake = fake_name(i, len(name), ids.names, job=p.job if p else None,
                         job_rank=ranks[p.cid] if p else None, used=used_fakes)
        fakes[name] = fake
        used_fakes.add(fake)
    for p in layout.players:
        if (rank := ranks[p.cid]) is not None:
            label = fakes[p.name].decode("ascii")
            report.same_job_labels.append(f"{label}({same_job_dye(rank)[1]})" if options.job_look else label)
    hits = {name: replace_all(out, name + b"\0", fakes[name].ljust(len(name) + 1, b"\0"), ds, de)
            for _, name in ordered}
    report.name_hits = [hits[name] for name in ids.names]
    report.bare_name_hits = sum(replace_all(out, name, fakes[name].ljust(len(name), b" "), ds, de)
                                for _, name in ordered)
    if not options.keep_cid:
        report.cid_hits = [replace_all(out, q8(cid), q8(_fresh_fake(FAKE_CID_BASE, i, ids.cids)), ds, de)
                           for i, cid in enumerate(ids.cids)]
    if not options.keep_account:
        report.account_hits = [replace_all(out, q8(acc), q8(_fresh_fake(FAKE_ACCOUNT_BASE, i, ids.accounts)), ds, de)
                               for i, acc in enumerate(ids.accounts)]
    report.party_id_hits = [replace_all(out, q8(pid), q8(FAKE_PARTY_IDS[k]), ds, de) for pid, k in ids.party_ids]

    # 2. PlayerSpawn 原地覆写
    world = struct.pack("<H", options.world)
    world_fields = 0
    spawn_segs = _segments_of(replay, layout.spawn_op)
    for seg in spawn_segs:
        b = seg.offset
        cid = u64(buf, b + SPAWN_CID)
        if not options.keep_world:
            out[b + SPAWN_CURRENT_WORLD:b + SPAWN_CURRENT_WORLD + 2] = world
            out[b + SPAWN_HOME_WORLD:b + SPAWN_HOME_WORLD + 2] = world
            world_fields += 2
        out[b + SPAWN_TITLE:b + SPAWN_TITLE + 2] = b"\0\0"
        out[b + SPAWN_GC] = 0
        out[b + SPAWN_GC_RANK] = 0
        out[b + SPAWN_ONLINE_STATUS] = ONLINE_STATUS_IN_DUTY
        out[b + SPAWN_GLASSES:b + SPAWN_GLASSES + 2] = b"\0\0"
        if options.job_look:
            _write_gear(out, b, gears[cid], SPAWN_WEAPON_MAIN, SPAWN_WEAPON_OFF, SPAWN_ARMOR, SPAWN_DYE2, SPAWN_GLASSES)
            out[b + SPAWN_CUSTOMIZE:b + SPAWN_CUSTOMIZE + CUSTOMIZE_LEN] = targets[cid]
    report.spawn_segments = len(spawn_segs)

    # 3. PartyList 槽位 World & 单人身份事件包（如 Countdown）World
    party_segs = _segments_of(replay, party.opcode if party else None)
    if party is not None and party.world_off is not None and not options.keep_world:
        for seg in party_segs:
            for base in party.slot_bases():
                s = seg.offset + base
                if u64(buf, s + party.cid_off):
                    out[s + party.world_off:s + party.world_off + 2] = world
                    world_fields += 1
    wp_segs = 0
    if not options.keep_world:
        for wp in layout.world_packets:
            if wp.world_off is None:
                continue
            for seg in _segments_of(replay, wp.opcode):
                if u64(buf, seg.offset + wp.cid_off):
                    out[seg.offset + wp.world_off:seg.offset + wp.world_off + 2] = world
                    world_fields += 1
                    wp_segs += 1
    report.world_packet_segments = wp_segs
    report.world_fields = None if options.keep_world else world_fields

    # 4. Banner：清自定义铭牌、装备 ItemId、染色/眼镜；job-look 时覆写匿名化脸
    banner_segs = _segments_of(replay, layout.banner_op)
    banner_slots = 0
    for seg in banner_segs:
        for k in range(BANNER_SLOTS):
            s = seg.offset + k * BANNER_SLOT
            cid = u64(buf, s + BANNER_CID)
            if not options.keep_banner:
                out[s + BANNER_FLAGS] &= ~BANNER_FLAG_CUSTOM & 0xFF
                for lo, hi in (BANNER_PORTRAIT, BANNER_ITEMS, BANNER_PAD, BANNER_TAIL):
                    out[s + lo:s + hi] = bytes(hi - lo)
                banner_slots += bool(cid)
            if options.job_look and cid:
                own = bytes(buf[s + BANNER_CUSTOMIZE:s + BANNER_CUSTOMIZE + CUSTOMIZE_LEN])
                face = targets[cid] if cid in targets else anonymize_customize(own, options.keep_race)
                out[s + BANNER_CUSTOMIZE:s + BANNER_CUSTOMIZE + CUSTOMIZE_LEN] = face
    report.banner_slots = None if options.keep_banner else banner_slots

    # 5. ModelEquip：清眼镜；job-look 时按 oid -> 玩家专属模板（含同职业染色）覆写
    equip_segs = [s for s in _segments_of(replay, layout.equip_op) if _equip_job(buf, s, by_oid) is not None]
    for seg in equip_segs:
        out[seg.offset + EQUIP_GLASSES:seg.offset + EQUIP_GLASSES + 2] = b"\0\0"
        if options.job_look:
            gear = _gear_for_equip(buf, seg, by_oid, gears)
            _write_gear(out, seg.offset, gear, EQUIP_WEAPON_MAIN, EQUIP_WEAPON_OFF, EQUIP_ARMOR, EQUIP_DYE2,
                        EQUIP_GLASSES)
    report.equip_segments = len(equip_segs)

    # 6. 玩家衍生 NPC
    for pos, new in npc_edits.items():
        out[pos:pos + len(new)] = new

    # 7. 文件头
    struct.pack_into("<I", out, HDR_TIMESTAMP, options.header_timestamp)
    struct.pack_into("<Q", out, HDR_LOCAL_CID, 0)

    problems = verify(buf, out, replay, layout, ids, options, targets, gears)
    if problems:
        raise ReplayError("回扫校验失败，未写出任何文件：" + "；".join(problems))

    fake_set = set(fakes.values())
    report.leftover_latin = len({m.group() for m in LATIN_NAME_IN_DATA.finditer(out, ds, de)} - fake_set)
    return bytes(out), report


def verify(orig: bytes, out: bytearray, replay: Replay, layout: Layout, ids: _Identities, options: SanitizeOptions,
           targets: dict[int, bytes], gears: dict[int, JobGear]) -> list[str]:
    """fail-closed 多层回扫；返回问题列表（不含任何原始值）。"""
    problems: list[str] = []
    whole = bytes(out)
    if len(whole) != len(orig):
        problems.append(f"输出长度 {len(whole)} != 输入 {len(orig)}")
        return problems
    try:
        new_replay = parse_replay(whole)
    except ReplayError as exc:
        return problems + [f"输出 segment 链损坏：{exc}"]
    if [(s.opcode, s.length, s.ms, s.oid, s.offset) for s in new_replay.segments] != \
            [(s.opcode, s.length, s.ms, s.oid, s.offset) for s in replay.segments]:
        problems.append("输出 segment 头与输入不一致")
    if whole[:len(MAGIC)] != MAGIC or u64(whole, HDR_LOCAL_CID) != 0 \
            or struct.unpack_from("<I", whole, HDR_TIMESTAMP)[0] != options.header_timestamp:
        problems.append("文件头 localCID / timestamp 未按预期改写")

    def scan(label: str, needles: Iterable[bytes]) -> None:
        left = sum(1 for n in needles if n in whole)
        if left:
            problems.append(f"全文件仍检出 {left} 个原始{label}")

    scan("姓名", ids.names)
    if not options.keep_cid:
        scan(" ContentId", (q8(c) for c in ids.cids))
    if not options.keep_account:
        scan(" AccountId", (q8(a) for a in ids.accounts))
    scan(" PartyId", (q8(pid) for pid, _ in ids.party_ids))

    world = options.world
    bad_spawn = 0
    for seg in replay.segments:
        if seg.opcode != layout.spawn_op:
            continue
        b = seg.offset
        cid = u64(orig, b + SPAWN_CID)
        ok = (u16(whole, b + SPAWN_TITLE) == 0 and whole[b + SPAWN_GC] == 0 and whole[b + SPAWN_GC_RANK] == 0
              and u16(whole, b + SPAWN_GLASSES) == 0 and whole[b + SPAWN_ONLINE_STATUS] == ONLINE_STATUS_IN_DUTY)
        if not options.keep_world:
            ok &= u16(whole, b + SPAWN_CURRENT_WORLD) == world and u16(whole, b + SPAWN_HOME_WORLD) == world
        if options.job_look:
            ok &= _gear_matches(whole, b, gears[cid], SPAWN_WEAPON_MAIN, SPAWN_WEAPON_OFF, SPAWN_ARMOR, SPAWN_DYE2)
            ok &= whole[b + SPAWN_CUSTOMIZE:b + SPAWN_CUSTOMIZE + CUSTOMIZE_LEN] == targets[cid]
        bad_spawn += not ok
    if bad_spawn:
        problems.append(f"{bad_spawn} 个 PlayerSpawn 的 World/Title/GC/眼镜/在线状态/外观未按预期改写")

    party = layout.party
    if party is not None and party.world_off is not None and not options.keep_world:
        bad = sum(1 for seg in replay.segments if seg.opcode == party.opcode for base in party.slot_bases()
                  if u64(whole, seg.offset + base + party.cid_off)
                  and u16(whole, seg.offset + base + party.world_off) != world)
        if bad:
            problems.append(f"{bad} 个 PartyList 槽位 World 未更新")

    if not options.keep_world:
        for wp in layout.world_packets:
            if wp.world_off is None:
                continue
            bad = sum(1 for seg in replay.segments if seg.opcode == wp.opcode
                      if u64(orig, seg.offset + wp.cid_off)
                      and u16(whole, seg.offset + wp.world_off) != world)
            if bad:
                problems.append(f"事件封包 {fmt_op(wp.opcode)} 有 {bad} 个段 World 未更新")

    if layout.banner_op is not None and not options.keep_banner:
        lo, hi = BANNER_PORTRAIT
        bad = sum(1 for seg in replay.segments if seg.opcode == layout.banner_op for k in range(BANNER_SLOTS)
                  if any(whole[seg.offset + k * BANNER_SLOT + lo:seg.offset + k * BANNER_SLOT + hi])
                  or whole[seg.offset + k * BANNER_SLOT + BANNER_FLAGS] & BANNER_FLAG_CUSTOM)
        if bad:
            problems.append(f"{bad} 个 Banner 槽位自定义铭牌未清零")

    if layout.equip_op is not None:
        by_oid = layout.by_oid()
        bad = 0
        for seg in replay.segments:
            if seg.opcode != layout.equip_op or _equip_job(orig, seg, by_oid) is None:
                continue
            ok = u16(whole, seg.offset + EQUIP_GLASSES) == 0
            if options.job_look:
                ok &= _gear_matches(whole, seg.offset, _gear_for_equip(orig, seg, by_oid, gears),
                                    EQUIP_WEAPON_MAIN, EQUIP_WEAPON_OFF, EQUIP_ARMOR, EQUIP_DYE2)
            bad += not ok
        if bad:
            problems.append(f"{bad} 个 ModelEquip 未按职业模板覆写")

    if options.job_look:
        written = set(targets.values())
        scan(" CustomizeData", {p.customize for p in layout.players} - written)
    return problems
