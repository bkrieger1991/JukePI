# Contributing to JukePI

Thank you for your interest in contributing to JukePI! Please follow the guidelines below so reviews stay fast and all components remain consistent.

## Development Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/) (or newer preview SDK supporting `net10.0`)
- Docker Desktop / Engine (for testing `Dockerfile` and `docker-compose.yml` changes)
- Windows (optional): only required to build/test `src/JukePI.DesktopImporter` (`.NET 10` WPF)

## Running the Test Suites

All three test projects should pass before submitting a pull request:

```bash
# 1. Raspberry Pi application tests
dotnet test test/JukePI.Pi.Test/JukePI.Pi.Test.csproj -c Release

# 2. Cloud WebApp tests (SQLite in-memory; skips Postgres-only tests unless connection env var is set)
dotnet test test/JukePI.WebApp.Test/JukePI.WebApp.Test.csproj -c Release

# 3. Desktop Media-Importer tests (on Windows, or via dotnet test JukePI.slnx)
dotnet test test/JukePI.DesktopImporter.Test/JukePI.DesktopImporter.Test.csproj -c Release
```

To also run PostgreSQL provider integration tests locally:

```bash
docker run -d --name jukepi-pg-test -e POSTGRES_DB=jukepi_ci -e POSTGRES_USER=jukepi -e POSTGRES_PASSWORD=ci_password -p 5432:5432 postgres:16-alpine
export JUKEPI_TEST_POSTGRES_CONNECTION="Host=localhost;Port=5432;Database=jukepi_ci;Username=jukepi;Password=ci_password"
dotnet test test/JukePI.WebApp.Test/JukePI.WebApp.Test.csproj -c Release --filter "Category=Postgres"
```

## Coding Rules & Conventions

1. **Language Split:**
   - **English:** All C# code, identifiers, comments, logs, shell scripts, commit messages, and technical documentation (`README.md`, `PROJECT.md`, `INSTALL.md`, etc.).
   - **German:** All user-facing UI strings (`src/JukePI.WebApp`, `src/JukePI.Pi/UI`, `src/JukePI.DesktopImporter`), user alerts, and error messages shown on screen.
2. **Commits:** Use [Conventional Commits](https://www.conventionalcommits.org/) (`feat(pi): ...`, `fix(webapp): ...`, `docs: ...`, `chore(ci): ...`). Keep each commit focused on a single concern.
3. **Shell Scripts:** All `.sh` files (`jukepi-install.sh`, `scripts/*.sh`, `scripts/ota-migrations/*.sh`) must use **LF (`\n`)** line endings — never CRLF.
4. **Architecture & Safety Invariants:**
   - Do **not** add `yt-dlp`, `deno`, or `python3` to the Cloud Docker container or Raspberry Pi runtime.
   - Always enforce `VolumeScaler.VirtualToRealVolume` (`max_hardware_limit`) on every playback backend (`mpv`, Spotify, Windows).
   - Never store plaintext device/provisioning/importer tokens or Spotify credentials in the Cloud database or logs.
   - Keep `PROJECT.md` and `INSTALL.md` in sync whenever behavior, routes, configuration keys, or test counts change.

## Pull Request Process

1. Fork the repository and create a feature branch from `main`.
2. Implement your change along with unit/integration tests for any new logic or bug fix.
3. Verify all relevant test suites pass in `-c Release`.
4. Fill out the checklist in `.github/PULL_REQUEST_TEMPLATE.md` and open a PR against `main`.
