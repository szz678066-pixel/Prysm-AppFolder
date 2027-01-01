using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using STG = System.Runtime.InteropServices.ComTypes;

// Isolated real IDropTarget.Drop entry: a native CF_HDROP payload, the same COM object
// Explorer calls, and a private journal root. Never invokes the installed watcher.
static class DropTimingProbe
{
    [DllImport("ole32.dll")] static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    delegate bool EnumProc(IntPtr window, IntPtr parameter);
    [StructLayout(LayoutKind.Sequential)] struct DropFiles { public uint Offset; public int X, Y, NonClient, Wide; }

    static IntPtr FirstVisibleAbsorb;
    static bool Visit(IntPtr window, IntPtr parameter)
    {
        var title = new StringBuilder(64);
        GetWindowText(window, title, title.Capacity);
        if (title.ToString() == "absorb" && IsWindowVisible(window)) { FirstVisibleAbsorb = window; return false; }
        return true;
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length != 6) { Console.Error.WriteLine("usage: dll appExe desktop storage common report"); return 2; }
        string dll = Path.GetFullPath(args[0]), exe = Path.GetFullPath(args[1]);
        string desktop = Path.GetFullPath(args[2]), storage = Path.GetFullPath(args[3]);
        string common = Path.GetFullPath(args[4]), report = Path.GetFullPath(args[5]);
        string basket = Path.Combine(desktop, "fixture.appfolder");
        string source = Path.Combine(desktop, "source.txt");
        Directory.CreateDirectory(desktop); Directory.CreateDirectory(storage); Directory.CreateDirectory(common);
        File.WriteAllText(basket, "\r\n#APPFOLDER-CONFIG\r\ntitle=Isolated\r\n", new UTF8Encoding(false));
        File.WriteAllText(source, "fixture");
        string journal = Path.Combine(Path.GetDirectoryName(report), "journal");
        Environment.SetEnvironmentVariable("PRYSM_JOURNAL_DIR", journal);
        Environment.SetEnvironmentVariable("PRYSM_FEEDBACK_WINDOW", "PrysmFolder.DropFeedback.Isolated." + Process.GetCurrentProcess().Id);
        object target = null;
        bool co = false;
        try
        {
            co = CoInitializeEx(IntPtr.Zero, 2) >= 0;
            var asm = Assembly.LoadFrom(dll);
            var type = asm.GetType("BasketDropTarget", true);
            type.GetField("ExePathOverrideForTest", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, exe);
            type.GetField("DropFeedbackWindowNameForTest", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, Environment.GetEnvironmentVariable("PRYSM_FEEDBACK_WINDOW"));
            target = Activator.CreateInstance(type);
            type.GetMethod("Load").Invoke(target, new object[] { basket, (uint)0 });
            string prefix = " --drop-fixture-roots \"" + desktop + "\" \"" + storage + "\" \"" + common + "\"";
            type.GetField("ChildStartObserverForTest", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null,
                (Action<string, string, int, Process>)delegate(string path, string arguments, int batch, Process child)
                { if (child != null) child.StartInfo.Arguments = arguments + prefix; });
            var data = new HdropDataObject(source);
            // The loaded BasketDropTarget is a managed object from another assembly, so invoke
            // its public IDropTarget.Drop method directly; the payload is the same CF_HDROP
            // IDataObject Explorer hands the shell handler.
            var dropMethod = type.GetMethod("Drop");
            object[] dropArgs = new object[] { data, 0, 0L, 0 };
            var clock = Stopwatch.StartNew();
            dropMethod.Invoke(target, dropArgs);
            int effect = (int)dropArgs[3];
            long acceptedMs = clock.ElapsedMilliseconds;
            long first = -1;
            while (clock.ElapsedMilliseconds < 6000)
            {
                EnumWindows(Visit, IntPtr.Zero);
                if (FirstVisibleAbsorb != IntPtr.Zero) { first = clock.ElapsedMilliseconds; break; }
                System.Threading.Thread.Sleep(1);
            }
            string op = (string)type.GetProperty("LastAsyncOpIdForTest", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null, null);
            string journalFile = Path.Combine(journal, "Prysm Folder", "journal", op + ".journal");
            bool committed = false;
            while (clock.ElapsedMilliseconds < 15000)
            {
                if (!string.IsNullOrEmpty(op) && !File.Exists(journalFile)) { committed = true; break; }
                System.Threading.Thread.Sleep(5);
            }
            string[] config = File.ReadAllLines(basket, Encoding.UTF8);
            int adds = 0;
            foreach (string line in config) if (line.StartsWith("item=", StringComparison.Ordinal)) adds++;
            var result = new[] {
                "effect=" + effect,
                "accepted_ms=" + acceptedMs,
                "first_visible_ms=" + first,
                "transaction_completed=" + committed,
                "item_count=" + adds,
                "opid_present=" + (!string.IsNullOrEmpty(op)),
                "source_preserved=" + File.Exists(source)
            };
            File.WriteAllLines(report, result, Encoding.UTF8);
            foreach (string line in result) Console.WriteLine(line);
            return effect != 0 && acceptedMs < 100 && first >= 0 && first < 100 && committed && adds == 1 ? 0 : 3;
        }
        catch (Exception ex)
        {
            File.WriteAllText(report, "error=" + ex.GetType().Name + ": " + ex.Message, Encoding.UTF8);
            Console.Error.WriteLine(ex);
            return 2;
        }
        finally
        {
            if (target != null) { try { if (Marshal.IsComObject(target)) Marshal.FinalReleaseComObject(target); } catch { } }
            if (co) CoUninitialize();
        }
    }
}

// The harness reuses the repository's tested native CF_HDROP implementation.
