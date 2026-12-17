# Standalone Ren’Py translations

## 1.4.131 · 任务通知

例如 `notify_queue.append(__("Quest «{}» unlocked!").format(__("Silver Tower")))`。扫描器会分别列出任务通知模板和名称，游戏在运行时填入名称。校对时保留占位符、两侧引号和名称顺序。导入上一版 ZIP 可复用通过检查的译文。

支持 notify_queue、notification_queue 和 notifications 的 append 调用，以及 renpy.notify 和 Notify。模板与一到四个名称须分别由 _ 或 __ 标记，且数量对应。此路径不会运行表达式，也不推测任意列表中的文字。无引号的空花括号、混合控制标签等仍有可能被跳过。应检查模型是否把道具、角色与任务名的含义译对。

## 1.4.114 · Ren’Py 条件界面文字

屏幕内的 text、label、tooltip 和 textbutton 可以紧贴引号。括号中的简单条件表达式可分别导出两个静态分支，例如 `textbutton ("Open" if closed else "Close") action Function(toggle)`。比较值、样式、回调参数与语言选择按钮不进入这条路径。遇到函数条件、混合拼接或动态下标时跳过。

## 1.4.113 · Ren’Py 对白与选项

整项目扫描会读取 renpy.say 中可确定的静态台词，以及带参数的对白、菜单项和带函数调用的转场。动态拼接、格式化表达式与超过 64 层的参数嵌套不在新增支持范围。仅收录显示原文，导出的语言包不执行原脚本。

## 1.4.108 · 按键与等待指令

CreatorBatch.Projection 在本机 Ren’Py 整项目导出时调用 CreatorRenPyContext.TryCreate。英语按键命令中的可识别键名及成对样式折叠为一个占位符，重复请求复用译文后由各行展开。单次句中等待以省略号表示，时长、原点号在本地恢复。多个停顿、非标准控制符、零散点号和混合变量不走该路径。

CreatorRenPySentence.Restore 拒绝缺失、额外或首尾停顿。失败时 CreatorBatch.Send 仅分段重试受影响条目。按键与等待使用独立的进度键，旧分段结果不会作为整句结果复用。在线接口和实时翻译保持原路径。

回归见 CreatorRenPyContextTests 和 tools/ReadOnlyMatrix/NativeTableProbe.cs。keyLines、pauseLines 为候选往返测试计数，需另外用本机模型和合成句验证翻译、样式与等待控制符。

## 1.4.107 · 菜单与整句翻译

CreatorRenPyProject.ProjectScan 只为源码已识别的系统界面按钮匹配菜单词典。相同原文在剧情、未知位置或编译条目中出现时取消资格。CreatorReview 通过 AUTO-MENU 摘要在更新时复核自动译文，保留人工修改。

CreatorBatch.ProjectInput / TranslateProjectAsync 与 CreatorRenPySentence 负责本机 Ren’Py 整项目短句。仅 ILocalRenPySentenceProvider 使用编号代替 1–4 个变量，表达式留在本地。独立缓存键隔离旧分段结果。标记损坏时只重试受影响条目。格式、等待指令和在线接口沿用原路径。

回归用例见 CreatorRenPyProjectTests、CreatorRenPySentenceTests。

## For players

Use a pack for the same release of the game. Close the game and unpack the ZIP into a separate copy of the installation. Merge the two game folders. Keep existing files backed up and check any conflicting paths before replacing them. A pack contains scripts, so only install packs from a source you trust.

Select a language in the game's settings, or press **Ctrl + Shift + L** to step through installed TranslatorLAB packs. After the last pack, the shortcut returns to the game language active when you started the cycle. If you started the session inside a pack or that language is no longer available, it returns to the original script language.

The shortcut is shared by the installed packs. It does not add a floating menu. A game can reserve the same key combination or disable keyboard shortcuts on a particular screen. Use the native language control in that case. Installing a pack does not set a startup language.

## Fonts on the player's computer

A pack carries its own licensed CJK and Latin fonts. It can also use locally installed Windows fonts. For example, Hindi and Bengali can use Nirmala UI, Khmer can use Leelawadee UI, Burmese can use Myanmar Text, and Tibetan can use Microsoft Himalaya. These Windows files stay on the computer. If a character is missing on a player's system, check which language fonts are installed there. A font with the right characters may still need a game that supports the script's shaping and reading direction.

## For authors

- **Full project export** scans supported source and compiled statements and builds an editable translation table. For an update, select your previous ZIP for that same project and language direction. Review retained translations when the surrounding story changes.
- **Saved translation export** includes the translations available from earlier sessions. It may have less coverage than a full project export. Both types include the same shortcut in version 1.4.101.
- **Review** rebuilds supported string tables from the current trusted templates. An inherited translation may also contain source-language dialogue blocks. Re-export these through the original project to preserve those blocks.
- **Fonts** require separate validation. Language registration and label checks cannot establish glyph coverage, line wrapping, shaping or right-to-left layout.

Before distributing a pack, verify that you have permission to share its contents, review untranslated lines and check the license files. Keep a clean copy of the original project. Do not include save files, API credentials, progress logs or personal information in your release.

## Checking a translation

Keep the game's commands in their original order. For example, keep both tags in `{i}Hello [name]{/i}` and keep the expression `[name]` intact. A wait such as `{w=1}` changes when the player can advance. A link may run an action. TranslatorLAB rejects a translation that adds, drops or changes these commands. A doubled opening brace displays a literal brace.

An empty pair of braces may be a slot that the game fills later. Export leaves that source unchanged and flags the location. When updating a project, an older pack containing such rows can still supply its other valid translations. The review editor requires a valid table, so rebuild the project with the old pack as the previous ZIP before editing it.

## For contributors

RenPyNativePackageService builds the standalone ZIP. RenPyLanguageSupport provides shared language registration and the native control adapter. The shortcut looks at owned registrations that the engine actually knows. An arbitrary language sharing a name prefix is not itself a registration. Switching calls the engine's Language action. The translator does not directly modify persistent preferences.

For regression tests run the app tests and the Python tests under tests/bridge. The standalone memory probe reads original and simulated translated strings as JSON. It executes only the translator's own shortcut template, with a simulated language action. Never load Python from a game or an imported ZIP into the probe.

To check local glyph coverage on Windows with Python, Pillow and fontTools, run the following from the source root using a fonts folder containing the two packaged faces and the folder of community UI JSON packs.

```text
python -B tests/bridge/probe_native_glyphs.py <fonts-folder> <ui-packs-folder>
```

The probe routes individual letters, marks and numbers from language names, interface translations and short built-in samples. It checks the selected font's character map and rasterizes each character independently. It reports missing or blank glyphs by code point and exits with a nonzero status on a miss. It does not run the game or test shaping, word wrapping or alignment.

See [Ren’Py catalog internals](RENPY_CATALOG.md) for how the scanner finds dialogue.
