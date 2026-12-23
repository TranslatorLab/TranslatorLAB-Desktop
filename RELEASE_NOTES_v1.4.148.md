# TranslatorLAB 1.4.148

## 简体中文

- 长短章节交错补位。缓存占多数的中短章保留全文，只要求返回缺译行。超长章重试时按剩余文本调整输出空间。重试完整章节时，持续生成的内容会刷新超时计时，不重复计算进度。
- 加强英文照抄、连续错行、截断及占位符检查。RPG Maker 的剧情文本可保留单独出现的方括号。
- 修复部分 Ren’Py 页码模板无法完成的问题，减少把播放命令、计时参数和英文缩写残片识别为台词。分别核对同文的对白和界面项目。
- 离线界面文字仍整组提交。编号与顺序正确时，单项格式错误不再丢弃同组其他合格译文。

## 繁體中文

- 長短章節交錯補位。快取占多數的中短章保留全文，只要求傳回缺譯行。超長章重試時依剩餘文字調整輸出空間。重試完整章節時，持續產生的內容會重設逾時計時，不重複計算進度。
- 加強英文照抄、連續錯行、截斷和預留位置檢查。RPG Maker 的劇情文字可保留單獨出現的方括號。
- 修正部分 Ren’Py 頁碼範本無法完成的問題，減少將播放指令、計時參數和英文縮寫殘片辨識為臺詞。分別核對文字相同的對白與介面項目。
- 離線介面文字仍整組送出。編號與順序正確時，單項格式錯誤不再丟棄同組其他合格譯文。

## English

- Mix short and long chapters. With most lines cached, smaller chapters still send all text but request only missing lines. Long retries get more room. Active generation resets the timeout without double-counting.
- Check for copied English, shifted dialogue, truncated lines and damaged placeholders. Preserve standalone brackets in RPG Maker dialogue.
- Handle Ren’Py page numbers and reduce false matches on playback commands, timing values and English contractions. Check distinct dialogue and interface entries that share the same wording.
- Offline interface text still travels as one group. With the order and IDs verified, a formatting error in one entry no longer discards other valid entries.
