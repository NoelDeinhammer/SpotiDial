# Branch, PR & Release Workflow

Every feature, fix, or refactor follows this workflow:

1. **Branch from `main`:**
   - Features: `feat/<short-name>`
   - Bug fixes: `fix/<short-name>`
   - Performance / maintenance: `perf/<short-name>` or `chore/<short-name>`
2. **Develop & test locally:**
   - Run `powershell -ExecutionPolicy Bypass -File .\build.ps1` and verify zero compiler errors/warnings.
   - Visually inspect UI changes and benchmark affected features (FPS / RAM / capture affinity / hook behavior).
   - Never commit `settings.ini`, temp test files, or compiled `.exe` / `.zip` outputs.
3. **Open a Pull Request** targeting `main` with a clear summary and test results.
4. **Merge to `main`** once verified, then delete the feature branch.
5. **Release (when cutting a new version):**
   - Bump `AssemblyVersion` / `AssemblyFileVersion` in `src/AssemblyInfo.cs` and `tag.version` in `src/Lang.cs`.
   - Rebuild with `build.ps1`, tag `vX.Y.Z`, and publish a GitHub Release attaching `SpotifyVolumeKnob.exe` and `SpotifyVolumeKnob-Portable.zip`.
