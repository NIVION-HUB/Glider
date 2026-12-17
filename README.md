# Glider

Standalone Windows 11 desktop AI companion built with **.NET 10 (C# / WPF)** and a local **Glider Python brain** communicating over Protocol v1 WebSocket (`ws://127.0.0.1:8765/v1/session`).

## Features

- **Native Windows 11 Capture & Privacy (`Glider.Windows`):**
  - Windows Graphics Capture (`WgcCaptureService` + D3D11 readback) with `PerMonitorV2` DPI awareness.
  - All Glider windows excluded from screen capture (`WDA_EXCLUDEFROMCAPTURE` + HWND exclusion).
  - UI Automation (`UiaAccessibilityService`) password-subtree exclusion and physical pixel redaction before JPEG encoding.
- **Four Execution Modes:**
  - **Dry-run:** Shows planned actions without sending OS input.
  - **Background:** Acts only inside a bound Private target window using UI Automation and verified window messages without moving the mouse cursor.
  - **Drive:** Global `SendInput` control behind explicit consent, `OurTag` input isolation, held-input tracking, and double-`Esc` kill switch.
  - **Guide:** Explains and points visually without posting OS input.
- **Voice Input & Shortcuts:**
  - 24 kHz mono signed PCM16 capture (`winmm.dll`) with **Microphone Priority** ranking in **Settings → Microphone**.
  - Customizable **Push to talk** (`Ctrl+Space` default) and **Hands-free mode** (`Double-tap RightAlt` default) in **Settings → Shortcuts**.
- **Wispr-Style Pill & 7-State Companion:**
  - Bottom-center floating `PillWindow` with live waveform bars and quick mic/menu controls; collapsing the menu keeps the Pill docked cleanly.
  - 7-state floating companion cursor (`Idle`, `Listening`, `Thinking`, `Working`, `Paused`, `Error`, `Done`).

## Quick Start

1. Copy `.env.example` to `.env` (or configure API keys in **Settings → API Keys**) and add your key (e.g., `GEMINI_API_KEY`).
2. Launch Glider:
   ```powershell
   .\run_glider.ps1
   ```
3. Press **`Ctrl+Space`** (or click **`🎙`**) to speak, or type a request in the popover and click **Run**. Press **`Esc` twice within 1 second** at any time to stop immediately.

## Project Structure

```text
Glider/
├── Glider.sln                 # .NET 10 WPF + core + tests solution
├── pyproject.toml             # Local Python `glider` brain package
├── protocol/                  # glider-protocol.v1.json schema
├── brain/                     # Local Python brain (`src/glider/`, `scripts/fake_brain.py`)
├── src/
│   ├── Glider.App/            # WPF Tray, Pill, Popover, Companion Overlay, Settings, Modals
│   ├── Glider.Core/           # SessionCoordinator, BrainProcessManager, Preferences, Consent
│   ├── Glider.Protocol/       # Protocol v1 DTOs, HMAC OwnerProof, 13-byte >BdI media framing
│   └── Glider.Windows/        # WGC Capture, UIA STA Worker, AudioCaptureService, Hooks, SendInput
├── tests/                     # xUnit test projects (Protocol, Core, Windows, App)
└── run_glider.ps1             # Launcher script
```

## Running Tests

```powershell
dotnet test Glider.sln
```
