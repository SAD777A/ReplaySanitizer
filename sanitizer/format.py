"""`.dat` 录像容器格式：文件头、ChapterArray、DataSegment 的解析、校验与构造，以及 8 人本封包字段偏移。

布局参考 Hypostasis `FFXIVReplay.cs`：Header 0x68 + ChapterArray 0x304，数据区从 0x36C 开始。
每个 segment 头 12 字节 `<HHII` = (opcode, dataLength, ms, objectID)，后接 dataLength 字节正文。
"""
from __future__ import annotations

import struct
from collections.abc import Iterable, Iterator
from dataclasses import dataclass

MAGIC = b"FFXIVREPLAY"
HEADER_SIZE = 0x68
CHAPTER_OFFSET = HEADER_SIZE
CHAPTER_ARRAY_SIZE = 0x304
CHAPTER_MAX = 64
CHAPTER_ENTRY = struct.Struct("<iII")  # type, offset, ms
DATA_START = HEADER_SIZE + CHAPTER_ARRAY_SIZE  # 0x36C
SEGMENT_HEADER = struct.Struct("<HHII")  # opcode, dataLength, ms, objectID

# 文件头字段
HDR_VERSION_FIELDS = struct.Struct("<hhiIIIH")  # @0x0C: version, os, build, timestamp, totalMS, displayedMS, contentID
HDR_TIMESTAMP = 0x14
HDR_INFO = 0x28
HDR_LOCAL_CID = 0x30
HDR_JOBS = 0x38
HDR_PLAYER_INDEX = 0x40
HDR_REPLAY_LENGTH = 0x48

PLAYER_OID_MIN, PLAYER_OID_MAX = 0x10000000, 0x20000000

NAME_FIELD = 32
CUSTOMIZE_LEN = 26
ARMOR_LEN = 40  # 10 x u32
DYE2_LEN = 10  # 10 x u8

# PlayerSpawn（7.57h 0x017C，664B）
SPAWN_ACCOUNT = 0x00
SPAWN_CID = 0x08
SPAWN_TITLE = 0x10
SPAWN_CURRENT_WORLD = 0x14
SPAWN_HOME_WORLD = 0x16
SPAWN_GC = 0x19
SPAWN_GC_RANK = 0x1A
SPAWN_WEAPON_MAIN = 0x30
SPAWN_WEAPON_OFF = 0x38
SPAWN_LEVEL = 0x96
SPAWN_JOB = 0x97
SPAWN_ONLINE_STATUS = 0x9E
SPAWN_ARMOR = 0x21C
SPAWN_DYE2 = 0x244
SPAWN_GLASSES = 0x24E
SPAWN_NAME = 0x252  # 594
SPAWN_CUSTOMIZE = 0x272  # 626
SPAWN_MIN_LEN = SPAWN_CUSTOMIZE + CUSTOMIZE_LEN  # 652
ONLINE_STATUS_IN_DUTY = 0x24

# PartyList（7.57h 0x02E7，8 x 456 + 24）默认预期偏移，实际由探测确定
PARTY_DEFAULT_STRIDE = 456
PARTY_DEFAULT_WORLD = 0x50
PARTY_ID_LEN = 16  # 尾部 PartyId + PartyId_2

# Banner（7.57h 0x00AF，8 x 176）
BANNER_SLOT = 176
BANNER_SLOTS = 8
BANNER_LEN = BANNER_SLOT * BANNER_SLOTS
BANNER_ACCOUNT = 0
BANNER_CID = 8
BANNER_FLAGS = 16
BANNER_FLAG_CUSTOM = 0x02
BANNER_JOB = 17
BANNER_PORTRAIT = (18, 72)  # 54B 自定义铭牌参数
BANNER_ITEMS = (72, 120)  # 12 x u32 ItemId
BANNER_PAD = (120, 124)
BANNER_CUSTOMIZE = 124
BANNER_TAIL = (150, 176)  # 染色 / 眼镜

# ModelEquip（7.57h 0x0330，72B）
EQUIP_LEN = 72
EQUIP_WEAPON_MAIN = 0
EQUIP_WEAPON_OFF = 8
EQUIP_JOB = 0x11
EQUIP_ARMOR = 20
EQUIP_DYE2 = 60
EQUIP_GLASSES = 70

# 单人身份事件包（如 Countdown：7.58 CN 0x0264，64B；AccountId +0、ContentId +8、EntityId +0x10、World +0x14、Name +0x1B）
COUNTDOWN_DEFAULT_ACCOUNT = 0x00
COUNTDOWN_DEFAULT_CID = 0x08
COUNTDOWN_DEFAULT_WORLD = 0x14
COUNTDOWN_DEFAULT_ENTITY = 0x10
COUNTDOWN_DEFAULT_NAME = 0x1B


class ReplayError(Exception):
    """格式错误、探测失败或回扫校验失败；调用方必须中止且不落盘。"""


@dataclass(frozen=True)
class Header:
    version: int
    os_type: int
    build: int
    timestamp: int
    total_ms: int
    displayed_ms: int
    content_id: int
    info: int
    local_cid: int
    jobs: tuple[int, ...]
    player_index: int
    replay_length: int


@dataclass(frozen=True)
class Chapter:
    type: int
    offset: int
    ms: int


@dataclass(frozen=True)
class Segment:
    opcode: int
    length: int
    ms: int
    oid: int
    offset: int  # 正文在整个文件中的绝对偏移

    @property
    def end(self) -> int:
        return self.offset + self.length


@dataclass(frozen=True)
class Replay:
    header: Header
    chapters: tuple[Chapter, ...]
    segments: tuple[Segment, ...]

    @property
    def data_end(self) -> int:
        return DATA_START + self.header.replay_length


def parse_header(buf: bytes) -> Header:
    if len(buf) < DATA_START:
        raise ReplayError(f"文件过短（{len(buf)} B），不足文件头 + ChapterArray")
    if buf[:len(MAGIC)] != MAGIC:
        raise ReplayError("不是 FFXIVREPLAY 录像文件")
    version, os_type, build, ts, total_ms, disp_ms, content_id = HDR_VERSION_FIELDS.unpack_from(buf, 0x0C)
    replay_length = struct.unpack_from("<i", buf, HDR_REPLAY_LENGTH)[0]
    if replay_length < 0 or DATA_START + replay_length > len(buf):
        raise ReplayError(f"replayLength={replay_length} 超出文件范围（{len(buf)} B）")
    return Header(
        version=version, os_type=os_type, build=build, timestamp=ts, total_ms=total_ms,
        displayed_ms=disp_ms, content_id=content_id, info=buf[HDR_INFO],
        local_cid=struct.unpack_from("<Q", buf, HDR_LOCAL_CID)[0],
        jobs=tuple(buf[HDR_JOBS:HDR_JOBS + 8]), player_index=buf[HDR_PLAYER_INDEX],
        replay_length=replay_length,
    )


def parse_chapters(buf: bytes) -> tuple[Chapter, ...]:
    count = struct.unpack_from("<i", buf, CHAPTER_OFFSET)[0]
    if not 0 <= count <= CHAPTER_MAX:
        raise ReplayError(f"ChapterArray 数量异常：{count}")
    base = CHAPTER_OFFSET + 4
    return tuple(Chapter(*CHAPTER_ENTRY.unpack_from(buf, base + i * CHAPTER_ENTRY.size)) for i in range(count))


def iter_segments(buf: bytes, start: int, end: int) -> Iterator[Segment]:
    """遍历 [start, end) 的 segment 链；链不完整时抛 ReplayError。"""
    off = start
    while off + SEGMENT_HEADER.size <= end:
        op, ln, ms, oid = SEGMENT_HEADER.unpack_from(buf, off)
        body = off + SEGMENT_HEADER.size
        if body + ln > end:
            raise ReplayError(f"segment @0x{off:X} 长度 {ln} 越过数据区末尾")
        yield Segment(op, ln, ms, oid, body)
        off = body + ln
    if off != end:
        raise ReplayError(f"segment 链在 0x{off:X} 结束，数据区末尾为 0x{end:X}")


def parse_replay(buf: bytes) -> Replay:
    header = parse_header(buf)
    chapters = parse_chapters(buf)
    segments = tuple(iter_segments(buf, DATA_START, DATA_START + header.replay_length))
    return Replay(header, chapters, segments)


def read_cstr(buf: bytes, pos: int, size: int = NAME_FIELD) -> bytes | None:
    """读定长 `\\0` 结尾字段；字段内没有 `\\0` 时返回 None。"""
    raw = bytes(buf[pos:pos + size])
    end = raw.find(b"\0")
    return None if end < 0 else raw[:end]


def u16(buf: bytes, pos: int) -> int:
    return struct.unpack_from("<H", buf, pos)[0]


def u32(buf: bytes, pos: int) -> int:
    return struct.unpack_from("<I", buf, pos)[0]


def u64(buf: bytes, pos: int) -> int:
    return struct.unpack_from("<Q", buf, pos)[0]


def d4(value: int) -> bytes:
    return struct.pack("<I", value)


def q8(value: int) -> bytes:
    return struct.pack("<Q", value)


def find_all(buf: bytes, needle: bytes, start: int = 0, end: int | None = None) -> Iterator[int]:
    """在 [start, end) 中逐个返回 needle 的不重叠出现位置。"""
    stop = len(buf) if end is None else end
    pos = start
    while needle and (pos := buf.find(needle, pos, stop)) != -1:
        yield pos
        pos += len(needle)


def build_replay(
    segments: Iterable[tuple[int, int, int, bytes]],
    *,
    jobs: Iterable[int] = (),
    player_index: int = 0,
    timestamp: int = 0,
    local_cid: int = 0,
    build: int = 0,
    content_id: int = 0,
    total_ms: int = 0,
    chapters: Iterable[tuple[int, int, int]] = (),
    version: int = 5,
    os_type: int = 3,
    trailer: bytes = b"",
) -> bytes:
    """构造合法 `.dat`。segments 为 (opcode, ms, objectID, body)；trailer 追加在数据区之后。"""
    data = bytearray()
    for op, ms, oid, body in segments:
        if len(body) > 0xFFFF:
            raise ReplayError(f"segment 正文过长：{len(body)}")
        data += SEGMENT_HEADER.pack(op, len(body), ms, oid) + body
    job_bytes = bytes(jobs)
    if len(job_bytes) > 8:
        raise ReplayError("jobs 最多 8 个")
    chapter_list = list(chapters)
    if len(chapter_list) > CHAPTER_MAX:
        raise ReplayError("chapters 过多")

    buf = bytearray(DATA_START)
    buf[:len(MAGIC)] = MAGIC
    HDR_VERSION_FIELDS.pack_into(buf, 0x0C, version, os_type, build, timestamp, total_ms, total_ms, content_id)
    struct.pack_into("<Q", buf, HDR_LOCAL_CID, local_cid)
    buf[HDR_JOBS:HDR_JOBS + len(job_bytes)] = job_bytes
    buf[HDR_PLAYER_INDEX] = player_index
    struct.pack_into("<i", buf, HDR_REPLAY_LENGTH, len(data))
    struct.pack_into("<i", buf, CHAPTER_OFFSET, len(chapter_list))
    for i, entry in enumerate(chapter_list):
        CHAPTER_ENTRY.pack_into(buf, CHAPTER_OFFSET + 4 + i * CHAPTER_ENTRY.size, *entry)
    return bytes(buf + data + trailer)
