# TranslatorLAB 1.4.149

## 简体中文

- 离线翻译时可以启动当前游戏或另一款游戏。支持一个前台游戏和一个后台队列。同一游戏共用翻译会话，另一款游戏并行时可能临时使用 CPU。
- 在左侧右键点击游戏可启动游戏、打开目录或选择“优先离线翻译”。优先项目排在当前游戏之后。DLSS5 按游戏单独保存，默认关闭，下次启动或连接时生效。
- 修复部分 HY-MT3 长章被限制在 16,384 个 Token 的问题。保留整章上下文，接近完成时仅请求缺失行。队列显示失败章节和剩余行数，其他游戏处理完后再重试一次。
- 复用重复文本和可验证的占位符模板，对可识别的角色名去重并批量处理。加强简体中文、对白截断和异常行号检查。

## 繁體中文

- 離線翻譯時可以啟動目前的遊戲或另一款遊戲。支援一款前景遊戲和一個背景佇列。同一遊戲共用翻譯工作階段，另一款遊戲同時執行時可能暫時使用 CPU。
- 在左側以滑鼠右鍵點選遊戲，可啟動遊戲、開啟資料夾或選擇優先離線翻譯。優先項目排在目前遊戲之後。DLSS5 依遊戲分別儲存，預設關閉，下次啟動或連線時生效。
- 修正部分 HY-MT3 長章節受到 16,384 個 Token 限制的問題。保留整章上下文，接近完成時只要求翻譯缺漏的行。佇列顯示失敗章節及剩餘行數，處理完其他遊戲後再重試一次。
- 重複使用相同文字和通過驗證的預留位置範本，將可辨識的角色名去重後整批處理。加強簡體中文、對白截斷和異常行號檢查。

## English

- Launch the same game or a different one while an offline queue runs. One foreground game can run alongside one queue. The same game shares a session. A second session may temporarily use the CPU.
- Right-click a game to launch it, open its folder or move it next in the offline queue. DLSS5 defaults to off and is saved per game. Changes apply on the next launch or attachment.
- Fixed a 16,384-token limit affecting some long HY-MT3 chapters. Keep full chapter context and request only missing lines near completion. The queue shows failed chapters and remaining lines, then retries once after other games.
- Reuse repeated text and validated placeholder templates. Deduplicate and batch recognized character names. Improved checks for Simplified Chinese, truncated dialogue and stray row numbers.
