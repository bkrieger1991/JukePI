# Security Policy

## Supported Versions

Security updates are provided on the active `main` branch and the latest tagged release.

## Reporting a Vulnerability

Please **do not** report security vulnerabilities through public GitHub issues.

Instead, report vulnerabilities privately via **GitHub Security Advisories** (**Security → Advisories → Report a vulnerability** in this repository). Include:

- A description of the affected component (`JukePI.WebApp`, `JukePI.Pi`, `JukePI.DesktopImporter`, or installer/OTA scripts)
- Steps to reproduce or a proof-of-concept
- Potential impact and any suggested remediation

We aim to acknowledge reports within **72 hours** and keep you updated as a fix is prepared and validated.

## Security Model Overview

- **Multi-Tenant Isolation:** Every Cloud database entity, API query, uploaded file, WebSocket broadcast, and backup export is strictly scoped by `HouseholdId`.
- **Token Hygiene:** Device (`jb_dev_...`), provisioning (`jb_prov_...`), and importer (`jb_imp_...`) bearer tokens are stored exclusively as SHA-256 hashes in the database; raw secrets are shown only once upon creation and never logged.
- **Credential Isolation on Pi:** Device credentials (`/opt/jukepi/device_credentials.json`) and optional Spotify Connect credentials (`/opt/jukepi/spotify/`) stay local on the Raspberry Pi (`0600`/`0700`) and are never uploaded to the Cloud database or included in backups.
- **OTA Integrity & Least Privilege:** `OtaUpdater` validates SHA-256 manifests and blocks archive path traversal, symlinks, hardlinks, and device nodes (`SafeExtractTarGz`). The `jukepi` Linux service user runs unprivileged with passwordless `sudo` restricted in `/etc/sudoers.d/jukepi` solely to `systemctl reboot/poweroff/restart` and `/usr/local/sbin/jukepi-run-ota-migration`.
