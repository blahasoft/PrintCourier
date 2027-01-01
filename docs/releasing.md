# Releasing

1. Raise `<Version>` in `Directory.Build.props`, commit, and run the tests:
   `dotnet test tests/PrintCourier.Tests`, and `tests/cups/run.sh` in a Linux container (see its first lines).
2. Windows, on the computer with the code signing certificate:
   `powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1` creates the signed `dist\PrintCourier.exe`.
   Try the update with it: while the previous release is installed and running, copy the new file to
   `%LOCALAPPDATA%\Programs\PrintCourier\PrintCourier.new.exe` and start it with `--update`. It has to replace the running version,
   start and connect by itself.
3. Linux: `packaging/linux/build.sh x64` and `packaging/linux/build.sh arm64` create the `.tar.gz` and `.deb` files in `dist/`.
4. Create a GitHub release with the tag `v<version>` and attach `PrintCourier.exe` and the Linux files. Keep the name
   `PrintCourier.exe`: agents on Windows look for it in the latest release, compare its SHA-256 with the one GitHub shows, check
   that it is signed by the same publisher (tested by `tests/windows/signature.ps1`) and that it really is PrintCourier of the
   version in the tag, and install it. A draft or a pre-release is not offered to anybody.
   Uploading in the browser can fail for the Linux files and leave them unfinished. The command line works:
   `gh release upload v<version> <files> --repo blahasoft/PrintCourier`.
5. Check that GitHub shows the same SHA-256 for every file as `sha256sum` (`Get-FileHash` on Windows) does for the built one.
6. Watch one computer with the previous release update itself (a minute after the agent starts).

Agents look for a new version a minute after they start and then once a day.
