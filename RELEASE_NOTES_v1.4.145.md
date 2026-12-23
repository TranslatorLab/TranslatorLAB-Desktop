# TranslatorLAB 1.4.145

## 简体中文

- 本地离线翻译和边玩边译支持滚动补位。一个章节完成就可提交下一个，较长的章节继续生成，不用等整批结束。
- 队列充足时最多有 32 个任务在途，实际同时生成的数量受显存和章节长度影响。每章保持完整，译文通过校验后单独保存。
- 切换章节时进度跟随当前剧情。暂停、跳转或取消后，已校验的译文保留。

## 繁體中文

- 本機離線翻譯和邊玩邊譯支援滾動補位。一章完成即可送出下一章，較長的章節繼續生成，無需等整批結束。
- 佇列充足時最多有 32 個任務在途，實際同時生成的數量受顯示記憶體和章節長度影響。每章保持完整，譯文通過驗證後個別儲存。
- 切換章節時進度跟隨目前劇情。暫停、跳轉或取消後，已驗證的譯文會保留。

## English

- Live and offline translation now submit a new chapter as soon as a slot opens. Longer chapters keep running while shorter ones finish.
- Up to 32 requests can be in flight. GPU memory and chapter length determine how many generate at once. Each chapter stays intact and is saved independently after validation.
- Progress follows the current chapter. Validated translations survive a pause, a scene change or cancellation.
