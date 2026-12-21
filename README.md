# elevate-broker

Elevated PowerShell for AI coding agents on Windows — and root bash scripts on Linux — with a
human approving every script. The Linux version is described in [Linux](#linux).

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

Requirements: Windows 10/11 x64, PowerShell 7 (falls back to Windows PowerShell 5.1).

Download `elevate-broker-<version>-win-x64.msi` from the
[releases](https://github.com/sedlacl/elevate-broker/releases) and run it (one UAC prompt), or:

```powershell
msiexec /i elevate-broker-1.2.3-win-x64.msi /qn      # from an elevated PowerShell
```

The installer puts one exe into `%ProgramFiles%\elevate-broker` (writable only by
administrators — important, because that exe runs elevated) and adds a Start menu
shortcut *Elevate Broker* for all users. Uninstall it in *Settings → Apps*; the audit log in
`%ProgramFiles%\elevate-broker\logs` stays. The MSI is not code-signed, so SmartScreen may
warn about it; `SHA256SUMS` in the release lists its checksum.

From source — needs the .NET 10 SDK and the MSVC build tools (Native AOT links with `link.exe`):

```powershell
.\build.ps1                 # Native AOT build into .\publish
gsudo .\install.ps1         # or run it from an elevated PowerShell; -Uninstall removes it
```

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

## Linux

The same broker runs on Linux: the agent sends **bash** scripts, the broker runs them as root
after you approve them in a terminal — the terminal of an ssh session, or a root-owned `screen`
session that survives a dropped connection. Typical setup: the agent works on a dev server
(Claude Code / Cursor over ssh), you keep one ssh window open with the broker in it.

Requirements: x86-64 or arm64 Linux with glibc 2.34 or newer (Ubuntu 22.04+, Debian 12+),
`sudo` (sudo-rs works too), `/usr/bin/setsid` (util-linux), `bash`, and `screen` for the
screen mode.

On Debian and Ubuntu, install the package from the
[releases](https://github.com/sedlacl/elevate-broker/releases):

```bash
sudo apt install ./elevate-broker_1.2.3_amd64.deb     # or _arm64; sudo apt remove elevate-broker
```

It installs `/usr/bin/elevate-broker` (root:root 0755) and `/var/log/elevate-broker` (root
only). From source — the .NET 10 SDK with `clang` and `zlib1g-dev`, or just docker:
`build.sh` falls back to the .NET SDK container image:

```bash
./build.sh                 # Native AOT build into ./publish/linux-x64
sudo ./install.sh          # /usr/local/bin/elevate-broker (root:root 0755), /var/log/elevate-broker
```

Start the broker — one sudo password prompt — in one of two ways:

```bash
# In an ssh window of its own; requests show up in that window. -t is needed (a terminal).
ssh -t devbox elevate-broker start

# Or in a root-owned screen session that keeps running when ssh drops:
ssh -t devbox elevate-broker start --screen     # detach with Ctrl+A D
ssh -t devbox elevate-broker attach             # attach again (sudo screen -r)
```

`start --screen --detached` starts the screen session without attaching to it. Closing the ssh
window of a broker that is not in screen stops the broker; a script it is running is killed.
`sudo elevate-broker start` works too: the broker is still for the user who ran sudo
(`SUDO_UID`), not for root.

Then the agent (any process of your account) sends scripts — same options and exit codes as on
Windows, `--file` takes a bash script:

```bash
elevate-broker run --reason "Install nginx for the local proxy" --command "apt-get install -y nginx"
elevate-broker run --reason "Open port 8080" --file ./open-port.sh --cwd ~/src/app
elevate-broker status
```

The waiting request rings the terminal bell (and again after `--notify-after` seconds); a
terminal emulator turns that into a sound or a flashing tab/taskbar button, screen into
"Bell in window".

Instruction for the agent:

```markdown
## Root rights
Never call sudo, su, pkexec or doas. Run anything that needs root through elevate-broker, one
logical step per call, with a clear --reason:

    elevate-broker run --reason "<why>" --file <script.sh>

Put multi-step work into one bash script so the user can review it at once. Exit code 79 means
the broker is not running: ask the user to start it (`ssh -t <host> elevate-broker start`).
77 means the user denied the request: do not retry it unchanged.
```

How the Linux version protects the approval:

- **The approval happens in a terminal your account cannot type into.** The broker runs as
  root (sudo). In the ssh mode its input is the ssh session's terminal; in the screen mode the
  `screen` process itself runs as root, so its socket lives in root's socket folder and
  `screen -x` / `screen -X stuff y` from your account find nothing. (A `screen` or `tmux` of
  your own would let any of your processes type `y` into the broker — `start --screen` never
  does that.)
- **The socket is yours only.** `/run/elevate-broker/<uid>.sock`, mode 0600, owned by you, in a
  folder only root can write to (no squatting). The broker also checks the peer's uid
  (`SO_PEERCRED`) and refuses everybody else. Root (which passes any file mode anyway) may ask
  for the status, so `sudo elevate-broker status` works, but its requests are refused. The
  process chain of every request is read from `/proc`.
- **What you see is what runs.** bash reads the whole script from stdin before it runs any of
  it; stdin is `/dev/null` while the script runs, so a command cannot read the rest of the
  script as input. Hidden characters are shown as markers, as on Windows.
- **Nothing user-writable steers the root process.** Native AOT binary in `/usr/bin` (package)
  or `/usr/local/bin` (install.sh)
  (the broker refuses to run as root from a copy in your home or from a group/world-writable
  place); scripts run in `bash --noprofile --norc` with a fixed environment (`PATH` =
  sudo's secure path, `HOME=/root`, `LANG=C.UTF-8`, plus `SUDO_USER`/`SUDO_UID`/`SUDO_GID`);
  `sudo` and `screen` are called by absolute path, screen without `.screenrc`.
- **Disconnect means stop.** Each script runs as the leader of a new process group (setsid).
  Pressing `K`, the client going away, or the broker ending (Q, Ctrl+C, SIGHUP when ssh drops)
  kills the whole group; whatever the script leaves running in it is killed when it ends
  (like the job object on Windows). To start a lasting service, use `systemctl`.

What it does not protect against, on top of the Windows list:

- **sudo without a password.** If your account may run `sudo` without a password
  (`NOPASSWD`, or a cached sudo timestamp the agent's terminal can use), the agent does not
  need the broker at all. Require the password for your account.
- **Your shell's startup files are writable by the agent.** A changed `~/.bashrc` could wrap
  `sudo` or `elevate-broker` in the terminal where you start the broker. Glance at what you
  type the password into; `/usr/bin/sudo /usr/bin/elevate-broker serve` started from a
  clean shell is the paranoid way.

Audit log on Linux: `/var/log/elevate-broker/audit.jsonl` (folder readable by root only).

## Audit log

`%ProgramFiles%\elevate-broker\logs\audit.jsonl` — one JSON object per line: broker start/stop,
every request with client chain, directory, reason, source and full script, the decision
(`approved`, `approved-all`, `auto-approved`, `denied`, `expired`, `client-gone`) and the
result (`finished`/`killed`, exit code, duration). Script output is shown in the window but not
logged.

## Development

```powershell
dotnet build src\ElevateBroker            # Debug, framework-dependent (Windows or Linux)
```

The platform parts live in `*.Windows.cs` / `*.Unix.cs` and `Transport.cs` (named pipe vs.
Unix socket); the approval UI in `Server.cs` is shared.

Debug builds accept `serve --dev` (run without elevation) and `--test-approve-all` (approve
without asking) for automated tests. Both are compiled out of Release builds, which refuse them.

### Packages and releases

`.github/workflows/build.yml` builds the MSI (`packaging/windows`, WiX v5) and the `.deb`
packages for amd64 and arm64 (`packaging/linux/build-deb.sh`) on every push and pull request,
installs each one on a clean runner or container, checks it and uninstalls it again; the
packages are kept as workflow artifacts. Pushing a tag `vX.Y.Z` also publishes them, with
`SHA256SUMS`, as a GitHub release:

```bash
git tag v1.2.3 && git push origin v1.2.3
```

The version comes from the tag; other builds show the csproj version with `-dev.<run>`.

## License

[MIT](LICENSE)
