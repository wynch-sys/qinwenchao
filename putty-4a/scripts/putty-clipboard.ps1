[CmdletBinding(DefaultParameterSetName = "ReadOnly")]
param(
    [Parameter(Mandatory = $true, ParameterSetName = "ReadOnly")]
    [Parameter(Mandatory = $true, ParameterSetName = "Run")]
    [Parameter(Mandatory = $true, ParameterSetName = "Validate")]
    [Parameter(Mandatory = $true, ParameterSetName = "FocusTest")]
    [string]$Title,

    # List visible PuTTY windows without focusing, typing, or touching the
    # clipboard. Optional -Match narrows the title substring.
    [Parameter(Mandatory = $true, ParameterSetName = "List")]
    [switch]$List,

    [Parameter(ParameterSetName = "List")]
    [string]$Match = "",

    [Parameter(ParameterSetName = "Run")]
    [string]$Command,

    # Run mode: read the command text verbatim from a UTF-8 file instead of
    # -Command. Use this whenever the command contains double quotes (JSON
    # payloads such as --extra-args '{"ignore_eos":true}'). Passing such text
    # through a PowerShell/native argument boundary silently drops the inner
    # double quotes, which corrupts the command without any error from PuTTY.
    [Parameter(ParameterSetName = "Run")]
    [string]$CommandFile,

    # Unique marker appended by the local plugin. Its numeric suffix is the
    # remote command's exit code, not this helper's exit code.
    [Parameter(ParameterSetName = "Run")]
    [string]$CompletionMarker,

    [Parameter(ParameterSetName = "ReadOnly")]
    [switch]$ReadOnly,

    [Parameter(ParameterSetName = "Validate")]
    [switch]$Validate,

    # Focus the matching window and restore the previous window without
    # sending terminal input or touching the clipboard.
    [Parameter(Mandatory = $true, ParameterSetName = "FocusTest")]
    [switch]$FocusTest,

    [Parameter(ParameterSetName = "Run")]
    [ValidateRange(1, 3600)]
    [int]$TimeoutSeconds = 15,

    [switch]$FullOutput,

    [int]$Tail = 120,

    [switch]$NoKeepClipboard,

    # Run mode: leave focus in PuTTY instead of restoring the window that was
    # foreground before command execution. By default, focus is restored right
    # after the first post-command copy; later polling works in the background.
    [Parameter(ParameterSetName = "Run")]
    [switch]$NoRestoreFocus,

    # .NET regex, not POSIX: '[[:space:]]' would silently match the literal
    # characters [ : s p a c e instead of whitespace.
    [string]$PromptPattern = '[#$%>][ \t]*$'
)

# Keep old callers working without maintaining a second active implementation.
# The native executable is preferred by the plugin and skill; this branch is
# intentionally before Add-Type so legacy callers do not pay compilation cost.
$nativeHelper = Join-Path $PSScriptRoot '..\bin\putty-4a.exe'
if (Test-Path -LiteralPath $nativeHelper) {
    $nativeArgs = @()
    foreach ($entry in $PSBoundParameters.GetEnumerator()) {
        if ($entry.Value -is [switch]) {
            if ($entry.Value.IsPresent) { $nativeArgs += "-$($entry.Key)" }
        } else {
            $nativeArgs += "-$($entry.Key)"
            $nativeArgs += [string]$entry.Value
        }
    }
    & $nativeHelper @nativeArgs
    exit $LASTEXITCODE
}

$ErrorActionPreference = "Stop"
$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8
Add-Type -AssemblyName System.Windows.Forms

Add-Type -ReferencedAssemblies System.Windows.Forms @"
using System;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public static class Putty4aClipboard {
    [DllImport("user32.dll")] static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr desktop, EnumWindowsProc callback, IntPtr param);
    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr processId);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetSystemMenu(IntPtr hwnd, bool revert);
    [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr menu);
    [DllImport("user32.dll")] static extern uint GetMenuItemID(IntPtr menu, int position);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuStringW(IntPtr menu, uint item, StringBuilder text, int max, uint flags);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, IntPtr extraInfo);

    struct RECT { public int Left, Top, Right, Bottom; }
    const uint CopyAllCommand = 368;
    static Exception workerError;

    // ---- cross-process clipboard lock ----
    // Shares the mutex name with putty_ctl.py (OP_LOCK_NAME), so this script and
    // putty_ctl.py serialize against each other: the clipboard is a system-wide
    // singleton and concurrent set/read/copy-all operations corrupt each other
    // (e.g. pasting terminal history into the shell line by line).
    const string OpLockName = "putty_ctl_global_op_lock";
    const int OpLockTimeoutMs = 120000;
    static Mutex opLock;

    // ---- user-clipboard save/restore state ----
    static bool clipSaveOk, savedHadText, savedHadNontext;
    static string savedClipText;

    static void OpLockAcquire() {
        if (opLock == null) opLock = new Mutex(false, OpLockName);
        try {
            if (!opLock.WaitOne(OpLockTimeoutMs))
                throw new Exception("Another putty clipboard operation is holding the global clipboard lock. The clipboard is a system singleton; concurrent operations corrupt each other. Retry after it finishes.");
        }
        catch (AbandonedMutexException) {
            // Previous holder process died without releasing; the mutex is now ours.
        }
    }

    static void OpLockRelease() {
        try { opLock.ReleaseMutex(); } catch (Exception) { }
    }

    // Clipboard viewer (Win+V history etc.) briefly locks the clipboard right
    // after a write; immediate re-open fails half-open. Retry with backoff.
    static string ReadTextRetry() {
        for (int i = 0; i < 4; i++) {
            try {
                if (!Clipboard.ContainsText()) return null;
                return Clipboard.GetText();
            }
            catch (Exception) { Thread.Sleep(150); }
        }
        throw new Exception("Clipboard read failed after retries.");
    }

    static void WriteTextRetry(string text) {
        for (int i = 0; i < 4; i++) {
            try { Clipboard.SetText(text); return; }
            catch (Exception) { Thread.Sleep(150); }
        }
        throw new Exception("Clipboard write failed after retries.");
    }

    static void SaveClipboardState() {
        clipSaveOk = false; savedHadText = false; savedHadNontext = false; savedClipText = null;
        for (int i = 0; i < 4; i++) {
            try {
                savedHadText = Clipboard.ContainsText();
                savedHadNontext = !savedHadText &&
                    (Clipboard.ContainsImage() || Clipboard.ContainsFileDropList() || Clipboard.ContainsAudio());
                savedClipText = savedHadText ? Clipboard.GetText() : null;
                clipSaveOk = true;
                return;
            }
            catch (Exception) { Thread.Sleep(150); }
        }
        Console.Error.WriteLine("[clipboard] save failed; continuing without restore.");
    }

    static void RestoreClipboardState(bool keep) {
        if (!keep || !clipSaveOk) return;
        if (savedHadText) { WriteTextRetry(savedClipText); return; }
        if (savedHadNontext) {
            Console.Error.WriteLine("[clipboard] previous clipboard had non-text data (image/files); cannot be restored, terminal text left in place.");
            return;
        }
        // Clipboard was empty before the operation: restore it to empty.
        for (int i = 0; i < 4; i++) {
            try { Clipboard.Clear(); return; }
            catch (Exception) { Thread.Sleep(150); }
        }
    }

    static IntPtr FindUnique(string title, IntPtr desktop) {
        IntPtr found = IntPtr.Zero;
        int count = 0;
        EnumDesktopWindows(desktop, (hwnd, param) => {
            StringBuilder caption = new StringBuilder(512);
            GetWindowText(hwnd, caption, caption.Capacity);
            if (IsWindowVisible(hwnd) && caption.ToString().IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0) {
                found = hwnd;
                count++;
            }
            return true;
        }, IntPtr.Zero);
        if (count == 0) throw new Exception("No visible PuTTY window matches the specified title. This helper matches the PuTTY window class only; a Windows Terminal / WSL / other SSH client is not visible to it. Run -List to see what is present.");
        if (count > 1) throw new Exception("Multiple visible windows match; provide a unique title.");
        return found;
    }

    static void VerifyCopyAll(IntPtr terminal) {
        IntPtr menu = GetSystemMenu(terminal, false);
        int count = GetMenuItemCount(menu);
        for (int i = 0; i < count; i++) {
            if (GetMenuItemID(menu, i) == CopyAllCommand) {
                StringBuilder label = new StringBuilder(256);
                GetMenuStringW(menu, (uint)i, label, label.Capacity, 0x400);
                string normalizedLabel = label.ToString().Replace("&", "");
                if (normalizedLabel.IndexOf("Copy All to Clipboard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    label.ToString().Contains("复制")) return;
            }
        }
        throw new Exception("PuTTY Copy All to Clipboard menu command 368 was not verified; no terminal input sent.");
    }

    static string CopyAll(IntPtr terminal) {
        VerifyCopyAll(terminal);
        OpLockAcquire();
        try {
            SendMessage(terminal, 0x0111, new IntPtr(CopyAllCommand), IntPtr.Zero);
            Thread.Sleep(250);
            return ReadTextRetry() ?? "";
        }
        finally { OpLockRelease(); }
    }

    static bool TryActivate(IntPtr target, out string detail) {
        detail = "";
        if (!IsWindow(target)) {
            detail = "target window no longer exists";
            return false;
        }
        if (IsIconic(target)) ShowWindow(target, 9);

        IntPtr foreground = GetForegroundWindow();
        uint currentThread = GetCurrentThreadId();
        uint foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, IntPtr.Zero);
        uint targetThread = GetWindowThreadProcessId(target, IntPtr.Zero);
        bool attachedForeground = false;
        bool attachedTarget = false;
        bool brought = false;
        bool set = false;

        try {
            // Windows foreground permission belongs to the foreground thread.
            // Attach to it as well as the target so cross-process transitions
            // between Windows Terminal and PuTTY use the same input state.
            if (foregroundThread != 0 && foregroundThread != currentThread)
                attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
            if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);
            brought = BringWindowToTop(target);
            set = SetForegroundWindow(target);
        }
        finally {
            if (attachedTarget) AttachThreadInput(currentThread, targetThread, false);
            if (attachedForeground) AttachThreadInput(currentThread, foregroundThread, false);
        }

        Thread.Sleep(250);
        bool active = GetForegroundWindow() == target;
        detail = string.Format(
            "bring={0}, set={1}, attachForeground={2}, attachTarget={3}, foregroundThread={4}, targetThread={5}",
            brought, set, attachedForeground, attachedTarget, foregroundThread, targetThread);
        return active;
    }

    static void Focus(IntPtr terminal) {
        string detail = "";
        // Retries happen only before any terminal input has been sent.
        for (int attempt = 0; attempt < 3; attempt++) {
            if (TryActivate(terminal, out detail)) return;
            Thread.Sleep(200);
        }
        throw new Exception("Could not focus the intended PuTTY window; no terminal input sent. " + detail);
    }

    static bool RestorePreviousFocus(IntPtr previous, IntPtr terminal) {
        if (previous == IntPtr.Zero || previous == terminal) return true;
        if (!IsWindow(previous)) {
            Console.Error.WriteLine("[focus] Previous window no longer exists; cannot restore focus.");
            return false;
        }

        string detail = "";
        for (int attempt = 0; attempt < 3; attempt++) {
            // Respect a deliberate window switch made while the command was running.
            if (GetForegroundWindow() != terminal) return false;
            if (TryActivate(previous, out detail)) return true;
            Thread.Sleep(200);
        }
        Console.Error.WriteLine("[focus] Could not restore the previous foreground window. " + detail);
        return false;
    }

    // Prompt detection without System.Text.RegularExpressions: keep the helper
    // compilable with a single Add-Type reference set, and avoid the global
    // unhandled-exception hook PowerShell installs for Regex timeouts.
    // Deliberately lenient: the copied buffer ends in a newline, so a prompt is
    // whatever non-blank line ends with one of $ # % > .
    static bool HasPrompt(string text, string pattern) {
        int end = text.Length;
        while (end > 0 && (text[end - 1] == '\n' || text[end - 1] == '\r' || text[end - 1] == ' ' || text[end - 1] == '\t')) end--;
        if (end == 0) return false;
        char c = text[end - 1];
        return c == '$' || c == '#' || c == '%' || c == '>';
    }

    // Visible PuTTY windows on the interactive desktop, for -List mode.
    // Must run on a thread attached to that desktop, or EnumDesktopWindows
    // returns nothing (same constraint as Inspect).
    public static string ListWindows(string match) {
        string result = null;
        Exception error = null;
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try {
            Thread thread = new Thread(() => {
                try {
                    if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
                    StringBuilder output = new StringBuilder();
                    int count = 0;
                    EnumDesktopWindows(desktop, (hwnd, param) => {
                        StringBuilder caption = new StringBuilder(512);
                        StringBuilder cls = new StringBuilder(256);
                        GetWindowText(hwnd, caption, caption.Capacity);
                        GetClassNameW(hwnd, cls, cls.Capacity);
                        string title = caption.ToString();
                        if (!IsWindowVisible(hwnd) || title.Length == 0) return true;
                        if (cls.ToString().IndexOf("PuTTY", StringComparison.OrdinalIgnoreCase) < 0) return true;
                        if (match.Length > 0 && title.IndexOf(match, StringComparison.OrdinalIgnoreCase) < 0) return true;
                        RECT rect;
                        GetWindowRect(hwnd, out rect);
                        output.AppendLine(string.Format("{0}\t{1}\t{2}x{3}\t{4}",
                            hwnd.ToInt64().ToString("x"),
                            IsIconic(hwnd) ? "minimized" : "visible",
                            rect.Right - rect.Left, rect.Bottom - rect.Top, title));
                        count++;
                        return true;
                    }, IntPtr.Zero);
                    result = count == 0
                        ? "No visible PuTTY windows" + (match.Length > 0 ? " matching \"" + match + "\"" : "") + "."
                        : count + " PuTTY window(s) [hwnd  state  size  title]:\n" + output.ToString().TrimEnd();
                }
                catch (Exception e) { error = e; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null) throw error;
            return result;
        }
        finally { CloseDesktop(desktop); }
    }

    static bool HasCompletionMarker(string text, string marker, int baseline) {
        if (string.IsNullOrEmpty(marker)) return false;
        string prefix = marker + ":";
        int start = Math.Min(Math.Max(0, baseline), text.Length);
        int index = text.IndexOf(prefix, start, StringComparison.Ordinal);
        while (index >= 0) {
            int cursor = index + prefix.Length;
            int firstDigit = cursor;
            while (cursor < text.Length && text[cursor] >= '0' && text[cursor] <= '9') cursor++;
            bool lineStart = index == 0 || text[index - 1] == '\n';
            bool hasDigits = cursor > firstDigit;
            bool lineEnd = cursor == text.Length || text[cursor] == '\r' || text[cursor] == '\n';
            if (lineStart && hasDigits && lineEnd) return true;
            index = text.IndexOf(prefix, index + prefix.Length, StringComparison.Ordinal);
        }
        return false;
    }

    static int PollDelayMs(double elapsedSeconds) {
        if (elapsedSeconds < 10) return 1000;
        if (elapsedSeconds < 60) return 3000;
        if (elapsedSeconds < 300) return 10000;
        return 30000;
    }

    public static string FocusTest(string title) {
        string result = null;
        Exception error = null;
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try {
            Thread thread = new Thread(() => {
                try {
                    if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
                    IntPtr terminal = FindUnique(title, desktop);
                    IntPtr previous = GetForegroundWindow();
                    Focus(terminal);
                    if (!RestorePreviousFocus(previous, terminal))
                        throw new Exception("PuTTY focus succeeded, but the previous foreground window was not restored.");
                    result = "Focus test passed: target acquired and previous-window restoration completed. No terminal input or clipboard changes made.";
                }
                catch (Exception e) { error = e; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null) throw error;
            return result;
        }
        finally { CloseDesktop(desktop); }
    }

    public static string Inspect(string title, bool validateOnly, bool readOnly,
        string command, int timeoutSeconds, bool keepClipboard, bool restoreFocus,
        string promptPattern, string completionMarker, out bool completed, out int commandBaseline) {
        completed = false;
        commandBaseline = 0;
        workerError = null;
        bool finished = false;
        int capturedBaseline = 0;
        string text = "";
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try {
            Thread thread = new Thread(() => {
                try {
                    if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
                    IntPtr terminal = FindUnique(title, desktop);
                    VerifyCopyAll(terminal);
                    if (validateOnly) return;

                    // Save the user's clipboard before the first clipboard write
                    // (Copy All / SetText). Restore in finally even on error.
                    OpLockAcquire();
                    try { SaveClipboardState(); }
                    finally { OpLockRelease(); }
                    IntPtr previousFocus = IntPtr.Zero;
                    bool focusAcquired = false;
                    bool focusReturned = false;
                    try {
                        text = CopyAll(terminal);
                        if (readOnly) return;
                        if (string.IsNullOrEmpty(command)) throw new Exception("Command must not be empty.");

                        // Direct commands cannot rely on a model to inspect the
                        // terminal first. Require the same stable prompt twice
                        // before any input is sent.
                        Thread.Sleep(250);
                        string promptCheck = CopyAll(terminal);
                        if (promptCheck != text || !HasPrompt(promptCheck, promptPattern))
                            throw new Exception("A stable shell prompt was not detected; no terminal input sent.");
                        text = promptCheck;
                        capturedBaseline = text.Length;

                        previousFocus = GetForegroundWindow();
                        Focus(terminal);
                        focusAcquired = true;
                        // Hold the global lock across SetText -> right-click paste:
                        // another process overwriting the clipboard in this window
                        // pastes the wrong content into the terminal.
                        OpLockAcquire();
                        try {
                            WriteTextRetry(command);
                            SendKeys.SendWait("^u");
                            Thread.Sleep(200);
                            if (GetForegroundWindow() != terminal)
                                throw new Exception("Focus changed before command execution; stop and inspect the terminal.");
                            RECT rect;
                            GetWindowRect(terminal, out rect);
                            if (rect.Right - rect.Left < 300 || rect.Bottom - rect.Top < 400)
                                throw new Exception("PuTTY window is too small for reliable input positioning.");
                            SetCursorPos(rect.Left + 200, rect.Top + 300);
                            mouse_event(0x0008, 0, 0, 0, IntPtr.Zero);
                            mouse_event(0x0010, 0, 0, 0, IntPtr.Zero);
                            Thread.Sleep(300);
                        }
                        finally { OpLockRelease(); }
                        int baseline = capturedBaseline;
                        SendKeys.SendWait("{ENTER}");
                        text = CopyAll(terminal);

                        // The first post-command copy has completed, so return
                        // focus immediately. CopyAll uses window messages and
                        // later polling does not require PuTTY to stay foreground.
                        if (restoreFocus) {
                            try {
                                focusReturned = RestorePreviousFocus(previousFocus, terminal);
                            }
                            catch (Exception focusError) {
                                Console.Error.WriteLine("[focus] " + focusError.Message);
                            }
                        }

                        DateTime started = DateTime.UtcNow;
                        DateTime deadline = started.AddSeconds(timeoutSeconds);
                        int stable = 0;
                        while (DateTime.UtcNow < deadline) {
                            double elapsed = (DateTime.UtcNow - started).TotalSeconds;
                            Thread.Sleep(PollDelayMs(elapsed));
                            string previous = text;
                            text = CopyAll(terminal);
                            if (HasCompletionMarker(text, completionMarker, baseline)) {
                                finished = true;
                                break;
                            }
                            // Without a marker, early exit requires a prompt at
                            // the very end and two identical successive reads.
                            bool promptEnded = text.Length > baseline && HasPrompt(text, promptPattern);
                            stable = (promptEnded && text == previous) ? stable + 1 : 0;
                            if (stable >= 2) { finished = true; break; }
                        }
                    }
                    finally {
                        try {
                            OpLockAcquire();
                            try { RestoreClipboardState(keepClipboard); }
                            finally { OpLockRelease(); }
                        }
                        finally {
                            // Never override a deliberate focus change. If the
                            // immediate restore failed, make one final attempt.
                            if (restoreFocus && focusAcquired && !focusReturned) {
                                try { RestorePreviousFocus(previousFocus, terminal); }
                                catch (Exception focusError) {
                                    Console.Error.WriteLine("[focus] " + focusError.Message);
                                }
                            }
                        }
                    }
                }
                catch (Exception error) { workerError = error; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (workerError != null) throw workerError;
            commandBaseline = capturedBaseline;
            completed = finished;
            return text;
        }
        finally { CloseDesktop(desktop); }
    }
}
"@

function Limit-Tail {
    param([string]$Text, [int]$N)
    if ($N -le 0 -or [string]::IsNullOrEmpty($Text)) { return $Text }
    $parts = $Text -split "\r?\n"
    if ($parts.Count -le $N) { return $Text }
    return (($parts | Select-Object -Last $N) -join "`n")
}

try {
    if ($PSCmdlet.ParameterSetName -eq "List") {
        [Putty4aClipboard]::ListWindows($Match)
        exit 0
    }
    if ($PSCmdlet.ParameterSetName -eq "FocusTest") {
        [Putty4aClipboard]::FocusTest($Title)
        exit 0
    }
    if ($PSCmdlet.ParameterSetName -eq "Run") {
        if ($CommandFile) {
            if ($Command) {
                Write-Error "Use either -Command or -CommandFile, not both."
                exit 1
            }
            if (-not (Test-Path -LiteralPath $CommandFile)) {
                Write-Error "Command file not found: $CommandFile"
                exit 1
            }
            $Command = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $CommandFile).Path)
        }
        if ([string]::IsNullOrWhiteSpace($Command)) {
            Write-Error "Command must not be empty."
            exit 1
        }
    }

    $completed = $false
    $commandBaseline = 0
    $text = [Putty4aClipboard]::Inspect(
        $Title,
        [bool]$Validate,
        $PSCmdlet.ParameterSetName -eq "ReadOnly",
        $Command,
        $TimeoutSeconds,
        -not $NoKeepClipboard,
        -not $NoRestoreFocus,
        $PromptPattern,
        $CompletionMarker,
        [ref]$completed,
        [ref]$commandBaseline
    )

    if ($Validate) {
        Write-Output "Validated: one matching window and PuTTY Copy All to Clipboard support. No input or clipboard changes made."
        exit 0
    }
    if ($PSCmdlet.ParameterSetName -eq "ReadOnly") {
        Limit-Tail -Text $text -N $Tail
        exit 0
    }

    if ($CompletionMarker) {
        $segment = if ($commandBaseline -lt $text.Length) { $text.Substring($commandBaseline) } else { '' }
        $markerExpression = '(?m)^' + [regex]::Escape($CompletionMarker) + ':(?<code>[0-9]+)\r?$'
        $markerMatch = [regex]::Match($segment, $markerExpression)

        if ($markerMatch.Success) {
            $remoteExitCode = [int]$markerMatch.Groups['code'].Value
            $output = $segment.Substring(0, $markerMatch.Index)
            if (-not $FullOutput) { $output = Limit-Tail -Text $output -N $Tail }
            Write-Output "__PUTTY4A_REMOTE_EXIT__:$remoteExitCode"
            Write-Output $output
            exit 0
        }

        $output = if ($FullOutput) { $text } else { Limit-Tail -Text $segment -N $Tail }
        if (-not $completed) {
            [Console]::Error.WriteLine("__PUTTY4A_BASELINE__:$commandBaseline")
            [Console]::Error.WriteLine("Timed out after $TimeoutSeconds seconds. The command was sent once; use the task ID to inspect it. Output:`n$output")
            exit 3
        }
        [Console]::Error.WriteLine("The shell prompt returned but completion marker $CompletionMarker was not detected. Do not resend the command.")
        exit 4
    }

    $lines = $text -split "\r?\n"
    $start = -1
    for ($i = $lines.Count - 1; $i -ge 0; $i--) {
        $line = $lines[$i].Trim()
        if ($line -eq $Command -or $line.EndsWith(" $Command")) {
            $start = $i + 1
            break
        }
    }
    if ($start -lt 0) {
        Write-Error "Command execution was not confirmed in the copied terminal. Do not retry blindly; use -ReadOnly to inspect."
        exit 2
    }
    $output = if ($FullOutput) { $text } else { $lines[$start..($lines.Count - 1)] -join "`n" }
    if (-not $FullOutput) { $output = Limit-Tail -Text $output -N $Tail }
    if (-not $completed) {
        Write-Error "Timed out after $TimeoutSeconds seconds. The command was sent once; use -ReadOnly to inspect before any further action. Output:`n$output"
        exit 3
    }
    if (-not ($output -match $PromptPattern)) {
        Write-Error "The prompt was not detected. Use -ReadOnly to inspect; do not resend the command. Output:`n$output"
        exit 4
    }
    $output
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
