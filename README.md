# ReplaySanitizer

FFXIV **A Realm Recorded (ARR)** 8 人高难本任务录像（`.dat`）离线扫描与隐私脱敏工具。同时提供：

- **纯 C# 原生 Dalamud API 15 插件**（`src/ReplaySanitizer.Plugin` + `src/ReplaySanitizer.Core`，零嵌入式 Python、零游戏内存 Hook、CN/Global 双服兼容，与 Python 参考实现逐字节一致）
- **Python 3.10+ 独立 CLI / 拖放脚本**（仅依赖标准库，同时作为跨语言字节级对拍基准）

> ⚠️ **安全约定**：绝不修改原始 `.dat`，始终输出到新文件且拒绝覆盖已有文件；脱敏后回扫只要检出任何原始标识就 **fail-closed** 中止，不写出任何文件。`.gitignore` 已屏蔽全部 `*.dat` 与 `*.dat.json`，测试只使用代码动态生成的合成夹具，请勿向仓库提交真实录像。

## 目录结构

| 路径 | 作用 |
| --- | --- |
| `src/ReplaySanitizer.Core/` | 纯托管 .NET 10 脱敏核心库（格式解析、封包自动探测、22 职业校服与 8 色分色、4 层脱敏与回扫、双服目录发现、原子独占写盘） |
| `src/ReplaySanitizer.Plugin/` | Dalamud API 15 插件层（`/rsan` 主窗口、4 步隐私体检/脱敏流、国服/国际服 `UserPathString` 自动路径探测） |
| `tests/ReplaySanitizer.Core.Tests/` | C# xUnit 单测与 Python/C# 跨语言逐字节对拍测试 |
| `build.ps1` / `verify.ps1` | CN + Global 双服一键编译打包与 L1–L4 全量门禁脚本 |
| `sanitizer/format.py` | 文件头（`0x68`）、ChapterArray（`0x304`）、DataSegment（`0x36C+`）的解析、校验与构造；各封包字段偏移常量 |
| `sanitizer/detect.py` | 自动探测 PlayerSpawn / PartyList / Banner / ModelEquip 的 opcode 与槽位偏移，支持手动覆盖 |
| `sanitizer/job_looks.py` | 22 个战斗职业（ClassJob 19..42）70/80 级校服 + 武器模板、职业缩写、同职业高对比分色，`anonymize_customize(raw, keep_race=False)` |
| `sanitizer/core.py` | 脱敏管线与 fail-closed 多层回扫 |
| `replay_sanitize.py` | 脱敏 CLI |
| `replay_scan.py` | 只读扫描 CLI（遮罩输出探测结果与隐私体检摘要） |
| `sanitize_drop.bat` | Windows 拖放入口 |
| `tests/test_sanitizer.py` | 合成 `.dat` 夹具离线测试 |

封包结构与格式参考公开项目：`ARealmRecorded`（含 `Hypostasis/Game/Structures/FFXIVReplay.cs`）、`A-Realm-Recorded-Unrestricted`、`FFXIVOpcodes`。

## 用法

```powershell
# 只读扫描（姓名 / ContentId / AccountId 遮罩输出）
python -I replay_scan.py "<输入.dat>" [本机ContentId十六进制]

# 基础身份脱敏；省略输出路径时写到同目录 sanitized_<输入内容 sha256 前 8 位>.dat
python -I replay_sanitize.py "<输入.dat>"
python -I replay_sanitize.py "<输入.dat>" "<输出.dat>"

# 外观匿名化：职业校服 + 统一中原男脸；--keep-race 保留种族/性别/体型/身高/部族
python -I replay_sanitize.py "<输入.dat>" --job-look --keep-race

# 只跑探测、脱敏与回扫，打印报告但不写盘
python -I replay_sanitize.py "<输入.dat>" --job-look --dry-run
```

| 选项 | 说明 |
| --- | --- |
| `--dry-run` | 完整运行并校验，不写磁盘 |
| `--job-look` / `--keep-race` | 外观与装备替换为职业模板；`--keep-race` 必须配合 `--job-look` |
| `--world N` / `--timestamp T` | 统一写入的 World ID（默认 `40`）与文件头 Unix 时间（默认 `1767225600`，即 2026-01-01 UTC） |
| `--keep-world` / `--keep-cid` / `--keep-account` / `--keep-banner` | 实机播放排错开关，**输出含真实信息，勿分享** |
| `--spawn-op` / `--party-op` / `--banner-op` / `--equip-op` | 手动指定 opcode（如 `0x017C`），覆盖自动探测；指定值仍会做结构校验 |

### 拖放

把 1 个或多个 `.dat` 拖到 `sanitize_drop.bat` 上，逐个以 `--job-look --keep-race` 脱敏，输出到各自同目录的 `sanitized_<短哈希>.dat`。原文件不会被修改；同名输出已存在时该文件报错跳过。批处理优先使用 `py -3`，否则用 `python`。

### Dalamud 插件构建与验证（CN / Global 双服）

```powershell
# 一键跑全量门禁：L1(Python 68 + C# xUnit 含跨语言逐字节对拍) -> L2(双服编译打包) -> L3(loadcheck 双服离线加载与原生零漂移) -> L4(静态安全检查)
powershell -NoProfile -ExecutionPolicy Bypass -File .\verify.ps1

# 仅编译打包 CN 与 Global 两个插件包与跨服通用单包（输出至 dist\ReplaySanitizer.zip）
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

在游戏内通过 `/xlsettings` → 开发插件位置加载对应区服的 `src\ReplaySanitizer.Plugin\bin\CN\Release`（或 `Global\Release`），启用后输入 `/rsan` 打开主窗口即可按「①选录像 → ②隐私体检 → ③脱敏程度 → ④输出位置」完成一键离线脱敏。

插件内的录像列表与批量处理：

- **原件 / 已脱敏区分以文件头为准**：本工具写出的文件头 `localCID`（`0x30`）恒为 0，录制时间（`0x14`）恒为统一值（默认 `1767225600`）。ARR 自动录制的原件 `localCID` 同样为 0，但录制时间是真实时间，因此两项须同时满足才判为已脱敏。排错输出（保留任一真实信息）在默认时间下改写为 `1767225601`（默认值 + 1 秒），仅凭文件头即可识别，改名也不会被标成已脱敏；旧版写出、仍以 `_debug.dat` 结尾的排错文件同样按排错输出处理。左栏分「原始录像 / 已脱敏 / 全部」三个视图；文件名带 `sanitized_` 但文件头是原件的标红「疑似原件」，按原件处理。「已脱敏」只是文件头判断，并非逐字节复核；在高级区改了文件头时间的输出会被当作原件显示。批量开始前会核对每份录像的大小和修改时间，勾选后被新录像覆盖的会跳过；单份脱敏同样拒绝导出载入后已被改动的旧快照。
- **批量脱敏**：勾选左栏可处理的原始录像（支持「全选当前筛选」、文件对话框多选），右栏切到批量面板，只提供「推荐分享」「极致匿名」两档，不含排错开关与手动 opcode。开始前的确认框列出全部已选文件，被筛选隐藏的会单独标出。开始后冻结路径、档位与输出目录，逐份独立读取快照 → 识别与脱敏 → 回扫 → 独占原子写出；一份失败不影响其余，已有同名输出的跳过不覆盖，取消时保留已完成、可只重试失败项或继续未处理项。「复制汇总」只含序号、状态和脱敏后的文件名。
- **输出文件名**：`sanitized_<副本名>_<档位>_<原录像 SHA-256 前 8 位>[_debug].dat`。副本名按文件头 ContentFinderCondition 取客户端语言名称（查不到时为 `cfc<ID>`）；副本 ID 本就在文件头里，写进文件名不新增泄露，不写录制时间与原文件名。判断“已有同名输出”时同时检查 0.2.0.0 的旧命名 `sanitized_<hash8>_<档位>.dat`。Python CLI 的默认输出名为 `sanitized_<hash8>.dat`；带任一 `--keep-world/cid/account/banner` 时为 `sanitized_<hash8>_debug.dat`，显式指定的输出路径也必须以 `_debug.dat` 结尾，否则拒绝写出。

### 测试

```powershell
python -m unittest discover -s tests -v
dotnet test tests\ReplaySanitizer.Core.Tests\ReplaySanitizer.Core.Tests.csproj -c Release --nologo
```

## 自动探测机制

不写死 opcode。先找到 PlayerSpawn 得到已知玩家集合，再用已知值交叉定位其他封包：

1. **PlayerSpawn**：某个 opcode 的全部 segment 都满足 `长度 ≥ 652`、偏移 `8` 的 ContentId 非零、偏移 `594` 为合法角色名（UTF-8、2..31 字节、无控制字符，兼容国际服 `First Last` 与国服中文名）、偏移 `0x97` 的 ClassJob 属于文件头 `jobs[8]`。同一 ContentId / 姓名 / EntityId 映射不一致即判为自相矛盾。
2. **PartyList**：segment 内出现 ≥2 个已知 ContentId，且间距为固定步长（允许非整除尾部，如 `8 × 456 + 24`）；在槽位内定位 `name\0` 偏移，并用 PlayerSpawn 的 `homeWorld` / `currentWorld` 交叉核对 World 偏移（多候选时优先 `+0x50`）。尾部 ≥16B 时前 16B 视为 `PartyId` / `PartyId_2`。
3. **Banner**：长度 `8 × 176`，至少 2 个槽位在 `+0` / `+8` 命中已知 `(AccountId, ContentId)`，且 `+124` 命中该玩家的 CustomizeData。
4. **ModelEquip**：长度 `72`，段头 objectID 命中已知玩家 EntityId 时偏移 `0x11` 都等于该玩家 ClassJob。
5. **单人身份事件包（WorldPacket，如 Countdown）**：在其余 opcode 中，segment 同时命中同一已知玩家的 `ContentId`、`name\0` 与 `AccountId`/`EntityId`，并在 2 字节对齐位置交叉命中该玩家的 `homeWorld`/`currentWorld`（典型如 64B `Countdown`，`cid+8` 时多候选优先 `+0x14`）。

找不到 PlayerSpawn、任一封包出现多个候选、PartyList / 事件包布局不一致或无法确定 World 偏移（未加 `--keep-world`）时，直接报错退出。Banner / ModelEquip / PartyList / 事件包不存在时视为该录像没有对应封包。

## 4 层隐私边界

| 层 | 内容 | 处理 |
| --- | --- | --- |
| 1. 直接身份 | 姓名、ContentId、AccountId、PartyId、文件头 localCID 与录制时间 | 姓名优先替换为职业缩写（单职如 `PLD` / `WHM`，同职业 ≥2 人自动编号 `SCH 1` / `BLU 1..8`，按字节长度降序保长替换，`name\0` 优先再回扫裸名）；CID / AccountId / PartyId 在整个数据区按值替换为确定性假值；文件头 localCID 清零、时间戳改写 |
| 2. 服务器与社交属性 | World、称号、大国防联军与军衔、在线状态、眼镜 | PlayerSpawn、PartyList 槽位及单人身份事件包（如 Countdown）的 World 统一改写；Title / GC / GCRank / Glasses 清零；OnlineStatus 统一为 `0x24`（副本中）；ModelEquip 眼镜清零 |
| 3. 外观（`--job-look`） | 外貌、武器、防具、染色、冒险者铭牌、局内换装、玩家衍生 NPC | 按各自 ClassJob **原地精准覆写** PlayerSpawn、ModelEquip（按 objectID）、Banner（按槽位 ContentId）以及携带玩家原始外貌的 NPC 段（如忍者分身，同脸时再用武器/防具判定归属）；同职业 ≥2 人时自动按序号为全身校服与武器分配 8 组高对比纯色（原色/宝石红/金丝雀黄/松石青/樱花粉/南瓜橙/纯白/煤玉黑），方便高难远视角直接区分同职业；不对共用的防具块做全文件替换，避免同款幻化互踩。Banner 的自定义铭牌参数、装备 ItemId、染色/眼镜默认始终清零 |
| 4. 无法去除的侧信道 | 副本 ID、职业配置、精确时长、通关标记、战斗数值时间线 | 播放所必需，无法脱敏。若同场战斗被他人上传到 FFLogs，仍可能被关联 |

回扫校验覆盖：整个文件中的原始姓名 / CID / AccountId / PartyId（相应 `--keep-*` 关闭时）、每个 PlayerSpawn 与 PartyList 槽位的定点字段、`--job-look` 下的原始外貌残留与模板一致性、Banner 自定义铭牌清零、segment 链完整且 segment 头不变、输出与输入等长。任一项失败都不落盘。

`--keep-banner` 只保留铭牌参数与装备；同时开启 `--job-look` 时 Banner 中的外貌仍会匿名化，以保证外貌回扫通过。

切勿随 `.dat` 附带 Veever 分支的 `.dat.json`，也不要保留含原始录制日期与副本名的文件名。

## 已核验布局（7.57h 国际服 × 5、7.58 国服 build `14363711` × 1）

| 封包 | 7.57h 国际服 | 7.58 国服（`14363711`） | 长度 | 关键字段 |
| --- | --- | --- | --- | --- |
| PlayerSpawn | `0x017C` | `0x00D1` | 664 | AccountId `+0`、ContentId `+8`、Title `+0x10`、World `+0x14/+0x16`、GC `+0x19/+0x1A`、武器 `+0x30/+0x38`、ClassJob `+0x97`、OnlineStatus `+0x9E`、防具 `+0x21C`、二染 `+0x244`、眼镜 `+0x24E`、姓名 `+594`、外貌 `+626` |
| PartyList | `0x02E7` | `0x01EF` | 3672 = 8 × 456 + 24 | 槽位 name `+0`、ContentId `+48`、World `+0x50`；尾部 PartyId × 2 + 8B 人数信息 |
| Banner | `0x00AF` | `0x0084` | 1408 = 8 × 176 | AccountId `+0`、ContentId `+8`、flags `+16`、ClassJob `+17`、铭牌参数 `18..72`、ItemId `72..120`、外貌 `124..150`、染色/眼镜 `150..176` |
| ModelEquip | `0x0330` | 未出现（无人换装） | 72 | 武器 `0/8`、ClassJob `0x11`、防具 `20..60`、二染 `60..70`、眼镜 `70..72` |
| Countdown | — | `0x0264` | 64 | AccountId `+0`、ContentId `+8`、EntityId `+0x10`、World `+0x14`、Seconds `+0x16`、Name `+0x1B` |

## 适用范围与现状

- **定位**：专注 **8 人高难本** `.dat` 离线脱敏，不介入 ARR 插件的录制/播放/转换功能，不考虑 24 人团本 / 72 人战场等多人场景。
- **只负责脱敏，不负责版本转换**：输出保留原录像的 build 号与 opcode，不做任何版本或 opcode 转换。旧版本录到的录像在当前客户端能否播放，取决于 ARR 本身，与原件完全一致；原件放不了，脱敏版也放不了。
- **验收状态**：国服 7.58（build `14363711`）8 人本已完成实机录制、自动探测、脱敏播放验收，并补堵了 `Countdown` 倒计时包内 `+0x14` WorldId 漏点及同职业编号/高对比分色区分；国际服 7.58（build `14251429`）后续按需补验 1 份短 8 人本即可。
- **开源协议**：MIT License，详见 [LICENSE](LICENSE)。
