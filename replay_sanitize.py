"""脱敏 FFXIV A Realm Recorded 8 人本录像（.dat）中的玩家身份。

绝不修改输入文件；输出到新文件，任何回扫校验失败都 fail-closed 中止且不落盘。
opcode 默认自动探测，可用 --spawn-op / --party-op / --banner-op / --equip-op 覆盖。
"""
from __future__ import annotations

import argparse
import errno
import hashlib
import os
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # python -I 不会把脚本目录加入 sys.path

from sanitizer.core import DEFAULT_TIMESTAMP, DEFAULT_WORLD, SanitizeOptions, sanitize  # noqa: E402
from sanitizer.detect import OpcodeOverrides  # noqa: E402
from sanitizer.format import ReplayError  # noqa: E402


def _int(text: str) -> int:
    return int(text, 0)


DEBUG_SUFFIX = "_debug.dat"


def default_output(src: Path, data: bytes, debug: bool = False) -> Path:
    """同目录下的匿名文件名，不保留原文件名中的副本名与日期时间；排错输出强制带 _debug。"""
    return src.parent / f"sanitized_{hashlib.sha256(data).hexdigest()[:8]}{DEBUG_SUFFIX if debug else '.dat'}"


def build_parser() -> argparse.ArgumentParser:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("src", help="输入 .dat（只读）")
    ap.add_argument("dst", nargs="?", help="输出 .dat；省略时写到同目录 sanitized_<sha256 前 8 位>.dat"
                                           "（带任一 --keep-world/cid/account/banner 时为 ..._debug.dat，显式路径也须以此结尾）")
    ap.add_argument("--dry-run", action="store_true", help="完整探测、脱敏与回扫并打印报告，但不写磁盘")
    ap.add_argument("--job-look", action="store_true", help="外观与装备替换为职业模板（含 ModelEquip / Banner / 玩家衍生 NPC）")
    ap.add_argument("--keep-race", action="store_true", help="配合 --job-look：保留种族/性别/体型/身高/部族")
    ap.add_argument("--keep-world", action="store_true", help="保留 World ID（排错用，含真实信息）")
    ap.add_argument("--keep-cid", action="store_true", help="保留 ContentId（排错用，含真实信息）")
    ap.add_argument("--keep-account", action="store_true", help="保留 AccountId（排错用，含真实信息）")
    ap.add_argument("--keep-banner", action="store_true", help="不清理冒险者铭牌（排错用，含真实信息）")
    ap.add_argument("--world", type=int, default=DEFAULT_WORLD, help=f"统一写入的 World ID（默认 {DEFAULT_WORLD}）")
    ap.add_argument("--timestamp", type=int, default=DEFAULT_TIMESTAMP,
                    help=f"文件头 Unix 时间（默认 {DEFAULT_TIMESTAMP} = 2026-01-01 UTC）")
    for name, label in (("spawn", "PlayerSpawn"), ("party", "PartyList"), ("banner", "Banner"), ("equip", "ModelEquip")):
        ap.add_argument(f"--{name}-op", type=_int, default=None, help=f"手动指定 {label} opcode（如 0x017C）")
    return ap


def write_exclusive_atomic(dst: Path, content: bytes) -> None:
    """先完整写同目录临时文件并 fsync，再拒绝覆盖地原子提交，避免异常留下半截 .dat。"""
    tmp_path: Path | None = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="wb", dir=dst.parent, prefix=".rsan_tmp_", suffix=".tmp", delete=False
        ) as fh:
            tmp_path = Path(fh.name)
            fh.write(content)
            fh.flush()
            os.fsync(fh.fileno())
        try:
            os.link(tmp_path, dst)  # 原子创建目标且拒绝覆盖已存在文件
        except OSError as exc:
            if exc.errno in (errno.EEXIST,):
                raise FileExistsError(f"输出文件已存在，拒绝覆盖：{dst}") from exc
            _write_exclusive_fallback(dst, content)
    finally:
        if tmp_path is not None:
            try:
                tmp_path.unlink(missing_ok=True)
            except OSError:
                pass


def _write_exclusive_fallback(dst: Path, content: bytes) -> None:
    """不支持硬链接的文件系统（如 FAT32）回退：独占新建目标（已存在即失败，绝不覆盖），
    写入失败时删除这份由本次新建的半截文件。"""
    try:
        fh = open(dst, "xb")
    except FileExistsError as exc:
        raise FileExistsError(f"输出文件已存在，拒绝覆盖：{dst}") from exc
    try:
        with fh:
            fh.write(content)
            fh.flush()
            os.fsync(fh.fileno())
    except BaseException:
        try:
            dst.unlink(missing_ok=True)
        except OSError:
            pass
        raise


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(errors="backslashreplace")
    args = build_parser().parse_args(argv)
    src = Path(args.src)
    try:
        if args.keep_race and not args.job_look:
            raise ReplayError("--keep-race 需要配合 --job-look 使用")
        debug = args.keep_world or args.keep_cid or args.keep_account or args.keep_banner
        if debug and args.dst and not args.dst.lower().endswith(DEBUG_SUFFIX):
            raise ReplayError(f"带 --keep-* 的排错输出含真实信息，输出文件名须以 {DEBUG_SUFFIX} 结尾")
        data = src.read_bytes()
        dst = Path(args.dst) if args.dst else default_output(src, data, debug)
        if not args.dry_run:
            if dst.resolve() == src.resolve():
                raise ReplayError("输出路径不能与输入相同")
            if dst.exists():
                raise ReplayError(f"输出文件已存在，拒绝覆盖：{dst}")
        options = SanitizeOptions(
            job_look=args.job_look, keep_race=args.keep_race, keep_world=args.keep_world, keep_cid=args.keep_cid,
            keep_account=args.keep_account, keep_banner=args.keep_banner, world=args.world, timestamp=args.timestamp,
            overrides=OpcodeOverrides(args.spawn_op, args.party_op, args.banner_op, args.equip_op),
        )
        out, report = sanitize(data, options)
    except (ReplayError, OSError) as exc:
        print(f"错误：{exc}", file=sys.stderr)
        return 1

    for line in report.lines():
        print(line)
    if args.dry_run:
        print(f"dry-run：校验通过，未写出（{len(out)} B，与输入等长：{len(out) == len(data)}）")
        return 0
    try:
        write_exclusive_atomic(dst, out)
    except OSError as exc:
        print(f"错误：写出失败：{exc}", file=sys.stderr)
        return 1
    print(f"已写出：{dst}（{len(out)} B，与输入等长：{len(out) == len(data)}）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
