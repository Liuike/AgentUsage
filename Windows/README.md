# AgentUsage for Windows

The Windows edition is a native notification-area app for monitoring Codex and Gemini (via local Antigravity) usage. It uses the authenticated `codex app-server` and local Antigravity language server already installed on the machine and does not send analytics or telemetry.

## Requirements

- Windows 10 or Windows 11
- .NET Framework 4.7.2 or newer (included with supported Windows versions)
- Codex CLI / Codex Desktop and/or locally installed Antigravity (IDE, desktop app, or `agy` CLI)

Codex installed by the Codex Desktop app is discovered automatically in its versioned `%LOCALAPPDATA%\OpenAI\Codex\bin` directory, even when Explorer does not include that directory on `PATH`. For custom installations, set `AGENTUSAGE_CODEX_PATH` to the full path of `codex.exe` or `codex.cmd`.

For Gemini usage, AgentUsage discovers the running local Antigravity language server process and queries its loopback quota endpoints (`RetrieveUserQuotaSummary`, `GetUserStatus`, `GetCommandModelConfigs`). Set `AGENTUSAGE_ANTIGRAVITY_PATH` for a custom installation or `AGENTUSAGE_ANTIGRAVITY_URL` (plus optional `AGENTUSAGE_ANTIGRAVITY_CSRF`) to override endpoint discovery.

## Build and run

From PowerShell at the repository root:

```powershell
.\Scripts\build-windows.ps1
.\Windows\bin\AgentUsage.exe --show
```

No NuGet packages, SDK downloads, or JavaScript runtime are required. The build uses the .NET Framework compiler included with Windows.

To install under `%LOCALAPPDATA%\Programs\AgentUsage` and create a Start Menu shortcut:

```powershell
.\Scripts\install-windows.ps1
```

In a packaged release, extract the ZIP and run:

```powershell
.\Install-AgentUsage.ps1
```

Left-click an agent's tray icon to show or hide that agent's usage panel. Right-click it for open, refresh, startup, and quit commands.

## Windows behavior

- Settings are stored in `%APPDATA%\AgentUsage\settings.ini`.
- **Open on Startup** uses the current user's `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` key and does not require administrator access.
- Each active AI app gets its own notification-area icon reflecting the chosen metric and display mode, so multiple rings appear on the task tray when both Codex and Gemini (Antigravity) are active. Clicking each ring opens only that agent's usage view, and hovering it shows that provider's current limits.
- Day, Week, and Cumulative views use the same Codex activity data and visual language as the macOS app.
- Claude Code support is intentionally not part of the Windows edition.
