"""只读扫描 FFXIV A Realm Recorded 录像（.dat）：文件头、章节、opcode 分布、自动探测结果与隐私体检摘要。

姓名、ContentId、AccountId 均遮罩输出；不写任何文件。
"""
from __future__ import annotations

import argparse
import re
import sys
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # python -I 不会把脚本目录加入 sys.path

from sanitizer.detect import Layout, OpcodeOverrides, detect_layout, fmt_op  # noqa: E402
from sanitizer.format import (  # noqa: E402
    BANNER_FLAG_CUSTOM, BANNER_FLAGS, BANNER_ITEMS, BANNER_PORTRAIT, BANNER_SLOT, BANNER_SLOTS, BANNER_CID,
    DATA_START, EQUIP_GLASSES, PLAYER_OID_MAX, PLAYER_OID_MIN, SPAWN_CID, SPAWN_GC, SPAWN_GLASSES,
    SPAWN_ONLINE_STATUS, SPAWN_TITLE,
    Replay, ReplayError, parse_replay, u16, u64,
)

LATIN_NAME = re.compile(rb"(?<![A-Za-z'\-])[A-Z][a-z'\-]{1,14} [A-Z][a-z'\-]{1,14}\x00")


def mask_name(raw: bytes) -> str:
    text = raw.decode("utf-8", errors="replace")
    return " ".join("*" if len(p) <= 1 else p[:1] + "*" * (len(p) - 1) for p in text.split(" "))


def mask_hex(value: int) -> str:
    return "0" if value == 0 else f"****{value & 0xFFFF:04X}"


def print_header(replay: Replay, size: int) -> None:
    h = replay.header
    print("== Header")
    print(f"format={h.version} os={h.os_type} build={h.build} size={size}")
    print(f"timestamp={h.timestamp} -> {datetime.fromtimestamp(h.timestamp, timezone.utc).isoformat()} (UTC)")
    print(f"totalMS={h.total_ms} displayedMS={h.displayed_ms} contentID={h.content_id} info=0b{h.info:03b}")
    print(f"localCID={mask_hex(h.local_cid)} jobs={list(h.jobs)} playerIndex={h.player_index} replayLength={h.replay_length}")
    print(f"== Chapters ({len(replay.chapters)}): " + ", ".join(f"t{c.type}@{c.ms}ms" for c in replay.chapters))


def print_segments(replay: Replay) -> None:
    segs = replay.segments
    ops = Counter(s.opcode for s in segs)
    op_bytes: Counter[int] = Counter()
    sample: dict[int, int] = {}
    for s in segs:
        op_bytes[s.opcode] += s.length
        sample.setdefault(s.opcode, s.length)
    ms = f"{segs[0].ms}..{segs[-1].ms}" if segs else "-"
    print(f"== Segments: {len(segs)}, ms {ms}, distinct opcodes={len(ops)}")
    for op, count in ops.most_common(20):
        print(f"  0x{op:04X}: {count:6d} {op_bytes[op]:9d} B  len={sample[op]}")
    players = {s.oid for s in segs if PLAYER_OID_MIN <= s.oid < PLAYER_OID_MAX}
    print(f"player-range objectIDs: {len(players)}")


def print_layout(buf: bytes, replay: Replay, layout: Layout) -> None:
    party = layout.party
    print("== 自动探测")
    print(f"PlayerSpawn={fmt_op(layout.spawn_op)} Banner={fmt_op(layout.banner_op)} ModelEquip={fmt_op(layout.equip_op)}")
    if party is None:
        print("PartyList=未找到")
    else:
        world = "无法核对" if party.world_off is None else f"+0x{party.world_off:X}"
        pid = "无" if party.party_id_off is None else f"@{party.party_id_off}"
        print(f"PartyList={fmt_op(party.opcode)} {party.slots}x{party.stride}B 尾部"
              f"{party.length - party.slots * party.stride}B name+{party.name_off} cid+{party.cid_off} world{world} PartyId{pid}")
    if layout.world_packets:
        parts = []
        for wp in layout.world_packets:
            cnt = sum(1 for s in replay.segments if s.opcode == wp.opcode)
            woff = "无法核对" if wp.world_off is None else f"+0x{wp.world_off:X}"
            parts.append(f"{fmt_op(wp.opcode)}({wp.length}B,cid+{wp.cid_off},name+{wp.name_off},world{woff},x{cnt})")
        print("WorldPacket=" + ", ".join(parts))

    print(f"== 玩家（{len(layout.players)}，已遮罩）")
    spawn_by_cid: dict[int, int] = {}
    for s in replay.segments:
        if s.opcode == layout.spawn_op:
            spawn_by_cid.setdefault(u64(buf, s.offset + SPAWN_CID), s.offset)
    for p in layout.players:
        b = spawn_by_cid[p.cid]
        print(f"  {mask_name(p.name):24s} job={p.job:2d} cid={mask_hex(p.cid)} account={mask_hex(p.account_id)} "
              f"world={p.home_world}/{p.current_world} title={u16(buf, b + SPAWN_TITLE)} gc={buf[b + SPAWN_GC]} "
              f"online=0x{buf[b + SPAWN_ONLINE_STATUS]:02X} glasses={u16(buf, b + SPAWN_GLASSES)}")

    if layout.banner_op is not None:
        custom = items = 0
        for s in replay.segments:
            if s.opcode != layout.banner_op:
                continue
            for k in range(BANNER_SLOTS):
                base = s.offset + k * BANNER_SLOT
                if not u64(buf, base + BANNER_CID):
                    continue
                lo, hi = BANNER_PORTRAIT
                custom += bool(buf[base + BANNER_FLAGS] & BANNER_FLAG_CUSTOM or any(buf[base + lo:base + hi]))
                lo, hi = BANNER_ITEMS
                items += any(buf[base + lo:base + hi])
        print(f"== Banner：自定义铭牌槽位={custom} 含装备 ItemId 槽位={items}")
    if layout.equip_op is not None:
        by_oid = layout.by_oid()
        segs = [s for s in replay.segments if s.opcode == layout.equip_op]
        mine = [s for s in segs if s.oid in by_oid]
        glasses = sum(1 for s in mine if u16(buf, s.offset + EQUIP_GLASSES))
        print(f"== ModelEquip：总数={len(segs)} 玩家={len(mine)} 涉及玩家={len({s.oid for s in mine})} 含眼镜={glasses}")


def print_leftovers(buf: bytes, replay: Replay) -> None:
    data = buf[DATA_START:replay.data_end]
    names = {m.group() for m in LATIN_NAME.finditer(data)}
    cids = {data[i:i + 8] for i in range(len(data) - 7)
            if data[i + 5:i + 8] == b"\x00\x40\x00" and data[i + 4] == 0 and any(data[i:i + 4])}
    print(f"== 启发式：'First Last\\0' 形状字符串={len(names)} ContentId 形状值(0x0040...)={len(cids)}")


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(errors="backslashreplace")
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("path")
    ap.add_argument("local_cid", nargs="?", help="可选：本机 ContentId 十六进制，统计其原始字节命中次数")
    for name in ("spawn", "party", "banner", "equip"):
        ap.add_argument(f"--{name}-op", type=lambda s: int(s, 0), default=None)
    args = ap.parse_args(argv)

    try:
        buf = Path(args.path).read_bytes()
        replay = parse_replay(buf)
    except (ReplayError, OSError) as exc:
        print(f"错误：{exc}", file=sys.stderr)
        return 1
    print_header(replay, len(buf))
    print_segments(replay)
    print_leftovers(buf, replay)
    if args.local_cid:
        print(f"本机 CID 原始字节全文件命中：{buf.count(int(args.local_cid, 16).to_bytes(8, 'little'))}")
    try:
        layout = detect_layout(buf, replay, OpcodeOverrides(args.spawn_op, args.party_op, args.banner_op, args.equip_op))
    except ReplayError as exc:
        print(f"探测失败：{exc}", file=sys.stderr)
        return 2
    print_layout(buf, replay, layout)
    return 0


if __name__ == "__main__":
    sys.exit(main())
