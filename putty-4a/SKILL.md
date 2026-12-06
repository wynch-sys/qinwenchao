---
name: putty-4a
description: Run commands in an already-authenticated PuTTY (and other SSH-capable) terminal windows and read back real output through the clipboard instead of screenshots. Use for any task that needs to execute a shell command on a remote server reached through 4A, when a new SSH session is unavailable, or when the only route in is a window the user has already opened.
user-invocable: false
---

# 4A PuTTY Clipboard Terminal

Operate an existing PuTTY session the user has already authenticated (for
example through 4A). Never create a new connection, bypass access controls, or
request credentials. Read-only inspection is preferred; sending a command
requires the user's authorization for that command.

## Why this exists

PuTTY on Windows draws its terminal with GDI, so the UI Automation tree exposes
only the title bar and system menu — generic GUI drivers cannot read the
terminal text at all, and screenshots cost far more tokens than the command
output. This skill uses PuTTY's *Copy All to Clipboard* and right-click paste,
so one call = one command and its plain-text output.

## Native persistent helper

The preferred entry point is the prebuilt native executable:

```powershell
$p = "$env:USERPROFILE\.claude\skills\putty-4a\bin\putty-4a.exe"
& $p -List
& $p -List -Match "10.151"
& $p -Title "<title>" -ReadOnly
& $p -Title "<title>" -Command "lscpu"
& $p -Title "<title>" -CommandFile "C:\path\cmd.txt"
& $p --stop       # optional: stop the per-user persistent host
```

The first operation starts a hidden host; subsequent operations connect to its
local named pipe. The pipe ACL is restricted to the current Windows user. The
host owns the STA clipboard/UI work, so callers do not need `powershell -STA`.
The native executable accepts the same `-List`, `-ReadOnly`, `-Validate`,
`-FocusTest`, `-Command`, `-CommandFile`, `-CompletionMarker`, `-Tail`, and
focus/clipboard switches as the legacy script. It also accepts `-Wait` with
`-Baseline` and `-CompletionMarker` for long-poll observation without input.
If the executable is absent, the companion plugin falls back to the legacy
PowerShell script. Do not fall back after a native request has been sent: an IPC
failure may mean the command was delivered, and retrying could duplicate it.

To rebuild from the checked-in source, run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:USERPROFILE\.claude\skills\putty-4a\native\build-native.ps1" -Output "$env:USERPROFILE\.claude\skills\putty-4a\bin\putty-4a.exe"
```

The build uses the Windows .NET Framework C# compiler and needs no .NET SDK.
`--self-test` checks the local IPC codec and completion/prompt parsers; it never
touches a window, clipboard, or remote session.

## Direct local slash command

Use `/putty-4a <IPv4> "<command>"` for direct local execution without a model
round-trip. The companion plugin calls this skill's shared helper directly,
shows the returned text, and records the same result as model-readable context.
The skill itself is model-only (`user-invocable: false`) so it does not compete
with the plugin's slash-command registration.

The plugin appends a unique `__PUTTY4A_DONE_<task>:<remote-exit-code>` marker.
A command that takes more than 10 seconds becomes a persisted asynchronous task;
it is never sent a second time. The native helper uses a 30-second long-poll
that returns on output growth, a completion marker, or a stable prompt; no extra
fixed 1/3/10/30-second timer is added between native observations. The legacy
PowerShell fallback retains intervals of 1 s (under 10 s), 3 s (under 1 min),
10 s (under 5 min), then 30 s. Focus returns immediately after the first
post-command copy. Use:

```text
/putty-4a tasks
/putty-4a status <task-id>
/putty-4a result <task-id>
```

Running tasks owned by the current Claude session resume their timers after a
plugin reload. Three consecutive read failures stop observation, not the remote
command. A result's remote exit code is distinct from the local helper exit code.

## Run a command

1. Find the window with `-List` (no input, no clipboard change) and match on
   the PuTTY window title. If several match, ask which to use; never hardcode
   a user's server title, username, hostname, or hardware facts. `-List` marks
   `minimized` windows — those are still readable with `-ReadOnly`, and Run
   restores the window before typing.
2. Tell the user not to use the mouse or keyboard during the operation.
3. Read the terminal first with `-ReadOnly`. Confirm the target and that a
   shell prompt is available. If the prompt state is uncertain or a foreground
   command may still be running, ask the user instead of typing.
4. Run with `-Title "<unique title>" -Command "<command>"`. Before typing, the
   helper requires two identical prompt-ended snapshots. It clears the current
   input line, sets the clipboard, pastes with PuTTY right-click, and presses
   Enter exactly once. After the first post-command copy, it immediately tries
   to restore the window that was foreground before PuTTY. Later polling uses
   window messages and does not require PuTTY to stay foreground. A deliberate
   user focus switch is respected. Use `-NoRestoreFocus` to leave focus in PuTTY.
5. Verify from the clipboard text, not screenshots and not the exit code alone.
   A helper failure is **not** proof the command did not run — re-read with
   `-ReadOnly` before deciding anything.

The native executable above is preferred. The old script remains available for
compatibility when the executable has not been built:

```powershell
$h = "$env:USERPROFILE\.claude\skills\putty-4a\scripts\putty-clipboard.ps1"
powershell -NoProfile -STA -ExecutionPolicy Bypass -File $h -List
powershell -NoProfile -STA -ExecutionPolicy Bypass -File $h -Title "<title>" -ReadOnly
powershell -NoProfile -STA -ExecutionPolicy Bypass -File $h -Title "<title>" -CommandFile "C:\path\cmd.txt"
```

The legacy path requires an STA PowerShell process for each invocation. The
native path performs its own STA setup and should be used for normal operation.

If `-List` says no windows but the user can see a terminal, ask whether it is
Windows Terminal or another SSH client. `-List` matches the PuTTY window class
only; see the last section for other clients.

## Exit codes

| Exit | Meaning | What to do |
|---|---|---|
| 0 | Command echoed and a prompt came back; stdout is the output | Done |
| 1 | Setup/argument/focus/clipboard error; the message says whether input was sent | Read the message, then `-ReadOnly` |
| 2 | Command not found in the copied buffer (e.g. right after `clear`) | Do **not** resend; `-ReadOnly` |
| 3 | Timed out; command was sent once | `-ReadOnly` and poll, or check the last line |
| 4 | Prompt pattern not detected | `-ReadOnly`; do not resend |

The helper sets stdout/stderr to UTF-8 and writes concise errors through
`Console.Error`, avoiding Windows PowerShell 5.1 code-page mojibake and nested
`Write-Error` stack traces.

## Reading the output

- Default returns the text after the echoed command line, trimmed to the last
  `-Tail N` lines (default 120). `-Tail 0` keeps everything; `-FullOutput`
  returns the whole copied terminal untrimmed.
- The wait ends early once the buffer grows past the pre-command snapshot and
  ends in a stable prompt (`$ # % >`), so a short command costs about a second
  instead of the full `-TimeoutSeconds`. Output that legitimately ends in `#`
  (e.g. `cat /etc/hosts`) is safe: the check also requires the buffer to be
  identical across two successive reads.
- For an unusual prompt, pass `-PromptPattern` (a .NET regex, e.g.
  `'^mysql> $'`).
- Bound long output server-side first: `dmesg | tail -n 50`,
  `journalctl -n 100 --no-pager`, `head -c 20000`.
- To make the copy contain only this command, run `clear` as its own step
  first (the clear step exits 2 by design — it wipes its own echo). Do not
  combine `clear; <cmd>`: the wiped echo breaks confirmation.
- `-ReadOnly` never focuses the window and can be used while a command streams.

## Commands containing quotes: use `-CommandFile`

Pass `-Command` only for short, quote-free commands. Whenever the command
contains `"` — JSON payloads, `jq`, `awk` with quoted strings — write the exact
text to a UTF-8 file and pass `-CommandFile`. The file is used verbatim, with
no argument-boundary re-parsing.

PowerShell → native `-File` → command line silently drops inner double quotes,
producing e.g. `--extra-args '{ignore_eos:true}'` and a confusing failure inside
the target program. The helper cannot repair this afterwards: quote-stripped
text is still a valid keystroke sequence. `-Command` and `-CommandFile` are
mutually exclusive; a missing file fails before the window is touched.

```powershell
# write the file with the Write tool, then:
powershell -NoProfile -STA -ExecutionPolicy Bypass -File $h -Title "<title>" -CommandFile "C:\temp\cmd.txt"
```

Avoid here-strings for this: a closing `"@` at column 0 inside a cmdlet whose
parenthesis is still open makes PowerShell continue the prompt instead of
closing the here-string, and the shell hangs. A file has no such hazard.

## Long-running commands

The direct plugin waits 10 seconds for the fast path, then returns a task ID.
With the native helper, subsequent observation uses `-Wait`: the persistent host
returns on a completion marker, output growth, or a stable prompt, with a
30-second deadline. The plugin immediately starts the next wait when needed;
there is no additional fixed polling timer. With the legacy PowerShell helper,
observation instead resumes with intervals increasing from 1 to 3, 10, and 30
seconds according to elapsed time. Use `status` or `result` with that ID; do not
start the same test again merely because it is still running. The unique
completion marker carries the remote command's `$?` value.
The marker, rather than the prompt alone, proves completion. If the prompt
returns stably without the marker, the task becomes an error and is not retried.

For model-driven helper use, `-TimeoutSeconds` still caps at 3600. A timeout is
not a test failure; it only means the helper stopped waiting. Never resend a
command or press Enter because output is delayed, and never type while a
foreground command is streaming.

## Focus failures

`Could not focus the intended PuTTY window; no terminal input sent.` means all
three pre-input activation attempts failed; nothing was typed. The helper
attaches to both the foreground and target window threads, and the diagnostic
suffix reports the `BringWindowToTop`, `SetForegroundWindow`, and attachment
results. Do not resend the remote command. Use `-Title "<title>" -FocusTest`
to test acquisition and restoration without terminal input or clipboard changes.

## Windows Terminal / WSL / other clients

PuTTY-only mechanisms (system-menu Copy All, right-click paste) do not apply to
Windows Terminal panes, which are UWP/XAML hosted. For those:

- No copy-all: select the text and copy, or have the command write a file you
  read back; `tmux capture-pane -p` is reliable when the session is in tmux.
- Paste is `Ctrl+Shift+V`, not right-click; send it as a key chord, not as
  clipboard text typed character by character.
- Prefer invoking `wsl.exe` or an SSH client directly over driving the pane.

## Safety and clipboard behavior

- `Ctrl+V` does not paste in PuTTY; the tested method is right-click.
- Do not rely on `Ctrl+Shift+A` to select/copy terminal contents in PuTTY.
- Do not send `Ctrl+U` blindly when a command could still be running.
- The helper uses PuTTY system-menu command `368` (*Copy All to Clipboard*),
  verified by its label, and refuses if absent. If the menu changes, stop and
  verify rather than invoking a guessed menu ID.
- The user's clipboard is saved before and restored after the operation,
  including on error. Images/file lists cannot be restored; the helper reports
  this on stderr. `-NoKeepClipboard` leaves the terminal text in place on
  purpose. Never expose passwords, tokens, keys or unrelated terminal contents.
- All clipboard operations take a global cross-process mutex
  (`putty_ctl_global_op_lock`). The clipboard is a system singleton, so parallel
  agent calls corrupt each other. On lock timeout, wait — do not kill the
  holder.
- Do not retry execution automatically after errors, timeouts or focus changes.

## Validation

`-Validate` checks prerequisites and Copy All support without focusing,
typing, or touching the clipboard. `-FocusTest` checks cross-process focus
acquisition and restoration without terminal input or clipboard changes.
`-ReadOnly` and `-Validate` work on a minimized window (the helper restores it
when it sends input or runs a focus test). To prove the route end to end, use
`-ReadOnly` first, then a harmless read-only command the user approves, e.g.
`hostname` or `lscpu`.
