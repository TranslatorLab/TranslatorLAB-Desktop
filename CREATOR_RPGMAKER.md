# RPG Maker MV / MZ language packs

## Export and test

1. Choose **File → Developer** and select RPG Maker MV/MZ. Pick the project root containing `data/` or `www/data/`. If both exist, the exporter uses the web build under www.
2. Choose the source and target languages. HY runs locally. With an online provider, visible text fragments go to the service you select. Only use a provider authorized for your project.
3. Choose a new ZIP outside the project. Keep the original project and a backup of your saves. Extract the ZIP into a separate test copy of the **same build**. Check the folder layout before merging.
4. Check the title screen, menus, long dialogue, character names, choices, branch results and battle messages. Check the target font, wrapping and line breaks. An exported ZIP does not include new fonts.
5. Export again for a new game build. Each changed JSON file includes the whole map or database table. Applying old files to a newer build can undo changes to events and scripts. Only distribute content you have permission to share.

## Carry translations to a new build

1. Keep the original ZIP exported with TranslatorLAB 1.4.116 or later. Editing the translated game tables alone does not update its reuse index.
2. Select RPG Maker MV / MZ, the original language pair and the option to reuse exact translations from an older ZIP. Choose the **new** project directory, then select the previous ZIP from the same game. Save to a new ZIP outside the project.
3. Check the report and merge the new data folder into a test copy of the new build. Never merge the previous build's tables into a newer game. Keep the new ZIP for the next update.

The importer reads only `TranslatorLAB-rpg.json`. It matches the complete source field, including whitespace and control codes, by SHA-256. It replays translated fragments through the normal controls and name-box checks and rebuilds the tables from the current project. Deleted fields do not carry over. Reordered choices use the new branch indices. Changed fields run through the normal translation cache and model. If a translation no longer fits a changed context, export again without reusing that ZIP and review the results.

Use a trusted ZIP. The index is not a digital signature or a game identity check. It contains hashes and translated fragments, so treat it as game content. A language mismatch, missing index or rejected fragment stops the import. Uncheck reuse to make a fresh export. For large projects the index is bounded at 500,000 unique entries and a conservative 64 MiB estimate. The report counts omissions. These fields still appear in the exported game data when translated.

## Quest journals

In a supported project, the ZIP includes `data/Quests.json` or `www/data/Quests.json` if a quest translation changed. Check the journal in a separate test copy before distribution. A plugin that uses a title to look up a quest may depend on the original spelling.

The supported table is an array indexed by positive quest ID. A row has integer `id`, `cat`, and `icon`, string `name` and `desc`, and arrays `steps` and `rewards`. Only the first element of a seven-element step with the recognized types can supply text. Unused rows in angle brackets, conditions, scripts, reward records and the header at index zero stay unchanged. Other quest formats may require a separate adapter.

## Bracketed narration

A whole message such as `\.[Wait for me!]` can contain a sentence in brackets after a timing command. In this case the provider receives only the sentence. The surrounding spaces, timing command and brackets stay in the game data. Test the same message in live mode and in the exported JSON.

Detection requires a complete bracketed sentence with terminal punctuation. It excludes nested expressions, resource paths and ambiguous commands. A plugin argument such as `\V[2]` does not qualify. Projects using custom bracket syntax should check the affected messages before distribution.

## Name boxes and text styles

The export tool understands the same speaker labels as live mode. In `\NC<\C[2]Guard\C[0]>\FIWait!`, only `Guard` and `Wait!` need translation. Color changes, the name box, its alignment and the font command stay in the event data. Font commands FB, FI and FR can be adjacent to a word. A command with a resource argument such as `\FRAME[portrait.png]` stays intact. Test projects with other plugin conventions separately.

The exporter checks the sequence of controls again after replacing visible text. A broken name box stops export. When resuming an interrupted export, invalid name fragments are requested again. The original game data and existing ZIP files stay unchanged.

## Contributor guide

The exporter accepts ordinary JSON database files. It does not unpack encrypted data. See CreatorRpgMaker.cs in the Core project.

| Data | Eligible text |
|---|---|
| Maps | Display name and event pages |
| Common events and troops | Event lists and troop pages |
| Messages | Speaker field when present (101), normal and scrolling lines (401, 405) |
| Choices | Labels (102) and matching branch captions (402) scoped to indentation, ending at 404 |
| Actor changes | Name, nickname and profile (320, 324, 325) |
| Database | Explicit columns for actors, classes, skills, items, weapons, armor, enemies and states |
| System | Game title, currency, selected type lists and recognized terms |
| Quest journal | Name, description and supported step labels in Quests.json |

Skip scripts, plugin code, notes, asset references and internal names. A plugin can use a visible label as a lookup key. Test these interactions separately. Do not add a recursive string replacement pass.

Discovery and rendering use the same field visitor. The visitor keeps control sequences such as `\V[1]`, `\C[2]` and `%1` in the JSON and sends only the surrounding text. Translating split fragments can affect word order. Review sentences containing variables. Unexpected control sequences in a reply stop the export. A retry ignores unsafe cached fragments. The progress log is local and can contain translated content. Never commit it.

RpgMakerTextSyntax.TryNarration defines the shared frame. RenPyTextProtector uses it only for RPG Maker requests. CreatorRpgMaker and CreatorBatch preserve the same bounds during export and reject damaged replies before resuming from a journal. The version 2 cache migration checks old generated entries for unchanged English narration when translating into Chinese, Japanese, Korean or Russian. It does not reapply the earlier font migration to version 1 entries.

For a new field, add synthetic positive and negative cases to CreatorRpgMakerTests and CreatorBatchTests. Include a neighboring script or identifier with identical text. Verify that labels change, identifiers stay intact, nested branches remain linked and cancellation leaves no partial ZIP.

Run from the source root on Windows with the app test dependencies installed.

```powershell
dotnet test tests/EnCn.LiveTranslator.App.Tests -c Release --filter "FullyQualifiedName~CreatorRpgMakerTests|FullyQualifiedName~CreatorBatchTests"
```

The optional ReadOnlyMatrix probe uses in-memory archives and reverse-order synthetic replies. It compares decoded JSON with the single-item implementation. The quest probe also restores only the allowed edits in the decoded archive and compares all remaining JSON against the input. Both translation paths share the field visitor, so only independent fixtures and in-engine checks can establish whether a new field belongs in the allowlist.
