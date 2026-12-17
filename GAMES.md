# 测试过哪些游戏？ · Tested games

[⬇ 下载 Windows 版 · Download for Windows](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/latest/download/TranslatorLAB-Windows-x64.zip) · [按引擎查找 · Browse by engine](README.md#engines) · [反馈游戏问题 · Report a game](https://github.com/TranslatorLab/TranslatorLAB-Desktop/issues/new?template=compatibility.yml)

**按 Ctrl + F 搜游戏英文名或引擎名。** 例如搜 `Desert Stalker`、`Ren’Py` 或 `Unity`。同名游戏可能换过引擎，请核对你下载的版本。没有列出的游戏也可以先试同引擎的翻译方式。

**TranslatorLAB 1.4.131** · 以下为部分游戏的只读测试记录，按名称排序。测试用模拟译文检查文字能否读取、写入、回读或复用，未启动游戏。数字表示本次检查的条目或字段数，不代表已完成汉化、实际翻译质量或全剧情兼容。

Use **Ctrl + F** to find a title or engine. These selected checks used game data and simulated translations without launching the games. Counts measure the operation shown, not translation quality or full playthrough coverage. Different builds can use different engines.

| 游戏 · Game | 引擎或格式 · Engine or format | 实际验证 · What was checked |
| --- | --- | --- |
| A Perfect Couple | Ren’Py | 语言包写入并回读 6,719 条 · Pack round-trip |
| A Wife and Mother | Ren’Py | 语言包写入并回读 31,608 条 · Pack round-trip |
| Animus Non Grata – Special Edition | Ren’Py | 语言包写入并回读 14,489 条 · Pack round-trip |
| Anna – Exciting Affection (Chapter 3) | Ren’Py | 语言包写入并回读 894 条 · Pack round-trip |
| Anna – Exciting Affection (RPG Maker MV) | RPG Maker MV | 读取并复用 51,675 个字段 · Text fields reused |
| AsmodeusDesire | Godot | 读取内嵌语言表并复用 1,419 条 · Embedded translations reused |
| AWAM – Classroom Fantasies | Ren’Py | 语言包写入并回读 238 条 · Pack round-trip |
| AWAM – Playing Dress Up | Ren’Py | 语言包写入并回读 455 条 · Pack round-trip |
| Away From Home | Ren’Py | 语言包写入并回读 27,689 条 · Pack round-trip |
| Azeroth Survivors | MPQ | 独立字幕包回读 18,142 条 · Caption pack only |
| Between Us: Reckoning | Ren’Py | 语言包写入并回读 3,871 条 · Pack round-trip |
| Big Brother: Another Story Rebuild | Ren’Py | 语言包写入并回读 6,084 条 · Pack round-trip，含任务通知 · Includes quest messages |
| Cabin Corpse VN | Unity Mono | 核对并复用 4,047 个词条 · Dictionary entries reused |
| College of Mysteria | Ren’Py | 语言包写入并回读 13,775 条 · Pack round-trip |
| Desert Stalker | Ren’Py | 语言包写入并回读 40,076 条 · Pack round-trip |
| Dontstop | Ren’Py | **未读出静态对白**，可尝试区域字幕。No static dialogue found. Try screen OCR. |
| Edge of Desire | Ren’Py | 语言包写入并回读 2,304 条 · Pack round-trip |
| Flower in the Night | Unity IL2CPP | 独立字幕包回读 1,845 条 · Caption pack only |
| Happily Ever After: Rethought | Ren’Py | 语言包写入并回读 5,504 条 · Pack round-trip |
| Lydia Chronicles | Ren’Py | 语言包写入并回读 893 条 · Pack round-trip |
| Milf's Resort | Unity Mono | 核对并复用 5,297 个词条 · Dictionary entries reused |
| Milfy Cases | Ren’Py | 语言包写入并回读 6,109 条 · Pack round-trip |
| Mode [LIFE] | Unity IL2CPP | 独立字幕包回读 3,681 条 · Caption pack only |
| My Pleasure | Ren’Py | 语言包写入并回读 39,534 条 · Pack round-trip |
| NerveFade | Ren’Py | 语言包写入并回读 4,201 条 · Pack round-trip |
| No Saints Among Us | Ren’Py | 语言包写入并回读 5,269 条 · Pack round-trip |
| Private Eyes and Secret Desires | Ren’Py | 语言包写入并回读 9,288 条 · Pack round-trip |
| Saving Paula | Ren’Py | 语言包写入并回读 1,804 条 · Pack round-trip |
| The Big Step | Ren’Py | 语言包写入并回读 24,912 条 · Pack round-trip |
| The Big Step Season 2 | Ren’Py | 语言包写入并回读 13,886 条 · Pack round-trip |
| The Escort – Special Edition | Ren’Py | 语言包写入并回读 762 条 · Pack round-trip |
| The Price of Ambition | Ren’Py | 语言包写入并回读 644 条 · Pack round-trip |
| The Suburbs | Ren’Py | 语言包写入并回读 1,034 条 · Pack round-trip |
| Tutoring Malfoid | TKPK | 独立字幕包回读 2,073 条 · Caption pack only |
| Two Heroes and a Burden | Ren’Py | 语言包写入并回读 1,891 条 · Pack round-trip |
| Veil | Unity Mono | 核对并复用 5,207 个词条 · Dictionary entries reused |
| Wrong Chat | Ren’Py | 语言包写入并回读 96 条 · Pack round-trip |
| Yumi | Ren’Py | 语言包写入并回读 4,005 条 · Pack round-trip |
| 退魔女神 | RPG Maker MV | 读取并复用 5,362 个字段 · Text fields reused |

## 怎么判断能不能帮到我？ · What should I try?

- **语言包、字段、词条**：说明工具能处理这份游戏数据里的部分文字。要看剧情，先在主程序选择游戏启动文件。开发者制作语言包前，请在测试副本上校对并试用。
- **独立字幕**：可以尝试在画面上选取对白区域。译文显示在字幕中，游戏里的原文字不会被替换。
- **未读出静态对白**：暂时无法从这份数据直接制作整部游戏的语言包。可尝试区域字幕，识别效果受字体、背景和画面变化影响。

For a language pack or dictionary entry, try selecting the game executable first. Caption checks cover a separate subtitle display. If the scanner finds no dialogue, try selecting the dialogue area for OCR. Check exported packs on a test copy before sharing.

找不到你的游戏？请提供作品名、版本、引擎（如果知道）、语言方向和卡住的步骤。请勿上传游戏文件、存档或私人日志。
Missing a game? Share its title, version, engine if known, language pair and the step that failed. Keep game files, saves and private logs out of reports.
