# Third-party downloads

Everything downloaded for this project: official source, exact version and SHA-256 of the file as downloaded.
Code copied or adapted from other projects is listed in `THIRD_PARTY_NOTICES.md`.

| Component | Version | URL | SHA-256 | License | Purpose |
|---|---|---|---|---|---|
| .NET SDK (win-x64, zip) | 10.0.404 (runtime 10.0.15, MSBuild 18.9.15) | https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-win-x64.zip | `f94f02eb8451605a893164bbd9c14e7f00ac8914c370c322822e6ac91b106bcc` | Microsoft Software License Terms, Microsoft .NET Library (`LICENSE.txt` in the zip); .NET sources are MIT | Build toolchain. Extracted per user, no admin, to `%LOCALAPPDATA%\Microsoft\dotnet`; run through `scripts/dotnet.ps1` or `scripts/dotnet.sh` |

## Notes

- .NET SDK, 2026-12-05: picked from the release metadata https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json
  (`latest-sdk` 10.0.404, release 10.0.15 of 2026-11-10). The zip (303,618,098 bytes) matched the SHA-512 published there:
  `330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee`.
  `dotnet.exe` carries a valid Microsoft Authenticode signature. The zip is kept in `%LOCALAPPDATA%\ClaudePetryk\downloads\dotnet-sdk\10.0.404\`.
