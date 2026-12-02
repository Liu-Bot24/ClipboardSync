using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

internal static class Program
{
    private const int DefaultIntervalMs = 1000;
    private const int ClassNameBufferCapacity = 256;
    private const int TitleBufferCapacity = 512;
    private const int StdinBufferSize = 4096;

    private static readonly char[] HexDigits = "0123456789abcdef".ToCharArray();

    private static readonly Regex EditableControlTypeRegex = new Regex(
        @"ControlType\.(Edit|Document|ComboBox)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly object SyncRoot = new object();
    private static Stream stdinStream;
    private static int latestRequestId;
    private static bool hasPendingInput;
    private static bool stdinClosed;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    private struct WindowInfo
    {
        public long Hwnd;
        public int Pid;
        public string ClassName;
        public string ProcessName;
        public string Title;
    }

    private struct FocusInfo
    {
        public bool CanPaste;
        public bool HasFocusedPid;
        public int FocusedPid;
        public string ControlType;
    }

    [STAThread]
    private static void Main(string[] args)
    {
        int intervalMs = ParseIntervalMs(args);

        try
        {
            stdinStream = Console.OpenStandardInput();
        }
        catch
        {
            return;
        }

        Stream stdoutStream;
        try
        {
            stdoutStream = Console.OpenStandardOutput();
        }
        catch
        {
            return;
        }

        UTF8Encoding utf8NoBom = new UTF8Encoding(false);
        StreamWriter stdout = new StreamWriter(stdoutStream, utf8NoBom);
        stdout.NewLine = "\n";

        Thread readerThread = new Thread(new ThreadStart(ReadStdinLoop));
        readerThread.IsBackground = true;
        readerThread.Name = "StdinReader";
        readerThread.Start();

        while (true)
        {
            int currentRequestId;
            lock (SyncRoot)
            {
                if (!hasPendingInput && !stdinClosed)
                {
                    Monitor.Wait(SyncRoot, intervalMs);
                }

                if (stdinClosed && !hasPendingInput)
                {
                    break;
                }

                hasPendingInput = false;
                currentRequestId = latestRequestId;
            }

            try
            {
                string jsonLine = SampleJsonLine(currentRequestId);
                stdout.WriteLine(jsonLine);
                stdout.Flush();
            }
            catch
            {
                // Never exit on sampling or output errors; only exit on stdin EOF/error.
            }
        }

        try
        {
            stdout.Dispose();
        }
        catch
        {
        }
    }

    private static int ParseIntervalMs(string[] args)
    {
        if (args != null && args.Length > 0 && !string.IsNullOrEmpty(args[0]))
        {
            int parsed;
            if (int.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0)
            {
                return parsed;
            }
        }
        return DefaultIntervalMs;
    }

    private static void ReadStdinLoop()
    {
        byte[] buffer = new byte[StdinBufferSize];
        try
        {
            while (true)
            {
                int count = stdinStream.Read(buffer, 0, buffer.Length);
                if (count <= 0)
                {
                    lock (SyncRoot)
                    {
                        stdinClosed = true;
                        Monitor.PulseAll(SyncRoot);
                    }
                    return;
                }

                int chunkMax = ParseMaxRequestId(buffer, count);
                lock (SyncRoot)
                {
                    if (chunkMax > latestRequestId)
                    {
                        latestRequestId = chunkMax;
                    }
                    hasPendingInput = true;
                    Monitor.PulseAll(SyncRoot);
                }
            }
        }
        catch
        {
            lock (SyncRoot)
            {
                stdinClosed = true;
                Monitor.PulseAll(SyncRoot);
            }
        }
    }

    private static int ParseMaxRequestId(byte[] buffer, int count)
    {
        int maxId = 0;
        string text = Encoding.ASCII.GetString(buffer, 0, count);
        string[] tokens = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            int value;
            if (int.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > maxId)
            {
                maxId = value;
            }
        }
        return maxId;
    }

    private static string SampleJsonLine(int requestId)
    {
        IntPtr fgHwnd = IntPtr.Zero;
        try
        {
            fgHwnd = GetForegroundWindow();
        }
        catch
        {
            fgHwnd = IntPtr.Zero;
        }

        WindowInfo target = ReadWindow(fgHwnd);
        FocusInfo focus = ReadFocus();

        IntPtr ownerHwnd = IntPtr.Zero;
        try
        {
            ownerHwnd = GetClipboardOwner();
        }
        catch
        {
            ownerHwnd = IntPtr.Zero;
        }

        WindowInfo owner = ReadWindow(ownerHwnd);

        StringBuilder sb = new StringBuilder(512);
        sb.Append("{\"requestId\":");
        sb.Append(requestId.ToString(CultureInfo.InvariantCulture));

        sb.Append(",\"target\":{\"hwnd\":");
        sb.Append(target.Hwnd.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"pid\":");
        sb.Append(target.Pid.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"className\":");
        AppendJsonStringOrNull(sb, target.ClassName ?? string.Empty);
        sb.Append(",\"processName\":");
        AppendJsonStringOrNull(sb, target.ProcessName);
        sb.Append(",\"title\":");
        AppendJsonStringOrNull(sb, target.Title ?? string.Empty);
        sb.Append(",\"canPaste\":");
        sb.Append(focus.CanPaste ? "true" : "null");
        sb.Append(",\"focusedPid\":");
        sb.Append(focus.HasFocusedPid ? focus.FocusedPid.ToString(CultureInfo.InvariantCulture) : "null");
        sb.Append(",\"controlType\":");
        AppendJsonStringOrNull(sb, focus.ControlType);
        sb.Append('}');

        sb.Append(",\"source\":{\"platform\":\"win32\",\"ownerHwnd\":");
        sb.Append(owner.Hwnd.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"ownerPid\":");
        sb.Append(owner.Pid.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"processName\":");
        AppendJsonStringOrNull(sb, owner.ProcessName);
        sb.Append(",\"title\":");
        AppendJsonStringOrNull(sb, owner.Title ?? string.Empty);
        sb.Append("}}");

        return sb.ToString();
    }

    private static WindowInfo ReadWindow(IntPtr hwnd)
    {
        WindowInfo info = new WindowInfo();
        info.Hwnd = hwnd.ToInt64();
        info.Pid = 0;
        info.ClassName = string.Empty;
        info.ProcessName = null;
        info.Title = string.Empty;

        if (hwnd != IntPtr.Zero)
        {
            try
            {
                int pid = 0;
                GetWindowThreadProcessId(hwnd, out pid);
                info.Pid = pid;
            }
            catch
            {
                info.Pid = 0;
            }

            try
            {
                StringBuilder classBuilder = new StringBuilder(ClassNameBufferCapacity);
                int classLen = GetClassName(hwnd, classBuilder, classBuilder.Capacity);
                info.ClassName = classLen > 0 ? classBuilder.ToString() : string.Empty;
            }
            catch
            {
                info.ClassName = string.Empty;
            }

            try
            {
                StringBuilder titleBuilder = new StringBuilder(TitleBufferCapacity);
                int titleLen = GetWindowText(hwnd, titleBuilder, titleBuilder.Capacity);
                info.Title = titleLen > 0 ? titleBuilder.ToString() : string.Empty;
            }
            catch
            {
                info.Title = string.Empty;
            }
        }

        if (info.Pid > 0)
        {
            Process process = null;
            try
            {
                process = Process.GetProcessById(info.Pid);
                info.ProcessName = process.ProcessName;
            }
            catch
            {
                info.ProcessName = null;
            }
            finally
            {
                if (process != null)
                {
                    try
                    {
                        process.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        return info;
    }

    private static FocusInfo ReadFocus()
    {
        try
        {
            return ReadFocusCore();
        }
        catch
        {
            return default(FocusInfo);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static FocusInfo ReadFocusCore()
    {
        FocusInfo result = default(FocusInfo);
        AutomationElement focused = AutomationElement.FocusedElement;
        if (focused != null)
        {
            int focusedPid = focused.Current.ProcessId;
            ControlType ct = focused.Current.ControlType;
            string controlTypeName = (ct != null) ? (ct.ProgrammaticName ?? string.Empty) : string.Empty;

            object pattern;
            bool supportsValue = focused.TryGetCurrentPattern(ValuePattern.Pattern, out pattern);
            pattern = null;
            bool supportsText = focused.TryGetCurrentPattern(TextPattern.Pattern, out pattern);
            bool looksEditable = !string.IsNullOrEmpty(controlTypeName) && EditableControlTypeRegex.IsMatch(controlTypeName);

            result.HasFocusedPid = true;
            result.FocusedPid = focusedPid;
            result.ControlType = controlTypeName;
            if (supportsValue || supportsText || looksEditable)
            {
                result.CanPaste = true;
            }
        }
        return result;
    }

    private static void AppendJsonStringOrNull(StringBuilder sb, string value)
    {
        if (value == null)
        {
            sb.Append("null");
            return;
        }

        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (c < (char)0x20 || c == '\u2028' || c == '\u2029')
                    {
                        AppendUnicodeEscape(sb, c);
                    }
                    else if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                        {
                            sb.Append(c);
                            sb.Append(value[i + 1]);
                            i++;
                        }
                        else
                        {
                            AppendUnicodeEscape(sb, c);
                        }
                    }
                    else if (char.IsLowSurrogate(c))
                    {
                        AppendUnicodeEscape(sb, c);
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
    }

    private static void AppendUnicodeEscape(StringBuilder sb, char c)
    {
        int v = (int)c;
        sb.Append("\\u");
        sb.Append(HexDigits[(v >> 12) & 0xF]);
        sb.Append(HexDigits[(v >> 8) & 0xF]);
        sb.Append(HexDigits[(v >> 4) & 0xF]);
        sb.Append(HexDigits[v & 0xF]);
    }
}
