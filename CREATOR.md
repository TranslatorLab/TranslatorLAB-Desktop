# Create a language pack · 制作语言包

Open **File → Developer** (文件 → 开发者 · 制作语言包). Work on a project you have permission to translate. Back up the project before importing a result. Choose the source and target languages, engine and model, then choose a fresh ZIP outside the project.

| Input | What to select | Using the ZIP |
| --- | --- | --- |
| Ren’Py project | Select the directory containing game, one level above the scripts. | Merge into a separate copy, then use Ctrl + Shift + L to cycle the original and installed TranslatorLAB languages. Check keyboard conflicts, fonts and the included review report. |
| Ren’Py SDK templates | Generate empty translations in the SDK for your chosen language. Select the matching game/tl/language folder, for example game/tl/japanese. | Merge game/tl into a copy of the same project. Ensure the project has a language switch and fonts for that language. Run lint and play through branches. |
| RPG Maker MV/MZ | Project root containing data or www/data | Merge changed JSON into a separate matching build. Check events, names, control codes and line breaks. Never overwrite an updated build with older data. |
| Unity Localization / Godot | A UTF-8 localization CSV with a source column | Import the translated CSV through the editor, verify locale mappings and rebuild. A CSV alone cannot patch a shipped executable. |

## Direct project export

The project route handles standard one-line dialogue, choices and selected screen statements in .rpy scripts. It can also extract recognized Say and Menu fields from supported .rpyc files and compatible RPA 2/3 containers. The reader interprets a bounded subset of the data format without importing Python modules or running project scripts. If a source and compiled file share a name, the source wins. Only share a language pack with the rights holder’s permission.

The standalone package uses Ren’Py string translations. Identical source strings share one translation, so ambiguous short choices need review. The language shortcut is included only in direct project exports. Check the report and README for omissions. Unrecognized AST formats, dynamic strings and custom screens may need SDK templates or live translation. A synthetic Ren’Py 8.5.0 project was tested with loose source, compiled dialogue and compiled dialogue in RPA 3.0.

直接选择含 game 的项目根目录。解压到同版本游戏副本，在游戏内按 Ctrl + Shift + L 切换原文及已安装的语言。检查包内报告、按键冲突和短句。相同原文使用同一译文，依赖语境的对白建议改用 SDK 模板。

## SDK template workflow

Ren’Py example from the SDK directory, with a trusted project only

~~~text
./renpy.sh /path/to/project translate japanese --empty
./renpy.sh /path/to/project lint
~~~

Generate first, then import the ZIP into the test copy before linting that copy. The exporter handles standard one-line dialogue and old/new strings. It retains filled translations. It rejects executable or unsupported template syntax. Review the report for skipped lines, short phrases and unchanged translations. Dynamic strings, plugin code, pictures, voice, fonts and layout can need manual work. For the separate player-side Ren’Py workflow use the existing library export command.

Local HY is the default. The optional API sends project text to the selected provider and may cost money. Set a request limit. For retries the local Library/Creator folder holds translations with hashed identifiers. Reuse the same input path, language pair and model to resume. To force a new pass, close the app and move the relevant journal out of that folder. Do not share journals. Keys are session-only.

开发者先在 Ren’Py SDK 中为目标语言生成空模板，再选对应的语言目录。ZIP 解压到同版本测试副本，检查语言切换、字体和选项。RPG Maker 的 JSON 会替换数据，请只合并到副本。Unity 和 Godot 的 CSV 要导回编辑器。机器译文需要校对，尤其是短选项。API 可能收费，本地资料库会保留已完成的译文。

## Contributor entry points

MainWindow.Creator.cs handles selection and consent. CreatorExport.cs routes one operation, journals completed translations and commits the ZIP after success. CreatorRenPy.cs, CreatorRenPyProject.cs, RenPyCompiledDialogue.cs, CreatorRpgMaker.cs and CreatorCsv.cs own format validation and rendering. Add synthetic fixtures to the matching Creator*Tests.cs. See [engine references](ENGINES.md).
