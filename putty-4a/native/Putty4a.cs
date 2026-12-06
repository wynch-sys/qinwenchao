using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

// Putty4a is deliberately a .NET Framework executable rather than a PowerShell
// script.  The first client starts a hidden, per-user named-pipe host; later
// clients only pay for a small native process and an IPC round trip.
internal static class Putty4aProgram
{
    private const string Version = "2.0.0";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--serve") return Putty4aHost.Serve();
        if (args.Length > 0 && args[0] == "--version")
        {
            Console.WriteLine(Version);
            return 0;
        }

        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.Length > 0 && args[0] == "--stop")
            {
                Putty4aResponse stopped = Putty4aClient.Stop();
                WriteResponse(stopped);
                return stopped.ExitCode;
            }
            if (args.Length > 0 && args[0] == "--self-test")
            {
                return Putty4aSelfTest.Run();
            }

            Putty4aRequest request = Putty4aCli.Parse(args);
            Putty4aResponse response = Putty4aClient.Send(request);
            WriteResponse(response);
            return response.ExitCode;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void WriteResponse(Putty4aResponse response)
    {
        if (!string.IsNullOrEmpty(response.Output))
        {
            Console.Out.Write(response.Output);
            if (!response.Output.EndsWith("\n")) Console.Out.Write("\n");
        }
        if (!string.IsNullOrEmpty(response.Error)) Console.Error.WriteLine(response.Error.TrimEnd());
    }
}

internal sealed class Putty4aRequest
{
    public string Operation = "read";
    public string Title = "";
    public string Match = "";
    public string Command = "";
    public string Marker = "";
    public string PromptPattern = "[#$%>][ \\t]*$";
    public int TimeoutSeconds = 15;
    public int Tail = 120;
    public int Baseline;
    public bool FullOutput;
    public bool KeepClipboard = true;
    public bool RestoreFocus = true;

    public int Flags
    {
        get { return (FullOutput ? 1 : 0) | (KeepClipboard ? 2 : 0) | (RestoreFocus ? 4 : 0); }
        set
        {
            FullOutput = (value & 1) != 0;
            KeepClipboard = (value & 2) != 0;
            RestoreFocus = (value & 4) != 0;
        }
    }
}

internal sealed class Putty4aResponse
{
    public int ExitCode;
    public int Baseline;
    public int RemoteExitCode = -1;
    public bool Completed;
    public string Output = "";
    public string Error = "";

    public static Putty4aResponse Failure(string message)
    {
        return new Putty4aResponse { ExitCode = 1, Error = message };
    }
}

internal static class Putty4aCli
{
    public static Putty4aRequest Parse(string[] args)
    {
        if (args.Length == 0) throw new Exception(Usage());
        Putty4aRequest request = new Putty4aRequest();
        bool modeSet = false;
        string commandFile = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string key = arg.ToLowerInvariant();
            switch (key)
            {
                case "-list":
                    SetMode(request, "list", ref modeSet);
                    break;
                case "-readonly":
                    SetMode(request, "read", ref modeSet);
                    break;
                case "-validate":
                    SetMode(request, "validate", ref modeSet);
                    break;
                case "-focustest":
                    SetMode(request, "focus", ref modeSet);
                    break;
                case "-wait":
                    SetMode(request, "wait", ref modeSet);
                    break;
                case "-title": request.Title = Value(args, ref i, arg); break;
                case "-match": request.Match = Value(args, ref i, arg); break;
                case "-command": request.Command = Value(args, ref i, arg); SetMode(request, "run", ref modeSet); break;
                case "-commandfile": commandFile = Value(args, ref i, arg); SetMode(request, "run", ref modeSet); break;
                case "-completionmarker": request.Marker = Value(args, ref i, arg); break;
                case "-promptpattern": request.PromptPattern = Value(args, ref i, arg); break;
                case "-timeoutseconds": request.TimeoutSeconds = PositiveInt(Value(args, ref i, arg), arg); break;
                case "-tail": request.Tail = NonNegativeInt(Value(args, ref i, arg), arg); break;
                case "-baseline": request.Baseline = NonNegativeInt(Value(args, ref i, arg), arg); break;
                case "-fulloutput": request.FullOutput = true; break;
                case "-nokeepclipboard": request.KeepClipboard = false; break;
                case "-norestorefocus": request.RestoreFocus = false; break;
                case "-h":
                case "-help":
                case "--help": throw new Exception(Usage());
                default: throw new Exception("Unknown argument: " + arg + "\n" + Usage());
            }
        }

        if (commandFile != null)
        {
            if (request.Command.Length != 0) throw new Exception("Use either -Command or -CommandFile, not both.");
            if (!File.Exists(commandFile)) throw new Exception("Command file not found: " + commandFile);
            request.Command = File.ReadAllText(commandFile, Encoding.UTF8);
        }
        if (request.TimeoutSeconds < 1 || request.TimeoutSeconds > 3600)
            throw new Exception("-TimeoutSeconds must be between 1 and 3600.");
        if (request.Operation != "list" && request.Title.Length == 0)
            throw new Exception("-Title is required for this operation.");
        if (request.Operation == "run" && string.IsNullOrWhiteSpace(request.Command))
            throw new Exception("Command must not be empty.");
        if (request.Operation == "wait" && request.Command.Length != 0)
            throw new Exception("-Wait cannot be combined with -Command.");
        return request;
    }

    private static void SetMode(Putty4aRequest request, string mode, ref bool modeSet)
    {
        if (modeSet && request.Operation != mode)
            throw new Exception("Only one operation mode may be specified.");
        request.Operation = mode;
        modeSet = true;
    }

    private static string Value(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length) throw new Exception("Missing value for " + option);
        index++;
        return args[index];
    }

    private static int PositiveInt(string value, string option)
    {
        int result;
        if (!int.TryParse(value, out result) || result < 1) throw new Exception("Invalid value for " + option);
        return result;
    }

    private static int NonNegativeInt(string value, string option)
    {
        int result;
        if (!int.TryParse(value, out result) || result < 0) throw new Exception("Invalid value for " + option);
        return result;
    }

    private static string Usage()
    {
        return "putty-4a.exe -List [-Match text]\n" +
            "putty-4a.exe -Title title -ReadOnly [-Tail N]\n" +
            "putty-4a.exe -Title title -Command command [-CompletionMarker marker]\n" +
            "putty-4a.exe -Title title -CommandFile file [-CompletionMarker marker]\n" +
            "putty-4a.exe -Title title -Wait -CompletionMarker marker -Baseline N\n" +
            "putty-4a.exe -Title title -Validate | -FocusTest\n" +
            "putty-4a.exe --stop | --version | --self-test";
    }
}

internal static class Putty4aWire
{
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    public static void WriteRequest(Stream stream, Putty4aRequest request)
    {
        BinaryWriter writer = new BinaryWriter(stream, Utf8);
        writer.Write("PUTTY4A2");
        writer.Write(request.Operation);
        writer.Write(request.Title ?? "");
        writer.Write(request.Match ?? "");
        writer.Write(request.Command ?? "");
        writer.Write(request.Marker ?? "");
        writer.Write(request.PromptPattern ?? "");
        writer.Write(request.TimeoutSeconds);
        writer.Write(request.Tail);
        writer.Write(request.Baseline);
        writer.Write(request.Flags);
        writer.Flush();
    }

    public static Putty4aRequest ReadRequest(Stream stream)
    {
        BinaryReader reader = new BinaryReader(stream, Utf8);
        string magic = reader.ReadString();
        if (magic != "PUTTY4A2") throw new Exception("Unsupported putty-4a IPC protocol.");
        Putty4aRequest request = new Putty4aRequest();
        request.Operation = reader.ReadString();
        request.Title = reader.ReadString();
        request.Match = reader.ReadString();
        request.Command = reader.ReadString();
        request.Marker = reader.ReadString();
        request.PromptPattern = reader.ReadString();
        request.TimeoutSeconds = reader.ReadInt32();
        request.Tail = reader.ReadInt32();
        request.Baseline = reader.ReadInt32();
        request.Flags = reader.ReadInt32();
        return request;
    }

    public static void WriteResponse(Stream stream, Putty4aResponse response)
    {
        BinaryWriter writer = new BinaryWriter(stream, Utf8);
        writer.Write("PUTTY4A2");
        writer.Write(response.ExitCode);
        writer.Write(response.Baseline);
        writer.Write(response.RemoteExitCode);
        writer.Write(response.Completed);
        writer.Write(response.Output ?? "");
        writer.Write(response.Error ?? "");
        writer.Flush();
    }

    public static Putty4aResponse ReadResponse(Stream stream)
    {
        BinaryReader reader = new BinaryReader(stream, Utf8);
        string magic = reader.ReadString();
        if (magic != "PUTTY4A2") throw new Exception("Unsupported putty-4a IPC response.");
        Putty4aResponse response = new Putty4aResponse();
        response.ExitCode = reader.ReadInt32();
        response.Baseline = reader.ReadInt32();
        response.RemoteExitCode = reader.ReadInt32();
        response.Completed = reader.ReadBoolean();
        response.Output = reader.ReadString();
        response.Error = reader.ReadString();
        return response;
    }
}

internal static class Putty4aNames
{
    public static string Pipe
    {
        get { return "putty-4a-host-" + Sid(); }
    }

    public static string Mutex
    {
        get { return @"Local\putty-4a-host-" + Sid(); }
    }

    private static string Sid()
    {
        WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User == null ? Environment.UserName : identity.User.Value;
    }
}

internal static class Putty4aClient
{
    public static Putty4aResponse Send(Putty4aRequest request)
    {
        DateTime lastStart = DateTime.MinValue;
        DateTime deadline = DateTime.UtcNow.AddSeconds(90);
        while (true)
        {
            NamedPipeClientStream pipe = null;
            bool connected = false;
            try
            {
                pipe = new NamedPipeClientStream(".", Putty4aNames.Pipe,
                    PipeDirection.InOut, PipeOptions.None);
                pipe.Connect(500);
                connected = true;
                // Once connected, never repeat a request.  In particular, a
                // broken pipe after writing Run is not permission to retype it.
                Putty4aWire.WriteRequest(pipe, request);
                return Putty4aWire.ReadResponse(pipe);
            }
            catch (Exception error)
            {
                if (connected)
                    throw new Exception("常驻 putty-4a helper 通信中断；请求可能已执行，不要重发远端命令。 " + error.Message);
                // A replacement host can lose the singleton race while the
                // previous host is still exiting after --stop.  Retry the
                // launch only before any request is written; never retry the
                // request itself.  The mutex prevents concurrent hosts.
                if (DateTime.UtcNow - lastStart >= TimeSpan.FromMilliseconds(500))
                {
                    StartHost();
                    lastStart = DateTime.UtcNow;
                }
                if (DateTime.UtcNow >= deadline)
                    throw new Exception("无法连接常驻 putty-4a helper。 " + error.Message);
                Thread.Sleep(25);
            }
            finally
            {
                if (pipe != null) pipe.Dispose();
            }
        }
    }

    public static Putty4aResponse Stop()
    {
        try
        {
            using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", Putty4aNames.Pipe,
                PipeDirection.InOut, PipeOptions.None))
            {
                pipe.Connect(1000);
                Putty4aRequest request = new Putty4aRequest { Operation = "stop" };
                Putty4aWire.WriteRequest(pipe, request);
                return Putty4aWire.ReadResponse(pipe);
            }
        }
        catch
        {
            return new Putty4aResponse { Output = "常驻 putty-4a helper 未运行。" };
        }
    }

    private static void StartHost()
    {
        ProcessStartInfo start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--serve");
        // Do not let the persistent host inherit the caller's captured stdout,
        // stderr, or stdin handles.  Otherwise process.run waits for the host
        // (and therefore never sees EOF) even after the client has exited.
        start.UseShellExecute = true;
        start.CreateNoWindow = true;
        start.WindowStyle = ProcessWindowStyle.Hidden;
        using (Process host = Process.Start(start)) { }
    }
}

internal static class Putty4aHost
{
    public static int Serve()
    {
        bool created;
        using (Mutex singleton = new Mutex(true, Putty4aNames.Mutex, out created))
        {
            if (!created) return 0;
            while (true)
            {
                using (NamedPipeServerStream pipe = CreatePipe())
                {
                    try
                    {
                        pipe.WaitForConnection();
                        Putty4aRequest request = Putty4aWire.ReadRequest(pipe);
                        if (request.Operation == "stop")
                        {
                            Putty4aWire.WriteResponse(pipe, new Putty4aResponse { Output = "常驻 putty-4a helper 已停止。" });
                            return 0;
                        }
                        Putty4aResponse response = RunOnSta(request);
                        Putty4aWire.WriteResponse(pipe, response);
                    }
                    catch (IOException)
                    {
                        // The remote side may disappear after a command was
                        // delivered.  The host stays alive and never replays it.
                    }
                    catch (Exception error)
                    {
                        try
                        {
                            if (pipe.IsConnected)
                                Putty4aWire.WriteResponse(pipe, Putty4aResponse.Failure(error.Message));
                        }
                        catch { }
                    }
                }
            }
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        PipeSecurity security = new PipeSecurity();
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return new NamedPipeServerStream(Putty4aNames.Pipe, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.None, 8192, 8192, security);
    }

    private static Putty4aResponse RunOnSta(Putty4aRequest request)
    {
        Putty4aResponse response = null;
        Exception failure = null;
        Thread thread = new Thread(delegate()
        {
            try { response = Putty4aEngine.Execute(request); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return failure == null ? response : Putty4aResponse.Failure(failure.Message);
    }
}

internal sealed class Putty4aClipboardState
{
    public bool Saved;
    public bool HadText;
    public bool HadNonText;
    public string Text;
}

internal static class Putty4aEngine
{
    private const uint CopyAllCommand = 368;
    private const string OpLockName = "putty_ctl_global_op_lock";
    private static Mutex opLock;

    [DllImport("user32.dll")] private static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern bool EnumDesktopWindows(IntPtr desktop, EnumWindowsProc callback, IntPtr param);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetSystemMenu(IntPtr hwnd, bool revert);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(IntPtr menu);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(IntPtr menu, int position);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMenuStringW(IntPtr menu, uint item, StringBuilder text, int max, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, IntPtr extraInfo);

    private struct RECT { public int Left, Top, Right, Bottom; }

    public static Putty4aResponse Execute(Putty4aRequest request)
    {
        switch (request.Operation)
        {
            case "list": return new Putty4aResponse { Output = ListWindows(request.Match) };
            case "validate": return Validate(request.Title);
            case "focus": return FocusTest(request.Title);
            case "read": return ReadOnly(request);
            case "wait": return Wait(request);
            case "run": return Run(request);
            default: return Putty4aResponse.Failure("Unknown operation: " + request.Operation);
        }
    }

    private static Putty4aResponse Validate(string title)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(title, desktop);
            VerifyCopyAll(terminal);
            return new Putty4aResponse { Output = "Validated: one matching PuTTY window and Copy All to Clipboard support. No input or clipboard changes made." };
        }
        finally { CloseDesktop(desktop); }
    }

    private static Putty4aResponse FocusTest(string title)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(title, desktop);
            IntPtr previous = GetForegroundWindow();
            Focus(terminal);
            if (!RestorePreviousFocus(previous, terminal))
                throw new Exception("PuTTY focus succeeded, but the previous foreground window was not restored.");
            return new Putty4aResponse { Output = "Focus test passed: target acquired and previous-window restoration completed. No terminal input or clipboard changes made." };
        }
        finally { CloseDesktop(desktop); }
    }

    private static Putty4aResponse ReadOnly(Putty4aRequest request)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(request.Title, desktop);
            VerifyCopyAll(terminal);
            string text = ReadPreservingClipboard(terminal, request.KeepClipboard);
            return new Putty4aResponse { Output = LimitTail(text, request.Tail) };
        }
        finally { CloseDesktop(desktop); }
    }

    private static Putty4aResponse Wait(Putty4aRequest request)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(request.Title, desktop);
            VerifyCopyAll(terminal);
            string text = ReadPreservingClipboard(terminal, request.KeepClipboard);
            string previous = text;
            int stable = 0;
            DateTime stableSince = DateTime.MinValue;
            DateTime started = DateTime.UtcNow;
            DateTime deadline = started.AddSeconds(request.TimeoutSeconds);

            while (true)
            {
                int code;
                if (HasCompletionMarker(text, request.Marker, request.Baseline, out code))
                    return new Putty4aResponse { Output = text, Completed = true, RemoteExitCode = code };
                if (DateTime.UtcNow >= deadline) return new Putty4aResponse { Output = text };

                double elapsed = (DateTime.UtcNow - started).TotalSeconds;
                Thread.Sleep(PollDelayMs(elapsed));
                text = ReadPreservingClipboard(terminal, request.KeepClipboard);
                if (HasCompletionMarker(text, request.Marker, request.Baseline, out code))
                    return new Putty4aResponse { Output = text, Completed = true, RemoteExitCode = code };

                if (text != previous)
                {
                    // Return immediately on output growth.  The caller can
                    // update its tail and issue another wait without a fixed
                    // one-second timer or a fresh PowerShell process.
                    return new Putty4aResponse { Output = text };
                }

                if (HasPrompt(text, request.PromptPattern))
                {
                    if (stable == 0) stableSince = DateTime.UtcNow;
                    stable++;
                    if (stable >= 2 && DateTime.UtcNow - stableSince >= TimeSpan.FromMilliseconds(500))
                        return new Putty4aResponse { Output = text };
                }
                else stable = 0;
                previous = text;
            }
        }
        finally { CloseDesktop(desktop); }
    }

    private static Putty4aResponse Run(Putty4aRequest request)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(request.Title, desktop);
            VerifyCopyAll(terminal);
            Putty4aClipboardState clipboard = SaveClipboardState();
            IntPtr previousFocus = IntPtr.Zero;
            bool focusAcquired = false;
            bool focusReturned = false;
            string text = "";
            int baseline = 0;
            bool finished = false;
            try
            {
                text = CopyAll(terminal);
                if (request.Command.Length == 0) throw new Exception("Command must not be empty.");

                // Do not type until two identical prompt-ended snapshots prove
                // that a foreground command is not streaming output.
                Thread.Sleep(100);
                string promptCheck = CopyAll(terminal);
                if (promptCheck != text || !HasPrompt(promptCheck, request.PromptPattern))
                    throw new Exception("A stable shell prompt was not detected; no terminal input sent.");
                text = promptCheck;
                baseline = text.Length;

                previousFocus = GetForegroundWindow();
                Focus(terminal);
                focusAcquired = true;
                OpLockAcquire();
                try
                {
                    WriteTextRetry(request.Command);
                    SendKeys.SendWait("^u");
                    Thread.Sleep(50);
                    if (GetForegroundWindow() != terminal)
                        throw new Exception("Focus changed before command execution; stop and inspect the terminal.");
                    RECT rect;
                    GetWindowRect(terminal, out rect);
                    if (rect.Right - rect.Left < 300 || rect.Bottom - rect.Top < 400)
                        throw new Exception("PuTTY window is too small for reliable input positioning.");
                    SetCursorPos(rect.Left + 200, rect.Top + 300);
                    mouse_event(0x0008, 0, 0, 0, IntPtr.Zero);
                    mouse_event(0x0010, 0, 0, 0, IntPtr.Zero);
                    Thread.Sleep(100);
                }
                finally { OpLockRelease(); }

                // Exactly one Enter, exactly one delivered request.
                SendKeys.SendWait("{ENTER}");
                text = CopyAll(terminal);
                if (request.RestoreFocus)
                {
                    try { focusReturned = RestorePreviousFocus(previousFocus, terminal); }
                    catch (Exception focusError) { Console.Error.WriteLine("[focus] " + focusError.Message); }
                }

                DateTime started = DateTime.UtcNow;
                DateTime deadline = started.AddSeconds(request.TimeoutSeconds);
                int stable = 0;
                DateTime stableSince = DateTime.MinValue;
                while (DateTime.UtcNow < deadline)
                {
                    double elapsed = (DateTime.UtcNow - started).TotalSeconds;
                    Thread.Sleep(PollDelayMs(elapsed));
                    string previous = text;
                    text = CopyAll(terminal);
                    int remoteCode;
                    if (HasCompletionMarker(text, request.Marker, baseline, out remoteCode))
                    {
                        finished = true;
                        break;
                    }
                    bool promptEnded = text.Length > baseline && HasPrompt(text, request.PromptPattern);
                    if (promptEnded && text == previous)
                    {
                        if (stable == 0) stableSince = DateTime.UtcNow;
                        stable++;
                    }
                    else
                    {
                        stable = 0;
                        stableSince = DateTime.MinValue;
                    }
                    if (stable >= 2 && DateTime.UtcNow - stableSince >= TimeSpan.FromMilliseconds(250))
                    {
                        finished = true;
                        break;
                    }
                }
            }
            finally
            {
                try { RestoreClipboardState(clipboard, request.KeepClipboard); }
                finally
                {
                    if (request.RestoreFocus && focusAcquired && !focusReturned)
                    {
                        try { RestorePreviousFocus(previousFocus, terminal); }
                        catch { }
                    }
                }
            }

            if (request.Marker.Length > 0)
            {
                int remoteCode;
                if (HasCompletionMarker(text, request.Marker, baseline, out remoteCode))
                {
                    string segment = baseline < text.Length ? text.Substring(baseline) : "";
                    Match match = Regex.Match(segment, "(?m)^" + Regex.Escape(request.Marker) + ":(?<code>[0-9]+)\\r?$");
                    string output = match.Success ? segment.Substring(0, match.Index) : segment;
                    if (!request.FullOutput) output = LimitTail(output, request.Tail);
                    return new Putty4aResponse
                    {
                        Output = "__PUTTY4A_REMOTE_EXIT__:" + remoteCode + "\n" + output,
                        Baseline = baseline,
                        RemoteExitCode = remoteCode,
                        Completed = true
                    };
                }
                string pending = request.FullOutput ? text : LimitTail(baseline < text.Length ? text.Substring(baseline) : "", request.Tail);
                if (!finished)
                {
                    return new Putty4aResponse
                    {
                        ExitCode = 3,
                        Baseline = baseline,
                        Output = pending,
                        Error = "__PUTTY4A_BASELINE__:" + baseline + "\nTimed out after " + request.TimeoutSeconds + " seconds. The command was sent once; use the task ID to inspect it."
                    };
                }
                return new Putty4aResponse
                {
                    ExitCode = 4,
                    Baseline = baseline,
                    Output = pending,
                    Error = "The shell prompt returned but completion marker " + request.Marker + " was not detected. Do not resend the command."
                };
            }

            string[] lines = Regex.Split(text, "\\r?\\n");
            int start = -1;
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i].Trim();
                if (line == request.Command || line.EndsWith(" " + request.Command)) { start = i + 1; break; }
            }
            if (start < 0)
                return new Putty4aResponse { ExitCode = 2, Baseline = baseline, Error = "Command execution was not confirmed in the copied terminal. Do not retry blindly; use -ReadOnly to inspect." };
            string result = request.FullOutput ? text : string.Join("\n", lines, start, lines.Length - start);
            if (!request.FullOutput) result = LimitTail(result, request.Tail);
            if (!finished)
                return new Putty4aResponse { ExitCode = 3, Baseline = baseline, Output = result, Error = "Timed out after " + request.TimeoutSeconds + " seconds. The command was sent once; use -ReadOnly to inspect before any further action." };
            if (!Regex.IsMatch(result, request.PromptPattern, RegexOptions.Multiline))
                return new Putty4aResponse { ExitCode = 4, Baseline = baseline, Output = result, Error = "The prompt was not detected. Use -ReadOnly to inspect; do not resend the command." };
            return new Putty4aResponse { Output = result, Baseline = baseline, Completed = true };
        }
        finally { CloseDesktop(desktop); }
    }

    private static string ReadPreservingClipboard(IntPtr terminal, bool keep)
    {
        Putty4aClipboardState state = SaveClipboardState();
        try { return CopyAll(terminal); }
        finally { RestoreClipboardState(state, keep); }
    }

    private static string ListWindows(string match)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            StringBuilder output = new StringBuilder();
            int count = 0;
            EnumDesktopWindows(desktop, delegate(IntPtr hwnd, IntPtr param)
            {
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
                    hwnd.ToInt64().ToString("x"), IsIconic(hwnd) ? "minimized" : "visible",
                    rect.Right - rect.Left, rect.Bottom - rect.Top, title));
                count++;
                return true;
            }, IntPtr.Zero);
            return count == 0 ? "No visible PuTTY windows" + (match.Length > 0 ? " matching \"" + match + "\"" : "") + "."
                : count + " PuTTY window(s) [hwnd  state  size  title]:\n" + output.ToString().TrimEnd();
        }
        finally { CloseDesktop(desktop); }
    }

    private static IntPtr FindUnique(string title, IntPtr desktop)
    {
        IntPtr found = IntPtr.Zero;
        int count = 0;
        EnumDesktopWindows(desktop, delegate(IntPtr hwnd, IntPtr param)
        {
            StringBuilder caption = new StringBuilder(512);
            StringBuilder cls = new StringBuilder(256);
            GetWindowText(hwnd, caption, caption.Capacity);
            GetClassNameW(hwnd, cls, cls.Capacity);
            if (IsWindowVisible(hwnd) && cls.ToString().IndexOf("PuTTY", StringComparison.OrdinalIgnoreCase) >= 0 &&
                caption.ToString().IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                found = hwnd;
                count++;
            }
            return true;
        }, IntPtr.Zero);
        if (count == 0) throw new Exception("No visible PuTTY window matches the specified title.");
        if (count > 1) throw new Exception("Multiple visible PuTTY windows match; provide a unique title.");
        return found;
    }

    private static void VerifyCopyAll(IntPtr terminal)
    {
        IntPtr menu = GetSystemMenu(terminal, false);
        int count = GetMenuItemCount(menu);
        for (int i = 0; i < count; i++)
        {
            if (GetMenuItemID(menu, i) == CopyAllCommand)
            {
                StringBuilder label = new StringBuilder(256);
                GetMenuStringW(menu, (uint)i, label, label.Capacity, 0x400);
                string normalized = label.ToString().Replace("&", "");
                if (normalized.IndexOf("Copy All to Clipboard", StringComparison.OrdinalIgnoreCase) >= 0 || label.ToString().Contains("复制")) return;
            }
        }
        throw new Exception("PuTTY Copy All to Clipboard menu command 368 was not verified; no terminal input sent.");
    }

    private static string CopyAll(IntPtr terminal)
    {
        VerifyCopyAll(terminal);
        OpLockAcquire();
        try
        {
            SendMessage(terminal, 0x0111, new IntPtr(CopyAllCommand), IntPtr.Zero);
            return ReadTextRetry();
        }
        finally { OpLockRelease(); }
    }

    private static string ReadTextRetry()
    {
        Exception last = null;
        for (int i = 0; i < 24; i++)
        {
            try
            {
                if (Clipboard.ContainsText()) return Clipboard.GetText();
            }
            catch (Exception error) { last = error; }
            Thread.Sleep(i < 4 ? 10 : 25);
        }
        if (last != null) throw new Exception("Clipboard read failed after retries: " + last.Message);
        return "";
    }

    private static void WriteTextRetry(string text)
    {
        Exception last = null;
        for (int i = 0; i < 8; i++)
        {
            try { Clipboard.SetText(text); return; }
            catch (Exception error) { last = error; Thread.Sleep(25); }
        }
        throw new Exception("Clipboard write failed after retries: " + (last == null ? "unknown error" : last.Message));
    }

    private static Putty4aClipboardState SaveClipboardState()
    {
        Putty4aClipboardState state = new Putty4aClipboardState();
        OpLockAcquire();
        try
        {
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    state.HadText = Clipboard.ContainsText();
                    state.HadNonText = !state.HadText && (Clipboard.ContainsImage() || Clipboard.ContainsFileDropList() || Clipboard.ContainsAudio());
                    state.Text = state.HadText ? Clipboard.GetText() : null;
                    state.Saved = true;
                    return state;
                }
                catch { Thread.Sleep(25); }
            }
            Console.Error.WriteLine("[clipboard] save failed; continuing without restore.");
            return state;
        }
        finally { OpLockRelease(); }
    }

    private static void RestoreClipboardState(Putty4aClipboardState state, bool keep)
    {
        if (!keep || state == null || !state.Saved) return;
        OpLockAcquire();
        try
        {
            if (state.HadText) { WriteTextRetry(state.Text); return; }
            if (state.HadNonText)
            {
                Console.Error.WriteLine("[clipboard] previous clipboard had non-text data (image/files); cannot be restored, terminal text left in place.");
                return;
            }
            for (int i = 0; i < 8; i++)
            {
                try { Clipboard.Clear(); return; }
                catch { Thread.Sleep(25); }
            }
        }
        finally { OpLockRelease(); }
    }

    private static void OpLockAcquire()
    {
        if (opLock == null) opLock = new Mutex(false, OpLockName);
        try
        {
            if (!opLock.WaitOne(120000)) throw new Exception("Another putty clipboard operation holds the global clipboard lock; retry after it finishes.");
        }
        catch (AbandonedMutexException) { }
    }

    private static void OpLockRelease()
    {
        try { opLock.ReleaseMutex(); } catch { }
    }

    private static bool TryActivate(IntPtr target, out string detail)
    {
        detail = "";
        if (!IsWindow(target)) { detail = "target window no longer exists"; return false; }
        if (IsIconic(target)) ShowWindow(target, 9);
        IntPtr foreground = GetForegroundWindow();
        uint currentThread = GetCurrentThreadId();
        uint foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, IntPtr.Zero);
        uint targetThread = GetWindowThreadProcessId(target, IntPtr.Zero);
        bool attachedForeground = false;
        bool attachedTarget = false;
        bool brought = false;
        bool set = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
                attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
            if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);
            brought = BringWindowToTop(target);
            set = SetForegroundWindow(target);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(currentThread, targetThread, false);
            if (attachedForeground) AttachThreadInput(currentThread, foregroundThread, false);
        }
        for (int i = 0; i < 30; i++)
        {
            if (GetForegroundWindow() == target) break;
            Thread.Sleep(10);
        }
        bool active = GetForegroundWindow() == target;
        detail = string.Format("bring={0}, set={1}, attachForeground={2}, attachTarget={3}, foregroundThread={4}, targetThread={5}",
            brought, set, attachedForeground, attachedTarget, foregroundThread, targetThread);
        return active;
    }

    private static void Focus(IntPtr terminal)
    {
        string detail = "";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (TryActivate(terminal, out detail)) return;
            Thread.Sleep(50);
        }
        throw new Exception("Could not focus the intended PuTTY window; no terminal input sent. " + detail);
    }

    private static bool RestorePreviousFocus(IntPtr previous, IntPtr terminal)
    {
        if (previous == IntPtr.Zero || previous == terminal) return true;
        if (!IsWindow(previous)) return false;
        string detail = "";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetForegroundWindow() != terminal) return false;
            if (TryActivate(previous, out detail)) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    internal static bool HasPrompt(string text, string pattern)
    {
        if (!string.IsNullOrEmpty(pattern) && pattern != "[#$%>][ \\t]*$")
        {
            // Keep trailing spaces for patterns such as '^mysql> $', but only
            // inspect the final line: a historical prompt is not proof that
            // the foreground command has finished.
            string withoutNewlines = text.TrimEnd('\r', '\n');
            int lineStart = withoutNewlines.LastIndexOf('\n') + 1;
            string lastLine = withoutNewlines.Substring(lineStart).TrimEnd('\r');
            return Regex.IsMatch(lastLine, pattern);
        }
        string trimmed = text.TrimEnd('\r', '\n', ' ', '\t');
        if (trimmed.Length == 0) return false;
        char c = trimmed[trimmed.Length - 1];
        return c == '$' || c == '#' || c == '%' || c == '>';
    }

    internal static bool HasCompletionMarker(string text, string marker, int baseline, out int code)
    {
        code = -1;
        if (string.IsNullOrEmpty(marker)) return false;
        string prefix = marker + ":";
        int start = Math.Min(Math.Max(0, baseline), text.Length);
        while (true)
        {
            int index = text.IndexOf(prefix, start, StringComparison.Ordinal);
            while (index >= 0)
            {
                int cursor = index + prefix.Length;
                int firstDigit = cursor;
                while (cursor < text.Length && text[cursor] >= '0' && text[cursor] <= '9') cursor++;
                bool lineStart = index == 0 || text[index - 1] == '\n';
                bool hasDigits = cursor > firstDigit;
                bool lineEnd = cursor == text.Length || text[cursor] == '\r' || text[cursor] == '\n';
                if (lineStart && hasDigits && lineEnd)
                {
                    int parsed;
                    if (int.TryParse(text.Substring(firstDigit, cursor - firstDigit), out parsed))
                    {
                        code = parsed;
                        return true;
                    }
                }
                index = text.IndexOf(prefix, index + prefix.Length, StringComparison.Ordinal);
            }
            // PuTTY may trim the original baseline from its scrollback.  The
            // marker is unique per task, so a global fallback is safe and keeps
            // native -Wait from polling forever after a large output burst.
            if (start == 0) return false;
            start = 0;
        }
    }

    private static int PollDelayMs(double elapsedSeconds)
    {
        if (elapsedSeconds < 0.5) return 25;
        if (elapsedSeconds < 2) return 50;
        if (elapsedSeconds < 10) return 100;
        if (elapsedSeconds < 60) return 250;
        if (elapsedSeconds < 300) return 1000;
        return 3000;
    }

    private static string LimitTail(string text, int count)
    {
        if (count <= 0 || string.IsNullOrEmpty(text)) return text;
        string[] lines = Regex.Split(text, "\\r?\\n");
        if (lines.Length <= count) return text;
        return string.Join("\n", lines, lines.Length - count, count);
    }
}

internal static class Putty4aSelfTest
{
    public static int Run()
    {
        // Pure local checks; this mode never enumerates windows or touches the
        // clipboard.  It is intentionally independent of any remote session.
        string marker = "__PUTTY4A_DONE_TEST";
        string text = "before\n" + marker + ":17\n";
        // Exercise the wire format through memory, including quotes and UTF-8.
        Putty4aRequest request = new Putty4aRequest
        {
            Operation = "run",
            Title = "测试",
            Command = "printf '%s' \"a b\"",
            Marker = marker,
            Baseline = 6,
            Flags = 7
        };
        using (MemoryStream stream = new MemoryStream())
        {
            Putty4aWire.WriteRequest(stream, request);
            stream.Position = 0;
            Putty4aRequest copy = Putty4aWire.ReadRequest(stream);
            if (copy.Command != request.Command || copy.Title != request.Title || copy.Baseline != 6 || copy.Flags != 7)
                throw new Exception("IPC request round-trip failed.");
        }
        using (MemoryStream stream = new MemoryStream())
        {
            Putty4aWire.WriteResponse(stream, new Putty4aResponse { ExitCode = 3, Baseline = 6, Output = text, Error = "x" });
            stream.Position = 0;
            Putty4aResponse copy = Putty4aWire.ReadResponse(stream);
            if (copy.ExitCode != 3 || copy.Output != text || copy.Error != "x") throw new Exception("IPC response round-trip failed.");
        }
        int code;
        if (!Putty4aEngine.HasCompletionMarker("trimmed\n" + marker + ":17\n", marker, 99999, out code) || code != 17)
            throw new Exception("Completion-marker scrollback fallback failed.");
        if (Putty4aEngine.HasCompletionMarker("echo " + marker + ":%s\n", marker, 0, out code))
            throw new Exception("Echoed wrapper was incorrectly accepted as a completion marker.");
        if (!Putty4aEngine.HasPrompt("mysql> ", "^mysql> $"))
            throw new Exception("Custom prompt with trailing space failed.");
        if (Putty4aEngine.HasPrompt("mysql> \ncommand still running", "^mysql> $"))
            throw new Exception("A historical custom prompt was incorrectly accepted.");
        if (!Putty4aEngine.HasPrompt("root#", "[#$%>][ \\t]*$"))
            throw new Exception("Default shell prompt failed.");
        Console.WriteLine("putty-4a native self-test passed; no window, clipboard, or remote command was touched.");
        return 0;
    }
}
