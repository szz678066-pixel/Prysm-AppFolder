// In-process shell drop handler for .appfolder baskets.
// Explorer only accepts in-proc DLLs as shellex DropHandler, so this small COM class is the only way
// to make "drop onto a basket icon" a first-class target: it answers a conservative effect while
// dragging and hands the dropped files to the normal收纳 pipeline.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using STG = System.Runtime.InteropServices.ComTypes;

[assembly: ComVisible(true)]

[ComVisible(true)]
[ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDropTarget
{
    void DragEnter([MarshalAs(UnmanagedType.Interface)] object pDataObj, int grfKeyState, long pt, ref int pdwEffect);
    void DragOver(int grfKeyState, long pt, ref int pdwEffect);
    void DragLeave();
    void Drop([MarshalAs(UnmanagedType.Interface)] object pDataObj, int grfKeyState, long pt, ref int pdwEffect);
}

[ComVisible(true)]
[ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPersistFile
{
    void GetClassID(out Guid pClassID);
    [PreserveSig] int IsDirty();
    void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
    void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
    void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
    void GetCurFileName([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
}

// native layout, used only to hand the medium back to ole32
[StructLayout(LayoutKind.Sequential)]
struct NativeMedium
{
    public int tymed;
    public IntPtr handle;
    public IntPtr pUnkForRelease;
}

[ComVisible(true), Guid("8B6D3F2A-4C71-4E58-9A3D-1F27C5E0B4A6"), ClassInterface(ClassInterfaceType.None)]
public class BasketDropTarget : IDropTarget, IPersistFile
{
    const short CF_HDROP = 15;
    const int DROPEFFECT_NONE = 0, DROPEFFECT_COPY = 1, DROPEFFECT_MOVE = 2;
    const int DROP_TIMEOUT_MS = 12000;   // G127/H2: cap Explorer STA stall; child runs hidden
    const int ASYNC_QUEUE_LIMIT = 32;     // accepted but not yet completed operations, including the active one
    const int MAX_COMMAND_LINE_CHARS = 32767;
    const int COMMAND_LINE_RESERVE_CHARS = 256;
    // G141: " --opid " (8) + 32 hex = 40 chars every batch now carries; reserved rounded up to 48.
    const int OPID_COMMAND_LINE_BUDGET = 48;
    const string OPID_ARGUMENT_SEPARATOR = " --opid ";
    const string JOURNAL_FOLDER_NAME = "Prysm Folder";
    const string JOURNAL_SUBFOLDER_NAME = "journal";
    const string JOURNAL_VERSION_LINE = "v=1";
    const string JOURNAL_MUTEX_PREFIX = "PrysmFolder.journal.";
    const int JOURNAL_MUTEX_WAIT_MS = 2000;
    const int OPID_CHARS = 32;
    // Test seam only: a private journal root so automated checks never touch the real profile.
    const string JOURNAL_DIR_OVERRIDE_ENV = "PRYSM_JOURNAL_DIR";

    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder lpszFile, uint cch);
    [DllImport("ole32.dll")] static extern void ReleaseStgMedium(ref NativeMedium pmedium);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    internal static string DropFeedbackOpIdForTest = string.Empty;
    internal static string DropFeedbackWindowNameForTest = string.Empty;
    internal static string DropFeedbackOverrideForTest = string.Empty;
    internal static bool DropFeedbackDeliveredForTest;
    internal static readonly IntPtr FeedbackAccepted = new IntPtr(0x50525953);

    static bool NotifyFeedback(string message, string opId)
    {
        try
        {
            string mode = DropFeedbackOverrideForTest;
            if (mode == "unavailable") return false;
            string windowName = DropFeedbackWindowNameForTest;
            if (string.IsNullOrEmpty(windowName)) windowName = Environment.GetEnvironmentVariable("PRYSM_FEEDBACK_WINDOW");
            if (string.IsNullOrEmpty(windowName)) windowName = "PrysmFolder.DropFeedback";
            IntPtr hwnd = FindWindow(null, windowName);
            if (hwnd == IntPtr.Zero) return false;
            uint msg = RegisterWindowMessage(message);
            if (msg == 0) return false;
            Guid parsed;
            if (opId == null || opId.Length != OPID_CHARS || !Guid.TryParseExact(opId, "N", out parsed)) return false;
            byte[] id = parsed.ToByteArray();
            IntPtr result;
            // Never make an unresponsive helper stall Explorer's OLE thread. Only an acknowledged
            // operation suppresses the child's fallback animation.
            if (SendMessageTimeout(hwnd, msg, new IntPtr(BitConverter.ToInt64(id, 0)),
                new IntPtr(BitConverter.ToInt64(id, 8)), 0x0002, 50, out result) != IntPtr.Zero
                && result == FeedbackAccepted)
            {
                DropFeedbackOpIdForTest = opId;
                return true;
            }
        }
        catch { }
        return false;
    }

    string basket;
    int lastEffect;

    // proves whether the shell ever loads this assembly at all
    static BasketDropTarget() { Log("comdrop: type loaded"); }

    static readonly object logLock = new object();
    static string PrivateLogDirectory()
    {
        // G156: per-user LocalApplicationData log directory with protected DACL; never write to a shared
        // world-writable D:\Temp or %TEMP% root where another local account can pre-plant a symlink.
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prysm Folder", "logs");
            if (!Directory.Exists(dir))
            {
                var sec = new DirectorySecurity();
                sec.SetAccessRuleProtection(true, false);
                var full = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                var allow = AccessControlType.Allow;
                sec.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, full, PropagationFlags.None, allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, full, PropagationFlags.None, allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, full, PropagationFlags.None, allow));
                try { Directory.CreateDirectory(dir, sec); } catch { Directory.CreateDirectory(dir); }
            }
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return null;
            return dir;
        }
        catch { return null; }
    }
    static void Log(string msg)
    {
        try
        {
            string dir = PrivateLogDirectory();
            if (dir == null) return;
            string file = Path.Combine(dir, "PrysmDrop.log");
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + RedactLog(msg) + Environment.NewLine;
            byte[] bytes = new UTF8Encoding(false).GetBytes(line);
            string me = WindowsIdentity.GetCurrent().User.Value;
            lock (logLock)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        var sec = new FileSecurity();
                        sec.SetAccessRuleProtection(true, false);
                        sec.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
                        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
                        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
                        using (var fs = new FileStream(file, FileMode.CreateNew, FileSystemRights.Write, FileShare.Read, 4096, FileOptions.None, sec))
                        { fs.Write(bytes, 0, bytes.Length); fs.Flush(); }
                        return;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { return; }
                    try
                    {
                        var attr = File.GetAttributes(file);
                        if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return;
                        var owner = File.GetAccessControl(file, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                        if (owner == null || !(owner.Value == me || owner.Value == "S-1-5-18" || owner.Value == "S-1-5-32-544")) return;
                        if (new FileInfo(file).Length > 512 * 1024)
                        {
                            string q = file + ".old-" + Guid.NewGuid().ToString("N") + ".log";
                            try { File.Move(file, q); try { File.Delete(q); } catch { } continue; } catch { }
                        }
                        using (var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read))
                        { fs.Write(bytes, 0, bytes.Length); fs.Flush(); }
                        return;
                    }
                    catch (FileNotFoundException) { continue; }
                    catch { return; }
                }
            }
        }
        catch { }
    }
    // G154 (P2-23): the shared log must not carry the account's profile or Desktop paths.
    static string RedactLog(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            text = ReplacePrefix(text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%");
            text = ReplacePrefix(text, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "%DESKTOP%");
            text = ReplacePrefix(text, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "%PUBLIC_DESKTOP%");
            string tmp = Path.GetTempPath();
            if (!string.IsNullOrEmpty(tmp)) text = ReplacePrefix(text, tmp.TrimEnd('\\'), "%TEMP%");
        }
        catch { }
        return text;
    }
    static string ReplacePrefix(string text, string prefix, string token)
    {
        if (text == null || string.IsNullOrEmpty(prefix)) return text;
        prefix = prefix.TrimEnd('\\');
        if (prefix.Length < 3) return text;
        int start = 0, hit;
        StringBuilder sb = null;
        while ((hit = text.IndexOf(prefix, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            if (sb == null) sb = new StringBuilder(text.Length + 16);
            sb.Append(text, start, hit - start);
            sb.Append(token);
            start = hit + prefix.Length;
        }
        if (sb == null) return text;
        sb.Append(text, start, text.Length - start);
        return sb.ToString();
    }
    // G154 (P2-23): the log file is readable only by the current user, SYSTEM and Administrators.
    static void HardenPrivate(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            File.SetAccessControl(path, sec);
        }
        catch { }
    }

    internal static string ExePathOverrideForTest = string.Empty;

    static string ExePath()
    {
        try
        {
            if (!string.IsNullOrEmpty(ExePathOverrideForTest)) return ExePathOverrideForTest;
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppFolder.Folder\shell\open\command"))
            {
                string cmd = k == null ? null : k.GetValue(null) as string;
                if (string.IsNullOrEmpty(cmd)) return null;
                int a = cmd.IndexOf('"'), b = a >= 0 ? cmd.IndexOf('"', a + 1) : -1;
                if (a >= 0 && b > a) return cmd.Substring(a + 1, b - a - 1);
                int sp = cmd.IndexOf(' ');
                return sp > 0 ? cmd.Substring(0, sp) : cmd;
            }
        }
        catch { return null; }
    }

    static STG.FORMATETC HdropFormat()
    {
        var fe = new STG.FORMATETC();
        fe.cfFormat = CF_HDROP;
        fe.ptd = IntPtr.Zero;
        fe.dwAspect = STG.DVASPECT.DVASPECT_CONTENT;
        fe.lindex = -1;
        fe.tymed = STG.TYMED.TYMED_HGLOBAL;
        return fe;
    }

    static bool ReadHdrop(IntPtr hGlobal, List<string> list)
    {
        if (list == null || hGlobal == IntPtr.Zero) return false;
        try
        {
            IntPtr p = GlobalLock(hGlobal);
            if (p == IntPtr.Zero) { Log("comdrop: GlobalLock failed"); return false; }
            try
            {
                uint n = DragQueryFileW(p, 0xFFFFFFFF, null, 0);
                for (uint i = 0; i < n; i++)
                {
                    uint len = DragQueryFileW(p, i, null, 0);
                    if (len == 0 || len > 32768) { Log("comdrop: invalid HDROP item length index=" + i + " len=" + len); return false; }
                    var sb = new StringBuilder((int)len + 1);
                    if (DragQueryFileW(p, i, sb, (uint)sb.Capacity) == 0)
                    {
                        Log("comdrop: HDROP item read failed index=" + i);
                        return false;   // fail closed: never turn a partial list into a batch MOVE
                    }
                    list.Add(sb.ToString());
                }
                return true;
            }
            finally { GlobalUnlock(p); }
        }
        catch (Exception ex) { Log("comdrop: HDROP read failed " + ex.GetType().Name); return false; }
    }

    internal static bool ReadHdropForTest(IntPtr hGlobal, List<string> files)
    {
        return ReadHdrop(hGlobal, files);
    }

    static List<string> Files(object pDataObj)
    {
        var list = new List<string>();
        var d = pDataObj as STG.IDataObject;
        if (d == null)
        {
            Log("comdrop: no data object (" + (pDataObj == null ? "null" : pDataObj.GetType().FullName) + ")");
            return null;
        }
        var fe = HdropFormat();
        STG.STGMEDIUM stg;
        try { d.GetData(ref fe, out stg); }
        catch (Exception ex) { Log("comdrop: getdata failed " + ex.GetType().Name); return null; }
        object um = stg.unionmember;
        bool complete = um is IntPtr && ReadHdrop((IntPtr)um, list);
        object ur = stg.pUnkForRelease;
        var native = new NativeMedium
        {
            tymed = (int)stg.tymed,
            handle = um is IntPtr ? (IntPtr)um : IntPtr.Zero,
            pUnkForRelease = ur == null ? IntPtr.Zero : (ur is IntPtr ? (IntPtr)ur : Marshal.GetIUnknownForObject(ur))
        };
        try { ReleaseStgMedium(ref native); } catch { }
        if (!complete) { Log("comdrop: incomplete HDROP; drop rejected"); return null; }
        return list;
    }

    static bool HasFiles(object pDataObj)
    {
        var d = pDataObj as STG.IDataObject;
        if (d == null) return false;
        var fe = HdropFormat();
        try { return d.QueryGetData(ref fe) == 0; }
        catch { return false; }
    }

    static string NormalizePath(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim()));
            string root = Path.GetPathRoot(full);
            if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch { return null; }
    }

    static List<string> NormalizeDesktopPaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        if (paths == null) return result;
        foreach (string path in paths)
        {
            string normalized = NormalizePath(path);
            if (normalized == null) continue;
            bool duplicate = false;
            foreach (string existing in result)
                if (string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase)) { duplicate = true; break; }
            if (!duplicate) result.Add(normalized);
        }
        return result;
    }

    static bool NormalizeKeepDesktopPaths(IEnumerable<string> values, out HashSet<string> keep)
    {
        keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (values == null) return true;
        foreach (string value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            string normalized = NormalizePath(value);
            if (normalized == null) return false;   // an unreadable keep-list is not proof an item may move
            keep.Add(normalized);
        }
        return true;
    }

    static bool TryReadKeepDesktop(out HashSet<string> keep)
    {
        keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\AppFolder"))
            {
                if (key == null) return true;
                object raw = key.GetValue("KeepDesktop", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (raw == null) return true;
                var values = raw as string[];
                if (values == null) return false;  // unexpected registry type: conservative COPY
                return NormalizeKeepDesktopPaths(values, out keep);
            }
        }
        catch (Exception ex)
        {
            Log("comdrop: KeepDesktop read failed " + ex.GetType().Name);
            return false;
        }
    }

    static bool AllMovableDesktopCore(List<string> files, List<string> desktops,
        HashSet<string> keep, bool keepDesktopKnown)
    {
        if (!keepDesktopKnown || files == null || files.Count == 0 || desktops == null || desktops.Count == 0 || keep == null)
            return false;
        foreach (string file in files)
        {
            string full = NormalizePath(file);
            if (full == null || keep.Contains(full)) return false;
            if (full.EndsWith(".appfolder", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(Path.GetFileName(full), "desktop.ini", StringComparison.OrdinalIgnoreCase)) return false;
            bool exists;
            try { exists = File.Exists(full) || Directory.Exists(full); }
            catch { return false; }
            if (!exists) return false;             // missing, inaccessible and unknown items stay COPY
            string parent = NormalizePath(Path.GetDirectoryName(full));
            if (parent == null) return false;
            bool onDesktop = false;
            foreach (string desktop in desktops)
                if (string.Equals(parent, desktop, StringComparison.OrdinalIgnoreCase)) { onDesktop = true; break; }
            if (!onDesktop) return false;
        }
        return true;
    }

    static bool AllMovableDesktop(List<string> files)
    {
        try
        {
            HashSet<string> keep;
            bool known = TryReadKeepDesktop(out keep);
            var desktops = NormalizeDesktopPaths(new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            });
            return AllMovableDesktopCore(files, desktops, keep, known);
        }
        catch { return false; }
    }

    // Test-only in-process hook: no registry or real Desktop mutation is needed by the COM tests.
    internal static bool AllMovableDesktopForTest(List<string> files, string[] desktops,
        string[] keepDesktopPaths, bool keepDesktopKnown)
    {
        HashSet<string> keep;
        bool normalized = NormalizeKeepDesktopPaths(keepDesktopPaths, out keep);
        return AllMovableDesktopCore(files, NormalizeDesktopPaths(desktops), keep,
            keepDesktopKnown && normalized);
    }

    internal static int Effect(int grfKeyState, bool ok, bool runDropSucceeded, bool allMovableDesktop)
    {
        if (!ok) return DROPEFFECT_NONE;
        // DragEnter has not run the drop yet and advertises COPY. On Drop, ok and
        // runDropSucceeded both carry the RunDrop result; movable sources alone are insufficient.
        if (!runDropSucceeded) return DROPEFFECT_COPY;
        return allMovableDesktop ? DROPEFFECT_MOVE : DROPEFFECT_COPY;
    }

    // ---- IDropTarget ----
    public void DragEnter(object pDataObj, int grfKeyState, long pt, ref int pdwEffect)
    {
        var f = Files(pDataObj);
        // No RunDrop has succeeded during drag; never promise MOVE before the real drop outcome.
        lastEffect = Effect(grfKeyState, f != null && f.Count > 0, false, false);
        pdwEffect = lastEffect;
        Log("comdrop: dragenter on " + (basket ?? "?") + " effect=" + pdwEffect);
    }

    public void DragOver(int grfKeyState, long pt, ref int pdwEffect)
    {
        pdwEffect = lastEffect;
    }

    public void DragLeave() { }

    // ProcessStartInfo.Arguments is parsed by the child using the Win32 command-line rules.
    // In particular, a trailing backslash must be doubled before the closing quote.
    static string QuoteArgument(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"')
            {
                if (slashes > 0) sb.Append('\\', slashes * 2);
                sb.Append('\\').Append('"');
                slashes = 0;
                continue;
            }
            if (slashes > 0) { sb.Append('\\', slashes); slashes = 0; }
            sb.Append(c);
        }
        if (slashes > 0) sb.Append('\\', slashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    static bool TryBuildBatch(string basket, List<string> files, int first, int maxChars,
        out string arguments, out int next)
    {
        arguments = null;
        next = first;
        string quotedBasket = QuoteArgument(basket);
        if (quotedBasket.Length > maxChars)
        {
            Log("comdrop: basket argument too long chars=" + quotedBasket.Length + " limit=" + maxChars);
            return false;
        }
        var sb = new StringBuilder(quotedBasket);
        int i = first;
        for (; i < files.Count; i++)
        {
            if (files[i] == null) { Log("comdrop: null file path at index " + i); return false; }
            string quoted = QuoteArgument(files[i]);
            if (sb.Length + 1 + quoted.Length > maxChars)
            {
                if (i == first)
                {
                    Log("comdrop: single file argument too long index=" + i + " chars=" + quoted.Length + " limit=" + maxChars);
                    return false;
                }
                break;
            }
            sb.Append(' ').Append(quoted);
        }
        arguments = sb.ToString();
        next = i;
        return next > first;
    }

    enum ChildRunResult { Failed, Succeeded, Uncertain }

    // Standalone-test fault injection only; null/empty in production. "kill-failure" throws at
    // the Kill site and "reap-timeout" takes the WaitForExit(5000)==false branch after a real Kill.
    internal static string TimeoutKillFaultForTest = string.Empty;
    // "initial-wait" throws after Process.Start succeeded but before the first WaitForExit call.
    internal static string WaitForExitFaultForTest = string.Empty;

    // G161: child exited right at timeout can close .NET's cached process handle so Kill() throws
    // "Access is denied" even though the child is already dead. Verify actual exit via WaitHandle/PID.
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static bool ChildAlreadyExited(Process child)
    {
        try { if (child.HasExited) return true; } catch { }
        return false;
    }

    static void ForceTerminateByPid(int pid)
    {
        // PROCESS_TERMINATE (0x0001)
        IntPtr h = OpenProcess(0x0001, false, pid);
        if (h == IntPtr.Zero) return;
        try { TerminateProcess(h, 2); } catch { }
        finally { try { CloseHandle(h); } catch { } }
    }

    internal static Action<string, string, int, Process> ChildStartObserverForTest;
    static Process StartChildProcess(string exe, string arguments)
    {
        return Process.Start(new ProcessStartInfo("\"" + exe + "\"", arguments)
        { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
    }

    static ChildRunResult RunChild(string exe, string arguments, int timeoutMs, int batch, string opId)
    {
        Process child = null;
        int pid = -1;
        bool started = false;
        bool exitConfirmed = false;
        try
        {
            child = StartChildProcess(exe, arguments);   // G128/COM1: quote exe for install paths with spaces
            var observer = ChildStartObserverForTest;
            if (observer != null) observer(exe, arguments, batch, child);
            if (child == null) { Log("comdrop: start returned null batch=" + batch); return ChildRunResult.Failed; }
            started = true;
            try { pid = child.Id; } catch { }
            // G158: record live child worker PID/StartTime so recovery can distinguish a running worker
            // from an orphaned journal without using Explorer's long-lived PID as the liveness proxy.
            try
            {
                // G158: write child liveness to a sidecar file WITHOUT acquiring the journal mutex or
                // modifying the journal file (tests hold the journal lock across child lifetime).
                long childTicks = 0;
                try { childTicks = child.StartTime.ToUniversalTime().Ticks; } catch { }
                string jp = JournalPathForTest(opId);
                if (pid > 0 && childTicks > 0 && !string.IsNullOrEmpty(jp))
                {
                    string tmpChild = jp + ".child.tmp-" + Guid.NewGuid().ToString("N");
                    File.WriteAllText(tmpChild, pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\t" + childTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    string dstChild = jp + ".child";
                    if (File.Exists(dstChild)) File.Replace(tmpChild, dstChild, null); else File.Move(tmpChild, dstChild);
                }
            }
            catch { }
            Log("comdrop: started batch=" + batch + " pid=" + pid);
            var callWatch = System.Diagnostics.Stopwatch.StartNew();
            if (WaitForExitFaultForTest == "initial-wait")
                throw new InvalidOperationException("injected initial WaitForExit failure");
            if (!child.WaitForExit(timeoutMs))
            {
                Log("comdrop: timeout batch=" + batch + " pid=" + pid + " timeoutMs=" + timeoutMs);
                try
                {
                    if (TimeoutKillFaultForTest == "kill-failure")
                        throw new InvalidOperationException("injected timeout Kill failure");
                    bool exitedBeforeKill = ChildAlreadyExited(child);
                    if (!exitedBeforeKill)
                    {
                        try { child.Kill(); }
                        catch (Exception killErr)
                        {
                            // Process may have just exited (Process handle closed -> Win32 ERROR_ACCESS_DENIED),
                            // or .NET refused on a closing handle: retry via fresh kernel handle, then re-check.
                            int errCode = (killErr as System.ComponentModel.Win32Exception) != null
                                ? ((System.ComponentModel.Win32Exception)killErr).NativeErrorCode : -1;
                            Log("comdrop: child.Kill failed pid=" + pid + " hr=0x" + killErr.HResult.ToString("X") + " win32=" + errCode + " msg=" + killErr.Message);
                            if (pid > 0) ForceTerminateByPid(pid);
                        }
                    }
                    bool reaped = TimeoutKillFaultForTest == "reap-timeout"
                        ? false : (child.WaitForExit(5000) || ChildAlreadyExited(child));
                    if (reaped) exitConfirmed = true;
                    Log("comdrop: timeout kill batch=" + batch + " pid=" + pid + " reaped=" + reaped);
                    if (!reaped) return ChildRunResult.Uncertain;
                }
                catch (Exception killEx)
                {
                    bool exitedNow = ChildAlreadyExited(child);
                    if (exitedNow) exitConfirmed = true;
                    Log("comdrop: timeout kill " + (exitConfirmed ? "failed" : "uncertain") + " batch=" + batch + " pid=" + pid + " " + killEx.GetType().Name + " " + killEx.Message);
                    return exitConfirmed ? ChildRunResult.Failed : ChildRunResult.Uncertain;
                }
                return ChildRunResult.Failed; // Kill and reaping both confirmed.
            }
            exitConfirmed = true;
            int exitCode = child.ExitCode;
            // G161: if child exited right after WaitForExit deadline boundary, honor the budget strictly.
            bool exitedLate = callWatch.ElapsedMilliseconds > timeoutMs;
            Log("comdrop: exited batch=" + batch + " pid=" + pid + " code=" + exitCode + " ms=" + callWatch.ElapsedMilliseconds + " budgetMs=" + timeoutMs);
            return (exitCode == 0 && !exitedLate) ? ChildRunResult.Succeeded : ChildRunResult.Failed;
        }
        catch (Exception ex)
        {
            bool uncertain = started && !exitConfirmed;
            Log("comdrop: process " + (uncertain ? "uncertain" : "failed") + " batch=" + batch + " pid=" + pid + " " + ex.GetType().Name + " " + ex.Message);
            return uncertain ? ChildRunResult.Uncertain : ChildRunResult.Failed;
        }
        finally { if (child != null) child.Dispose(); }
    }

    // ---- G141 operation journal (append-only, crash-recoverable) ----
    // Layout (must match the main program): %LOCALAPPDATA%\Prysm Folder\journal\<opId>.journal
    //   v=1
    //   begin\t<opId>\t<pid>\t<processStartUtcTicks>\tcom\t<basketBase64>
    //   ...child move/rollback/save/batch lines...
    //   end\tcommitted | end\taborted
    // Paths never appear in clear text: every path field is Base64(UTF8(path ?? "")).
    static string JournalDirectory()
    {
        // Only the standalone tests override the root so a drop never writes the real profile.
        string overrideRoot = null;
        try { overrideRoot = Environment.GetEnvironmentVariable(JOURNAL_DIR_OVERRIDE_ENV); } catch { }
        string baseDir = overrideRoot;
        if (string.IsNullOrEmpty(baseDir))
        {
            try { baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } catch { }
        }
        if (string.IsNullOrEmpty(baseDir)) return null;
        return Path.Combine(Path.Combine(baseDir, JOURNAL_FOLDER_NAME), JOURNAL_SUBFOLDER_NAME);
    }

    internal static string JournalPathForTest(string opId)
    {
        string dir = JournalDirectory();
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(opId)) return null;
        return Path.Combine(dir, opId + ".journal");
    }

    static string Base64Path(string path)
    {
        try { return Convert.ToBase64String(Encoding.UTF8.GetBytes(path ?? "")); }
        catch { return ""; }
    }

    // Holds the per-opId named mutex. AbandonedMutexException counts as acquired; a wait that
    // fails or times out is logged and treated as not acquired, so we skip the append rather
    // than risk an interleaved line. Journal problems are never thrown back into Explorer.
    sealed class JournalLock : IDisposable
    {
        Mutex mutex;
        bool owned;
        internal JournalLock(string opId)
        {
            try
            {
                var ms = new MutexSecurity();
                ms.SetAccessRuleProtection(true, false);
                var mr = MutexRights.FullControl;
                var al = AccessControlType.Allow;
                ms.AddAccessRule(new MutexAccessRule(WindowsIdentity.GetCurrent().User, mr, al));
                ms.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), mr, al));
                ms.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), mr, al));
                bool createdTmp;
                mutex = new Mutex(false, JOURNAL_MUTEX_PREFIX + opId, out createdTmp, ms);
            }
            catch (UnauthorizedAccessException) { try { mutex = new Mutex(false); } catch (Exception ex2) { Log("comdrop: journal fallback mutex failed opId=" + opId + " " + ex2.GetType().Name); return; } }
            catch (System.IO.IOException) { try { mutex = new Mutex(false); } catch (Exception ex2) { Log("comdrop: journal fallback mutex failed " + ex2.GetType().Name); return; } }
            catch (System.Threading.WaitHandleCannotBeOpenedException) { try { mutex = new Mutex(false); } catch (Exception ex2) { Log("comdrop: journal fallback mutex failed " + ex2.GetType().Name); return; } }
            catch (Exception ex) { Log("comdrop: journal mutex create failed opId=" + opId + " " + ex.GetType().Name); return; }
            try { owned = mutex.WaitOne(JOURNAL_MUTEX_WAIT_MS); }
            catch (AbandonedMutexException) { owned = true; Log("comdrop: journal mutex abandoned opId=" + opId + " (treated as acquired)"); }
            catch (Exception ex) { Log("comdrop: journal mutex wait failed opId=" + opId + " " + ex.GetType().Name); owned = false; }
            if (!owned) Log("comdrop: journal mutex not acquired opId=" + opId);
        }
        internal bool Owned { get { return owned; } }
        public void Dispose()
        {
            try { if (owned && mutex != null) mutex.ReleaseMutex(); } catch { }
            try { if (mutex != null) mutex.Close(); } catch { }
            owned = false;
            mutex = null;
        }
    }

    // Unlocked append primitive: FileMode.Append + FileAccess.Write + FileShare.Read, UTF-8 without
    // BOM, explicit Flush. Callers own the locking decision; every failure is logged, never thrown.
    static bool AppendLinesDirect(string path, string opId, string[] lines)
    {
        try
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i] == null) continue;
                    sw.Write(lines[i]);
                    sw.Write('\n');
                }
                sw.Flush();
                fs.Flush();
            }
            return true;
        }
        catch (Exception ex)
        {
            Log("comdrop: journal append failed opId=" + opId + " " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    static bool TryAppendJournal(string opId, string[] lines)
    {
        string path = JournalPathForTest(opId);
        if (string.IsNullOrEmpty(path)) return false;
        using (var guard = new JournalLock(opId))
        {
            if (!guard.Owned) return false;
            return AppendLinesDirect(path, opId, lines);
        }
    }

    static bool JournalContainsBegin(string opId)
    {
        string path = JournalPathForTest(opId);
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) return false;
            string prefix = "begin\t" + opId + "\t";
            foreach (string line in File.ReadAllLines(path))
                if (line.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        catch (Exception ex) { Log("comdrop: journal begin probe failed opId=" + opId + " " + ex.GetType().Name); }
        return false;
    }

    static bool WriteJournalBegin(string opId, string basket)
    {
        if (string.IsNullOrEmpty(opId)) return false;
        try
        {
            if (JournalContainsBegin(opId)) return true;   // idempotent: never duplicate begin
            int pid = 0;
            long startTicks = 0;
            try
            {
                using (var self = Process.GetCurrentProcess())
                {
                    pid = self.Id;
                    startTicks = self.StartTime.ToUniversalTime().Ticks;
                }
            }
            catch (Exception ex) { Log("comdrop: journal process info unavailable opId=" + opId + " " + ex.GetType().Name); }
            string begin = "begin\t" + opId + "\t" + pid.ToString() + "\t" +
                startTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\tcom\t" + Base64Path(basket);
            bool ok = TryAppendJournal(opId, new string[] { JOURNAL_VERSION_LINE, "manifest_v1", begin });
            Log("comdrop: journal begin opId=" + opId + " written=" + ok);
            return ok;
        }
        catch (Exception ex)
        {
            Log("comdrop: journal begin failed opId=" + opId + " " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    // Committed: append end committed (best effort) and delete the journal while still holding the
    // opId mutex, so the child can never interleave a line into a file being retired. Aborted:
    // append end aborted and keep the file for startup recovery. Failures are only logged.
    static void FinishJournal(string opId, bool committed) { FinishJournal(opId, committed, false); }

    static void FinishJournal(string opId, bool committed, bool refusedBeforeRun)
    {
        if (string.IsNullOrEmpty(opId)) return;
        string path = JournalPathForTest(opId);
        if (string.IsNullOrEmpty(path)) return;
        using (var guard = new JournalLock(opId))
        {
            if (!guard.Owned)
            {
                // Every journal write requires the same named mutex. Leave a no-end journal for
                // recovery when it is unavailable; never append unlocked and never delete here.
                Log("comdrop: journal finish deferred; lock unavailable opId=" + opId +
                    " committed=" + committed + " keptWithoutEnd=true");
                return;
            }
            try
            {
                bool endWritten = AppendLinesDirect(path, opId, new string[] { "end\t" + (committed ? "committed" : "aborted") });
                if (committed && endWritten && File.Exists(path))
                {
                    try
                    {
                        File.Delete(path);
                        try { if (File.Exists(path + ".refused")) File.Delete(path + ".refused"); } catch { }
                        try { if (File.Exists(path + ".child")) File.Delete(path + ".child"); } catch { }
                        Log("comdrop: journal committed+deleted opId=" + opId);
                    }
                    catch (Exception delEx)
                    {
                        // Committed journal left on disk is safely retired by RecoverFileLocked without replay.
                        Log("comdrop: committed journal delete deferred opId=" + opId + " " + delEx.GetType().Name);
                    }
                }
                else if (committed)
                {
                    Log("comdrop: journal end commit write failed; keeping uncommitted journal opId=" + opId);
                }
                else if (!committed)
                {
                    Log(endWritten ? "comdrop: journal aborted+kept opId=" + opId
                                   : "comdrop: journal abort end-write failed opId=" + opId);
                    // G158: if the abort marker could not be persisted (or this manifest was refused before any
                    // child could run), write a sidecar .refused tombstone so recovery never replays sources that
                    // Explorer was already told (DROPEFFECT_NONE) were not accepted.
                    if (refusedBeforeRun || !endWritten)
                    {
                        try { File.WriteAllText(path + ".refused", "refused"); } catch (Exception tEx) { Log("comdrop: refused tombstone write failed opId=" + opId + " " + tEx.Message); }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("comdrop: journal finish failed opId=" + opId + " committed=" + committed + " " + ex.GetType().Name + " " + ex.Message);
            }
        }
    }

    // Internal for the standalone test script. Ordinary drops still use one child; batches are
    // needed only because the existing main CLI accepts literal paths, not a manifest file.
    internal static bool RunDrop(string exe, string basket, List<string> files, int timeoutMs)
    {
        return RunDrop(exe, basket, files, timeoutMs, null);
    }

    internal static bool RunDrop(string exe, string basket, List<string> files, int timeoutMs, string opId)
    {
        if (string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(basket) || files == null || files.Count == 0 || timeoutMs <= 0)
        {
            Log("comdrop: invalid process request exe=" + (exe ?? "null") + " basket=" + (basket ?? "null") +
                " files=" + (files == null ? -1 : files.Count) + " timeoutMs=" + timeoutMs);
            return false;
        }
        // Include the executable, quotes, separators and terminator with a conservative reserve.
        // G141: every batch now ends with " --opid <32 hex>", so that cost is removed up front.
        int maxArguments = MAX_COMMAND_LINE_CHARS - exe.Length - COMMAND_LINE_RESERVE_CHARS - OPID_COMMAND_LINE_BUDGET;
        if (maxArguments <= 0) { Log("comdrop: executable path leaves no command-line budget"); return false; }
        if (string.IsNullOrEmpty(opId)) opId = Guid.NewGuid().ToString("N");
        if (string.IsNullOrEmpty(opId) || opId.Length != OPID_CHARS)
        {
            Log("comdrop: opId generation failed length=" + (opId == null ? -1 : opId.Length));
            return false;
        }
        var timer = Stopwatch.StartNew();
        // begin first: without a durable begin marker no child may perform moves for this opId.
        if (!WriteJournalBegin(opId, basket))
        {
            Log("comdrop: journal begin unavailable; child launch blocked opId=" + opId);
            return false;
        }
        int first = 0, batch = 0;
        bool succeeded = false;
        bool uncertain = false;
        try
        {
            while (first < files.Count)
            {
                string arguments;
                int next;
                if (!TryBuildBatch(basket, files, first, maxArguments, out arguments, out next)) break;
                batch++;
                long elapsed = timer.ElapsedMilliseconds;
                int remaining = elapsed >= timeoutMs ? 0 : timeoutMs - (int)elapsed;
                if (remaining <= 0)
                {
                    Log("comdrop: total timeout before batch=" + batch + " timeoutMs=" + timeoutMs);
                    break;
                }
                string delivered = arguments + OPID_ARGUMENT_SEPARATOR + opId;
                Log("comdrop: launch batch=" + batch + " opId=" + opId + " files=" + (next - first) +
                    " argsChars=" + delivered.Length +
                    " estimatedCommandChars=" + (exe.Length + delivered.Length + 4) + " remainingMs=" + remaining);
                ChildRunResult childResult = RunChild(exe, delivered, remaining, batch, opId);
                if (childResult != ChildRunResult.Succeeded)
                {
                    uncertain = childResult == ChildRunResult.Uncertain;
                    break;
                }
                first = next;
            }
            // G161: never report success past the drop-wide deadline even if the last child
            // exited 0 after overrun (Process.WaitForExit can return slightly late on exit races).
            bool withinDeadline = timer.ElapsedMilliseconds <= timeoutMs;
            if (first >= files.Count && !withinDeadline)
                Log("comdrop: total deadline exceeded at finish elapsedMs=" + timer.ElapsedMilliseconds + " timeoutMs=" + timeoutMs);
            succeeded = batch > 0 && first >= files.Count && withinDeadline;
        }
        catch (Exception ex)
        {
            succeeded = false;
            Log("comdrop: run failed opId=" + opId + " " + ex.GetType().Name + " " + ex.Message);
        }
        if (uncertain)
            Log("comdrop: child liveness uncertain; journal retained without end opId=" + opId);
        else
        {
            // G158: all spawned children have exited/reaped at this point; clear stale sidecar before finish.
            try { string jpEnd = JournalPathForTest(opId); if (!string.IsNullOrEmpty(jpEnd) && File.Exists(jpEnd + ".child")) File.Delete(jpEnd + ".child"); } catch { }
            FinishJournal(opId, succeeded);
        }
        if (succeeded)
            Log("comdrop: all batches succeeded count=" + batch + " opId=" + opId + " elapsedMs=" + timer.ElapsedMilliseconds);
        else
            Log("comdrop: drop incomplete count=" + batch + " opId=" + opId +
                " consumed=" + first + " of=" + files.Count + " elapsedMs=" + timer.ElapsedMilliseconds +
                "; journal kept=" + !succeeded + " noEnd=" + uncertain);
        return succeeded;
    }

    sealed class AsyncDropRequest
    {
        internal readonly string Exe;
        internal readonly string Basket;
        internal readonly List<string> Files;
        internal readonly int TimeoutMs;
        internal readonly string OpId;

        internal AsyncDropRequest(string exe, string basket, List<string> files, int timeoutMs, string opId)
        {
            Exe = exe;
            Basket = basket;
            Files = files;
            TimeoutMs = timeoutMs;
            OpId = opId;
        }
    }

    static readonly object asyncDropSync = new object();
    static readonly Queue<AsyncDropRequest> asyncDropQueue = new Queue<AsyncDropRequest>();
    static Thread asyncDropWorker;
    static int asyncDropOutstanding;
    static int asyncDropCompleted;

    // Deterministic in-process probes only. Defaults impose no production behaviour change.
    internal static string AsyncRunDropFaultForTest = string.Empty;
    internal static int AsyncQueueLimitForTest { get { return ASYNC_QUEUE_LIMIT; } }
    internal static int AsyncPendingCountForTest { get { lock (asyncDropSync) return asyncDropOutstanding; } }
    internal static int AsyncWaitingCountForTest { get { lock (asyncDropSync) return asyncDropQueue.Count; } }
    internal static int AsyncWorkerCountForTest { get { lock (asyncDropSync) return asyncDropWorker == null ? 0 : 1; } }
    internal static int AsyncCompletedCountForTest { get { lock (asyncDropSync) return asyncDropCompleted; } }

    // The journal directory also holds retired operations from earlier scenarios, so a
    // "which file is the queued one" test cannot pick by directory order. Expose exactly the
    // opId that acceptance durably recorded; defaults impose no production behaviour change.
    static string lastAsyncOpIdForTest = string.Empty;
    internal static string LastAsyncOpIdForTest { get { lock (asyncDropSync) return lastAsyncOpIdForTest; } }

    // Accept only a complete, immutable request. The single worker reuses RunDrop so every
    // accepted operation keeps the same opId, batching, timeout and journal semantics as sync.
    internal static bool RunDropAsync(string exe, string basket, List<string> files, int timeoutMs)
    {
        string opId = null;
        bool journalStarted = false;
        try
        {
            if (string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(basket) ||
                files == null || files.Count == 0 || timeoutMs <= 0)
            {
                Log("comdrop: async rejected invalid request");
                return false;
            }
            if (!File.Exists(exe)) { Log("comdrop: async rejected invalid exe"); return false; }

            var snapshot = new List<string>(files);
            opId = Guid.NewGuid().ToString("N");
            if (!TryAppendJournal(opId, new[] { "manifest_v1" }))
            {
                Log("comdrop: async manifest failed; acceptance refused " + opId);
                return false;
            }
            journalStarted = true;
            lock (asyncDropSync) { lastAsyncOpIdForTest = opId; }
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (!TryAppendJournal(opId, new[] { "source\t" + Base64Path(basket) + "\t" + Base64Path(snapshot[i]) + "\t" + Base64Path(snapshot[i]) }))
                {
                    Log("comdrop: async manifest source failed; acceptance refused " + opId);
                    // A refused drop must not leave a pending manifest: startup recovery would
                    // otherwise replay files that Explorer was told (NONE) were never accepted.
                    FinishJournal(opId, false, true);
                    return false;
                }
            }
            // Durable acceptance must precede queueing and return. Waiting requests now have an
            // opId and recoverable begin record even if Explorer exits before the worker starts.
            if (AsyncRunDropFaultForTest == "begin-failure" || !WriteJournalBegin(opId, basket))
            {
                Log("comdrop: async begin failed; acceptance refused " + opId);
                FinishJournal(opId, false, true);
                return false;
            }
            var request = new AsyncDropRequest(exe, basket, snapshot, timeoutMs, opId);
            lock (asyncDropSync)
            {
                if (asyncDropOutstanding >= ASYNC_QUEUE_LIMIT)
                {
                    Log("comdrop: async rejected full limit=" + ASYNC_QUEUE_LIMIT);
                    FinishJournal(opId, false, true);
                    return false;
                }
                if (asyncDropWorker == null)
                {
                    var worker = new Thread(RunDropWorker);
                    worker.IsBackground = true;
                    worker.Name = "prysm-com-drop";
                    // Start while holding the gate: the worker cannot observe the empty queue
                    // until this request has been enqueued and the gate is released.
                    worker.Start();
                    asyncDropWorker = worker;
                }
                asyncDropQueue.Enqueue(request);
                asyncDropOutstanding++;
                Monitor.PulseAll(asyncDropSync);
            }
            // Do not hold the queue lock across a cross-process window message. Acceptance is
            // durable and the worker owns the transaction; visual feedback never owns file moves.
            DropFeedbackDeliveredForTest = NotifyFeedback("PrysmFolder.DropFeedback.Begin", opId);
            return true;
        }
        catch (Exception ex)
        {
            Log("comdrop: async enqueue failed " + ex.GetType().Name + " " + ex.Message);
            if (journalStarted) FinishJournal(opId, false, true);
            return false;
        }
    }

    static void RunDropWorker()
    {
        try
        {
            while (true)
            {
                AsyncDropRequest request;
                lock (asyncDropSync)
                {
                    if (asyncDropQueue.Count == 0)
                    {
                        // Clear the slot in the same lock that observes empty. A producer that
                        // arrives afterwards starts a replacement instead of stranding its item.
                        asyncDropWorker = null;
                        Monitor.PulseAll(asyncDropSync);
                        return;
                    }
                    request = asyncDropQueue.Dequeue();
                    Monitor.PulseAll(asyncDropSync);
                }

                try
                {
                    bool success;
                    try
                    {
                        if (AsyncRunDropFaultForTest == "throw")
                            throw new InvalidOperationException("injected async RunDrop failure");
                        success = RunDrop(request.Exe, request.Basket, request.Files, request.TimeoutMs, request.OpId);
                        Log("comdrop: async completed success=" + success);
                    }
                    finally { NotifyFeedback("PrysmFolder.DropFeedback.End", request.OpId); }
                }
                catch (Exception ex)
                {
                    // No worker exception crosses into Explorer or terminates its process.
                    Log("comdrop: async run failed " + ex.GetType().Name + " " + ex.Message);
                }
                finally
                {
                    lock (asyncDropSync)
                    {
                        if (asyncDropOutstanding > 0) asyncDropOutstanding--;
                        asyncDropCompleted++;
                        Monitor.PulseAll(asyncDropSync);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Last-resort guard for a failure outside an individual RunDrop. Never allow an
            // unhandled background-thread exception to tear down the COM host.
            Log("comdrop: async worker failed " + ex.GetType().Name + " " + ex.Message);
            lock (asyncDropSync)
            {
                if (ReferenceEquals(asyncDropWorker, Thread.CurrentThread)) asyncDropWorker = null;
                while (asyncDropQueue.Count > 0)
                {
                    asyncDropQueue.Dequeue();
                    if (asyncDropOutstanding > 0) asyncDropOutstanding--;
                }
                Monitor.PulseAll(asyncDropSync);
            }
        }
    }

    public void Drop(object pDataObj, int grfKeyState, long pt, ref int pdwEffect)
    {
        pdwEffect = DROPEFFECT_NONE;
        try
        {
            var files = Files(pDataObj);
            if (files == null || files.Count == 0 || string.IsNullOrEmpty(basket))
            {
                Log("comdrop: drop rejected files=" + (files == null ? -1 : files.Count) + " basket=" + (basket ?? "null"));
                return;
            }
            string exe = ExePath();
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) { Log("comdrop: no exe"); return; }
            Log("comdrop: drop queue basket=" + Path.GetFileName(basket) + " files=" + files.Count);
            bool accepted = RunDropAsync(exe, basket, files, DROP_TIMEOUT_MS);
            pdwEffect = accepted ? DROPEFFECT_COPY : DROPEFFECT_NONE;
            Log("comdrop: drop accepted=" + accepted + " effect=" + pdwEffect);
        }
        catch (Exception ex)
        {
            pdwEffect = DROPEFFECT_NONE;
            Log("comdrop: drop failed " + ex.GetType().Name + " " + ex.Message);
        }
    }

    // ---- IPersistFile ----
    public void GetClassID(out Guid pClassID) { pClassID = new Guid("8B6D3F2A-4C71-4E58-9A3D-1F27C5E0B4A6"); }
    public int IsDirty() { return 0; }
    public void Load(string pszFileName, uint dwMode) { basket = pszFileName; Log("comdrop: load " + pszFileName); }
    public void Save(string pszFileName, bool fRemember) { }
    public void SaveCompleted(string pszFileName) { }
    public void GetCurFileName(out string ppszFileName) { ppszFileName = basket; }
}
