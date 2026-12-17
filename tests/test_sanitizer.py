"""离线测试：全部使用代码动态生成的合成 .dat 夹具，不读取任何真实录像。

运行：python -m unittest discover -s tests -v
"""
from __future__ import annotations

import contextlib
import io
import struct
import sys
import tempfile
import unittest
from dataclasses import dataclass, replace
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

import replay_sanitize  # noqa: E402
import replay_scan  # noqa: E402
from sanitizer.core import (  # noqa: E402
    DEBUG_TIMESTAMP, DEFAULT_TIMESTAMP, FAKE_PARTY_IDS, SanitizeOptions, fake_name, sanitize,
)
from sanitizer.detect import OpcodeOverrides, detect_layout, is_valid_name  # noqa: E402
from sanitizer.format import (  # noqa: E402
    BANNER_LEN, BANNER_SLOT, CHAPTER_OFFSET, DATA_START, HDR_LOCAL_CID, HDR_REPLAY_LENGTH, ONLINE_STATUS_IN_DUTY,
    SEGMENT_HEADER, ReplayError, build_replay, parse_replay, q8, u16, u64,
)
from sanitizer.job_looks import (  # noqa: E402
    JOB_ABBR, JOB_LOOKS, NEUTRAL_CUSTOMIZE_TAIL, SAME_JOB_DYES, UNIFORM_CUSTOMIZE, anonymize_customize, job_gear,
)

# 故意不用 7.57h 的真实 opcode，证明探测不依赖硬编码
SPAWN_OP, PARTY_OP, BANNER_OP, EQUIP_OP = 0x1234, 0x0456, 0x0789, 0x0ABC
COUNTDOWN_OP, CANCEL_OP = 0x0911, 0x0912
NPC_OP, COPY_OP, CHAT_OP, BIG_DECOY_OP, SMALL_DECOY_OP = 0x0DEF, 0x0333, 0x0444, 0x0555, 0x0666
NPC_OID = 0x40000001
PARTY_IDS = (0x1122334455667788, 0x0102030405060708)
PARTY_TAIL_INFO = bytes([8, 0, 0, 0, 1, 0, 0, 0])
NAMES = [b"Alice Smith", b"Bob Jones", b"Carol Ward", b"Dan Brown", b"Eve Stone", b"Frank Lowe", b"Gina Holt",
         b"Hank Moss"]
JOBS = [19, 24, 28, 30, 23, 25, 34, 38]  # PLD WHM SCH NIN BRD BLM SAM DNC
NIN = 3


@dataclass(frozen=True)
class FP:
    name: bytes
    cid: int
    account: int
    oid: int
    job: int
    home: int
    current: int
    customize: bytes
    main: bytes
    off: bytes
    armor: bytes
    dye2: bytes
    title: int = 321
    gc: int = 2
    rank: int = 7
    online: int = 0x1E
    glasses: int = 123


def make_player(i: int, name: bytes, job: int) -> FP:
    return FP(
        name=name, cid=0x0040000010000000 + i * 0x111 + 1, account=0x0011223300000000 + i * 0x77 + 5,
        oid=0x10000000 + 0x100 * i + 1, job=job, home=1042 + i, current=1100 + i,
        customize=bytes([1 + i % 8, i % 2, 1, 40 + i, 1 + i % 2] + [(i * 7 + k * 3) % 200 + 2 for k in range(21)]),
        main=q8(0x0002000000000000 + 0x1000 * (i + 1) + 1), off=q8(0x0002000000000000 + 0x1000 * (i + 1) + 2),
        armor=b"".join(struct.pack("<I", 0x01000000 * (i + 1) + 0x1000 * i + k + 1) for k in range(10)),
        dye2=bytes(i + 1 + k for k in range(10)),
    )


def make_players(names: list[bytes] = NAMES, jobs: list[int] = JOBS) -> list[FP]:
    return [make_player(i, n, j) for i, (n, j) in enumerate(zip(names, jobs))]


def spawn_body(p: FP) -> bytes:
    b = bytearray(664)
    b[0:8], b[8:16] = q8(p.account), q8(p.cid)
    struct.pack_into("<HxxHH", b, 0x10, p.title, p.current, p.home)
    b[0x19], b[0x1A] = p.gc, p.rank
    b[0x30:0x38], b[0x38:0x40] = p.main, p.off
    b[0x96], b[0x97], b[0x9E] = 90, p.job, p.online
    b[0x21C:0x244], b[0x244:0x24E] = p.armor, p.dye2
    struct.pack_into("<H", b, 0x24E, p.glasses)
    b[594:594 + len(p.name)] = p.name
    b[626:652] = p.customize
    return bytes(b)


def party_body(members: list[FP], world_of=lambda p: p.home, party_ids: tuple[int, int] = PARTY_IDS) -> bytes:
    b = bytearray(8 * 456 + 24)
    for k, m in enumerate(members):
        s = k * 456
        b[s:s + len(m.name)] = m.name
        b[s + 48:s + 56] = q8(m.cid)
        struct.pack_into("<H", b, s + 0x50, world_of(m))
        b[s + 0x58] = m.job
    b[3648:3672] = q8(party_ids[0]) + q8(party_ids[1]) + PARTY_TAIL_INFO
    return bytes(b)


def countdown_body(p: FP, secs: int = 10, world: int | None = None) -> bytes:
    b = bytearray(64)
    b[0:8], b[8:16] = q8(p.account), q8(p.cid)
    struct.pack_into("<IHH", b, 0x10, p.oid, p.home if world is None else world, secs)
    b[0x1B:0x1B + len(p.name)] = p.name
    return bytes(b)


def banner_body(players: list[FP]) -> bytes:
    b = bytearray(BANNER_LEN)
    for k, p in enumerate(players):
        s = k * BANNER_SLOT
        b[s:s + 8], b[s + 8:s + 16] = q8(p.account), q8(p.cid)
        b[s + 16], b[s + 17] = 0x03, p.job
        b[s + 18:s + 72] = bytes(range(1, 55))
        b[s + 72:s + 120] = b"".join(struct.pack("<I", 0x00010000 + 100 * k + j) for j in range(12))
        b[s + 120:s + 124] = b"\x09\x08\x07\x06"
        b[s + 124:s + 150] = p.customize
        b[s + 150:s + 176] = b"\xEE" * 26
    return bytes(b)


def equip_body(p: FP) -> bytes:
    b = bytearray(72)
    b[0:8], b[8:16] = p.main, p.off
    b[0x11] = p.job
    b[20:60], b[60:70] = p.armor, p.dye2
    struct.pack_into("<H", b, 70, p.glasses)
    return bytes(b)


NPC_MAIN, NPC_OFF, NPC_CUST, NPC_ARMOR = 0x20, 0x28, 0x60, 0x100


def npc_body(p: FP, with_gear: bool = True) -> bytes:
    b = bytearray(320)
    b[0:4] = b"\x05\x06\x07\x08"
    b[NPC_CUST:NPC_CUST + 26] = p.customize
    if with_gear:
        b[NPC_MAIN:NPC_MAIN + 8], b[NPC_OFF:NPC_OFF + 8] = p.main, p.off
        b[NPC_ARMOR:NPC_ARMOR + 40], b[NPC_ARMOR + 40:NPC_ARMOR + 50] = p.armor, p.dye2
    return bytes(b)


def make_replay(players: list[FP], *, party_members: list[FP] | None = None, party_world=lambda p: p.home,
                banner: bool = True, equip: bool = True, npc_owner: int | None = NIN, npc_gear: bool = True,
                extra: list[tuple[int, int, int, bytes]] = (), header_jobs: list[int] | None = None,
                local_cid: int | None = None, trailer: bytes = b"") -> bytes:
    segs: list[tuple[int, int, int, bytes]] = [
        (BIG_DECOY_OP, 0, 0x40000010, bytes(700)),
        (SMALL_DECOY_OP, 0, 0x40000011, bytes(72)),
    ]
    segs += [(SPAWN_OP, 100 + k, p.oid, spawn_body(p)) for k, p in enumerate(players)]
    segs.append((PARTY_OP, 200, players[0].oid, party_body(players if party_members is None else party_members,
                                                          party_world)))
    if banner:
        segs.append((BANNER_OP, 300, players[0].oid, banner_body(players)))
    if equip:
        segs += [(EQUIP_OP, 400 + k, p.oid, equip_body(p)) for k, p in enumerate(players[:4])]
    if npc_owner is not None:
        segs.append((NPC_OP, 500, NPC_OID, npc_body(players[npc_owner], npc_gear)))
    segs.append((COPY_OP, 600, players[0].oid, q8(players[0].cid) + q8(players[0].account)))
    segs += list(extra)
    segs.append((PARTY_OP, 700, players[0].oid, party_body(players if party_members is None else party_members,
                                                          party_world)))
    return build_replay(segs, jobs=header_jobs or [p.job for p in players][:8], player_index=0,
                        timestamp=1765000000, local_cid=players[0].cid if local_cid is None else local_cid,
                        build=14155597, content_id=1010, total_ms=123456,
                        chapters=[(1, 0, 0), (2, 100, 5000)], trailer=trailer)


def segs_of(data: bytes, op: int):
    return [s for s in parse_replay(data).segments if s.opcode == op]


# ---------------------------------------------------------------- format

class FormatTests(unittest.TestCase):
    def test_build_and_parse_roundtrip(self) -> None:
        players = make_players()
        data = make_replay(players)
        rp = parse_replay(data)
        h = rp.header
        self.assertEqual((h.build, h.timestamp, h.content_id, h.total_ms), (14155597, 1765000000, 1010, 123456))
        self.assertEqual(h.local_cid, players[0].cid)
        self.assertEqual(list(h.jobs), JOBS)
        self.assertEqual(len(rp.chapters), 2)
        self.assertEqual(rp.data_end, len(data))
        self.assertEqual(rp.segments[0].offset, DATA_START + SEGMENT_HEADER.size)
        self.assertEqual(len(segs_of(data, SPAWN_OP)), 8)

    def test_bad_magic(self) -> None:
        data = bytearray(make_replay(make_players()))
        data[0:4] = b"XXXX"
        with self.assertRaises(ReplayError):
            parse_replay(bytes(data))

    def test_replay_length_out_of_range(self) -> None:
        data = bytearray(make_replay(make_players()))
        struct.pack_into("<i", data, HDR_REPLAY_LENGTH, len(data))
        with self.assertRaises(ReplayError):
            parse_replay(bytes(data))

    def test_broken_segment_chain(self) -> None:
        data = bytearray(make_replay(make_players()))
        struct.pack_into("<i", data, HDR_REPLAY_LENGTH, len(data) - DATA_START - 5)
        with self.assertRaises(ReplayError):
            parse_replay(bytes(data))

    def test_too_short_and_bad_chapter_count(self) -> None:
        with self.assertRaises(ReplayError):
            parse_replay(b"FFXIVREPLAY")
        data = bytearray(make_replay(make_players()))
        struct.pack_into("<i", data, CHAPTER_OFFSET, 65)
        with self.assertRaises(ReplayError):
            parse_replay(bytes(data))


# ---------------------------------------------------------------- names

class NameTests(unittest.TestCase):
    def test_is_valid_name(self) -> None:
        for ok in (b"Alice Smith", "光之战士".encode(), "白雪".encode(), b"Ab", "A'la Mhigo".encode()):
            self.assertTrue(is_valid_name(ok), ok)
        for bad in (b"A", b"x" * 32, b"Bad\x01Name", b"\xff\xfe\xfd", b" Lead", b"Trail ", b"Tab\tName", b""):
            self.assertFalse(is_valid_name(bad), bad)
        self.assertTrue(is_valid_name(b"x" * 31))

    def test_fake_name_degradation(self) -> None:
        self.assertEqual(fake_name(0, 11), b"Player Aaaa")
        self.assertEqual(fake_name(0, 10), b"Player A")
        self.assertEqual(fake_name(1, 7), b"P B")
        self.assertEqual(fake_name(0, 3, avoid=[b"P A"]), b"P01")
        self.assertEqual(fake_name(2, 2), b"C")
        self.assertEqual(fake_name(25, 31), b"Player Zzzz")

    def test_fake_name_beyond_26(self) -> None:
        self.assertEqual(fake_name(26, 31), b"Player P27")
        self.assertEqual(fake_name(26, 4), b"P 27")
        self.assertEqual(fake_name(26, 3), b"P27")
        self.assertEqual(fake_name(26, 2), b"Ba")
        for max_len in (31, 4, 3):
            fakes = [fake_name(i, max_len) for i in range(100)]
            self.assertEqual(len(set(fakes)), 100)
            self.assertTrue(all(fake.isascii() and len(fake) <= max_len for fake in fakes))
        with self.assertRaises(ReplayError):
            fake_name(0, 0)

    def test_fake_name_respects_utf8_length(self) -> None:
        orig = "白雪".encode()  # 6 B
        fake = fake_name(0, len(orig))
        self.assertLessEqual(len(fake), len(orig))
        self.assertEqual(fake, b"P A")


# ---------------------------------------------------------------- job looks

class JobLookTests(unittest.TestCase):
    def test_22_job_templates(self) -> None:
        self.assertEqual(set(JOB_LOOKS), set(range(19, 43)) - {26, 29})
        for job in JOB_LOOKS:
            gear = job_gear(job)
            self.assertEqual((len(gear.main_weapon), len(gear.off_weapon), len(gear.armor)), (8, 8, 40))
            self.assertEqual(gear.armor[20:], bytes(20))  # 饰品清空
            self.assertEqual(gear.main_weapon[6:], b"\0\0")  # 染色清空
        self.assertEqual(job_gear(19).armor[:4], struct.pack("<I", 65854))

    def test_unknown_job_fails(self) -> None:
        with self.assertRaises(ReplayError):
            job_gear(1)

    def test_job_gear_dye_packing(self) -> None:
        self.assertEqual(set(JOB_ABBR), set(JOB_LOOKS))
        g0 = job_gear(36, dye=0)
        g = job_gear(36, dye=86)
        # 前 5 件防具高 8 位写入 dye1=86，后 5 件饰品保持 0
        for k in range(5):
            self.assertEqual(g.armor[k * 4 + 3], 86)
        self.assertEqual(g.armor[20:], bytes(20))
        self.assertEqual(g.dye2, bytes([86] * 5 + [0] * 5))
        # 主手非零写入 Stain0/Stain1，BLU 副手为 0 保持全 0
        self.assertEqual(g.main_weapon[6:8], bytes([86, 86]))
        self.assertEqual(g.main_weapon[:6], g0.main_weapon[:6])
        self.assertEqual(g.off_weapon, bytes(8))

    def test_anonymize_customize(self) -> None:
        raw = bytes([5, 1, 1, 77, 9] + list(range(10, 31)))
        self.assertEqual(anonymize_customize(raw), UNIFORM_CUSTOMIZE)
        kept = anonymize_customize(raw, keep_race=True)
        self.assertEqual(kept[:5], raw[:5])
        self.assertEqual(kept[5:], NEUTRAL_CUSTOMIZE_TAIL)
        self.assertEqual(list(NEUTRAL_CUSTOMIZE_TAIL), [1, 1, 0, 1, 1, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 50, 0, 50, 0, 0])
        with self.assertRaises(ReplayError):
            anonymize_customize(b"\0" * 25)


# ---------------------------------------------------------------- detect

class DetectTests(unittest.TestCase):
    def detect(self, data: bytes, overrides: OpcodeOverrides = OpcodeOverrides()):
        return detect_layout(data, parse_replay(data), overrides)

    def test_auto_detect_all(self) -> None:
        players = make_players()
        lay = self.detect(make_replay(players))
        self.assertEqual((lay.spawn_op, lay.banner_op, lay.equip_op), (SPAWN_OP, BANNER_OP, EQUIP_OP))
        self.assertEqual({p.cid for p in lay.players}, {p.cid for p in players})
        party = lay.party
        assert party is not None
        self.assertEqual((party.opcode, party.length, party.stride, party.slots), (PARTY_OP, 3672, 456, 8))
        self.assertEqual((party.name_off, party.cid_off, party.world_off, party.party_id_off), (0, 48, 0x50, 3648))

    def test_world_offset_cross_checked_against_current_world(self) -> None:
        lay = self.detect(make_replay(make_players(), party_world=lambda p: p.current))
        assert lay.party is not None
        self.assertEqual(lay.party.world_off, 0x50)

    def test_optional_packets_missing(self) -> None:
        lay = self.detect(make_replay(make_players(), banner=False, equip=False))
        self.assertIsNone(lay.banner_op)
        self.assertIsNone(lay.equip_op)

    def test_no_spawn_fails(self) -> None:
        data = build_replay([(0x0101, 0, 1, bytes(700)), (0x0102, 0, 1, bytes(100))], jobs=JOBS)
        with self.assertRaisesRegex(ReplayError, "PlayerSpawn"):
            self.detect(data)

    def test_spawn_conflict_fails_and_override_resolves(self) -> None:
        players = make_players()
        extra = [(0x7777, 900, players[0].oid, spawn_body(players[0]))]
        data = make_replay(players, extra=extra)
        with self.assertRaisesRegex(ReplayError, "冲突"):
            self.detect(data)
        with self.assertRaisesRegex(ReplayError, "--party-op"):
            self.detect(data, OpcodeOverrides(spawn=SPAWN_OP, party=0x7777))
        self.assertEqual(self.detect(data, OpcodeOverrides(spawn=SPAWN_OP)).spawn_op, SPAWN_OP)

    def test_wrong_spawn_override_fails(self) -> None:
        data = make_replay(make_players())
        with self.assertRaisesRegex(ReplayError, "--spawn-op"):
            self.detect(data, OpcodeOverrides(spawn=PARTY_OP))
        with self.assertRaisesRegex(ReplayError, "--spawn-op"):
            self.detect(data, OpcodeOverrides(spawn=0x4242))

    def test_spawn_job_must_match_header(self) -> None:
        data = make_replay(make_players(), header_jobs=[1, 2, 3, 4, 5, 6, 7, 8])
        with self.assertRaises(ReplayError):
            self.detect(data)

    def test_spawn_contradiction_fails(self) -> None:
        players = make_players()
        clone = replace(players[1], name=b"Other Name")
        extra = [(SPAWN_OP, 950, clone.oid, spawn_body(clone))]
        with self.assertRaisesRegex(ReplayError, "自相矛盾"):
            self.detect(make_replay(players, extra=extra))

    def test_banner_and_equip_overrides_validate_length(self) -> None:
        data = make_replay(make_players())
        with self.assertRaisesRegex(ReplayError, "--banner-op"):
            self.detect(data, OpcodeOverrides(banner=EQUIP_OP))
        with self.assertRaisesRegex(ReplayError, "--equip-op"):
            self.detect(data, OpcodeOverrides(equip=BANNER_OP))
        self.assertEqual(self.detect(data, OpcodeOverrides(banner=BANNER_OP, equip=EQUIP_OP)).equip_op, EQUIP_OP)

    def test_equip_conflict_fails(self) -> None:
        players = make_players()
        extra = [(0x0EEE, 960, players[0].oid, equip_body(players[0]))]
        with self.assertRaisesRegex(ReplayError, "ModelEquip"):
            self.detect(make_replay(players, extra=extra))

    def test_party_override(self) -> None:
        data = make_replay(make_players())
        lay = self.detect(data, OpcodeOverrides(party=PARTY_OP))
        assert lay.party is not None
        self.assertEqual(lay.party.opcode, PARTY_OP)
        with self.assertRaisesRegex(ReplayError, "--party-op"):
            self.detect(data, OpcodeOverrides(party=BANNER_OP))

    def test_cn_names_detected(self) -> None:
        names = ["光之战士", "白雪", "小白雪", "暗黑骑士", "龙骑", "诗人", "黑魔", "舞者"]
        players = make_players([n.encode() for n in names])
        lay = self.detect(make_replay(players))
        self.assertEqual(sorted(p.name for p in lay.players), sorted(n.encode() for n in names))
        assert lay.party is not None
        self.assertEqual(lay.party.name_off, 0)


# ---------------------------------------------------------------- sanitize

class SanitizeTests(unittest.TestCase):
    def assert_absent(self, out: bytes, needles: list[bytes]) -> None:
        for n in needles:
            self.assertNotIn(n, out)

    def test_basic_privacy_boundaries(self) -> None:
        players = make_players()
        data = make_replay(players)
        before = bytes(data)
        out, report = sanitize(data, SanitizeOptions())
        self.assertEqual(data, before)
        self.assertEqual(len(out), len(data))
        self.assertEqual([(s.opcode, s.length, s.oid) for s in parse_replay(out).segments],
                         [(s.opcode, s.length, s.oid) for s in parse_replay(data).segments])
        self.assert_absent(out, [p.name for p in players])
        self.assert_absent(out, [q8(p.cid) for p in players] + [q8(p.account) for p in players])
        self.assert_absent(out, [q8(pid) for pid in PARTY_IDS])
        self.assertEqual(u64(out, HDR_LOCAL_CID), 0)
        self.assertEqual(parse_replay(out).header.timestamp, 1767225600)

        for seg in segs_of(out, SPAWN_OP):
            b = seg.offset
            self.assertEqual((u16(out, b + 0x10), u16(out, b + 0x14), u16(out, b + 0x16)), (0, 40, 40))
            self.assertEqual((out[b + 0x19], out[b + 0x1A], out[b + 0x9E]), (0, 0, ONLINE_STATUS_IN_DUTY))
            self.assertEqual(u16(out, b + 0x24E), 0)
        spawn_out = segs_of(out, SPAWN_OP)[0]
        self.assertEqual(out[spawn_out.offset + 0x21C:spawn_out.offset + 0x244], players[0].armor)  # 未开 job-look

        for seg in segs_of(out, PARTY_OP):
            for k in range(8):
                self.assertEqual(u16(out, seg.offset + k * 456 + 0x50), 40)
            tail = out[seg.offset + 3648:seg.offset + 3672]
            self.assertEqual(tail, q8(FAKE_PARTY_IDS[0]) + q8(FAKE_PARTY_IDS[1]) + PARTY_TAIL_INFO)

        banner = segs_of(out, BANNER_OP)[0]
        for k in range(8):
            s = banner.offset + k * BANNER_SLOT
            self.assertEqual(out[s + 16], 0x01)
            self.assertEqual(out[s + 17], players[k].job)
            self.assertEqual(out[s + 18:s + 124], bytes(106))
            self.assertEqual(out[s + 150:s + 176], bytes(26))
            self.assertEqual(out[s + 124:s + 150], players[k].customize)  # 未开 job-look 保持外貌

        for seg in segs_of(out, EQUIP_OP):
            self.assertEqual(u16(out, seg.offset + 70), 0)
        self.assertEqual(report.name_hits, [3] * 8)  # spawn + 2 x PartyList
        self.assertEqual(report.world_fields, 8 * 2 + 2 * 8)
        self.assertEqual(report.banner_slots, 8)

    def test_name_field_padding(self) -> None:
        players = make_players()
        out, _ = sanitize(make_replay(players))
        party = segs_of(out, PARTY_OP)[0]
        self.assertEqual(out[party.offset:party.offset + 12], b"PLD" + b"\0" * 9)
        spawn = segs_of(out, SPAWN_OP)[1]
        self.assertEqual(out[spawn.offset + 594:spawn.offset + 594 + 10], b"WHM" + b"\0" * 7)

    def test_descending_length_order_for_suffix_names(self) -> None:
        names = ["光之战士", "白雪", "小白雪", "暗黑骑士", "龙骑", "诗人", "黑魔", "舞者"]
        players = make_players([n.encode() for n in names])
        out, _ = sanitize(make_replay(players))
        self.assert_absent(out, [n.encode() for n in names])
        spawns = segs_of(out, SPAWN_OP)
        short = out[spawns[1].offset + 594:spawns[1].offset + 594 + 7]  # 白雪 6 B
        longer = out[spawns[2].offset + 594:spawns[2].offset + 594 + 10]  # 小白雪 9 B
        self.assertEqual(short, b"WHM\0\0\0\0")
        self.assertEqual(longer, b"SCH\0\0\0\0\0\0\0")

    def test_bare_name_residue_replaced(self) -> None:
        players = make_players()
        chat = b"<" + players[2].name + b"> hello"
        out, report = sanitize(make_replay(players, extra=[(CHAT_OP, 800, 0x40000099, chat)]))
        self.assertNotIn(players[2].name, out)
        self.assertEqual(report.bare_name_hits, 1)
        self.assertIn(b"<SCH       > hello", out)

    def test_party_only_member_sanitized(self) -> None:
        players = make_players()
        ghost = replace(make_player(9, b"Ghost Member", 33), oid=0x10009999)
        members = players[:7] + [ghost]
        out, report = sanitize(make_replay(players, party_members=members))
        self.assert_absent(out, [ghost.name, q8(ghost.cid)])
        self.assertEqual(report.names, 9)

    def test_job_look_full(self) -> None:
        players = make_players()
        data = make_replay(players)
        out, report = sanitize(data, SanitizeOptions(job_look=True))
        for seg, p in zip(segs_of(out, SPAWN_OP), players):
            b, gear = seg.offset, job_gear(p.job)
            self.assertEqual(out[b + 0x30:b + 0x38], gear.main_weapon)
            self.assertEqual(out[b + 0x38:b + 0x40], gear.off_weapon)
            self.assertEqual(out[b + 0x21C:b + 0x244], gear.armor)
            self.assertEqual(out[b + 0x244:b + 0x24E], bytes(10))
            self.assertEqual(out[b + 626:b + 652], UNIFORM_CUSTOMIZE)
        for seg, p in zip(segs_of(out, EQUIP_OP), players):
            gear = job_gear(p.job)
            self.assertEqual(out[seg.offset:seg.offset + 8], gear.main_weapon)
            self.assertEqual(out[seg.offset + 20:seg.offset + 60], gear.armor)
            self.assertEqual(out[seg.offset + 0x11], p.job)
        banner = segs_of(out, BANNER_OP)[0]
        for k in range(8):
            s = banner.offset + k * BANNER_SLOT
            self.assertEqual(out[s + 124:s + 150], UNIFORM_CUSTOMIZE)
        npc = segs_of(out, NPC_OP)[0].offset
        nin = job_gear(30)
        self.assertEqual(out[npc + NPC_CUST:npc + NPC_CUST + 26], UNIFORM_CUSTOMIZE)
        self.assertEqual(out[npc + NPC_MAIN:npc + NPC_MAIN + 8], nin.main_weapon)
        self.assertEqual(out[npc + NPC_OFF:npc + NPC_OFF + 8], nin.off_weapon)
        self.assertEqual(out[npc + NPC_ARMOR:npc + NPC_ARMOR + 40], nin.armor)
        self.assertEqual(out[npc + NPC_ARMOR + 40:npc + NPC_ARMOR + 50], bytes(10))
        self.assertEqual(out[npc:npc + 4], b"\x05\x06\x07\x08")
        self.assert_absent(out, [p.customize for p in players])
        self.assertEqual((report.equip_segments, report.npc_segments), (4, 1))

    def test_keep_race(self) -> None:
        players = make_players()
        out, _ = sanitize(make_replay(players), SanitizeOptions(job_look=True, keep_race=True))
        for seg, p in zip(segs_of(out, SPAWN_OP), players):
            face = out[seg.offset + 626:seg.offset + 652]
            self.assertEqual(face, p.customize[:5] + NEUTRAL_CUSTOMIZE_TAIL)
        banner = segs_of(out, BANNER_OP)[0]
        self.assertEqual(out[banner.offset + 124:banner.offset + 150], players[0].customize[:5] + NEUTRAL_CUSTOMIZE_TAIL)
        self.assert_absent(out, [p.customize for p in players])

    def test_shared_outfit_between_jobs_no_cross_talk(self) -> None:
        players = make_players()
        shared = dict(armor=players[0].armor, main=players[0].main, off=players[0].off, dye2=players[0].dye2)
        players[1] = replace(players[1], **shared)
        out, _ = sanitize(make_replay(players), SanitizeOptions(job_look=True))
        spawns = segs_of(out, SPAWN_OP)
        for k in (0, 1):
            gear = job_gear(players[k].job)
            self.assertEqual(out[spawns[k].offset + 0x21C:spawns[k].offset + 0x244], gear.armor)
            self.assertEqual(out[spawns[k].offset + 0x30:spawns[k].offset + 0x38], gear.main_weapon)
        equips = segs_of(out, EQUIP_OP)
        self.assertEqual(out[equips[1].offset + 20:equips[1].offset + 60], job_gear(24).armor)
        self.assertNotEqual(job_gear(19).armor, job_gear(24).armor)

    def test_npc_owner_disambiguated_by_gear(self) -> None:
        players = make_players()
        players[2] = replace(players[2], customize=players[1].customize)  # 两名不同职业玩家同脸
        out, _ = sanitize(make_replay(players, npc_owner=2), SanitizeOptions(job_look=True))
        npc = segs_of(out, NPC_OP)[0].offset
        self.assertEqual(out[npc + NPC_ARMOR:npc + NPC_ARMOR + 40], job_gear(players[2].job).armor)
        self.assertNotIn(players[1].customize, out)

    def test_npc_owner_ambiguous_fails(self) -> None:
        players = make_players()
        players[2] = replace(players[2], customize=players[1].customize)
        with self.assertRaisesRegex(ReplayError, "归属"):
            sanitize(make_replay(players, npc_owner=2, npc_gear=False), SanitizeOptions(job_look=True))

    def test_keep_switches(self) -> None:
        players = make_players()
        data = make_replay(players)
        out, report = sanitize(data, SanitizeOptions(keep_cid=True, keep_account=True, keep_world=True,
                                                     keep_banner=True))
        self.assertIn(q8(players[0].cid), out)
        self.assertIn(q8(players[0].account), out)
        self.assertNotIn(players[0].name, out)
        self.assertEqual(u16(out, segs_of(out, SPAWN_OP)[0].offset + 0x16), players[0].home)
        banner = segs_of(out, BANNER_OP)[0].offset
        self.assertEqual(out[banner + 18:banner + 72], bytes(range(1, 55)))
        self.assertIsNone(report.cid_hits)
        self.assertIsNone(report.world_fields)
        self.assertIsNone(report.banner_slots)
        # 排错输出写入专用时间，仅凭文件头即可与可分享输出区分
        self.assertEqual(parse_replay(out).header.timestamp, DEBUG_TIMESTAMP)
        self.assertEqual(parse_replay(sanitize(data)[0]).header.timestamp, DEFAULT_TIMESTAMP)
        custom, _ = sanitize(data, SanitizeOptions(keep_world=True, timestamp=1700000000))
        self.assertEqual(parse_replay(custom).header.timestamp, 1700000000)

    def test_keep_banner_with_job_look_still_anonymizes_face(self) -> None:
        players = make_players()
        out, _ = sanitize(make_replay(players), SanitizeOptions(job_look=True, keep_banner=True))
        banner = segs_of(out, BANNER_OP)[0].offset
        self.assertEqual(out[banner + 18:banner + 72], bytes(range(1, 55)))
        self.assertEqual(out[banner + 124:banner + 150], UNIFORM_CUSTOMIZE)

    def test_custom_world_and_timestamp(self) -> None:
        out, _ = sanitize(make_replay(make_players()), SanitizeOptions(world=77, timestamp=1700000000))
        self.assertEqual(u16(out, segs_of(out, SPAWN_OP)[0].offset + 0x14), 77)
        self.assertEqual(parse_replay(out).header.timestamp, 1700000000)
        with self.assertRaises(ReplayError):
            sanitize(make_replay(make_players()), SanitizeOptions(world=70000))

    def test_deterministic(self) -> None:
        data = make_replay(make_players())
        self.assertEqual(sanitize(data, SanitizeOptions(job_look=True))[0],
                         sanitize(data, SanitizeOptions(job_look=True))[0])

    # ---- fail-closed

    def test_fail_closed_name_outside_data_area(self) -> None:
        players = make_players()
        data = make_replay(players, trailer=players[4].name + b"\0")
        with self.assertRaisesRegex(ReplayError, "姓名"):
            sanitize(data)

    def test_fail_closed_cid_in_chapter_area(self) -> None:
        players = make_players()
        data = bytearray(make_replay(players))
        data[CHAPTER_OFFSET + 4 + 12 * 20:CHAPTER_OFFSET + 4 + 12 * 20 + 8] = q8(players[5].cid)
        with self.assertRaisesRegex(ReplayError, "ContentId"):
            sanitize(bytes(data))
        sanitize(bytes(data), SanitizeOptions(keep_cid=True))  # 排错开关下不检查 CID

    def test_fail_closed_account_outside_data_area(self) -> None:
        players = make_players()
        data = make_replay(players, trailer=q8(players[6].account))
        with self.assertRaisesRegex(ReplayError, "AccountId"):
            sanitize(data)
        sanitize(data, SanitizeOptions(keep_account=True))

    def test_fail_closed_party_id_outside_data_area(self) -> None:
        data = make_replay(make_players(), trailer=q8(PARTY_IDS[1]))
        with self.assertRaisesRegex(ReplayError, "PartyId"):
            sanitize(data)

    def test_fail_closed_customize_outside_data_area(self) -> None:
        players = make_players()
        data = make_replay(players, trailer=players[0].customize)
        sanitize(data)  # 未开 job-look 不检查外貌
        with self.assertRaisesRegex(ReplayError, "CustomizeData"):
            sanitize(data, SanitizeOptions(job_look=True))

    def test_fail_closed_job_without_template(self) -> None:
        players = make_players(jobs=[1, 24, 28, 30, 23, 25, 34, 38])
        data = make_replay(players)
        sanitize(data)
        with self.assertRaisesRegex(ReplayError, "ClassJob 1"):
            sanitize(data, SanitizeOptions(job_look=True))

    def test_fail_closed_world_offset_unresolved(self) -> None:
        data = make_replay(make_players(), party_world=lambda p: 0)
        with self.assertRaisesRegex(ReplayError, "World"):
            sanitize(data)
        out, _ = sanitize(data, SanitizeOptions(keep_world=True))
        self.assertEqual(len(out), len(data))

    def test_fail_closed_invalid_party_name(self) -> None:
        players = make_players()
        ghost = replace(make_player(9, b"Bad\x01Name", 33), oid=0x10009999)
        with self.assertRaisesRegex(ReplayError, "PartyList"):
            sanitize(make_replay(players, party_members=players[:7] + [ghost]))

    def test_countdown_world_sanitized_and_keep_world(self) -> None:
        players = make_players()
        extra = [
            (COUNTDOWN_OP, 1200, players[0].oid, countdown_body(players[3], secs=10)),
            (COUNTDOWN_OP, 2400, players[0].oid, countdown_body(players[5], secs=15)),
        ]
        data = make_replay(players, extra=extra)
        out, report = sanitize(data, SanitizeOptions(world=77))
        self.assertEqual(len(report.layout.world_packets), 1)
        wp = report.layout.world_packets[0]
        self.assertEqual((wp.opcode, wp.length, wp.cid_off, wp.world_off), (COUNTDOWN_OP, 64, 8, 0x14))
        self.assertEqual(report.world_packet_segments, 2)
        cd_segs = [s for s in parse_replay(out).segments if s.opcode == COUNTDOWN_OP]
        self.assertEqual([u16(out, s.offset + 0x14) for s in cd_segs], [77, 77])
        # --keep-world 保留原始 World
        kept, kept_report = sanitize(data, SanitizeOptions(keep_world=True))
        self.assertEqual(kept_report.world_packet_segments, 0)
        kept_segs = [s for s in parse_replay(kept).segments if s.opcode == COUNTDOWN_OP]
        self.assertEqual([u16(kept, s.offset + 0x14) for s in kept_segs], [players[3].home, players[5].home])

    def test_multiple_world_packets_and_default_tiebreak(self) -> None:
        players = make_players()
        # Countdown secs 恰好等于 home_world，仍应优先命中默认 +0x14
        cd = countdown_body(players[2], secs=players[2].home)
        # 另一个不同长度/偏移的单人事件包（如 CountdownCancel，56B，cid+0、oid+8、world+0x0E、name+0x10）
        cancel = bytearray(56)
        cancel[0:8] = q8(players[4].cid)
        struct.pack_into("<IxxH", cancel, 8, players[4].oid, players[4].current)
        cancel[0x10:0x10 + len(players[4].name)] = players[4].name
        # 非 Countdown 布局且不含 WorldId 的普通身份包，不应误报
        no_world = bytearray(48)
        no_world[0:8] = q8(players[1].cid)
        struct.pack_into("<I", no_world, 8, players[1].oid)
        no_world[12:12 + len(players[1].name)] = players[1].name
        data = make_replay(players, extra=[
            (COUNTDOWN_OP, 1500, players[0].oid, cd),
            (CANCEL_OP, 1600, players[0].oid, bytes(cancel)),
            (0x0913, 1700, players[0].oid, bytes(no_world)),
        ])
        out, report = sanitize(data, SanitizeOptions(world=88))
        self.assertEqual([(wp.opcode, wp.world_off) for wp in report.layout.world_packets],
                         [(COUNTDOWN_OP, 0x14), (CANCEL_OP, 0x0E)])
        self.assertEqual(report.world_packet_segments, 2)
        parsed = parse_replay(out)
        for op, off in ((COUNTDOWN_OP, 0x14), (CANCEL_OP, 0x0E)):
            seg = next(s for s in parsed.segments if s.opcode == op)
            self.assertEqual(u16(out, seg.offset + off), 88)

    def test_ambiguous_non_default_world_packet_fails_closed(self) -> None:
        players = make_players()
        ambig = bytearray(56)
        ambig[0:8] = q8(players[1].cid)
        struct.pack_into("<IHH", ambig, 8, players[1].oid, players[1].home, players[1].home)
        ambig[0x10:0x10 + len(players[1].name)] = players[1].name
        data = make_replay(players, extra=[(CANCEL_OP, 1800, players[0].oid, bytes(ambig))])
        with self.assertRaisesRegex(ReplayError, "World"):
            sanitize(data)
        out, _ = sanitize(data, SanitizeOptions(keep_world=True))
        self.assertEqual(len(out), len(data))

    def test_same_job_numbering_and_dyes(self) -> None:
        # 8 青魔（含 2 汉字 6B 短中文名），验证编号 BLU 1..8 与 8 色分色（含 ModelEquip 同步）
        cn_names = ["测试甲", "测试乙", "测试丙", "测试丁", "测试戊一", "测试己二", "测试庚三", "测试辛四"]
        players = make_players([n.encode() for n in cn_names], jobs=[36] * 8)
        data = make_replay(players)
        out, report = sanitize(data, SanitizeOptions(job_look=True, keep_race=True))
        spawns = segs_of(out, SPAWN_OP)
        for idx, (seg, (dye_id, dye_name)) in enumerate(zip(spawns, SAME_JOB_DYES), start=1):
            raw_name = out[seg.offset + 594:seg.offset + 594 + 32].split(b"\0", 1)[0]
            self.assertEqual(raw_name, f"BLU {idx}".encode())
            expected = job_gear(36, dye=dye_id)
            self.assertEqual(out[seg.offset + 0x21C:seg.offset + 0x21C + 40], expected.armor)
            self.assertEqual(out[seg.offset + 0x244:seg.offset + 0x244 + 10], expected.dye2)
            self.assertEqual(out[seg.offset + 0x30:seg.offset + 0x38], expected.main_weapon)
            self.assertIn(f"BLU {idx}({dye_name})", report.same_job_labels)
        # ModelEquip 必须按各自玩家编号保持对应染色（players[0]=原色0，players[1]=宝石红86）
        equips = segs_of(out, EQUIP_OP)
        self.assertEqual(out[equips[0].offset + 20:equips[0].offset + 60], job_gear(36, dye=0).armor)
        self.assertEqual(out[equips[1].offset + 20:equips[1].offset + 60], job_gear(36, dye=86).armor)

    def test_mixed_duplicate_and_unique_jobs(self) -> None:
        # 双学者 + 其余 6 个单职业：只有学者加编号与分色，单职保持纯缩写与原色
        players = make_players(jobs=[19, 28, 28, 30, 23, 25, 34, 38])
        out, report = sanitize(make_replay(players), SanitizeOptions(job_look=True))
        spawns = segs_of(out, SPAWN_OP)
        got_names = [out[s.offset + 594:s.offset + 594 + 32].split(b"\0", 1)[0].decode() for s in spawns]
        self.assertEqual(got_names, ["PLD", "SCH 1", "SCH 2", "NIN", "BRD", "BLM", "SAM", "DNC"])
        self.assertEqual(report.same_job_labels, ["SCH 1(原色)", "SCH 2(宝石红)"])
        self.assertEqual(out[spawns[0].offset + 0x21C:spawns[0].offset + 0x21C + 40], job_gear(19, dye=0).armor)
        self.assertEqual(out[spawns[1].offset + 0x21C:spawns[1].offset + 0x21C + 40], job_gear(28, dye=0).armor)
        self.assertEqual(out[spawns[2].offset + 0x21C:spawns[2].offset + 0x21C + 40], job_gear(28, dye=86).armor)

    def test_countdown_unknown_player_also_sanitized(self) -> None:
        # P0-1a：同一 Countdown opcode 混入未在 Spawn/Party 出现的玩家，其身份与 World 均须清零
        players = make_players()
        stranger = make_player(9, b"Mystery Guest", 33)
        extra = [
            (COUNTDOWN_OP, 1200, players[0].oid, countdown_body(players[1], secs=10)),
            (COUNTDOWN_OP, 2400, players[0].oid, countdown_body(stranger, secs=15)),
        ]
        out, report = sanitize(make_replay(players, extra=extra), SanitizeOptions(world=77))
        self.assert_absent(out, [stranger.name, q8(stranger.cid), q8(stranger.account)])
        self.assertEqual(report.world_packet_segments, 2)
        self.assertEqual([u16(out, s.offset + 0x14) for s in segs_of(out, COUNTDOWN_OP)], [77, 77])

    def test_countdown_party_only_initiator_sanitized(self) -> None:
        # P0-1b：Countdown 发起者仅在 PartyList 出现，其 AccountId 与 WorldId 均须脱敏
        players = make_players()
        ghost = replace(make_player(9, b"Ghost Member", 33), oid=0x10009999)
        extra = [(COUNTDOWN_OP, 1200, players[0].oid, countdown_body(ghost, secs=10))]
        data = make_replay(players, party_members=players[:7] + [ghost], extra=extra)
        out, report = sanitize(data, SanitizeOptions(world=66))
        self.assert_absent(out, [ghost.name, q8(ghost.cid), q8(ghost.account)])
        self.assertEqual(report.world_packet_segments, 1)
        self.assertEqual(u16(out, segs_of(out, COUNTDOWN_OP)[0].offset + 0x14), 66)

    def test_countdown_only_stranger_initiator_sanitized(self) -> None:
        # 倒数只由既不在 PlayerSpawn 也不在 PartyList 的陌生人发起时，仍须识别该 opcode 并脱敏其身份与 World
        players = make_players()
        stranger = make_player(9, b"Lone Stranger", 33)
        extra = [(COUNTDOWN_OP, 1200, players[0].oid, countdown_body(stranger, secs=10))]
        out, report = sanitize(make_replay(players, extra=extra), SanitizeOptions(world=66))
        self.assertEqual([wp.opcode for wp in report.layout.world_packets], [COUNTDOWN_OP])
        self.assert_absent(out, [stranger.name, q8(stranger.cid), q8(stranger.account)])
        self.assertEqual(u16(out, segs_of(out, COUNTDOWN_OP)[0].offset + 0x14), 66)

    def test_party_interleaved_strangers_use_true_stride(self) -> None:
        # 已知队员恰好占偶数槽、陌生队员占奇数槽时，命中间距是真实槽距的 2 倍；不能因此漏掉奇数槽
        known = make_players()[:4]
        strangers = [make_player(10 + k, n, 33) for k, n in
                     enumerate([b"Ivy North", b"Jack South", b"Kim East", b"Leo West"])]
        members = [m for pair in zip(known, strangers) for m in pair]
        data = make_replay(known, party_members=members)
        layout = detect_layout(data, parse_replay(data))
        self.assertEqual((layout.party.stride, layout.party.slots), (456, 8))
        out, report = sanitize(data, SanitizeOptions(world=55))
        self.assert_absent(out, [s.name for s in strangers] + [q8(s.cid) for s in strangers])
        self.assertEqual(report.names, 8)
        for seg in segs_of(out, PARTY_OP):
            self.assertEqual([u16(out, seg.offset + k * 456 + 0x50) for k in range(8)], [55] * 8)

    def test_countdown_conflicting_world_fails_closed(self) -> None:
        # P0-2：Countdown 跨段 World 冲突（交集为空）不得静默跳过，须 fail-closed 中止
        players = make_players()
        extra = [
            (COUNTDOWN_OP, 1200, players[0].oid, countdown_body(players[0], secs=10)),
            (COUNTDOWN_OP, 2400, players[0].oid, countdown_body(players[1], secs=10, world=2345)),
        ]
        data = make_replay(players, extra=extra)
        with self.assertRaisesRegex(ReplayError, "World"):
            sanitize(data)
        out, _ = sanitize(data, SanitizeOptions(keep_world=True))
        self.assertEqual(len(out), len(data))

    def test_header_local_cid_scrubbed_in_data_area(self) -> None:
        # P0-3：非零 header.local_cid 未出现在 Spawn/Party/Banner 时，数据区副本也必须被替换与回扫
        players = make_players()
        extra_cid = 0x00400000DEAD9999
        data = make_replay(players, extra=[(CHAT_OP, 900, NPC_OID, b"hdr" + q8(extra_cid) + b"end")], local_cid=extra_cid)
        out, _ = sanitize(data)
        self.assertNotIn(q8(extra_cid), out)
        # 若副本藏在数据区外（trailer），须 fail-closed 报错
        leaky = make_replay(players, local_cid=extra_cid, trailer=q8(extra_cid))
        with self.assertRaisesRegex(ReplayError, "ContentId"):
            sanitize(leaky)

    def test_override_banner_and_equip_reject_decoy_packets(self) -> None:
        # P1-4：手动指定 --equip-op / --banner-op 到无关干扰包时须拒绝
        players = make_players()
        fake_banner = bytes(BANNER_LEN)
        data = make_replay(players, extra=[(0x0999, 500, NPC_OID, fake_banner)])
        with self.assertRaisesRegex(ReplayError, "ModelEquip"):
            sanitize(data, SanitizeOptions(overrides=OpcodeOverrides(equip=SMALL_DECOY_OP)))
        with self.assertRaisesRegex(ReplayError, "Banner"):
            sanitize(data, SanitizeOptions(overrides=OpcodeOverrides(banner=0x0999)))

    def test_mask_name_hides_single_char_parts(self) -> None:
        self.assertEqual(replay_scan.mask_name(b"A B"), "* *")
        self.assertEqual(replay_scan.mask_name("一".encode()), "*")
        self.assertEqual(replay_scan.mask_name(b"Alice Smith"), "A**** S****")


# ---------------------------------------------------------------- CLI

def run_cli(func, argv: list[str]) -> tuple[int, str, str]:
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = func(argv)
    return code, out.getvalue(), err.getvalue()


class CliTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        self.players = make_players()
        self.data = make_replay(self.players)
        self.src = self.dir / "2026.12.07 Some Duty 20-30-40.dat"
        self.src.write_bytes(self.data)

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def test_default_output_name_and_no_overwrite(self) -> None:
        code, out, err = run_cli(replay_sanitize.main, [str(self.src), "--job-look", "--keep-race"])
        self.assertEqual(code, 0, err)
        dst = replay_sanitize.default_output(self.src, self.data)
        self.assertRegex(dst.name, r"^sanitized_[0-9a-f]{8}\.dat$")
        self.assertTrue(dst.exists())
        self.assertEqual(self.src.read_bytes(), self.data)
        self.assertNotIn(self.players[0].name, dst.read_bytes())
        written = dst.read_bytes()
        code, _, err = run_cli(replay_sanitize.main, [str(self.src)])
        self.assertEqual(code, 1)
        self.assertIn("拒绝覆盖", err)
        self.assertEqual(dst.read_bytes(), written)

    def test_debug_output_always_marked(self) -> None:
        code, _, err = run_cli(replay_sanitize.main, [str(self.src), "--keep-account"])
        self.assertEqual(code, 0, err)
        dst = replay_sanitize.default_output(self.src, self.data, debug=True)
        self.assertRegex(dst.name, r"^sanitized_[0-9a-f]{8}_debug\.dat$")
        self.assertTrue(dst.exists())
        self.assertFalse(replay_sanitize.default_output(self.src, self.data).exists())
        # 显式路径不以 _debug.dat 结尾时拒绝写出
        code, _, err = run_cli(replay_sanitize.main, [str(self.src), str(self.dir / "share.dat"), "--keep-world"])
        self.assertEqual(code, 1)
        self.assertIn("_debug.dat", err)
        self.assertFalse((self.dir / "share.dat").exists())

    def test_exclusive_fallback_never_overwrites(self) -> None:
        dst = self.dir / "taken.dat"
        dst.write_bytes(b"keep me")
        with self.assertRaises(FileExistsError):
            replay_sanitize._write_exclusive_fallback(dst, b"new")
        self.assertEqual(dst.read_bytes(), b"keep me")
        fresh = self.dir / "fresh.dat"
        replay_sanitize._write_exclusive_fallback(fresh, b"new")
        self.assertEqual(fresh.read_bytes(), b"new")

    def test_dry_run_writes_nothing(self) -> None:
        code, out, _ = run_cli(replay_sanitize.main, [str(self.src), "--dry-run", "--job-look"])
        self.assertEqual(code, 0)
        self.assertIn("dry-run", out)
        self.assertEqual(sorted(p.name for p in self.dir.iterdir()), [self.src.name])

    def test_explicit_dst_and_overrides(self) -> None:
        dst = self.dir / "out.dat"
        code, out, err = run_cli(replay_sanitize.main, [
            str(self.src), str(dst), "--spawn-op", hex(SPAWN_OP), "--party-op", hex(PARTY_OP),
            "--banner-op", hex(BANNER_OP), "--equip-op", hex(EQUIP_OP), "--world", "55"])
        self.assertEqual(code, 0, err)
        self.assertIn("PlayerSpawn=0x1234", out)
        self.assertEqual(len(dst.read_bytes()), len(self.data))

    def test_same_path_and_errors(self) -> None:
        self.assertEqual(run_cli(replay_sanitize.main, [str(self.src), str(self.src)])[0], 1)
        self.assertEqual(run_cli(replay_sanitize.main, [str(self.src), "--keep-race"])[0], 1)
        bad = self.dir / "bad.dat"
        bad.write_bytes(b"not a replay")
        self.assertEqual(run_cli(replay_sanitize.main, [str(bad), str(self.dir / "o.dat")])[0], 1)
        self.assertFalse((self.dir / "o.dat").exists())
        leaky = self.dir / "leaky.dat"
        leaky.write_bytes(make_replay(self.players, trailer=self.players[0].name))
        code, _, err = run_cli(replay_sanitize.main, [str(leaky), str(self.dir / "leak_out.dat")])
        self.assertEqual(code, 1)
        self.assertIn("回扫校验失败", err)
        self.assertNotIn("Alice", err)
        self.assertFalse((self.dir / "leak_out.dat").exists())

    def test_scan_masks_identities(self) -> None:
        code, out, err = run_cli(replay_scan.main, [str(self.src), hex(self.players[0].cid)])
        self.assertEqual(code, 0, err)
        self.assertIn("PlayerSpawn=0x1234", out)
        self.assertIn("PartyList=0x0456", out)
        self.assertIn("A**** S****", out)
        for p in self.players:
            self.assertNotIn(p.name.decode(), out)
            self.assertNotIn(f"{p.cid:016X}", out)
            self.assertNotIn(f"{p.account:X}", out)

    def test_scan_detect_failure_exit_code(self) -> None:
        path = self.dir / "empty.dat"
        path.write_bytes(build_replay([(0x0101, 0, 1, bytes(16))]))
        self.assertEqual(run_cli(replay_scan.main, [str(path)])[0], 2)


if __name__ == "__main__":
    unittest.main()
