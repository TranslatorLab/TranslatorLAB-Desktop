# Engine and module map

The desktop detector currently recognizes six engine families or variants. Browser rendering has a separate extension. Coverage depends on how each title produces text.

| Module | Where text enters | Scope and limits |
| --- | --- | --- |
| Ren’Py | bridge/renpy8/bridge.rpy, Core/RenPyLegacyBridgeInstaller.cs, Core/GameTextCatalogScanner.cs | Dialogue, choices and screen text. Native language export uses LibraryExport, RenPyNativeTranslationStore and RenPyNativePackageService. Generated text can require runtime observation. |
| RPG Maker MV/MZ | bridge/rpgmaker/EN_CN_LiveTranslator_RPGMaker.js, Core/RpgMakerBridgeInstaller.cs | Event pages, choice windows and text drawing. Custom JS and image-based text need separate review. |
| Unity Mono | src/EnCn.LiveTranslator.UnityPlugin and Core/UnityLoaderInstaller.cs | Managed UI components, font routing and runtime events. Requires compatible runtime dependencies. |
| Unity IL2CPP | src/EnCn.LiveTranslator.UnityIl2Cpp | Version-specific support. Do not assume new games have compatible layouts. |
| Godot | bridge/godot/LiveBridge.gd and Core/GodotGameAdapter.cs | Selected compatible games. Check the detector before enabling a bridge. |
| HTML | browser/edge, src/EnCn.LiveTranslator.BrowserHost | DOM text on pages where the user enabled translation. A canvas is not a DOM text node. |

Core paths above refer to src/EnCn.LiveTranslator.Core. Use GameDetector → GameLibrary → TranslationRuntime → TranslationCoordinator → TranslationCache to trace the flow. TranslationProvider.cs defines the internal provider contract. ChatAdapter.cs contains the public API adapter. App controls are under src/EnCn.LiveTranslator.App.

## Adding an engine

1. Detect the engine using read-only metadata. Return unsupported on ambiguous input. Never run a game to infer its version.
2. Provide a safe replica or an editor-side export path. Do not replace original game data or saves.
3. Emit text with kind, stable context, original text, source and node. Keep story choices distinct from system menus. Avoid guessing a menu from a word alone.
4. Preserve placeholders, formatting and input hooks. Apply results only to the same live instance and generation. Prefer the visible scene over background translation.
5. Add synthetic tests for install, scene switch, cancellation, reload, cleanup, language toggle and offline reuse. Include failure cases for unknown versions. Report what was tested in a real engine separately.

## References

[Ren’Py dialogue and strings](https://www.renpy.org/doc/html/translation.html) · [Ren’Py translation CLI](https://www.renpy.org/doc/html/cli.html) · [RPG Maker MZ](https://developer.rpgmakerweb.com/rpg-maker-mz/) · [Godot CSV](https://docs.godotengine.org/en/stable/tutorials/i18n/localization_using_spreadsheets.html) · [Unity Localization CSV](https://docs.unity3d.com/Packages/com.unity.localization@1.5/manual/CSV.html)
