"""22 个战斗职业（ClassJob 19..42）的校服 + 武器模板、职业缩写、同职业高对比分色，以及外貌（CustomizeData）匿名化。

武器 u64：低 48 位为 Item.ModelMain/ModelSub，高 16 位为 Stain0/Stain1 染色（默认 0，同职业分色时写入）。
防具 u32：低 24 位为 id + variant，高 8 位为 dye1；后 5 件饰品清空。
"""
from __future__ import annotations

import struct
from dataclasses import dataclass

from .format import ARMOR_LEN, CUSTOMIZE_LEN, DYE2_LEN, ReplayError

JOB_ABBR: dict[int, str] = {
    19: "PLD", 20: "MNK", 21: "WAR", 22: "DRG", 23: "BRD", 24: "WHM", 25: "BLM",
    27: "SMN", 28: "SCH", 30: "NIN", 31: "MCH", 32: "DRK", 33: "AST", 34: "SAM",
    35: "RDM", 36: "BLU", 37: "GNB", 38: "DNC", 39: "RPR", 40: "SGE", 41: "VPR", 42: "PCT",
}

# 同职业 >=2 人时按序号分配的高对比纯色（均来自 Stain 表经典全服通用 ID）
SAME_JOB_DYES: tuple[tuple[int, str], ...] = (
    (0, "原色"),        # 1 号：默认原色
    (86, "宝石红"),     # 2 号：Ruby Red (#E40011)
    (88, "金丝雀黄"),   # 3 号：Canary Yellow (#FEF964)
    (91, "松石青"),     # 4 号：Turquoise Blue (#04AFCD)
    (87, "樱花粉"),     # 5 号：Cherry Pink (#F5379B)
    (26, "南瓜橙"),     # 6 号：Pumpkin Orange (#C57424)
    (101, "纯白"),      # 7 号：Pure White (#F9F9F4)
    (102, "煤玉黑"),    # 8 号：Jet Black (#1E1E1E)
)


def same_job_dye(rank: int) -> tuple[int, str]:
    """按同职业 1-based 序号返回 (StainId, 中文色名)。"""
    if rank < 1:
        raise ReplayError(f"同职业序号非法：{rank}")
    return SAME_JOB_DYES[(rank - 1) % len(SAME_JOB_DYES)]

# ClassJob -> (头身手腿脚 ModelMain), 主手, 副手。
# 国际服 Item 表（EXDViewer）：职业专属 Lv70 AF，否则 Lv80（每个部位首行）。
JOB_LOOKS: dict[int, tuple[tuple[int, ...], int, int]] = {
    19: ((65854,) * 5, 4301127881, 4299227237),  # PLD Chivalrous / Antiquated Galatyn + Evalach
    20: ((65855,) * 5, 4295034438, 74342),  # MNK Pacifist's / Antiquated Sudarshana Chakra
    21: ((65856,) * 5, 4299096465, 0),  # WAR Brutal / Antiquated Farsha
    22: ((65857,) * 5, 4299162101, 0),  # DRG Trueblood / Antiquated Ryunohige
    23: ((65858,) * 5, 4295033449, 4298834618),  # BRD Storyteller's / Antiquated Failnaught
    24: ((65859,) * 5, 4295033642, 0),  # WHM Seventh Heaven / Antiquated Aymur
    25: ((65860,) * 5, 4295033843, 0),  # BLM Seventh Hell / Antiquated Vanargand
    27: ((65861,) * 5, 4295034560, 0),  # SMN Channeler's / Antiquated Lemegeton
    28: ((65862,) * 5, 4295034562, 0),  # SCH Orator's / Antiquated Organum
    30: ((65863,) * 5, 4298966793, 4298966843),  # NIN Kage-kakushi / Antiquated Nagi
    31: ((65865,) * 5, 4297525201, 4295034931),  # MCH Gunner's / Antiquated Outsider
    32: ((65864,) * 5, 4298900957, 0),  # DRK Abyss / Antiquated Caladbolg
    33: ((65866,) * 5, 4295034941, 352187386007),  # AST Constellation / Antiquated Pleiades
    34: ((65913,) * 5, 4295755929, 4295035086),  # SAM Myochin / Antiquated Kiku-ichimonji
    35: ((65914,) * 5, 4295035133, 4295035183),  # RDM Duelist's / Antiquated Murgleis
    36: ((66347,) * 5, 4295297377, 0),  # BLU Lv80 Phantasmal / Blue-eyes
    37: ((66078,) * 5, 4295035337, 0),  # GNB Lv80 Bodyguard's / Lion Heart
    38: ((66079,) * 5, 4295035433, 4295035483),  # DNC Lv80 Dancer's / Krishna
    39: ((458958, 196911, 7143447, 196911, 459014), 12884970229, 0),  # RPR Lv80 Harvester's / High Durium Sickle
    40: ((3014676, 393505, 196950, 589944, 196950), 12885166734, 0),  # SGE Lv80 Therapeutes's / High Durium Milpreves
    41: ((197099, 327968, 327968, 327968, 524550), 4295363613, 4295363663),  # VPR Lv80 Snakebite / Weathered Twinfangs
    42: ((197203, 196980, 393506, 196923, 393506), 4295101269, 4295101319),  # PCT Lv80 Painter's / Weathered Round Brush
}

# Race, Sex, BodyType, Height, Tribe, Face, Hairstyle, Data7, SkinColor, EyeColorRight, HairColor,
# HighlightsColor, DataC, TattooColor, Eyebrows, EyeColorLeft, EyeShape, Nose, Jaw, Lip, LipColor,
# RaceFeatureSize, RaceFeatureType, Bust, Facepaint, FacepaintColor
KEEP_RACE_BYTES = 5  # Race, Sex, BodyType, Height, Tribe
NEUTRAL_CUSTOMIZE_TAIL = bytes([1, 1, 0, 1, 1, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 50, 0, 50, 0, 0])
UNIFORM_CUSTOMIZE = bytes([1, 0, 1, 50, 1]) + NEUTRAL_CUSTOMIZE_TAIL  # 中原族男性
assert len(UNIFORM_CUSTOMIZE) == CUSTOMIZE_LEN


@dataclass(frozen=True)
class JobGear:
    main_weapon: bytes  # 8B
    off_weapon: bytes  # 8B
    armor: bytes  # 40B
    dye2: bytes = bytes(DYE2_LEN)
    glasses: bytes = bytes(2)


def _pack_weapon(model: int, dye: int) -> bytes:
    base = model & 0xFFFFFFFFFFFF
    if base and dye:
        base |= (dye << 48) | (dye << 56)
    return struct.pack("<Q", base)


def job_gear(job: int, dye: int = 0) -> JobGear:
    """返回职业模板的原始字节；dye 非零时为 5 件防具与非空武器写入 Stain0/Stain1 染色。"""
    if job not in JOB_LOOKS:
        raise ReplayError(f"ClassJob {job} 没有外观模板，未写出任何文件")
    if not 0 <= dye <= 0xFF:
        raise ReplayError(f"染色 ID 超出 u8 范围：{dye}")
    armor, main_w, off_w = JOB_LOOKS[job]
    armor_u32 = [((dye << 24) | (m & 0xFFFFFF)) for m in armor] + [0] * 5  # 饰品清空
    armor_bytes = b"".join(struct.pack("<I", v) for v in armor_u32)
    dye2_bytes = bytes([dye] * len(armor) + [0] * (DYE2_LEN - len(armor)))
    assert len(armor_bytes) == ARMOR_LEN
    assert len(dye2_bytes) == DYE2_LEN
    return JobGear(_pack_weapon(main_w, dye), _pack_weapon(off_w, dye), armor_bytes, dye2_bytes)


def anonymize_customize(raw: bytes, keep_race: bool = False) -> bytes:
    """把 26B 外貌统一为中性模板；keep_race 时保留前 5 字节（种族、性别、体型、身高、部族）。"""
    if len(raw) != CUSTOMIZE_LEN:
        raise ReplayError(f"CustomizeData 长度应为 {CUSTOMIZE_LEN}，实际 {len(raw)}")
    if not keep_race:
        return UNIFORM_CUSTOMIZE
    return bytes(raw[:KEEP_RACE_BYTES]) + NEUTRAL_CUSTOMIZE_TAIL
