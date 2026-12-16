# Build inputs

The solution build and the standalone deployment are separate. Start with the README build commands. For an isolated interface preview run the application executable under src/EnCn.LiveTranslator.App/bin/x64/Release with --ui-preview --ui-snapshot and an absolute empty output directory.

## Additional distribution inputs

* Use a dedicated checkout in a workspace with empty sibling work and outputs directories. Inspect tools/Publish-Current.ps1 and tools/Publish-Release.ps1. Prefer -StageOnly while testing. The deployment scripts are intended for a dedicated staging machine.
* Supply a Win64 MinGW-w64 compiler to src/EnCn.LiveTranslator.Launcher/Build-Launcher.ps1. The launcher contains its own toolchain notices.
* For Unity Mono supply an authorized set of compatible Unity managed reference assemblies via UnityManagedPath and [BepInEx 5.4.23.5](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.5) under third_party/BepInExRuntime. For IL2CPP consult third_party/UnityDoorstopIl2Cpp/PROVENANCE.md for the external loader. Proprietary Unity engine files are excluded.
* For local translation supply an offline runtime matching the file checks in tools/Publish-Release.ps1, including Python, llama.cpp, required libraries and notices. The [model manifest](https://github.com/TranslatorLab/Models/tree/main/approved) identifies the default HY-MT2 file. Weights are excluded. The standard client can download model weights separately.
* Third-party components, including Noto fonts, retain their original licenses. Keep notices alongside them. The optional GPU adapter's MIT sources and attribution are in tools/dlss5. Separate third-party enhancement runtimes are excluded.
* Official publisher credentials and signing keys are never distributed. Building source does not require them. Do not run publishing tools against a live installation for development tests.
