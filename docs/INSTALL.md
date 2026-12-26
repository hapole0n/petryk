# Installation on Windows 11

You need Windows 11, the .NET SDK 10 and, for `petryk-tap`, the C++ build tools of Visual Studio. No administrator rights.

```powershell
git clone https://github.com/hapole0n/petryk.git
cd petryk
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install.ps1 -DryRun    # shows the plan
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install.ps1
```

| Step | Where |
|---|---|
| Program | `%LOCALAPPDATA%\Programs\Petryk` |
| Speech models, downloaded from their official pages and checked with SHA-256 | `%LOCALAPPDATA%\Petryk\models` |
| Start after sign-in, 10 s later | task `Petryk` in the Task Scheduler |
| Settings | `%APPDATA%\Petryk\settings.json` |

`-InstallStatuslineTap` also puts `petryk-tap` into the status line of the assistant. It keeps the old command and a backup of the
settings, `scripts\restore-statusline.ps1` puts them back.

From the first start the microphone is on as long as the widget runs. "Microphone on" in the right-click menu switches it off, in
`settings.json` the key is `microphoneOn`.

To try it without installing: `dotnet run --project src\Petryk -- --demo` shows invented numbers and all states.

`scripts\uninstall.ps1` removes the program, the task and the shortcut and asks before it deletes data.

## Known limits

- Only the main taskbar at the bottom, on the main screen.
- When the program crashes later, the task does not start it again.
- The Windows code was last run on the author's laptop on 7 December 2026. After that it was sorted into projects and renamed. Since
  then the build and the tests run in CI, the program itself has not been looked at on a real taskbar.
