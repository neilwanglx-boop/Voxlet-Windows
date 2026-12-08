# Windows tests

Build the app from the repository root. The offline word-correction suite requires Python 3 and no model or credential:

```powershell
python tests/learn/acceptance.py
```

Recordings for manual dictation and overlay checks can be generated from neutral text with `tests\make-test-audio.ps1` in Windows PowerShell. It requires the Windows desktop speech voices Microsoft Huihui (Chinese) and Microsoft Zira (English). Generated WAVs are ignored by Git. Install SenseVoice before running audio tests.

`e2e.ps1` and `e2e-handsfree.ps1` are desktop interaction checks. Run them from a disposable Windows user profile with the model installed. They simulate global hotkeys and take control of the keyboard focus.

The packaged app can also render a first-run preview from a fresh data directory using `--snapshot <folder> --setup`. Set `VOXLET_DATA_DIR` to a new test folder before running this preview.
