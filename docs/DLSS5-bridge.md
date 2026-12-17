# DLSS5 bridge contributor guide

The Ren’Py bridge is open for contributions. Start with [the scene tests](../tests/bridge/test_dlss5_presentation.py) and [skip and resume tests](../tests/bridge/test_dlss5_skip_resume.py).

Run from the repository root with Python 3 on Windows.

```powershell
python -B -m unittest discover -s tests/bridge -p "test_dlss5*.py"
```

For optional native movie tests, set RENPY_TEST_ENGINE_ROOT to an authorized SDK's renpy directory. These fixtures exercise bridge logic without starting a game. GPU hardware and runtime validation are separate. Private vendor binaries, model weights, credentials and game files are excluded.

## What to change

* [Session setup](../src/TranslatorLab.Core/Dlss5GameSession.cs) starts the host and prepares the external bridge.
* [Frame handling](../bridge/renpy8/dlss5.rpy) admits visible assets, holds a prior frame while waiting, and falls back to native pixels if the wait expires. Preserve input focus and release it when the current frame becomes visible.
* [Host](../tools/dlss5/host.py) validates messages. Keep sequence, generation and control revision checks intact. A stale result must never prove that the current frame was enhanced.
* [Video](../bridge/renpy8/dlss5_video.rpy) handles segment changes and decoder handoff. Test both slow and missing frames.

## Pull requests

Include a small synthetic reproduction, expected and observed behavior, engine version, CPU or GPU path, and test results. Separate simulated results from hardware observations. Keep saves, raw logs, user paths, private keys and proprietary assets out of issues and patches. AI-assisted changes follow the same review and testing requirements.
