using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// Putty4a is deliberately a .NET Framework executable rather than a PowerShell
// script.  The first client starts a hidden, per-user named-pipe host; later
// clients only pay for a small native process and an IPC round trip.
internal static class Putty4aProgram
{
    private const string Version = "2.1.0";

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
            WriteResponse(response, request.Json);
            return response.ExitCode;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void WriteResponse(Putty4aResponse response, bool json = false)
    {
        if (json)
        {
            Console.Out.WriteLine(Putty4aJson.Serialize(response));
            return;
        }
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
    public long Handle;
    public string Match = "";
    public string MatchPattern = "";
    public string Command = "";
    public string Marker = "";
    public string PromptPattern = "[#$%>][ \\t]*$";
    public int TimeoutSeconds = 15;
    public int Tail = 120;
    public int Baseline;
    public bool FullOutput;
    public bool KeepClipboard = true;
    public bool RestoreFocus = true;
    public bool Json;
    public bool ResetReadCursor;

    public int Flags
    {
        get
        {
            return (FullOutput ? 1 : 0) | (KeepClipboard ? 2 : 0) |
                (RestoreFocus ? 4 : 0) | (Json ? 8 : 0) | (ResetReadCursor ? 16 : 0);
        }
        set
        {
            FullOutput = (value & 1) != 0;
            KeepClipboard = (value & 2) != 0;
            RestoreFocus = (value & 4) != 0;
            Json = (value & 8) != 0;
            ResetReadCursor = (value & 16) != 0;
        }
    }
}

internal sealed class Putty4aWindowInfo
{
    public long Handle;
    public uint ProcessId;
    public string Title = "";
    public string State = "";
    public int Width;
    public int Height;
}

internal sealed class Putty4aResponse
{
    public int ExitCode;
    public int Baseline;
    public int RemoteExitCode = -1;
    public bool Completed;
    public bool Matched;
    public bool Incremental;
    public bool AnchorLost;
    public bool BaselineEstablished;
    public bool NoNewContent;
    public string Match = "";
    public long Handle;
    public uint ProcessId;
    public string WindowTitle = "";
    public string Output = "";
    public string Error = "";
    public List<Putty4aWindowInfo> Windows;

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
                case "-readnew":
                    SetMode(request, "readnew", ref modeSet);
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
                case "-handle": request.Handle = HandleValue(Value(args, ref i, arg)); break;
                case "-match": request.Match = Value(args, ref i, arg); break;
                case "-matchpattern": request.MatchPattern = Value(args, ref i, arg); break;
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
                case "-json": request.Json = true; break;
                case "-resetreadcursor": request.ResetReadCursor = true; break;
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
        if (request.Operation != "list" && request.Title.Length == 0 && request.Handle == 0)
            throw new Exception("-Title or -Handle is required for this operation.");
        if (request.MatchPattern.Length != 0 && request.Operation != "wait")
            throw new Exception("-MatchPattern is only valid with -Wait.");
        if (request.ResetReadCursor && request.Operation != "readnew")
            throw new Exception("-ResetReadCursor is only valid with -ReadNew.");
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

    private static long HandleValue(string value)
    {
        long result;
        bool ok = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result)
            : long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        if (!ok || result <= 0) throw new Exception("Invalid -Handle; use decimal or 0x-prefixed hexadecimal.");
        return result;
    }

    private static string Usage()
    {
        return "putty-4a.exe -List [-Match text] [-Json]\n" +
            "putty-4a.exe (-Title title | -Handle 0xHWND) -ReadOnly [-Tail N] [-Json]\n" +
            "putty-4a.exe (-Title title | -Handle 0xHWND) -ReadNew [-Tail N] [-ResetReadCursor] [-Json]\n" +
            "putty-4a.exe (-Title title | -Handle 0xHWND) -Wait [-MatchPattern regex] [-CompletionMarker marker] [-Baseline N] [-Json]\n" +
            "putty-4a.exe (-Title title | -Handle 0xHWND) -Command command [-CompletionMarker marker] [-Json]\n" +
            "putty-4a.exe (-Title title | -Handle 0xHWND) -CommandFile file [-CompletionMarker marker] [-Json]\n" +
            "putty-4a.exe (-Title title | -Handle 0xHWND) -Validate | -FocusTest\n" +
            "putty-4a.exe --stop | --version | --self-test";
    }
}

internal static class Putty4aWire
{
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    public static void WriteRequest(Stream stream, Putty4aRequest request)
    {
        BinaryWriter writer = new BinaryWriter(stream, Utf8);
        writer.Write("PUTTY4A3");
        writer.Write(request.Operation);
        writer.Write(request.Title ?? "");
        writer.Write(request.Handle);
        writer.Write(request.Match ?? "");
        writer.Write(request.MatchPattern ?? "");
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
        if (magic != "PUTTY4A3") throw new Exception("Unsupported putty-4a IPC protocol.");
        Putty4aRequest request = new Putty4aRequest();
        request.Operation = reader.ReadString();
        request.Title = reader.ReadString();
        request.Handle = reader.ReadInt64();
        request.Match = reader.ReadString();
        request.MatchPattern = reader.ReadString();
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
        writer.Write("PUTTY4A3");
        writer.Write(response.ExitCode);
        writer.Write(response.Baseline);
        writer.Write(response.RemoteExitCode);
        writer.Write(response.Completed);
        writer.Write(response.Matched);
        writer.Write(response.Incremental);
        writer.Write(response.AnchorLost);
        writer.Write(response.BaselineEstablished);
        writer.Write(response.NoNewContent);
        writer.Write(response.Match ?? "");
        writer.Write(response.Handle);
        writer.Write(response.ProcessId);
        writer.Write(response.WindowTitle ?? "");
        writer.Write(response.Output ?? "");
        writer.Write(response.Error ?? "");
        int windowCount = response.Windows == null ? -1 : response.Windows.Count;
        writer.Write(windowCount);
        for (int i = 0; i < windowCount; i++)
        {
            Putty4aWindowInfo window = response.Windows[i];
            writer.Write(window.Handle);
            writer.Write(window.ProcessId);
            writer.Write(window.Title ?? "");
            writer.Write(window.State ?? "");
            writer.Write(window.Width);
            writer.Write(window.Height);
        }
        writer.Flush();
    }

    public static Putty4aResponse ReadResponse(Stream stream)
    {
        BinaryReader reader = new BinaryReader(stream, Utf8);
        string magic = reader.ReadString();
        if (magic != "PUTTY4A3") throw new Exception("Unsupported putty-4a IPC response.");
        Putty4aResponse response = new Putty4aResponse();
        response.ExitCode = reader.ReadInt32();
        response.Baseline = reader.ReadInt32();
        response.RemoteExitCode = reader.ReadInt32();
        response.Completed = reader.ReadBoolean();
        response.Matched = reader.ReadBoolean();
        response.Incremental = reader.ReadBoolean();
        response.AnchorLost = reader.ReadBoolean();
        response.BaselineEstablished = reader.ReadBoolean();
        response.NoNewContent = reader.ReadBoolean();
        response.Match = reader.ReadString();
        response.Handle = reader.ReadInt64();
        response.ProcessId = reader.ReadUInt32();
        response.WindowTitle = reader.ReadString();
        response.Output = reader.ReadString();
        response.Error = reader.ReadString();
        int windowCount = reader.ReadInt32();
        if (windowCount < -1 || windowCount > 4096) throw new Exception("Invalid window count in IPC response.");
        if (windowCount >= 0) response.Windows = new List<Putty4aWindowInfo>();
        for (int i = 0; i < windowCount; i++)
        {
            response.Windows.Add(new Putty4aWindowInfo
            {
                Handle = reader.ReadInt64(),
                ProcessId = reader.ReadUInt32(),
                Title = reader.ReadString(),
                State = reader.ReadString(),
                Width = reader.ReadInt32(),
                Height = reader.ReadInt32()
            });
        }
        return response;
    }
}

internal static class Putty4aJson
{
    public static string Serialize(Putty4aResponse response)
    {
        Dictionary<string, object> result = new Dictionary<string, object>();
        result["ok"] = response.ExitCode == 0;
        result["exit_code"] = response.ExitCode;
        result["remote_exit_code"] = response.RemoteExitCode < 0 ? (object)null : response.RemoteExitCode;
        result["baseline"] = response.Baseline;
        result["completed"] = response.Completed;
        result["matched"] = response.Matched;
        result["match"] = response.Match;
        result["incremental"] = response.Incremental;
        result["anchor_lost"] = response.AnchorLost;
        result["baseline_established"] = response.BaselineEstablished;
        result["no_new_content"] = response.NoNewContent;
        result["output"] = response.Output;
        result["error"] = string.IsNullOrEmpty(response.Error) ? (object)null : response.Error;
        if (response.Handle != 0)
        {
            result["window"] = Window(response.Handle, response.ProcessId,
                response.WindowTitle, "", 0, 0);
        }
        if (response.Windows != null)
        {
            List<Dictionary<string, object>> windows = new List<Dictionary<string, object>>();
            foreach (Putty4aWindowInfo item in response.Windows)
                windows.Add(Window(item.Handle, item.ProcessId, item.Title, item.State, item.Width, item.Height));
            result["windows"] = windows;
        }
        return new JavaScriptSerializer().Serialize(result);
    }

    private static Dictionary<string, object> Window(long handle, uint processId,
        string title, string state, int width, int height)
    {
        Dictionary<string, object> result = new Dictionary<string, object>();
        result["handle"] = handle;
        result["handle_hex"] = "0x" + handle.ToString("x");
        result["process_id"] = processId;
        result["title"] = title;
        result["state"] = state;
        result["width"] = width;
        result["height"] = height;
        return result;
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

internal sealed class Putty4aReadCursor
{
    public string Anchor = "";
    public string PreviousText = "";
    public DateTime UpdatedUtc;
}

internal static class Putty4aEngine
{
    private const uint CopyAllCommand = 368;
    private const string OpLockName = "putty_ctl_global_op_lock";
    private static Mutex opLock;
    private static readonly Dictionary<string, Putty4aReadCursor> ReadCursors =
        new Dictionary<string, Putty4aReadCursor>(StringComparer.Ordinal);
    private static IntPtr currentTerminal;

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
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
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
        currentTerminal = IntPtr.Zero;
        Putty4aResponse response;
        switch (request.Operation)
        {
            case "list":
                List<Putty4aWindowInfo> windows;
                string output = ListWindows(request.Match, out windows);
                response = new Putty4aResponse { Output = output, Windows = windows };
                break;
            case "validate": response = Validate(request); break;
            case "focus": response = FocusTest(request); break;
            case "read": response = ReadOnly(request); break;
            case "readnew": response = ReadNew(request); break;
            case "wait": response = Wait(request); break;
            case "run": response = Run(request); break;
            default: response = Putty4aResponse.Failure("Unknown operation: " + request.Operation); break;
        }
        if (response != null && currentTerminal != IntPtr.Zero)
        {
            response.Handle = currentTerminal.ToInt64();
            uint processId;
            GetWindowThreadProcessId(currentTerminal, out processId);
            response.ProcessId = processId;
            StringBuilder title = new StringBuilder(512);
            GetWindowText(currentTerminal, title, title.Capacity);
            response.WindowTitle = title.ToString();
        }
        return response;
    }

    private static Putty4aResponse Validate(Putty4aRequest request)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(request.Title, request.Handle, desktop);
            VerifyCopyAll(terminal);
            return new Putty4aResponse { Output = "Validated: one matching PuTTY window and Copy All to Clipboard support. No input or clipboard changes made." };
        }
        finally { CloseDesktop(desktop); }
    }

    private static Putty4aResponse FocusTest(Putty4aRequest request)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(request.Title, request.Handle, desktop);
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
            IntPtr terminal = FindUnique(request.Title, request.Handle, desktop);
            VerifyCopyAll(terminal);
            string text = ReadPreservingClipboard(terminal, request.KeepClipboard);
            return new Putty4aResponse { Output = LimitTail(text, request.Tail) };
        }
        finally { CloseDesktop(desktop); }
    }

    private static Putty4aResponse ReadNew(Putty4aRequest request)
    {
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(request.Title, request.Handle, desktop);
            VerifyCopyAll(terminal);
            string text = ReadPreservingClipboard(terminal, request.KeepClipboard);
            string key = WindowKey(terminal);
            Putty4aReadCursor cursor;
            bool exists = ReadCursors.TryGetValue(key, out cursor);
            if (request.ResetReadCursor || !exists)
            {
                StoreReadCursor(key, text);
                return new Putty4aResponse
                {
                    Output = "[read-new] baseline established; existing terminal text was not returned.",
                    Baseline = text.Length,
                    BaselineEstablished = true,
                    Incremental = true,
                    NoNewContent = true
                };
            }

            string newText;
            if (!TryIncrementalText(text, cursor, out newText))
            {
                return new Putty4aResponse
                {
                    ExitCode = 5,
                    Baseline = text.Length,
                    Incremental = true,
                    AnchorLost = true,
                    Error = "Read cursor anchor lost; no terminal text was returned. Use -ResetReadCursor to establish a fresh baseline."
                };
            }
            StoreReadCursor(key, text);
            if (newText.Length == 0)
            {
                return new Putty4aResponse
                {
                    Output = "[read-new] no new content",
                    Baseline = text.Length,
                    Incremental = true,
                    NoNewContent = true
                };
            }
            return new Putty4aResponse
            {
                Output = LimitTail(newText, request.Tail),
                Baseline = text.Length,
                Incremental = true
            };
        }
        finally { CloseDesktop(desktop); }
    }

    private static Putty4aResponse Wait(Putty4aRequest request)
    {
        Regex matchExpression = null;
        if (request.MatchPattern.Length != 0)
            matchExpression = new Regex(request.MatchPattern,
                RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            IntPtr terminal = FindUnique(request.Title, request.Handle, desktop);
            VerifyCopyAll(terminal);
            string text = ReadPreservingClipboard(terminal, request.KeepClipboard);
            string previous = text;
            int regexBaseline = request.Baseline > 0 ? request.Baseline : text.Length;
            Putty4aReadCursor regexCursor = null;
            string regexNewContent = "";
            if (matchExpression != null)
            {
                if (regexBaseline > text.Length)
                    return new Putty4aResponse
                    {
                        ExitCode = 5,
                        Baseline = regexBaseline,
                        Incremental = true,
                        AnchorLost = true,
                        Error = "Regex wait baseline left the terminal scrollback; no match was returned. Start a new wait with a fresh baseline."
                    };
                string prefix = text.Substring(0, regexBaseline);
                regexCursor = new Putty4aReadCursor { Anchor = ImmutableTail(prefix), PreviousText = prefix };
            }
            int stable = 0;
            DateTime stableSince = DateTime.MinValue;
            DateTime started = DateTime.UtcNow;
            DateTime deadline = started.AddSeconds(request.TimeoutSeconds);

            while (true)
            {
                int code;
                if (HasCompletionMarker(text, request.Marker, request.Baseline, out code))
                    return new Putty4aResponse { Output = text, Completed = true, RemoteExitCode = code };

                if (matchExpression != null)
                {
                    if (!TryNewContent(text, regexCursor, out regexNewContent))
                        return new Putty4aResponse
                        {
                            ExitCode = 5,
                            Baseline = regexBaseline,
                            Incremental = true,
                            AnchorLost = true,
                            Error = "Regex wait anchor left the terminal scrollback; no match was returned. Start a new wait with a fresh baseline."
                        };
                    Match match = matchExpression.Match(regexNewContent);
                    if (match.Success)
                        return new Putty4aResponse
                        {
                            Baseline = regexBaseline,
                            Matched = true,
                            Match = match.Value,
                            Incremental = true,
                            Output = request.FullOutput ? text : LimitTail(regexNewContent, request.Tail)
                        };
                }

                if (DateTime.UtcNow >= deadline)
                {
                    if (matchExpression == null) return new Putty4aResponse { Output = text };
                    return new Putty4aResponse
                    {
                        ExitCode = 3,
                        Baseline = regexBaseline,
                        Incremental = true,
                        Output = LimitTail(regexNewContent, request.Tail),
                        Error = "Timed out after " + request.TimeoutSeconds + " seconds waiting for the regex; no input was sent."
                    };
                }

                if (stable >= 2 && DateTime.UtcNow - stableSince >= TimeSpan.FromMilliseconds(500))
                {
                    if (matchExpression == null) return new Putty4aResponse { Output = text };
                    return new Putty4aResponse
                    {
                        ExitCode = 3,
                        Baseline = regexBaseline,
                        Incremental = true,
                        Output = LimitTail(regexNewContent, request.Tail),
                        Error = "The shell prompt returned without a regex match; no input was sent."
                    };
                }

                double elapsed = (DateTime.UtcNow - started).TotalSeconds;
                Thread.Sleep(PollDelayMs(elapsed));
                previous = text;
                text = ReadPreservingClipboard(terminal, request.KeepClipboard);
                if (matchExpression == null && text != previous)
                {
                    // Preserve the original plugin behavior when no regex was
                    // requested. Regex waits only wake on match/completion/end.
                    return new Putty4aResponse { Output = text };
                }

                if (HasPrompt(text, request.PromptPattern))
                {
                    if (stable == 0) stableSince = DateTime.UtcNow;
                    stable++;
                }
                else stable = 0;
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
            IntPtr terminal = FindUnique(request.Title, request.Handle, desktop);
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

    private static string WindowKey(IntPtr terminal)
    {
        uint processId;
        GetWindowThreadProcessId(terminal, out processId);
        return processId + ":" + terminal.ToInt64().ToString("x");
    }

    private static void StoreReadCursor(string key, string text)
    {
        ReadCursors[key] = new Putty4aReadCursor
        {
            Anchor = ImmutableTail(text),
            PreviousText = text,
            UpdatedUtc = DateTime.UtcNow
        };
    }

    private static int CoreLength(string text)
    {
        if (text.EndsWith("\r\n", StringComparison.Ordinal)) return text.Length - 2;
        if (text.EndsWith("\n", StringComparison.Ordinal) || text.EndsWith("\r", StringComparison.Ordinal)) return text.Length - 1;
        return text.Length;
    }

    private static int ActiveLineStart(string text)
    {
        int coreLength = CoreLength(text);
        if (coreLength <= 0) return 0;
        int newline = text.LastIndexOf('\n', coreLength - 1);
        return newline < 0 ? 0 : newline + 1;
    }

    private static string ActiveLineText(string text)
    {
        int start = ActiveLineStart(text);
        return text.Substring(start, CoreLength(text) - start);
    }

    internal static string ImmutableTail(string text)
    {
        int activeStart = ActiveLineStart(text);
        if (activeStart <= 0) return "";
        string immutable = text.Substring(0, activeStart);
        return immutable.Length > 400 ? immutable.Substring(immutable.Length - 400) : immutable;
    }

    internal static bool TryIncrementalText(string current, Putty4aReadCursor cursor, out string newText)
    {
        newText = "";
        if (current == cursor.PreviousText) return true;
        int activeStart = ActiveLineStart(current);
        int start;
        if (cursor.Anchor.Length != 0)
        {
            int index = current.LastIndexOf(cursor.Anchor, StringComparison.Ordinal);
            if (index < 0) return false;
            start = index + cursor.Anchor.Length;
        }
        else
        {
            string previousActive = ActiveLineText(cursor.PreviousText);
            if (previousActive.Length == 0 || !current.StartsWith(previousActive, StringComparison.Ordinal)) return false;
            start = previousActive.Length;
        }
        if (start > activeStart) return false;
        if (start < activeStart)
            newText = current.Substring(start, activeStart - start).TrimStart('\r', '\n');
        return true;
    }

    internal static bool TryNewContent(string current, Putty4aReadCursor cursor, out string content)
    {
        content = "";
        if (current == cursor.PreviousText) return true;
        int start;
        if (cursor.Anchor.Length != 0)
        {
            int index = current.LastIndexOf(cursor.Anchor, StringComparison.Ordinal);
            if (index < 0) return false;
            start = index + cursor.Anchor.Length;
        }
        else
        {
            string previousActive = ActiveLineText(cursor.PreviousText);
            if (previousActive.Length == 0 || !current.StartsWith(previousActive, StringComparison.Ordinal)) return false;
            start = previousActive.Length;
        }
        if (start > current.Length) return false;
        content = current.Substring(start).TrimStart('\r', '\n');
        return true;
    }

    internal static Match MatchNewText(string text, int baseline, Regex expression)
    {
        if (baseline < 0 || baseline > text.Length) throw new InvalidOperationException("Regex wait baseline is outside the terminal buffer.");
        return expression.Match(text.Substring(baseline));
    }

    private static string ListWindows(string match, out List<Putty4aWindowInfo> windows)
    {
        List<Putty4aWindowInfo> foundWindows = new List<Putty4aWindowInfo>();
        IntPtr desktop = OpenDesktop("default", 0, false, 0x01FF);
        if (desktop == IntPtr.Zero) throw new Exception("Cannot access the interactive desktop.");
        try
        {
            if (!SetThreadDesktop(desktop)) throw new Exception("Cannot attach to the interactive desktop.");
            StringBuilder output = new StringBuilder();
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
                uint processId;
                GetWindowThreadProcessId(hwnd, out processId);
                string state = IsIconic(hwnd) ? "minimized" : "visible";
                foundWindows.Add(new Putty4aWindowInfo
                {
                    Handle = hwnd.ToInt64(),
                    ProcessId = processId,
                    Title = title,
                    State = state,
                    Width = rect.Right - rect.Left,
                    Height = rect.Bottom - rect.Top
                });
                output.AppendLine(string.Format("0x{0}\tpid={1}\t{2}\t{3}x{4}\t{5}",
                    hwnd.ToInt64().ToString("x"), processId, state,
                    rect.Right - rect.Left, rect.Bottom - rect.Top, title));
                return true;
            }, IntPtr.Zero);
            windows = foundWindows;
            return foundWindows.Count == 0 ? "No visible PuTTY windows" + (match.Length > 0 ? " matching \"" + match + "\"" : "") + "."
                : foundWindows.Count + " PuTTY window(s) [hwnd  pid  state  size  title]:\n" + output.ToString().TrimEnd();
        }
        finally { CloseDesktop(desktop); }
    }

    private static IntPtr FindUnique(string title, long handle, IntPtr desktop)
    {
        IntPtr found = IntPtr.Zero;
        int count = 0;
        EnumDesktopWindows(desktop, delegate(IntPtr hwnd, IntPtr param)
        {
            StringBuilder caption = new StringBuilder(512);
            StringBuilder cls = new StringBuilder(256);
            GetWindowText(hwnd, caption, caption.Capacity);
            GetClassNameW(hwnd, cls, cls.Capacity);
            bool handleMatches = handle == 0 || hwnd.ToInt64() == handle;
            bool titleMatches = title.Length == 0 || caption.ToString().IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0;
            if (handleMatches && titleMatches && IsWindowVisible(hwnd) &&
                cls.ToString().IndexOf("PuTTY", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                found = hwnd;
                count++;
            }
            return true;
        }, IntPtr.Zero);
        if (count == 0) throw new Exception("No visible PuTTY window matches the specified handle/title.");
        if (count > 1) throw new Exception("Multiple visible PuTTY windows match; use -Handle from -List or a unique title.");
        currentTerminal = found;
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
                    if (state.HadText && state.Text == null)
                    {
                        // Some clipboard owners expose a text format briefly
                        // but return null when the data is requested.  Do not
                        // turn restoration into Clipboard.SetText(null).
                        state.HadText = false;
                        state.HadNonText = true;
                    }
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
            if (state.HadText && state.Text != null) { WriteTextRetry(state.Text); return; }
            if (state.HadNonText || state.HadText)
            {
                Console.Error.WriteLine("[clipboard] previous clipboard had non-text or unreadable data; cannot be restored, terminal text left in place.");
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
            Handle = 0x1234,
            MatchPattern = "ERROR",
            Command = "printf '%s' \"a b\"",
            Marker = marker,
            Baseline = 6,
            Flags = 31
        };
        using (MemoryStream stream = new MemoryStream())
        {
            Putty4aWire.WriteRequest(stream, request);
            stream.Position = 0;
            Putty4aRequest copy = Putty4aWire.ReadRequest(stream);
            if (copy.Command != request.Command || copy.Title != request.Title || copy.Baseline != 6 || copy.Flags != 31 ||
                copy.Handle != 0x1234 || copy.MatchPattern != "ERROR" || !copy.Json || !copy.ResetReadCursor)
                throw new Exception("IPC request round-trip failed.");
        }
        Putty4aResponse wireResponse = new Putty4aResponse
        {
            ExitCode = 3,
            Baseline = 6,
            Output = text,
            Error = "x",
            Matched = true,
            Match = "ERROR",
            Incremental = true,
            AnchorLost = true,
            Handle = 0x1234,
            ProcessId = 42,
            WindowTitle = "测试窗口",
            Windows = new List<Putty4aWindowInfo>
            {
                new Putty4aWindowInfo { Handle = 0x1234, ProcessId = 42, Title = "测试窗口", State = "visible", Width = 800, Height = 600 }
            }
        };
        using (MemoryStream stream = new MemoryStream())
        {
            Putty4aWire.WriteResponse(stream, wireResponse);
            stream.Position = 0;
            Putty4aResponse copy = Putty4aWire.ReadResponse(stream);
            if (copy.ExitCode != 3 || copy.Output != text || copy.Error != "x" || !copy.Matched ||
                !copy.Incremental || !copy.AnchorLost || copy.Handle != 0x1234 || copy.ProcessId != 42 ||
                copy.Windows == null || copy.Windows.Count != 1 || copy.Windows[0].Width != 800)
                throw new Exception("IPC response round-trip failed.");
        }
        string json = Putty4aJson.Serialize(wireResponse);
        if (!json.Contains("\"matched\":true") || !json.Contains("\"anchor_lost\":true") ||
            !json.Contains("\"handle_hex\":\"0x1234\"") || !json.Contains("\"windows\":[{"))
            throw new Exception("JSON serialization failed.");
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

        Putty4aRequest parsed = Putty4aCli.Parse(new[] { "-Handle", "0x1234", "-ReadNew", "-Json" });
        if (parsed.Handle != 0x1234 || parsed.Operation != "readnew" || !parsed.Json)
            throw new Exception("Handle/ReadNew/JSON argument parsing failed.");

        string before = "old\r\n[root]#\r\n";
        Putty4aReadCursor cursor = new Putty4aReadCursor
        {
            Anchor = Putty4aEngine.ImmutableTail(before),
            PreviousText = before
        };
        string after = "old\r\n[root]# echo ok\r\nok\r\n[root]#\r\n";
        string delta;
        if (!Putty4aEngine.TryIncrementalText(after, cursor, out delta) || !delta.Contains("ok") || delta.Contains("old"))
            throw new Exception("Incremental read did not isolate new content.");
        if (!Putty4aEngine.TryIncrementalText(before, cursor, out delta) || delta.Length != 0)
            throw new Exception("Incremental read repeated unchanged content.");
        if (Putty4aEngine.TryIncrementalText("different\r\n[root]#\r\n", cursor, out delta))
            throw new Exception("Incremental read failed to detect a lost anchor.");
        cursor = new Putty4aReadCursor { Anchor = "", PreviousText = "[root]#\r\n" };
        if (!Putty4aEngine.TryIncrementalText(after.Replace("old\r\n", ""), cursor, out delta) || !delta.Contains("ok"))
            throw new Exception("Incremental read failed with an initially empty history anchor.");

        string log = "ERROR historical\r\nnew line\r\nERROR new\r\n";
        int baseline = "ERROR historical\r\n".Length;
        Match match = Putty4aEngine.MatchNewText(log, baseline,
            new Regex("ERROR[^\\r\\n]*", RegexOptions.None, TimeSpan.FromSeconds(1)));
        if (!match.Success || match.Value != "ERROR new")
            throw new Exception("Regex wait matched historical instead of new content.");
        if (Putty4aEngine.MatchNewText(log, log.Length,
            new Regex("ERROR", RegexOptions.None, TimeSpan.FromSeconds(1))).Success)
            throw new Exception("Regex wait matched content before its baseline.");
        string waitBefore = "ERROR historical\r\n[root]#\r\n";
        cursor = new Putty4aReadCursor
        {
            Anchor = Putty4aEngine.ImmutableTail(waitBefore),
            PreviousText = waitBefore
        };
        string waitAfter = "ERROR historical\r\n[root]# echo ok\r\nERROR new\r\n[root]#\r\n";
        string newContent;
        if (!Putty4aEngine.TryNewContent(waitAfter, cursor, out newContent) ||
            !newContent.Contains("ERROR new") || newContent.Contains("ERROR historical"))
            throw new Exception("Anchored regex wait did not isolate new content.");
        if (Putty4aEngine.TryNewContent("unrelated\r\n[root]#\r\n", cursor, out newContent))
            throw new Exception("Anchored regex wait failed to detect scrollback loss.");
        Console.WriteLine("putty-4a native self-test passed; no window, clipboard, or remote command was touched.");
        return 0;
    }
}
