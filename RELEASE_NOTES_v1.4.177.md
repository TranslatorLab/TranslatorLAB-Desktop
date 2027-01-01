# TranslatorLAB 1.4.177

## 简体中文

- 修复本地 HY 续译长章节时反复生成已译位置、导致等待过久的问题。遇到分散的缺口时，只翻译未完成的连续对白，按原位置合并并校验整章。
- 主界面显示当前章节的处理进度和已有译文。整章通过校验并保存后，已翻译总数才增加。

## 繁體中文

- 修正本機 HY 續譯長章節時反覆產生已譯位置、導致等候過久的問題。遇到分散的缺口時，只翻譯未完成的連續對白，依原位置合併並驗證整章。
- 主畫面顯示目前章節的處理進度和已有譯文。整章通過驗證並儲存後，已翻譯總數才會增加。

## English

- Local HY can now resume long chapters with many gaps without generating a placeholder for each cached line. It translates the missing passages in parallel, restores their original positions and checks the complete chapter.
- The main window shows work in progress and existing translations separately. Only verified results count toward the project total.
