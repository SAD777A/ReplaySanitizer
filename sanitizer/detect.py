"""8 人本封包自动探测：不写死 opcode，按结构特征识别 PlayerSpawn / PartyList / Banner / ModelEquip。

探测顺序：先由 PlayerSpawn 得到已知玩家集合（ContentId、AccountId、姓名、EntityId、ClassJob、World、外貌），
再用这些已知值交叉定位其余封包。任何冲突或找不到 PlayerSpawn 都抛 ReplayError（fail-closed）。
"""
from __future__ import annotations

import re
import unicodedata
from collections import defaultdict
from dataclasses import dataclass
from functools import reduce
from math import gcd

from .format import (
    ARMOR_LEN, BANNER_ACCOUNT, BANNER_CID, BANNER_CUSTOMIZE, BANNER_LEN, BANNER_SLOT, BANNER_SLOTS,
    COUNTDOWN_DEFAULT_ACCOUNT, COUNTDOWN_DEFAULT_CID, COUNTDOWN_DEFAULT_ENTITY, COUNTDOWN_DEFAULT_NAME,
    COUNTDOWN_DEFAULT_WORLD, CUSTOMIZE_LEN, DYE2_LEN, EQUIP_JOB,
    EQUIP_LEN, NAME_FIELD, PARTY_DEFAULT_WORLD, PARTY_ID_LEN, SPAWN_ACCOUNT, SPAWN_ARMOR, SPAWN_CID,
    SPAWN_CURRENT_WORLD, SPAWN_CUSTOMIZE, SPAWN_DYE2, SPAWN_HOME_WORLD, SPAWN_JOB, SPAWN_MIN_LEN, SPAWN_NAME,
    SPAWN_WEAPON_MAIN, SPAWN_WEAPON_OFF, PLAYER_OID_MAX, PLAYER_OID_MIN, Replay, ReplayError, Segment, d4, find_all,
    q8, read_cstr, u16, u32, u64,
)

LATIN_NAME = re.compile(rb"[A-Z][a-z'\-]{1,14} [A-Z][a-z'\-]{1,14}")
PARTY_MIN_STRIDE = 48  # 至少容纳 name[32] + ContentId


def is_valid_name(raw: bytes) -> bool:
    """角色名：UTF-8、2..31 字节、无控制字符、首尾无空白（兼容国际服 `First Last` 与国服中文名）。"""
    if not 2 <= len(raw) <= NAME_FIELD - 1:
        return False
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError:
        return False
    if text != text.strip():
        return False
    return not any(unicodedata.category(ch) in ("Cc", "Cf", "Zl", "Zp") for ch in text)


def fmt_op(op: int | None) -> str:
    return "未找到" if op is None else f"0x{op:04X}"


@dataclass(frozen=True)
class OpcodeOverrides:
    spawn: int | None = None
    party: int | None = None
    banner: int | None = None
    equip: int | None = None


@dataclass(frozen=True)
class Player:
    cid: int
    account_id: int
    name: bytes
    entity_id: int
    job: int
    home_world: int
    current_world: int
    customize: bytes
    main_weapon: bytes
    off_weapon: bytes
    armor: bytes
    dye2: bytes


@dataclass(frozen=True)
class PartyLayout:
    opcode: int
    length: int
    stride: int
    slots: int
    name_off: int
    cid_off: int
    world_off: int | None  # None：无法交叉核对 World 偏移
    party_id_off: int | None  # 尾部 16B PartyId 起点；尾部不足 16B 时为 None

    def slot_bases(self) -> range:
        return range(0, self.slots * self.stride, self.stride)


@dataclass(frozen=True)
class WorldPacketLayout:
    opcode: int
    length: int
    cid_off: int
    name_off: int
    world_off: int | None  # None：无法唯一安全确定 World 偏移（空交集冲突或多候选模糊）
    account_off: int | None = None  # 命中的 AccountId 偏移（用于提取未在 Spawn 出现的玩家 AccountId）


@dataclass(frozen=True)
class Layout:
    spawn_op: int
    players: tuple[Player, ...]
    party: PartyLayout | None
    banner_op: int | None
    equip_op: int | None
    world_packets: tuple[WorldPacketLayout, ...] = ()

    def by_cid(self) -> dict[int, Player]:
        return {p.cid: p for p in self.players}

    def by_oid(self) -> dict[int, Player]:
        return {p.entity_id: p for p in self.players}

    def known_ops(self) -> set[int]:
        ops = {self.spawn_op, self.banner_op, self.equip_op, self.party.opcode if self.party else None}
        ops.update(wp.opcode for wp in self.world_packets)
        return {op for op in ops if op is not None}


def group_segments(replay: Replay) -> dict[int, list[Segment]]:
    groups: dict[int, list[Segment]] = defaultdict(list)
    for seg in replay.segments:
        groups[seg.opcode].append(seg)
    return groups


# ---------- PlayerSpawn ----------

def parse_spawn(buf: bytes, seg: Segment, jobs: set[int]) -> Player | None:
    if seg.length < SPAWN_MIN_LEN:
        return None
    b = seg.offset
    cid = u64(buf, b + SPAWN_CID)
    name = read_cstr(buf, b + SPAWN_NAME)
    job = buf[b + SPAWN_JOB]
    if cid == 0 or name is None or not is_valid_name(name) or job == 0 or (jobs and job not in jobs):
        return None
    return Player(
        cid=cid, account_id=u64(buf, b + SPAWN_ACCOUNT), name=name, entity_id=seg.oid, job=job,
        home_world=u16(buf, b + SPAWN_HOME_WORLD), current_world=u16(buf, b + SPAWN_CURRENT_WORLD),
        customize=bytes(buf[b + SPAWN_CUSTOMIZE:b + SPAWN_CUSTOMIZE + CUSTOMIZE_LEN]),
        main_weapon=bytes(buf[b + SPAWN_WEAPON_MAIN:b + SPAWN_WEAPON_MAIN + 8]),
        off_weapon=bytes(buf[b + SPAWN_WEAPON_OFF:b + SPAWN_WEAPON_OFF + 8]),
        armor=bytes(buf[b + SPAWN_ARMOR:b + SPAWN_ARMOR + ARMOR_LEN]),
        dye2=bytes(buf[b + SPAWN_DYE2:b + SPAWN_DYE2 + DYE2_LEN]),
    )


def unique_players(parsed: list[Player]) -> tuple[Player, ...]:
    """合并重复 spawn；同一 CID / 姓名 / EntityId 映射不一致时视为自相矛盾。"""
    by_cid: dict[int, Player] = {}
    name_owner: dict[bytes, int] = {}
    oid_owner: dict[int, int] = {}
    for p in parsed:
        first = by_cid.setdefault(p.cid, p)
        if (first.name, first.account_id, first.job) != (p.name, p.account_id, p.job):
            raise ReplayError("PlayerSpawn 自相矛盾：同一 ContentId 的姓名 / AccountId / ClassJob 不一致")
        if name_owner.setdefault(p.name, p.cid) != p.cid:
            raise ReplayError("PlayerSpawn 自相矛盾：同一姓名对应多个 ContentId")
        if oid_owner.setdefault(p.entity_id, p.cid) != p.cid:
            raise ReplayError("PlayerSpawn 自相矛盾：同一 EntityId 对应多个 ContentId")
    return tuple(by_cid.values())


def detect_spawn(buf: bytes, replay: Replay, groups: dict[int, list[Segment]],
                 override: int | None) -> tuple[int, tuple[Player, ...]]:
    jobs = {j for j in replay.header.jobs if j}

    def evaluate(op: int) -> list[Player] | None:
        out: list[Player] = []
        for seg in groups.get(op, ()):
            if (p := parse_spawn(buf, seg, jobs)) is None:
                return None
            out.append(p)
        return out or None

    if override is not None:
        parsed = evaluate(override)
        if parsed is None:
            raise ReplayError(f"--spawn-op {fmt_op(override)} 的 segment 不符合 PlayerSpawn 布局")
        return override, unique_players(parsed)

    cands = {op: parsed for op, segs in groups.items()
             if all(s.length >= SPAWN_MIN_LEN for s in segs) and (parsed := evaluate(op))}
    if not cands:
        raise ReplayError("未识别到 PlayerSpawn，无法确定玩家身份；可用 --spawn-op 指定")
    if len(cands) > 1:
        raise ReplayError("PlayerSpawn 探测冲突：" + ", ".join(fmt_op(op) for op in sorted(cands)) + "；请用 --spawn-op 指定")
    op, parsed = next(iter(cands.items()))
    return op, unique_players(parsed)


# ---------- PartyList ----------

@dataclass(frozen=True)
class _PartyProbe:
    length: int
    stride: int
    cid_off: int
    name_off: int
    world_cands: frozenset[int]


def _intersect(sets: list[set[int]]) -> set[int]:
    return set.intersection(*sets) if sets else set()


def probe_party(buf: bytes, seg: Segment, by_cid: dict[int, Player], stride: int | None = None) -> _PartyProbe | None:
    """按已知 ContentId 命中位置推槽位布局；stride 省略时取命中间距的最大公约数，给定时须整除该值。"""
    body = bytes(buf[seg.offset:seg.end])
    hits = sorted((pos, cid) for cid in by_cid for pos in find_all(body, q8(cid)))
    if len(hits) < 2:
        return None
    step = reduce(gcd, (b[0] - a[0] for a, b in zip(hits, hits[1:])))
    if stride is None:
        stride = step
    if stride < PARTY_MIN_STRIDE or step % stride:
        return None
    cid_off = hits[0][0] % stride
    slots = seg.length // stride
    if cid_off + 8 > stride or hits[-1][0] + 8 > slots * stride:
        return None

    name_sets: list[set[int]] = []
    for pos, cid in hits:
        base = pos - cid_off
        needle = by_cid[cid].name + b"\0"
        name_sets.append({p - base for p in find_all(body, needle, base, base + stride)
                          if p - base + NAME_FIELD <= stride})
    names = _intersect(name_sets)
    if not names:
        return None
    name_off = min(names)

    reserved = set(range(name_off, name_off + NAME_FIELD)) | set(range(cid_off, cid_off + 8))
    world_sets: list[set[int]] = []
    for pos, cid in hits:
        p = by_cid[cid]
        base = pos - cid_off
        world_sets.append({o for o in range(stride - 1)
                           if o not in reserved and o + 1 not in reserved
                           and u16(body, base + o) in (p.home_world, p.current_world)})
    worlds = _intersect(world_sets)
    return _PartyProbe(seg.length, stride, cid_off, name_off, frozenset(worlds))


def _probe_party_all(buf: bytes, segs: list[Segment], by_cid: dict[int, Player],
                     stride: int | None = None) -> list[_PartyProbe]:
    return [pr for seg in segs if (pr := probe_party(buf, seg, by_cid, stride)) is not None]


def _finer_party_slots_found(buf: bytes, segs: list[Segment], stride: int, cid_off: int, name_off: int,
                             coarse: int) -> bool:
    """按更细的 stride 切槽：所有 ContentId 非零的槽都必须带合法姓名，且至少有一个这样的槽不在 coarse 网格上。"""
    found = False
    for seg in segs:
        for k in range(seg.length // stride):
            s = seg.offset + k * stride
            if not u64(buf, s + cid_off):
                continue
            name = read_cstr(buf, s + name_off)
            if not name or not is_valid_name(name):
                return False
            found |= (k * stride) % coarse != 0
    return found


def _refine_party_stride(buf: bytes, segs: list[Segment], by_cid: dict[int, Player],
                         probes: list[_PartyProbe]) -> list[_PartyProbe]:
    """已知队员恰好隔槽排列时，命中间距是真实槽距的整数倍，中间的陌生队员槽会被跳过。
    先把各段统一到槽距的最大公约数，再逐级尝试更细的约数：只有新增出来的槽里确有合法 ContentId + 姓名、
    且所有非空槽都自洽时才采用。"""
    stride = reduce(gcd, (pr.stride for pr in probes))
    if any(pr.stride != stride for pr in probes):
        regrid = _probe_party_all(buf, segs, by_cid, stride)
        if len(regrid) != len(probes):
            return probes  # 统一不了就保留原结果，交给后续一致性检查 fail-closed
        probes = regrid
    while True:
        for finer in range(stride // 2, PARTY_MIN_STRIDE - 1, -1):
            if stride % finer:
                continue
            cand = _probe_party_all(buf, segs, by_cid, finer)
            offs = {(pr.cid_off, pr.name_off) for pr in cand}
            if len(cand) != len(probes) or len(offs) != 1:
                continue
            cid_off, name_off = offs.pop()
            if _finer_party_slots_found(buf, segs, finer, cid_off, name_off, stride):
                probes, stride = cand, finer
                break
        else:
            return probes


def detect_party(buf: bytes, groups: dict[int, list[Segment]], spawn_op: int, by_cid: dict[int, Player],
                 override: int | None) -> PartyLayout | None:
    ops = [override] if override is not None else [op for op in groups if op != spawn_op]
    cands: dict[int, list[_PartyProbe]] = {}
    for op in ops:
        segs = [seg for seg in groups.get(op, ()) if seg.length >= 2 * PARTY_MIN_STRIDE]
        probes = _probe_party_all(buf, segs, by_cid)
        if probes:
            cands[op] = _refine_party_stride(buf, segs, by_cid, probes)
    if override is not None and not cands:
        raise ReplayError(f"--party-op {fmt_op(override)} 中找不到含已知 ContentId / 姓名的固定步长槽位")
    if not cands:
        return None
    if len(cands) > 1:
        raise ReplayError("PartyList 探测冲突：" + ", ".join(fmt_op(op) for op in sorted(cands)) + "；请用 --party-op 指定")

    op, probes = next(iter(cands.items()))
    shapes = {(pr.length, pr.stride, pr.cid_off, pr.name_off) for pr in probes}
    if len(shapes) != 1:
        raise ReplayError(f"PartyList {fmt_op(op)} 的槽位布局在不同 segment 间不一致")
    length, stride, cid_off, name_off = shapes.pop()
    if any(seg.length != length for seg in groups[op]):
        raise ReplayError(f"PartyList {fmt_op(op)} 存在长度不是 {length} 的 segment，无法安全处理")

    worlds = _intersect([set(pr.world_cands) for pr in probes])
    if PARTY_DEFAULT_WORLD in worlds:
        world_off: int | None = PARTY_DEFAULT_WORLD
    elif len(worlds) == 1:
        world_off = worlds.pop()
    else:
        world_off = None
    slots = length // stride
    tail = length - slots * stride
    return PartyLayout(op, length, stride, slots, name_off, cid_off, world_off,
                       slots * stride if tail >= PARTY_ID_LEN else None)


# ---------- Banner ----------

def banner_matches(buf: bytes, seg: Segment, by_cid: dict[int, Player]) -> int:
    hits = 0
    for k in range(BANNER_SLOTS):
        s = seg.offset + k * BANNER_SLOT
        p = by_cid.get(u64(buf, s + BANNER_CID))
        if p and u64(buf, s + BANNER_ACCOUNT) == p.account_id \
                and bytes(buf[s + BANNER_CUSTOMIZE:s + BANNER_CUSTOMIZE + CUSTOMIZE_LEN]) == p.customize:
            hits += 1
    return hits


def detect_banner(buf: bytes, groups: dict[int, list[Segment]], skip: set[int], by_cid: dict[int, Player],
                  override: int | None) -> int | None:
    if override is not None:
        segs = groups.get(override)
        if not segs or any(s.length != BANNER_LEN for s in segs):
            raise ReplayError(f"--banner-op {fmt_op(override)} 的 segment 长度不是 {BANNER_LEN}")
        if max(banner_matches(buf, s, by_cid) for s in segs) < 1:
            raise ReplayError(f"--banner-op {fmt_op(override)} 中未命中任何已知玩家，不像 Banner")
        return override
    need = min(2, len(by_cid))
    cands = [op for op, segs in groups.items()
             if op not in skip and all(s.length == BANNER_LEN for s in segs)
             and max(banner_matches(buf, s, by_cid) for s in segs) >= need]
    if len(cands) > 1:
        raise ReplayError("Banner 探测冲突：" + ", ".join(fmt_op(op) for op in sorted(cands)) + "；请用 --banner-op 指定")
    return cands[0] if cands else None


# ---------- ModelEquip ----------

def equip_job_votes(buf: bytes, segs: list[Segment], by_oid: dict[int, Player]) -> tuple[int, int]:
    good = bad = 0
    for s in segs:
        if (p := by_oid.get(s.oid)) is not None:
            if buf[s.offset + EQUIP_JOB] == p.job:
                good += 1
            else:
                bad += 1
    return good, bad


def detect_equip(buf: bytes, groups: dict[int, list[Segment]], skip: set[int], by_oid: dict[int, Player],
                 override: int | None) -> int | None:
    if override is not None:
        segs = groups.get(override)
        if not segs or any(s.length != EQUIP_LEN for s in segs):
            raise ReplayError(f"--equip-op {fmt_op(override)} 的 segment 长度不是 {EQUIP_LEN}")
        good, bad = equip_job_votes(buf, segs, by_oid)
        if bad or good == 0:
            raise ReplayError(f"--equip-op {fmt_op(override)} 未命中有效玩家或 ClassJob 不一致，不像 ModelEquip")
        return override
    cands = []
    for op, segs in groups.items():
        if op in skip or any(s.length != EQUIP_LEN for s in segs):
            continue
        good, bad = equip_job_votes(buf, segs, by_oid)
        if good and not bad:
            cands.append(op)
    if len(cands) > 1:
        raise ReplayError("ModelEquip 探测冲突：" + ", ".join(fmt_op(op) for op in sorted(cands)) + "；请用 --equip-op 指定")
    return cands[0] if cands else None


# ---------- 单人身份事件包（如 Countdown / CountdownCancel） ----------

@dataclass(frozen=True)
class _KnownActor:
    cid: int
    name: bytes
    account_id: int
    entity_id: int
    worlds: frozenset[int]


@dataclass(frozen=True)
class _WorldPacketProbe:
    length: int
    cid_off: int
    name_off: int
    account_offs: frozenset[int]
    world_cands: frozenset[int]


def _collect_known_actors(buf: bytes, groups: dict[int, list[Segment]], players: tuple[Player, ...],
                          party: PartyLayout | None) -> dict[int, _KnownActor]:
    """合并 PlayerSpawn 与 PartyList 中的已知玩家，避免仅在 PartyList 出现的事件发起者被漏探。"""
    actors: dict[int, _KnownActor] = {
        p.cid: _KnownActor(p.cid, p.name, p.account_id, p.entity_id,
                           frozenset(w for w in (p.home_world, p.current_world) if w))
        for p in players
    }
    if party is None:
        return actors
    for seg in groups.get(party.opcode, ()):
        for base in party.slot_bases():
            s = seg.offset + base
            cid = u64(buf, s + party.cid_off)
            if not cid or cid in actors:
                continue
            name = read_cstr(buf, s + party.name_off)
            if not name or not is_valid_name(name):
                continue
            world = u16(buf, s + party.world_off) if party.world_off is not None else 0
            actors[cid] = _KnownActor(cid, name, 0, 0, frozenset({world}) if world else frozenset())
    return actors


def _add_countdown_shaped_actors(buf: bytes, groups: dict[int, list[Segment]], skip: set[int],
                                 actors: dict[int, _KnownActor]) -> None:
    """补充只出现在单人事件包里的陌生发起者：段内按默认 Countdown 布局同时具备非零 AccountId、非零 ContentId、
    玩家 EntityId 与合法姓名时，视为已知角色，让后续探测能识别并脱敏该 opcode。
    ContentId 须超过 32 位（真实值形如 0x0040_xxxx_xxxx_xxxx），避免把小整数误当身份全局替换。"""
    for op in sorted(groups):
        if op in skip:
            continue
        for seg in groups[op]:
            if seg.length < COUNTDOWN_DEFAULT_NAME + 3:
                continue
            b = seg.offset
            acc, cid = u64(buf, b + COUNTDOWN_DEFAULT_ACCOUNT), u64(buf, b + COUNTDOWN_DEFAULT_CID)
            oid = u32(buf, b + COUNTDOWN_DEFAULT_ENTITY)
            if not acc or cid <= 0xFFFFFFFF or cid in actors or not PLAYER_OID_MIN <= oid < PLAYER_OID_MAX:
                continue
            name = read_cstr(buf, b + COUNTDOWN_DEFAULT_NAME, min(NAME_FIELD, seg.length - COUNTDOWN_DEFAULT_NAME))
            if not name or not is_valid_name(name):
                continue
            world = u16(buf, b + COUNTDOWN_DEFAULT_WORLD)
            actors[cid] = _KnownActor(cid, name, acc, oid, frozenset({world}) if world else frozenset())


def _probe_world_packet(buf: bytes, seg: Segment, actors: dict[int, _KnownActor]) -> _WorldPacketProbe | None:
    if seg.length < 32:
        return None
    body = bytes(buf[seg.offset:seg.end])
    hits = [(pos, cid) for cid in actors for pos in find_all(body, q8(cid))]
    if len(hits) != 1:
        return None
    cid_off, cid = hits[0]
    actor = actors[cid]
    cid_span = set(range(cid_off, cid_off + 8))

    needle = actor.name + b"\0"
    name_offs = [pos for pos in find_all(body, needle)
                 if not (set(range(pos, pos + len(needle))) & cid_span)]
    if not name_offs:
        return None
    name_off = name_offs[0]
    name_span = set(range(name_off, min(len(body), name_off + NAME_FIELD)))
    occupied = cid_span | name_span

    acc_offs = ([pos for pos in find_all(body, q8(actor.account_id))
                 if not (set(range(pos, pos + 8)) & occupied)] if actor.account_id else [])
    oid_offs = ([pos for pos in find_all(body, d4(actor.entity_id))
                 if pos % 4 == 0 and not (set(range(pos, pos + 4)) & occupied)] if actor.entity_id else [])
    # 若该角色仅来自 PartyList（无已知 AccountId/EntityId），允许以经典 Countdown 布局（cid+8 且含非零 u64 @0）或命中已知 World 佐证
    if not acc_offs and not oid_offs:
        has_countdown_hdr = cid_off == COUNTDOWN_DEFAULT_CID and u64(body, COUNTDOWN_DEFAULT_ACCOUNT) != 0
        if not has_countdown_hdr:
            return None
        acc_offs = [COUNTDOWN_DEFAULT_ACCOUNT]

    reserved = set(occupied)
    for pos in acc_offs:
        reserved.update(range(pos, pos + 8))
    for pos in oid_offs:
        reserved.update(range(pos, pos + 4))

    worlds = ({o for o in range(0, len(body) - 1, 2)
               if o not in reserved and o + 1 not in reserved and u16(body, o) in actor.worlds}
              if actor.worlds else set())
    return _WorldPacketProbe(seg.length, cid_off, name_off, frozenset(acc_offs), frozenset(worlds))


def detect_world_packets(buf: bytes, groups: dict[int, list[Segment]], skip: set[int],
                         actors: dict[int, _KnownActor]) -> tuple[WorldPacketLayout, ...]:
    found: list[WorldPacketLayout] = []
    for op in sorted(groups):
        if op in skip:
            continue
        segs = groups[op]
        probes = [pr for seg in segs if (pr := _probe_world_packet(buf, seg, actors)) is not None]
        if not probes:
            continue
        shapes = {(pr.length, pr.cid_off, pr.name_off) for pr in probes}
        if len(shapes) != 1:
            raise ReplayError(f"事件封包 {fmt_op(op)} 的身份字段布局在不同 segment 间不一致")
        length, cid_off, name_off = shapes.pop()
        if any(seg.length != length for seg in segs):
            raise ReplayError(f"事件封包 {fmt_op(op)} 存在长度不是 {length} 的 segment，无法安全处理")

        acc_sets = [set(pr.account_offs) for pr in probes if pr.account_offs]
        acc_common = _intersect(acc_sets) if acc_sets else set()
        if COUNTDOWN_DEFAULT_ACCOUNT in acc_common and cid_off == COUNTDOWN_DEFAULT_CID:
            account_off: int | None = COUNTDOWN_DEFAULT_ACCOUNT
        elif len(acc_common) == 1:
            account_off = next(iter(acc_common))
        else:
            account_off = None

        any_world_hit = any(pr.world_cands for pr in probes)
        is_countdown_shape = cid_off == COUNTDOWN_DEFAULT_CID and account_off == COUNTDOWN_DEFAULT_ACCOUNT
        worlds = _intersect([set(pr.world_cands) for pr in probes])
        if not worlds:
            # 区分“确实不含 World 字段的普通包”与“部分段命中过 World 或符合 Countdown 布局但跨段冲突”
            if not any_world_hit and not is_countdown_shape:
                continue
            world_off: int | None = None
        elif cid_off == COUNTDOWN_DEFAULT_CID and COUNTDOWN_DEFAULT_WORLD in worlds:
            world_off = COUNTDOWN_DEFAULT_WORLD
        elif len(worlds) == 1:
            world_off = next(iter(worlds))
        else:
            world_off = None
        found.append(WorldPacketLayout(op, length, cid_off, name_off, world_off, account_off))
    return tuple(found)


def detect_layout(buf: bytes, replay: Replay, overrides: OpcodeOverrides = OpcodeOverrides()) -> Layout:
    groups = group_segments(replay)
    spawn_op, players = detect_spawn(buf, replay, groups, overrides.spawn)
    by_cid = {p.cid: p for p in players}
    party = detect_party(buf, groups, spawn_op, by_cid, overrides.party)
    skip = {spawn_op} | ({party.opcode} if party else set())
    banner_op = detect_banner(buf, groups, skip, by_cid, overrides.banner)
    if banner_op is not None:
        skip.add(banner_op)
    equip_op = detect_equip(buf, groups, skip, {p.entity_id: p for p in players}, overrides.equip)
    if equip_op is not None:
        skip.add(equip_op)
    actors = _collect_known_actors(buf, groups, players, party)
    _add_countdown_shaped_actors(buf, groups, skip, actors)
    world_packets = detect_world_packets(buf, groups, skip, actors)
    return Layout(spawn_op, players, party, banner_op, equip_op, world_packets)
