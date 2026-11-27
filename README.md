# wBox Send-To-Email (`SendReceipt.exe`)

A lightweight **.NET 10 WPF + SQLite** Windows System Tray application that lets cashiers and operators email printed `wBox` POS receipt images (`.jpg`) directly to customers.

## Key Features
- **Watch Folder (`ImageInv` / `Zreports`):** Monitors `C:\Restrnt\ImageInv` (including `{YYYYMMDD}` subfolders) or `C:\Restrnt\Zreports` for newly printed `.jpg` receipts while ignoring `.SIG` signature files.
- **Customer Email Input + Autocomplete:** Pre-selects the latest receipt `.jpg` with an instant preview and SQLite-backed customer email autocomplete.
- **Raw `.jpg` Attachment Only:** Sends a clean plain-text email with the original `.jpg` receipt attached without locking the source file.
- **`SENT RECEIPTS` Folder:** Automatically creates a `SENT RECEIPTS` folder beside `SendReceipt.exe` and copies every delivered receipt into `SENT RECEIPTS\{YYYYMMDD}\` while keeping `wBox`'s original `ImageInv` files untouched.
- **Offline Queue & Automatic Retry:** Persists pending dispatches in SQLite (`WAL` mode) and retries automatically in the background if offline.
- **Secure Local SMTP Credentials:** Encrypts the Sender SMTP Password / App Password locally with Windows DPAPI (`CurrentUser` scope), with quick presets for **Gmail**, **Microsoft 365 / Outlook**, and **Custom SMTP**.
- **Native `wBox` Toolbar Button + Global Hotkey Fallback:** Uses a Single-Instance Mutex + Named Pipe IPC so clicking the custom toolbar button in `wDesktop.exe` (or pressing `Ctrl+Shift+E`) pops the running tray window to the front.

## Building & Publishing a Standalone Portable `.exe`

Run the included publish script to execute all unit tests and produce a self-contained single-file `win-x86` executable (compatible with both 32-bit and 64-bit Windows POS terminals without needing `.NET 10` installed):

```powershell
powershell -ExecutionPolicy Bypass -File .\publish-portable.ps1 -Runtime win-x86
```

Output binary:
- `dist\win-x86\SendReceipt.exe`

## `wBox` POS Button Setup (`wConfiguration.exe`)
1. Copy `SendReceipt.exe` to a path `<= 32` characters on the POS terminal, such as `C:\SendMail\SendReceipt.exe` (27 characters).
2. Open `wConfiguration.exe` -> `Interface2` -> `Philippine`.
3. Enable **Swirl Payment** (`Config63.L65`), set **Button Caption** (`Config65.S28`) to `Email Receipt`, and set **EXE FileName (Full Path)** (`Config65.S16`) to `C:\SendMail\SendReceipt.exe`.
