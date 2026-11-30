# elevate-broker

Elevated PowerShell for AI coding agents on Windows, with a human approving every script.

Tools like `gsudo` or the Windows `sudo` command raise a UAC prompt that says
*"Windows PowerShell wants to make changes"* — it never shows **what** will run. When an
agent needs admin rights ten times in a row you get ten identical prompts and no idea what
you are approving.

elevate-broker turns that around:

- You start **one elevated broker window** (one UAC prompt).
- The agent (running without admin rights) sends PowerShell scripts to it.
- The window shows each script in full — with the reason the agent gave, the working
  directory and the chain of processes that sent it — and waits for your key:

  | Key | Action |
  |-----|--------|
  | `Y` | run this script |
  | `N` | deny it |
  | `A` | run it and auto-approve everything for the next N minutes (default 10) |
  | `X` | turn auto-approve off again |
  | `K` | kill the running script (whole process tree) |
  | `Q` | quit the broker (pending requests are denied) |

- If a request waits more than a few seconds (`--notify-after`, default 5, `0` = never), a
  Windows notification pops up; clicking it brings the broker window to the front.
- Output and exit code stream back to the agent, so a call looks like an ordinary command.
- Every request, decision and result goes to an audit log.

```
════════════════════════════════════════════════════════════════════════
 Request #3   14:03:22   approval timeout 300 s
 From    claude(31684) → pwsh(2428) → elevate-broker(4961)
 Dir     C:\src\myapp
 Reason  Restart the print spooler after the driver update
 Source  --command
────────────────────────────────────────────────────────────────────────
 1 │ Restart-Service Spooler -Force
 2 │ Get-Service Spooler | Select-Object Status
────────────────────────────────────────────────────────────────────────
[Y] run   [N] deny   [A] run + auto-approve for 10 min   [Q] deny + quit broker
```

## Install

Requirements: Windows 10/11 x64, PowerShell 7 (falls back to Windows PowerShell 5.1),
.NET 10 SDK and the MSVC build tools to build (Native AOT links with `link.exe`).

```powershell
.\build.ps1                 # Native AOT build into .\publish
gsudo .\install.ps1         # or run it from an elevated PowerShell
```

The installer copies one exe to `%ProgramFiles%\elevate-broker` (writable only by
administrators — important, because that exe runs elevated) and adds a Start menu
shortcut *Elevate Broker*. `install.ps1 -Uninstall` removes both.

## Use

Start the broker once per session — from the Start menu, or from any shell:

```powershell
& "$env:ProgramFiles\elevate-broker\elevate-broker.exe" start
```

Then send scripts:

```powershell
$eb = "$env:ProgramFiles\elevate-broker\elevate-broker.exe"
& $eb run --reason "Open port 8080 for the dev server" --command "New-NetFirewallRule -DisplayName dev8080 -Direction Inbound -LocalPort 8080 -Protocol TCP -Action Allow"
& $eb run --reason "Install the service" --file .\install-service.ps1 --cwd C:\src\svc
Get-Content .\fix.ps1 | & $eb run --reason "Repair registry keys" --stdin
& $eb status
```

| `run` option | |
|---|---|
| `--reason <text>` | required — what the script does and why it needs admin rights |
| `--command <script>` / `--file <path>` / `--stdin` | exactly one script source; `--file` is read by the client and its **content** is sent, so what you see is what runs |
| `--cwd <dir>` | working directory (default: current) |
| `--timeout <s>` | how long to wait for your decision (default 300, max 3600) |

Exit codes of `run`: the script's own exit code, or `77` denied, `78` not approved in time,
`79` broker not running, `70` broker or protocol error, `64` bad arguments.

### Telling an agent to use it

Example instruction for Claude Code (`CLAUDE.md`), Cursor rules and similar:

```markdown
## Admin rights
Never call gsudo, sudo or Start-Process -Verb RunAs. Run anything that needs admin rights through
elevate-broker, one logical step per call, with a clear --reason:

    & "$env:ProgramFiles\elevate-broker\elevate-broker.exe" run --reason "<why>" --file <script.ps1> ; exit $LASTEXITCODE

Put multi-step work into one script file so the user can review it at once. Exit code 79 means the
broker is not running: ask the user to start it ("Elevate Broker" in the Start menu). 77 means the
user denied the request: do not retry it unchanged.
```

## How it works and what it protects

- **The approval happens in the elevated window.** The agent runs at medium integrity;
  Windows (UIPI) does not let it send keystrokes to, read the memory of, or kill an elevated
  process. It can ask, it cannot approve.
- **What you see is what runs.** The script text travels inside the request and is fed to
  PowerShell on stdin, where it runs as one script block — no temp file that could be swapped
  between approval and execution. Control characters, ANSI escape sequences and invisible or
  bidirectional Unicode characters in the script, reason and directory are shown as visible
  markers (`<1B>`, `<U+202E>`), so text cannot hide or rewrite what is on screen. The same
  applies to the script's output echoed in the window and to the notification text.
- **Nothing user-writable steers the elevated process.**
  - The broker is a Native AOT exe: no .NET runtime that `DOTNET_*` / `CORECLR_*` variables or
    startup hooks could inject into.
  - Scripts run in `pwsh -NoProfile -NonInteractive` with an environment built from
    *machine* variables only (user variables live in `HKCU`, writable without elevation).
  - `PSModulePath` is reset to the machine module folders, so a module in
    `Documents\PowerShell\Modules` cannot shadow a command.
  - Machine `PATH` entries inside the user profile (installers like to add them) are dropped;
    the broker prints how many at start-up.
- **The pipe is yours only.** `\\.\pipe\elevate-broker-<your SID>` allows read/write for your
  account, full control for Administrators and SYSTEM, and denies network access. Your account
  cannot create additional instances of it, and the broker refuses to start if the name is
  already taken (pipe squatting).
- **Disconnect means stop.** If the client goes away (agent cancelled, timeout), a queued
  request is withdrawn and a running script is killed together with its child processes
  (job object).

What it does **not** protect against:

- Approving something harmful. Read the script. A script that calls another file
  (`& .\setup.ps1`, `msiexec /i something.msi`) runs that file's current content — which you
  did not see and which a non-elevated process could change. Prefer `--file`, so the content
  itself is shown.
- Auto-approve (`A`) is a blank cheque for its duration. Keep it short; `X` ends it.
- Any process running as you can send requests — that is the point — and you will see its
  process chain.
- Scripts cannot read interactive input (stdin is the script itself); use non-interactive
  switches (`-Force`, `-Confirm:$false`, `/quiet`).

## Audit log

`%ProgramFiles%\elevate-broker\logs\audit.jsonl` — one JSON object per line: broker start/stop,
every request with client chain, directory, reason, source and full script, the decision
(`approved`, `approved-all`, `auto-approved`, `denied`, `expired`, `client-gone`) and the
result (`finished`/`killed`, exit code, duration). Script output is shown in the window but not
logged.

## Development

```powershell
dotnet build src\ElevateBroker            # Debug, framework-dependent
```

Debug builds accept `serve --dev` (run without elevation) and `--test-approve-all` (approve
without asking) for automated tests. Both are compiled out of Release builds, which refuse them.

## License

[MIT](LICENSE)
