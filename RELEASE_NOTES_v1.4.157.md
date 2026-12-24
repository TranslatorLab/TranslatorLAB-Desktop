# TranslatorLAB 1.4.157

## 简体中文

- 修复 HY 本地翻译把整批英文角色名原样标为已完成的问题。中文目标下加强人名音译与称呼翻译，识别重复原文和带箭头的双语结果。
- 自动备份并隔离旧机翻中明确未翻译的姓名，重新翻译时补齐。保留人工校对、代号和变量。
- 角色内心独白标签可复用对应的姓名译文，避免跨批出现不同译名。

## 繁體中文

- 修正 HY 本機翻譯將整批英文角色名原樣標為完成的問題。中文目標下加強姓名音譯與稱呼翻譯，辨識重複原文和帶箭頭的雙語結果。
- 自動備份並隔離舊機翻中明顯未翻譯的姓名，重新翻譯時補齊。保留人工校對、代號和變數。
- 角色內心獨白標籤可沿用對應的姓名譯文，避免不同批次使用不同譯名。

## English

- HY now checks English character names and role labels for Chinese targets. Copied source names and bilingual arrow output no longer count as successful machine translations.
- Back up and isolate affected machine drafts when loading the library. Keep manual corrections, identifiers and variables.
- Reuse the translated speaker name for matching thoughts labels across batches.
