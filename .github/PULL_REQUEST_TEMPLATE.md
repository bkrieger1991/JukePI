## Summary

Describe the motivation and changes introduced by this PR.

## Related Issue(s)

Fixes #

## Checklist

- [ ] Code, comments, logs, and technical docs are written in English; user-facing UI strings are in German.
- [ ] Commits follow Conventional Commits (`feat(...)`, `fix(...)`, `docs(...)`, `chore(...)`).
- [ ] All shell scripts (`*.sh`) use LF (`\n`) line endings only.
- [ ] Added/updated unit tests cover new logic or bug fixes.
- [ ] Verified test suites pass in `-c Release`:
  - [ ] `dotnet test test/JukePI.Pi.Test/JukePI.Pi.Test.csproj -c Release`
  - [ ] `dotnet test test/JukePI.WebApp.Test/JukePI.WebApp.Test.csproj -c Release`
  - [ ] `dotnet test test/JukePI.DesktopImporter.Test/JukePI.DesktopImporter.Test.csproj -c Release` (if applicable)
- [ ] Updated `PROJECT.md` / `INSTALL.md` if architecture, routes, or config changed.
