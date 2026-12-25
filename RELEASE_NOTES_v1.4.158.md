# TranslatorLAB 1.4.158

## 简体中文

- 修复部分 Ren’Py 游戏手动指定英语后离线任务立即停止的问题。可安全读取的编译版英语和日语文本现在也能用于离线翻译。
- 按游戏对白标识和菜单译对读取扩展包内的英文，避免 AUTO 混入多种语言。保留章节顺序、选项和一句对应多句的对白。
- 跳过独立色值及部分脚本表达式。中文菜单遇到整句外语回显或语序重排时重新尝试，保留人工校对。

## 繁體中文

- 修正部分 Ren’Py 遊戲手動指定英語後離線工作立即停止的問題。可安全讀取的編譯版英語和日語文字現在也能用於離線翻譯。
- 依照遊戲對白識別碼和選單譯對讀取擴充包內的英文，避免 AUTO 混入多種語言。保留章節順序、選項和一句對應多句的對白。
- 略過獨立色碼及部分指令碼運算式。中文選單遇到整句外語照抄或語序重排時重新嘗試，保留人工校對。

## English

- Fix offline startup with manually selected English in Ren’Py games that ship readable compiled English or Japanese translations.
- Use dialogue IDs and menu pairs to select localized add-on content outside the standard language folder. Keep chapter order, choices and multi-line dialogue blocks.
- Skip standalone color codes and selected script expressions. Retry detected Latin-language menu echoes for Chinese targets and retain manual edits.
