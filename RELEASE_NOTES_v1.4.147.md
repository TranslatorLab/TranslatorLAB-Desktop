# TranslatorLAB 1.4.147

## 简体中文

- 游戏和离线翻译保留完整章节。已译行仍提供上下文，模型只需输出缺失内容。加强行号和变量校验。
- 长短章交错调度，完成即补位。按实际词元数分配空间，减少长章重试时的等待。
- 修正部分英译中金额、收付款方向和否定语义错误。全部离线翻译在本机记录各项目进度和重试结果。
- 部分已适配的 Godot 和 Unity 游戏支持离线读取静态文本。改善对界面颜色、字号和变量的保护。

## 繁體中文

- 遊戲和離線翻譯保留完整章節。已譯行仍提供上下文，模型只需輸出缺少的內容。加強行號與變數檢查。
- 長短章交錯排程，完成即補位。依實際詞元數分配空間，減少長章重試時的等待。
- 修正部分英譯中金額、收付款方向與否定語意錯誤。全部離線翻譯在本機記錄各專案進度和重試結果。
- 部分已適配的 Godot 和 Unity 遊戲支援離線讀取靜態文字。改善介面顏色、字級與變數的保護。

## English

- Keep each chapter intact in live and offline translation. Cached lines stay in context while the model returns missing lines. Improved checks for row order and placeholders.
- Schedule short and long chapters together and refill slots as they finish. Token counts guide memory allocation and retries.
- Fixed some English to Chinese errors in amounts, payment direction and negation. The offline queue records local progress and retry results for each project.
- Supported Godot and Unity adapters can now read static text offline. Improved handling of interface colors, font sizes and variables.
