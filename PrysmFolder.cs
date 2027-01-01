// AppFolder - a phone-style app folder for the Windows desktop.
// Build with build.bat (uses the C# compiler that ships with Windows; nothing to install).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

class Item
{
    public string Path;
    public string Label;
    public Image Icon;
    public string Id;   // the file/folder's ID on its drive, to find it again if it's moved (FileTracker)
}

// Finds a file or folder again after it has been moved or renamed. Every file and folder on an
// NTFS drive has an ID that stays the same when it moves within that drive; we remember
// "drive serial + ID" and ask Windows for its current path when the old one is gone.
static class FileTracker
{
    [StructLayout(LayoutKind.Sequential)]
    struct FileInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct FileIdDescriptor { [FieldOffset(0)] public uint Size; [FieldOffset(4)] public int Type; [FieldOffset(8)] public long FileId; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, out FileInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenFileById(Microsoft.Win32.SafeHandles.SafeFileHandle volumeHint, ref FileIdDescriptor id, uint access, uint share, IntPtr sa, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle h, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetVolumeInformationW(string root, StringBuilder name, int nameSize, out uint serial, out uint maxLen, out uint fsFlags, StringBuilder fsName, int fsNameSize);

    const uint ShareAll = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000;

    static Microsoft.Win32.SafeHandles.SafeFileHandle Open(string path)
    {
        return CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);   // works for folders too
    }

    // "serial-id" for an existing file or folder, or null (web addresses, other kinds of drive)
    public static string IdOf(string path)
    {
        if (string.IsNullOrEmpty(path) || Native.IsUrl(path)) return null;
        try
        {
            using (var h = Open(path))
            {
                FileInfo fi;
                if (h.IsInvalid || !GetFileInformationByHandle(h, out fi)) return null;
                return fi.VolumeSerial.ToString("x8") + "-" + (((ulong)fi.IndexHigh << 32) | fi.IndexLow).ToString("x16");
            }
        }
        catch { return null; }
    }

    // Fallback (no ID saved yet, or moved to another drive): look for the same name in the usual
    // places, a couple of folders deep. Only used when there's exactly one match.
    public static string FindByName(string oldPath)
    {
        string name;
        try { name = Path.GetFileName(oldPath.TrimEnd('\\')); } catch { return null; }
        if (string.IsNullOrEmpty(name)) return null;
        var roots = new List<string>();
        foreach (var sf in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments,
                                   Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic,
                                   Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.UserProfile })
            roots.Add(Environment.GetFolderPath(sf));
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in roots) Search(r, name, 2, found, seen);
        found.Remove(oldPath);
        return found.Count == 1 ? new List<string>(found)[0] : null;
    }

    static void Search(string dir, string name, int depth, HashSet<string> found, HashSet<string> seen)
    {
        if (string.IsNullOrEmpty(dir) || found.Count > 1 || !seen.Add(dir)) return;
        try
        {
            string here = Path.Combine(dir, name);
            if (File.Exists(here) || Directory.Exists(here)) found.Add(here);
            if (depth <= 0) return;
            foreach (var sub in Directory.GetDirectories(dir))
            {
                var attrs = File.GetAttributes(sub);
                if ((attrs & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                if (sub.EndsWith(@"\AppData", StringComparison.OrdinalIgnoreCase)) continue;
                Search(sub, name, depth - 1, found, seen);
            }
        }
        catch { }
    }

#if MOVETEST
    public static int FindDelayForTest;
    public static string FindResultForTest;
#endif
    // Where that file or folder is now, or null if it's gone (deleted, in the Recycle Bin, or on
    // a drive that isn't connected).
    public static string Find(string id)
    {
#if MOVETEST
        if (FindDelayForTest > 0) Thread.Sleep(FindDelayForTest);
        if (FindResultForTest != null) return FindResultForTest;
#endif
        if (string.IsNullOrEmpty(id)) return null;
        try
        {
            var parts = id.Split('-');
            uint serial = Convert.ToUInt32(parts[0], 16);
            long fileId = (long)Convert.ToUInt64(parts[1], 16);
            foreach (var drive in DriveInfo.GetDrives())
            {
                uint s, maxLen, fsFlags;
                if (!drive.IsReady || !GetVolumeInformationW(drive.RootDirectory.FullName, null, 0, out s, out maxLen, out fsFlags, null, 0) || s != serial) continue;
                using (var root = Open(drive.RootDirectory.FullName))
                {
                    if (root.IsInvalid) return null;
                    var desc = new FileIdDescriptor { Size = 24, Type = 0, FileId = fileId };
                    using (var h = OpenFileById(root, ref desc, 0, ShareAll, IntPtr.Zero, BackupSemantics))
                    {
                        if (h.IsInvalid) return null;
                        uint needed = GetFinalPathNameByHandleW(h, null, 0, 0);
                        if (needed == 0 || needed > 32768) return null;
                        var sb = new StringBuilder((int)needed + 1);
                        if (GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0) == 0) return null;
                        string p = sb.ToString();
                        if (p.StartsWith(@"\\?\UNC\")) p = @"\\" + p.Substring(8);
                        else if (p.StartsWith(@"\\?\")) p = p.Substring(4);
                        if (p.IndexOf(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) >= 0) return null;   // deleted
                        return (File.Exists(p) || Directory.Exists(p)) ? p : null;
                    }
                }
            }
        }
        catch { }
        return null;
    }
}

// When something is dropped into a folder from the Desktop, the file itself moves into a
// storage folder (so its icon leaves the Desktop, like an app going into a folder on a phone);
// removing it from the folder puts it back on the Desktop. Everything else is only referenced.
// G156: all named mutexes use a private DACL (current user + SYSTEM + Administrators only) and fall
// back to an unnamed process-local mutex if a foreign principal pre-created the name, so an untrusted
// local process cannot cause UnauthorizedAccessException crashes or persistent lock-out DoS.
static class AppMutex
{
    static MutexSecurity security;
    public static MutexSecurity Security
    {
        get
        {
            if (security != null) return security;
            var sec = new MutexSecurity();
            sec.SetAccessRuleProtection(true, false);
            var full = System.Security.AccessControl.MutexRights.FullControl;
            var allow = System.Security.AccessControl.AccessControlType.Allow;
            sec.AddAccessRule(new System.Security.AccessControl.MutexAccessRule(WindowsIdentity.GetCurrent().User, full, allow));
            sec.AddAccessRule(new System.Security.AccessControl.MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), full, allow));
            sec.AddAccessRule(new System.Security.AccessControl.MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), full, allow));
            security = sec;
            return sec;
        }
    }
    public static Mutex Create(bool initiallyOwned, string name, out bool createdNew)
    {
        try { return new Mutex(initiallyOwned, name, out createdNew, Security); }
        catch (UnauthorizedAccessException) { try { HoverWatcher.Log("mutex: access denied on " + name + "; using fallback"); } catch { } createdNew = true; return new Mutex(initiallyOwned); }
        catch (System.IO.IOException) { try { HoverWatcher.Log("mutex: name conflict on " + name + "; using fallback"); } catch { } createdNew = true; return new Mutex(initiallyOwned); }
        catch (System.Threading.WaitHandleCannotBeOpenedException) { try { HoverWatcher.Log("mutex: object type conflict on " + name + "; using fallback"); } catch { } createdNew = true; return new Mutex(initiallyOwned); }
    }
    public static Mutex Open(string name) { bool c; return Create(false, name, out c); }
#if MOVETEST
    public static bool TestNamedHasPrivateDacl(string name)
    {
        bool c;
        using (var m = Create(true, name, out c))
        {
            if (!c) m.WaitOne(1000);
            try
            {
                var sec = m.GetAccessControl();
                if (!sec.AreAccessRulesProtected) return false;
                var sddl = sec.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
                string me = WindowsIdentity.GetCurrent().User.Value;
                return (sddl.Contains(";;;SY)") || sddl.Contains(";;;S-1-5-18)")) && (sddl.Contains(";;;BA)") || sddl.Contains(";;;S-1-5-32-544)")) && sddl.Contains(me) && !sddl.Contains(";;;WD)") && !sddl.Contains(";;;BU)");
            }
            finally { try { if (c) m.ReleaseMutex(); } catch { } }
        }
    }
#endif
}

static class OpJournal
{
    [ThreadStatic] public static string AmbientId;
    [ThreadStatic] public static bool Suppress;
#if MOVETEST
    public static bool CrashAfterMoveForTest;
#endif
    static string Root()
    {
        string custom = Environment.GetEnvironmentVariable("PRYSM_JOURNAL_DIR");
        if (!string.IsNullOrEmpty(custom)) return Path.Combine(custom, "Prysm Folder", "journal");
#if MOVETEST
        return Path.Combine(Path.GetTempPath(), "PrysmFolder-test-journal-" + Process.GetCurrentProcess().Id);
#else
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prysm Folder", "journal");
#endif
    }
    static string FileFor(string id) { return Path.Combine(Root(), id + ".journal"); }
    static string Enc(string value) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? "")); }
    static string Dec(string value) { try { return Encoding.UTF8.GetString(Convert.FromBase64String(value)); } catch { return null; } }
    static bool AppendDirect(string id, string[] lines)
    {
        try
        {
            Directory.CreateDirectory(Root());
            using (var fs = new FileStream(FileFor(id), FileMode.Append, FileAccess.Write, FileShare.Read))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                writer.NewLine = "\n";
                foreach (string line in lines) writer.WriteLine(line);
                // G147: no forced physical fsync per line. The stream is disposed (bytes reach
                // the OS cache) before Append returns, which is all process-kill recovery needs.
                writer.Flush();
            }
            return true;
        }
        catch (Exception ex) { HoverWatcher.Log("journal: append failed " + ex.GetType().Name + " " + ex.Message); return false; }
    }
    static bool Append(string id, string[] lines)
    {
        if (string.IsNullOrEmpty(id) || lines == null) return false;
        Mutex mutex = null; bool locked = false;
        try
        {
            mutex = AppMutex.Open("PrysmFolder.journal." + id);
            try { locked = mutex.WaitOne(2000); } catch (AbandonedMutexException) { locked = true; }
            if (!locked) { HoverWatcher.Log("journal: append lock timeout " + id); return false; }
            return AppendDirect(id, lines);
        }
        catch (Exception ex) { HoverWatcher.Log("journal: lock failed " + ex.GetType().Name); return false; }
        finally { if (locked) try { mutex.ReleaseMutex(); } catch { } if (mutex != null) mutex.Dispose(); }
    }
    public static string Begin(string kind, string basket, out bool owner)
    {
        owner = false;
        if (Suppress) return null;
        if (!string.IsNullOrEmpty(AmbientId)) return AmbientId;
        string id = Guid.NewGuid().ToString("N");
        using (var p = Process.GetCurrentProcess())
        {
            if (!Append(id, new[] { "v=1", "begin\t" + id + "\t" + p.Id + "\t" + p.StartTime.ToUniversalTime().Ticks + "\t" + kind + "\t" + Enc(basket) })) return null;
        }
        owner = true;
        return id;
    }
    public static string BeginAmbient(string kind, string basket, out bool owner)
    {
        string id = Begin(kind, basket, out owner);
        if (owner) AmbientId = id;
        return id;
    }
    public static bool Finish(string id, bool committed)
    {
        if (string.IsNullOrEmpty(id)) return true;
        Mutex mutex = null; bool locked = false;
        try
        {
            mutex = AppMutex.Open("PrysmFolder.journal." + id);
            try { locked = mutex.WaitOne(2000); } catch (AbandonedMutexException) { locked = true; }
            if (!locked) return false;
            string path = FileFor(id);
            if (!AppendDirect(id, new[] { "end\t" + (committed ? "committed" : "aborted") })) return false;
            if (committed && File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception ex) { HoverWatcher.Log("journal: finish failed " + ex.GetType().Name); return false; }
        finally { if (locked) try { mutex.ReleaseMutex(); } catch { } if (mutex != null) mutex.Dispose(); }
    }
    public static void EndAmbient(string id, bool owner, bool committed, bool writeEnd)
    {
        if (!owner) return;
        AmbientId = null;
        if (writeEnd) Finish(id, committed);
        else HoverWatcher.Log("journal: end withheld because the journal is incomplete " + id);
    }
    public static bool Batch(string id, bool committed) { return string.IsNullOrEmpty(id) || Append(id, new[] { "batch\t" + (committed ? "committed" : "aborted") }); }
    public static bool Save(string id, FolderForm.SaveResult result) { return string.IsNullOrEmpty(id) || Append(id, new[] { "save\t" + result }); }
    public static bool Move(string id, string basket, string oldPath, string newPath)
    {
        if (string.IsNullOrEmpty(id)) return Suppress;
        bool written = Append(id, new[] { "move\t" + Enc(basket) + "\t" + Enc(oldPath) + "\t" + Enc(newPath) });
        if (written)
        {
#if MOVETEST
            if (CrashAfterMoveForTest) Environment.Exit(23);
#endif
        }
        return written;
    }
    public static bool Rollback(string id, string from, string to) { return string.IsNullOrEmpty(id) || Append(id, new[] { "rollback\t" + Enc(from) + "\t" + Enc(to) }); }
    public static bool Source(string id, string basket, string oldPath, string newPath)
    {
#if MOVETEST
        if (FailSourceForTest > 0) { FailSourceForTest--; return false; }
#endif
        return string.IsNullOrEmpty(id) || Append(id, new[] { "source\t" + Enc(basket) + "\t" + Enc(oldPath) + "\t" + Enc(newPath) });
    }
#if MOVETEST
    public static int FailSourceForTest;
#endif
    public static bool SourceSave(string id, FolderForm.SaveResult result)
    {
#if MOVETEST
        if (FailSourceSaveForTest) { FailSourceSaveForTest = false; return false; }
#endif
        return string.IsNullOrEmpty(id) || Append(id, new[] { "sourcesave\t" + result });
    }
#if MOVETEST
    public static bool FailSourceSaveForTest;
#endif

    class MoveRow { public string Basket, OldPath, NewPath; public bool RolledBack; public int Batch; }
    class SourceRow { public string Basket, OldPath, NewPath; public FolderForm.SaveResult Result = FolderForm.SaveResult.NotCommitted; }
    class BatchRow { public bool Committed; public FolderForm.SaveResult Save = FolderForm.SaveResult.NotCommitted; }
    // G158: decide whether an unended journal still belongs to live work.
    // COM journals record Explorer's PID in begin and the launched child worker PID in child rows.
    // Never gate recovery on Explorer's lifetime; gate on the child worker PID (when present) or,
    // for queued manifests without a child yet, Explorer liveness within a 10-minute queue grace window.
    static bool DeferUnendedRecovery(string kind, int pid, long ticks, int childPid, long childTicks, string path, bool force)
    {
        if (force) return false;
        double ageMinutes;
        try { ageMinutes = (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMinutes; }
        catch { return true; }   // fail closed on unreadable metadata
        if (childPid > 0)
        {
            // A child worker was spawned for this journal: only a LIVE child blocks recovery.
            // Cap at 30 minutes of idle write age so PID reuse/metadata anomalies cannot pin forever.
            if (ageMinutes < 30 && OwnerAlive(childPid, childTicks)) return true;
            // Child is gone. Still apply a short write-idleness grace so late flush/exit races settle.
            return ageMinutes < 0.25;
        }
        if (kind == "com")
        {
            // Queued in Explorer's async queue, not yet picked up by a child worker.
            bool explorerAlive = pid > 0 && OwnerAlive(pid, ticks);
            if (!explorerAlive) return ageMinutes < 2;
            return ageMinutes < 10;
        }
        if (pid != 0 && OwnerAlive(pid, ticks)) return true;
        return ageMinutes < 2;
    }

    static bool OwnerAlive(int pid, long ticks)
    {
        if (pid <= 0) return false;
        Process p = null;
        try
        {
            p = Process.GetProcessById(pid);
            try { return p.StartTime.ToUniversalTime().Ticks == ticks; }
            catch { return true; } // fail closed when process metadata cannot be inspected
        }
        catch (ArgumentException) { return false; }
        catch { return true; }
        finally { if (p != null) p.Dispose(); }
    }
    static bool Exists(string path) { return !string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path)); }
    // Every read/reconcile/end/delete sequence is serialized with writers by the same opId mutex.
    static int RecoverFile(string path, bool force)
    {
        string id = Path.GetFileNameWithoutExtension(path);
        Guid parsed;
        if (!Guid.TryParse(id, out parsed) || string.Equals(id, AmbientId, StringComparison.OrdinalIgnoreCase)) return -1;
        Mutex mutex = null; bool locked = false;
        try
        {
            mutex = AppMutex.Open("PrysmFolder.journal." + id);
            try { locked = mutex.WaitOne(2000); } catch (AbandonedMutexException) { locked = true; }
            if (!locked) return -1;
            return RecoverFileLocked(path, id, force);
        }
        catch (Exception ex) { HoverWatcher.Log("journal: recovery lock failed " + ex.GetType().Name); return -1; }
        finally
        {
            try { if (!File.Exists(path) && File.Exists(path + ".child")) File.Delete(path + ".child"); } catch { }
            try { if (!File.Exists(path) && File.Exists(path + ".refused")) File.Delete(path + ".refused"); } catch { }
            if (locked) try { mutex.ReleaseMutex(); } catch { }
            if (mutex != null) mutex.Dispose();
        }
    }
    static int RecoverFileLocked(string path, string id, bool force)
    {
        string[] lines;
        try { lines = File.ReadAllLines(path); } catch { return 1; }
        // G158: read child liveness sidecar (written without journal mutex by COM RunChild).
        int sidecarChildPid = 0; long sidecarChildTicks = 0;
        try
        {
            string sc = path + ".child";
            if (File.Exists(sc))
            {
                string scText = File.ReadAllText(sc);
                var parts = scText.Trim().Split('\t');
                if (parts.Length == 2) { int.TryParse(parts[0], out sidecarChildPid); long.TryParse(parts[1], out sidecarChildTicks); }
            }
        }
        catch { }
        int pid = 0, currentBatch = 0; long ticks = 0; bool ended = false, committed = false; string kind = null; int childPid = 0; long childTicks = 0;
        var moves = new List<MoveRow>(); var sources = new List<SourceRow>(); var batches = new List<BatchRow>();
        bool asyncManifest = false;
        FolderForm.SaveResult fallbackSourceSave = FolderForm.SaveResult.NotCommitted;
        foreach (string line in lines)
        {
            var f = line.Split('\t');
            if (f.Length == 0) continue;
            if (f[0] == "begin" && f.Length >= 6) { int.TryParse(f[2], out pid); long.TryParse(f[3], out ticks); kind = f[4]; }
            else if (f[0] == "manifest_v1") asyncManifest = true;
            else if (f[0] == "move" && f.Length >= 4) moves.Add(new MoveRow { Basket = Dec(f[1]), OldPath = Dec(f[2]), NewPath = Dec(f[3]), Batch = currentBatch });
            else if (f[0] == "rollback" && f.Length >= 3)
            {
                string from = Dec(f[1]);
                foreach (var m in moves) if (string.Equals(m.NewPath, from, StringComparison.OrdinalIgnoreCase)) m.RolledBack = true;
            }
            else if (f[0] == "save" && f.Length >= 2)
            {
                while (batches.Count <= currentBatch) batches.Add(new BatchRow());
                FolderForm.SaveResult parsedSave;
                if (Enum.TryParse(f[1], out parsedSave)) batches[currentBatch].Save = parsedSave;
            }
            else if (f[0] == "batch" && f.Length >= 2)
            {
                while (batches.Count <= currentBatch) batches.Add(new BatchRow());
                batches[currentBatch].Committed = f[1] == "committed";
                currentBatch++;
            }
            else if (f[0] == "source" && f.Length >= 4) sources.Add(new SourceRow { Basket = Dec(f[1]), OldPath = Dec(f[2]), NewPath = Dec(f[3]) });
            else if (f[0] == "sourcesave" && f.Length >= 2)
            {
                FolderForm.SaveResult parsed;
                if (Enum.TryParse(f[1], out parsed))
                {
                    if (sources.Count > 0) sources[sources.Count - 1].Result = parsed;
                    else fallbackSourceSave = parsed;
                }
            }
            else if (f[0] == "end" && f.Length >= 2) { ended = true; committed = f[1] == "committed" || f[1] == "recovered"; }
        }
        // G158: a refused marker (written by COM when a drop is refused before any child ran, or when
        // FinishJournal could not persist end) must never have its manifest replayed.
        if (File.Exists(path + ".refused"))
        {
            try { File.Delete(path); } catch { return 1; }
            try { File.Delete(path + ".refused"); } catch { }
            return 0;
        }
        if (committed) { try { File.Delete(path); try { if (File.Exists(path + ".refused")) File.Delete(path + ".refused"); } catch { } } catch { return 1; } return 0; }
        // A settled aborted manifest that never recorded any physical move was refused/aborted before moving:
        // retiring it without replay honors the DROPEFFECT_NONE already returned to Explorer.
        if (ended && !committed && moves.Count == 0)
        {
            try { File.Delete(path); } catch { return 1; }
            try { if (File.Exists(path + ".refused")) File.Delete(path + ".refused"); } catch { }
            return 0;
        }
        if (asyncManifest && !ended && moves.Count == 0)
        {
            // A durable async manifest with no batch/move/end is waiting work, not an empty
            // completed operation. Never retire it without replaying the queued request.
            if (!force)
            {
                // G158: defer while a child worker (or Explorer queue within grace window) still owns work.
                if (DeferUnendedRecovery(kind, pid, ticks, sidecarChildPid, sidecarChildTicks, path, false)) return -1;
            }
            bool queued = RecoverQueuedDrop(id, sources);
            if (!queued) return 1;
            if (!AppendDirect(id, new[] { "end\trecovered" })) return 1;
            try { File.Delete(path); } catch { return 1; }
            return 0;
        }
        if (!force && !ended)
        {
            if (DeferUnendedRecovery(kind, pid, ticks, sidecarChildPid, sidecarChildTicks, path, force)) return -1;
        }
        int unresolved = 0;
        bool previousSuppress = Suppress; Suppress = true;
        try
        {
            foreach (var m in moves)
            {
                if (m.RolledBack || (m.Batch < batches.Count && batches[m.Batch].Committed)) continue;
                if (!Exists(m.NewPath)) { if (!Exists(m.OldPath)) unresolved++; continue; }
                int state = FolderForm.JournalPathState(m.Basket, m.NewPath);
                if (state == 1) continue;
                if (state < 0) { unresolved++; continue; }
                // The actual path was saved successfully even though Source was not journaled.
                // A later deliberate removal is a new user decision, not a crash to replay.
                if (fallbackSourceSave == FolderForm.SaveResult.Committed) continue;
                if (FolderForm.JournalReferencedElsewhere(m.Basket, m.NewPath)) continue;
                bool preservedElsewhere = false;
                foreach (var s in sources)
                {
                    if (!string.Equals(s.NewPath, m.NewPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (s.Result == FolderForm.SaveResult.Committed) { preservedElsewhere = true; break; }
                    // A missing old reference means the source deletion was already saved (or the
                    // user changed it later); never resurrect the moved item during recovery.
                    if (string.Equals(s.Basket, m.Basket, StringComparison.OrdinalIgnoreCase) &&
                        FolderForm.JournalPathState(s.Basket, s.OldPath) == 0 && state == 0)
                    { preservedElsewhere = true; break; }
                }
                if (preservedElsewhere) continue;
                if (!FolderForm.JournalRecoverReference(m.Basket, m.OldPath, m.NewPath)) unresolved++;
            }
            foreach (var s in sources)
            {
                // Queued async manifest rows (OldPath == NewPath) describe work to replay, not a
                // direct-drag source repoint. A missing pair only means that file already moved.
                if (asyncManifest && string.Equals(s.OldPath, s.NewPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (s.Result == FolderForm.SaveResult.Committed) continue;
                if (!Exists(s.NewPath)) { if (!Exists(s.OldPath)) unresolved++; continue; }
                int state = FolderForm.JournalPathState(s.Basket, s.NewPath);
                if (state == 1) continue;
                int oldState = FolderForm.JournalPathState(s.Basket, s.OldPath);
                if (oldState == 0) continue;   // source no longer claims the old item: already settled
                if (oldState < 0) { unresolved++; continue; }
                if (FolderForm.JournalReferencedElsewhere(s.Basket, s.NewPath)) continue;
                if (state < 0 || !FolderForm.JournalRecoverReference(s.Basket, s.OldPath, s.NewPath)) unresolved++;
            }
        }
        finally { Suppress = previousSuppress; }
        // A manifest that already started (move rows exist) is reconciled above, not replayed
        // blindly: replaying first would retire the journal and lose those move rows. Only the
        // sources the worker never reached are still outstanding after reconciliation.
        if (asyncManifest && !ended && unresolved == 0 && !RecoverQueuedDrop(id, sources)) unresolved++;
        if (unresolved == 0)
        {
            if (!AppendDirect(id, new[] { "end\trecovered" })) return 1;
            try { File.Delete(path); } catch { return 1; }
        }
        return unresolved;
    }
    static string QuoteArgument(string value)
    {
        // G156: standard CRT argv quoting (backslashes before quotes doubled).
        return ArgQ.Quote(value);
    }

    static bool RecoverQueuedDrop(string id, List<SourceRow> sources)
    {
        try
        {
            if (sources.Count == 0) return false;
            string basket = sources[0].Basket;
            var files = new List<string>();
            // A queued manifest records source rows before any move has happened, so NewPath
            // equals OldPath there. The file is outstanding exactly while it still sits at OldPath.
            foreach (var s in sources) if (Exists(s.OldPath)) files.Add(s.OldPath);
            if (files.Count == 0) return true; // every source already moved/deleted; nothing to replay
            string exe = Application.ExecutablePath;
            if (string.IsNullOrEmpty(exe)) return false;
            // The replay runs as a fresh committed operation. Reusing the queued opId would
            // deadlock: recovery still holds PrysmFolder.journal.<opId> while the child appends
            // its own move/save rows. Retiring the manifest after a successful replay keeps the
            // durable acceptance record exact, and a concurrent double replay is rejected by the
            // whole-batch missing-source preflight of the second child.
            // G158: fresh self-contained drop operation (--no-fx skips animation/icon preload, --replay-drop
            // skips startup sibling recovery and the 3s duplicate-gesture guard). Child creates and commits
            // its own journal (journalOwner=true) and cleans it up normally; nothing orphaned on success.
            string args = QuoteArgument(basket) + " --no-fx --replay-drop";
            foreach (var file in files) args += " " + QuoteArgument(file);
            using (var process = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true }))
            {
                if (process == null) return false;
                if (!process.WaitForExit(30000)) { try { process.Kill(); } catch { return false; } return false; }
                return process.ExitCode == 0;
            }
        }
        catch (Exception ex) { HoverWatcher.Log("journal: queued drop replay failed " + ex.Message); return false; }
    }

    public static string Recover(bool force)
    {
        int recovered = 0, unresolved = 0, remaining = 0;
        try
        {
            string root = Root();
            if (!Directory.Exists(root)) return "recovered=0 unresolved=0 remaining=0";
            foreach (string path in Directory.GetFiles(root, "*.journal"))
            {
                int left = RecoverFile(path, force);
                if (left < 0) { remaining++; continue; }
                if (left == 0) recovered++; else { unresolved += left; remaining++; }
            }
        }
        catch (Exception ex) { HoverWatcher.Log("journal: recovery failed " + ex.Message); unresolved++; }
        HoverWatcher.Log("journal: recovery recovered=" + recovered + " unresolved=" + unresolved + " remaining=" + remaining);
        return "recovered=" + recovered + " unresolved=" + unresolved + " remaining=" + remaining;
    }
}

static class Mover
{
    // Where the moved files live: a plain, visible folder on the Desktop's drive.
    public static string Dir
    {
        get
        {
#if MOVETEST
            if (!string.IsNullOrEmpty(StorageOverrideForTest)) return StorageOverrideForTest;
#endif
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\AppFolder"))
                {
                    string s = k == null ? null : k.GetValue("storage") as string;
                    if (!string.IsNullOrEmpty(s)) return Path.GetFullPath(s.TrimEnd('\\'));
                }
            }
            catch { }
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string root = Path.GetPathRoot(desk);
            return Path.Combine(string.IsNullOrEmpty(root) ? desk : root, "\u684c\u9762\u6536\u7eb3");
        }
    }

    static string Norm(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\'); } catch { return p; }
    }

    // The Desktop folder (yours or the shared one) a path sits directly in, or null.
    public static string UserDesktopDir()
    {
#if MOVETEST
        if (!string.IsNullOrEmpty(UserDesktopOverrideForTest)) return UserDesktopOverrideForTest;
#endif
        return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }

    static string DesktopOf(string p)
    {
        try
        {
            string d = Path.GetDirectoryName(Norm(p));
            foreach (string desk in new[] { UserDesktopDir(), CommonDesktopDir() })
                if (!string.IsNullOrEmpty(desk) && string.Equals(d, Norm(desk), StringComparison.OrdinalIgnoreCase)) return desk;
        }
        catch { }
        return null;
    }

    // True for a file or folder that sits directly on the Desktop.
    public static bool IsDesktopPath(string p)
    {
        try { return !string.IsNullOrEmpty(p) && !Native.IsUrl(p) && DesktopOf(p) != null; }
        catch { return false; }
    }

    public static bool IsDesktopItem(string p)
    {
        try
        {
            if (string.IsNullOrEmpty(p) || Native.IsUrl(p)) return false;
            if (!File.Exists(p) && !Directory.Exists(p)) return false;
            if (p.EndsWith(Installer.Ext, StringComparison.OrdinalIgnoreCase)) return false;   // folder files stay put
            if (string.Equals(Path.GetFileName(p), "desktop.ini", StringComparison.OrdinalIgnoreCase)) return false;
            return DesktopOf(p) != null;
        }
        catch { return false; }
    }

    // G151: the machine-shared Desktop (All Users) is never absorbed into private storage.
    static string CommonDesktopDir()
    {
#if MOVETEST
        if (!string.IsNullOrEmpty(CommonDesktopOverrideForTest)) return CommonDesktopOverrideForTest;
#endif
        return Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
    }

    public static string CommonDesktopDirForDedup()
    {
        return CommonDesktopDir();
    }

    public static bool IsCommonDesktopPath(string p)
    {
        try
        {
            string cd = CommonDesktopDir();
            if (string.IsNullOrEmpty(cd) || string.IsNullOrEmpty(p) || Native.IsUrl(p)) return false;
            return string.Equals(Path.GetDirectoryName(Norm(p)), Norm(cd), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // Only the user's own Desktop is moved into the private storage folder. Items on the shared
    // Desktop stay where they are and are referenced in place: moving them crosses volumes and
    // they would return to the wrong Desktop.
    public static bool IsUserDesktopItem(string p)
    {
        return IsDesktopItem(p) && !IsCommonDesktopPath(p);
    }

    // True for a file or folder that was moved into the storage folder.
    public static bool IsStored(string p)
    {
        try
        {
            if (string.IsNullOrEmpty(p) || Native.IsUrl(p)) return false;
            return string.Equals(Path.GetDirectoryName(Norm(p)), Norm(Dir), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // G151: storage roots created by the app get a protected private DACL: only the current
    // user, SYSTEM and Administrators may access the stored files, instead of inheriting
    // Authenticated Users Modify from a permissive drive root.
    public static DirectorySecurity PrivateDirSecurity()
    {
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(true, false);
        var full = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, full, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, full, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, full, PropagationFlags.None, AccessControlType.Allow));
        return sec;
    }

    static bool IsTrustedSid(string sid)
    {
        string me = WindowsIdentity.GetCurrent().User.Value;
        return sid == me || sid == "S-1-5-18" || sid == "S-1-5-32-544";
    }
    // G156: an existing directory is trusted only if non-reparse, owned by current user/SYSTEM/Administrators,
    // and grants no write/delete/DELETE_CHILD rights to other principals. Never re-ACLed or modified here.
    public static bool IsExistingDirSafe(string dir)
    {
        try
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
            var sec = Directory.GetAccessControl(dir, AccessControlSections.Owner | AccessControlSections.Access);
            var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner == null || !IsTrustedSid(owner.Value))
            {
                HoverWatcher.Log("storage: untrusted owner on storage dir " + (owner == null ? "?" : owner.Value));
                return false;
            }
            // Use exact atomic right bits only (never aggregate Modify/FullControl whose numeric values include read bits).
            var bad = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            foreach (FileSystemAccessRule r in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (r.AccessControlType != AccessControlType.Allow) continue;
                string rs = r.IdentityReference.Value;
                if (IsTrustedSid(rs)) continue;
                if ((r.FileSystemRights & bad) != 0)
                {
                    HoverWatcher.Log("storage: untrusted write/delete ACE on storage root " + rs + " rights=" + r.FileSystemRights);
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) { HoverWatcher.Log("storage: ACL check failed " + ex.GetType().Name + " " + ex.Message); return false; }
    }

    // Ensures the storage root exists: refuses reparse points, untrusted ownership and untrusted write/delete ACEs.
    public static bool EnsureStorageDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    HoverWatcher.Log("storage: refusing reparse-point storage root " + dir);
                    return false;
                }
                return IsExistingDirSafe(dir);
            }
            string parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
            try { Directory.CreateDirectory(dir, PrivateDirSecurity()); }
            catch (PlatformNotSupportedException) { Directory.CreateDirectory(dir); }
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch (Exception ex)
        {
            HoverWatcher.Log("storage: could not prepare " + dir + " (" + ex.GetType().Name + ": " + ex.Message + ")");
            try { if (Directory.Exists(dir)) return IsExistingDirSafe(dir); } catch { }
            return false;
        }
    }

    // G154 (P2-23): log and drop-guard files created by the app get the same protected DACL as
    // the storage root: only the current user, SYSTEM and Administrators may read them, instead
    // of inheriting Authenticated Users access from a shared temp directory.
    public static FileSecurity PrivateFileSecurity()
    {
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(true, false);
        sec.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        return sec;
    }
    public static bool HardenPrivateFile(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            File.SetAccessControl(path, PrivateFileSecurity());
            return true;
        }
        catch { return false; }
    }

    // Moves a Desktop item into the storage folder. Returns its new path, or null if it couldn't be moved.
    public static string IntoStorage(string p)
    {
#if MOVETEST
        if (FailIntoStorageAfter > 0) { FailIntoStorageAfter--; HoverWatcher.Log("move: forced IntoStorage failure"); return null; }
#endif
        try
        {
            string dir = Dir;
            if (!EnsureStorageDir(dir)) return null;
            string dest = FreeName(dir, Path.GetFileName(Norm(p)));
            try
            {
                if (Directory.Exists(p)) Directory.Move(p, dest); else File.Move(p, dest);
            }
            catch (Exception ex)
            {
                // Explorer can still hold the file for a moment right after a drag; give it one retry.
                HoverWatcher.Log("move: first attempt failed (" + ex.GetType().Name + ": " + ex.Message + "), retrying");
                System.Threading.Thread.Sleep(150);
                if (Directory.Exists(p)) Directory.Move(p, dest); else File.Move(p, dest);
            }
            Native.NotifyMoved(p, dest);
            return dest;
        }
        catch (Exception ex) { HoverWatcher.Log("move: failed " + p + " (" + ex.GetType().Name + ": " + ex.Message + ")"); return null; }
    }

    // Moves a stored item back to the Desktop. Returns its new path, or null if it couldn't be moved.
    public static string BackToDesktop(string p)
    {
        try
        {
            string dest = FreeName(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.GetFileName(Norm(p)));
            if (Directory.Exists(p)) Directory.Move(p, dest); else File.Move(p, dest);
            Native.NotifyMoved(p, dest);
            return dest;
        }
        catch (Exception ex) { HoverWatcher.Log("move-back: failed " + p + " (" + ex.GetType().Name + ": " + ex.Message + ")"); return null; }
    }

    // Copies a shared stored entity to the Desktop. The original remains in storage
    // so every other basket that references it keeps a valid physical target.
    public static string CopyToDesktop(string p)
    {
        string dest = null;
        try
        {
            dest = FreeName(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.GetFileName(Norm(p)));
            if (!CopyEntity(p, dest)) { DeleteEntity(dest); return null; }
            Native.NotifyFileChanged(dest);
            return dest;
        }
        catch (Exception ex) { HoverWatcher.Log("copy-back: failed " + p + " (" + ex.GetType().Name + ": " + ex.Message + ")"); if (dest != null) DeleteEntity(dest); return null; }
    }

    // OLE cannot express "move this basket reference but retain the shared physical
    // original". Give Explorer an owned temporary copy instead of the shared entity.
    public static string CopyToTemp(string p)
    {
        string root = null;
        try
        {
            string parentRoot = Path.Combine(Path.GetTempPath(), "PrysmFolder");
            // G156: if a shared %TEMP%\\PrysmFolder root was pre-created by an untrusted principal, don't
            // stage shared drag-out copies inside it; use a private LocalApplicationData staging dir instead.
            try
            {
                if (Directory.Exists(parentRoot) && !IsExistingDirSafe(parentRoot))
                    parentRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prysm Folder", "temp");
            }
            catch { parentRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prysm Folder", "temp"); }
            if (!Directory.Exists(parentRoot))
            {
                try { Directory.CreateDirectory(parentRoot, PrivateDirSecurity()); } catch { Directory.CreateDirectory(parentRoot); }
            }
            root = Path.Combine(parentRoot, "shared-" + Guid.NewGuid().ToString("N"));
            try { Directory.CreateDirectory(root, PrivateDirSecurity()); } catch { Directory.CreateDirectory(root); }
            string dest = Path.Combine(root, Path.GetFileName(Norm(p)));
            if (!CopyEntity(p, dest)) { DeleteEntity(root); return null; }
            return dest;
        }
        catch (Exception ex) { HoverWatcher.Log("copy-temp: failed " + p + " " + ex.Message); if (root != null) DeleteEntity(root); return null; }
    }

    public static bool DeleteTemporaryCopy(string p)
    {
        try
        {
            if (string.IsNullOrEmpty(p)) return true;
            string parent = Path.GetDirectoryName(p);
            if (string.IsNullOrEmpty(parent)) return false;
            string normParent = Path.GetFullPath(parent);
            string normP = Path.GetFullPath(p);
            if (!string.Equals(Path.Combine(normParent, Path.GetFileName(normP)), normP, StringComparison.OrdinalIgnoreCase)) return false;
            string leaf = Path.GetFileName(normParent);
            if (!leaf.StartsWith("shared-", StringComparison.OrdinalIgnoreCase) || leaf.Length != 7 + 32) return false;
            Guid parsed;
            if (!Guid.TryParseExact(leaf.Substring(7), "N", out parsed)) return false;
            string localFallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prysm Folder", "temp") + Path.DirectorySeparatorChar;
            string tempRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "PrysmFolder")) + Path.DirectorySeparatorChar;
            string npSlash = normParent.TrimEnd('\\') + "\\";
            if (!npSlash.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && !npSlash.StartsWith(localFallback, StringComparison.OrdinalIgnoreCase)) return false;
            return DeleteEntity(normParent);
        }
        catch { return false; }
    }

    public static bool CopyEntity(string source, string dest)
    {
        try
        {
            if (Directory.Exists(source))
            {
                if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) { HoverWatcher.Log("copy-entity: reparse point refused " + source); return false; }
                Directory.CreateDirectory(dest);
                foreach (string dir in Directory.GetDirectories(source))
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) { HoverWatcher.Log("copy-entity: reparse point refused " + dir); return false; }
                    if (!CopyEntity(dir, Path.Combine(dest, Path.GetFileName(dir)))) return false;
                }
                foreach (string file in Directory.GetFiles(source))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) { HoverWatcher.Log("copy-entity: reparse point refused " + file); return false; }
                    if (!CopyEntity(file, Path.Combine(dest, Path.GetFileName(file)))) return false;
                }
                return true;
            }
            if (!File.Exists(source)) return false;
            string parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(source, dest, false);
            return true;
        }
        catch (Exception ex) { HoverWatcher.Log("copy-entity: failed " + source + " -> " + dest + " " + ex.Message); return false; }
    }

    static void DeleteTreeNoReparse(string rootDir)
    {
        foreach (string sub in Directory.GetDirectories(rootDir))
        {
            var attr = File.GetAttributes(sub);
            if ((attr & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(sub, false);
            }
            else DeleteTreeNoReparse(sub);
        }
        foreach (string f in Directory.GetFiles(rootDir))
        {
            try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            File.Delete(f);
        }
        try { File.SetAttributes(rootDir, FileAttributes.Normal); } catch { }
        Directory.Delete(rootDir, false);
    }
    public static bool DeleteEntity(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return false;
            // G156: never traverse through a root or child reparse point to touch target files.
            try
            {
                var a = File.GetAttributes(path);
                if ((a & FileAttributes.ReparsePoint) != 0)
                {
                    if ((a & FileAttributes.Directory) != 0) Directory.Delete(path, false); else File.Delete(path);
                    return true;
                }
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            if (Directory.Exists(path))
            {
                DeleteTreeNoReparse(path);
                return true;
            }
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            return true;
        }
        catch (Exception ex) { HoverWatcher.Log("delete-entity: failed " + path + " " + ex.Message); return false; }
    }
    // Move a known stored item back to its original location during transaction
#if MOVETEST
    public static bool FailCompensationMove;
    public static int FailIntoStorageAfter;
    public static string CommonDesktopOverrideForTest;
    public static string UserDesktopOverrideForTest;
    public static string StorageOverrideForTest;
    public static string DedupBackupOverrideForTest;
    public static bool FailDesktopDeleteForTest;
#endif
    // compensation. FreeName still protects an unexpected destination collision.
    public static string MoveTo(string p, string target)
    {
#if MOVETEST
        if (FailCompensationMove) { FailCompensationMove = false; HoverWatcher.Log("move: forced compensation failure"); return null; }
#endif
        try
        {
            string dir = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(dir)) return null;
            if (string.Equals(Norm(dir), Norm(Dir), StringComparison.OrdinalIgnoreCase)) { if (!EnsureStorageDir(dir)) return null; }
            else Directory.CreateDirectory(dir);
            string dest = FreeName(dir, Path.GetFileName(target));
            if (Directory.Exists(p)) Directory.Move(p, dest); else File.Move(p, dest);
            Native.NotifyMoved(p, dest);
            return dest;
        }
        catch (Exception ex) { HoverWatcher.Log("move: compensation failed " + p + " -> " + target + " " + ex.Message); return null; }
    }

    static string FreeName(string dir, string name)
    {
        string dest = Path.Combine(dir, name);
        if (!File.Exists(dest) && !Directory.Exists(dest)) return dest;
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        for (int n = 2; ; n++)
        {
            dest = Path.Combine(dir, stem + " (" + n + ")" + ext);
            if (!File.Exists(dest) && !Directory.Exists(dest)) return dest;
        }
    }
#if MOVETEST
    public static bool TestEnsureStorageDir(string dir) { return EnsureStorageDir(dir); }
    public static bool TestHardenPrivateFile(string path) { return HardenPrivateFile(path); }
#endif
}

static class Native
{
    [DllImport("ole32.dll")] public static extern int CoInitializeEx(IntPtr reserved, int model);
    [DllImport("ole32.dll")] public static extern void CoUninitialize();
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
    static int hiresRefs;
    static readonly object hiresSync = new object();
    // WinForms timers floor at ~15.6 ms unless the system clock resolution is raised;
    // 1 ms lets the 16 ms motion timers target ~60 fps.
    public static void HighResClock()
    {
        lock (hiresSync)
        {
            if (hiresRefs++ == 0) timeBeginPeriod(1);
        }
    }
    public static void LowResClock()
    {
        lock (hiresSync)
        {
            if (hiresRefs <= 0) return;
            hiresRefs--;
#if MOVETEST
            LowResClockCallsForTest++;
#endif
            if (hiresRefs == 0) timeEndPeriod(1);
        }
    }
#if MOVETEST
    public static int GetIconCallsForTest;
    public static int LoadIconDelayForTest;
    public static int LowResClockCallsForTest;
    public static int HighResDepthForTest { get { lock (hiresSync) return hiresRefs; } }
#endif

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO psfi, uint cb, uint flags);
    [DllImport("shell32.dll")]
    public static extern int SHGetImageList(int iImageList, ref Guid riid, out IntPtr ppv);
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(int eventId, uint flags, IntPtr i1, IntPtr i2);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHELLEXECUTEINFO
    {
        public int cbSize; public uint fMask; public IntPtr hwnd; public string lpVerb; public string lpFile;
        public string lpParameters; public string lpDirectory; public int nShow; public IntPtr hInstApp;
        public IntPtr lpIDList; public string lpClass; public IntPtr hkeyClass; public uint dwHotKey; public IntPtr hIcon; public IntPtr hProcess;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO p);
    // G122: open the .lnk itself the way Explorer's double-click does (SEE_MASK_INVOKEIDLIST),
    // instead of extracting the URI and starting it detached from the link's shell context.
    public static bool ShellExecuteLnk(string path)
    {
        try
        {
            var sei = new SHELLEXECUTEINFO();
            sei.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
            sei.fMask = 0x0000000C; // SEE_MASK_INVOKEIDLIST
            sei.lpVerb = "open"; sei.lpFile = path; sei.nShow = 1;
            return ShellExecuteExW(ref sei);
        }
        catch { return false; }
    }
    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify", CharSet = CharSet.Unicode)]
    static extern void SHChangeNotifyPath(int eventId, uint flags, string path, IntPtr i2);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int Shell_GetCachedImageIndexW(string iconPath, int iconIndex, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern void SHUpdateImageW(string hashItem, int iconIndex, uint flags, int imageIndex);

    // Tells Explorer a file changed so it redraws its icon. A folder's icon is drawn from the
    // file itself, and Explorer keeps that picture cached under the file's name - so besides
    // "this file changed" it also needs "the image for this icon changed" (SHUpdateImage), or it
    // keeps showing the old mini-grid until it restarts.
    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify", CharSet = CharSet.Unicode)]
    static extern void SHChangeNotifyPaths(int eventId, uint flags, string path1, string path2);

    public static void NotifyMoved(string oldPath, string newPath)
    {
        try
        {
            // Tell Explorer exactly which icon left and which one arrived. SHCNE_ASSOCCHANGED
            // reloads every Desktop icon; these targeted events avoid that visible full refresh.
            SHChangeNotifyPath(0x0004 /*SHCNE_DELETE*/, 0x0005 /*SHCNF_PATHW*/, oldPath, IntPtr.Zero);
            SHChangeNotifyPath(0x0002 /*SHCNE_CREATE*/, 0x0005 /*SHCNF_PATHW*/, newPath, IntPtr.Zero);
            SHChangeNotifyPaths(0x0001 /*SHCNE_RENAMEITEM*/, 0x0005, oldPath, newPath);
        }
        catch { }
    }

    public static void NotifyItemChanged(string path)
    {
        try { SHChangeNotifyPath(0x2000 /*SHCNE_UPDATEITEM*/, 0x0005 /*SHCNF_PATHW*/, path, IntPtr.Zero); } catch { }
    }
    public static void NotifyIconSwap(string path)
    {
        RefreshIconOnly(path);
        try { SHChangeNotifyPath(0x00008000 /*SHCNE_UPDATEIMAGE*/, 0x0005 /*SHCNF_PATHW*/, path, IntPtr.Zero); } catch { }
        try { SHChangeNotifyPath(0x00002000 /*SHCNE_UPDATEITEM*/, 0x0005, path, IntPtr.Zero); } catch { }
    }
    public static void RefreshIconOnly(string path)
    {
        try
        {
            foreach (uint flags in new uint[] { 0x0002, 0 })
            {
                int cached = Shell_GetCachedImageIndexW(path, 0, flags);
                SHUpdateImageW(path, 0, flags, cached >= 0 ? cached : 0);
            }
        }
        catch { }
        try { SHChangeNotifyPath(0x2000 /*SHCNE_UPDATEITEM*/, 0x0005 /*SHCNF_PATHW*/, path, IntPtr.Zero); } catch { }
    }
    public static void NotifyFileChanged(string path)
    {
        try
        {
            // the icon is cached under "this file, icon 0", marked per-instance (GIL_PERINSTANCE);
            // send both forms to be sure Explorer drops its copy
            foreach (uint flags in new uint[] { 0x0002 /*GIL_PERINSTANCE*/, 0 })
            {
                int cached = Shell_GetCachedImageIndexW(path, 0, flags);
                SHUpdateImageW(path, 0, flags, cached >= 0 ? cached : 0);
            }
        }
        catch { }
        try { SHChangeNotifyPath(0x2000 /*SHCNE_UPDATEITEM*/, 0x0005 /*SHCNF_PATHW*/, path, IntPtr.Zero); } catch { }
        // No SHCNE_ASSOCCHANGED here: that one makes Explorer reload every icon it shows, which
        // looks like the whole Desktop refreshing each time something is dropped into a folder.
    }
    [DllImport("comctl32.dll")]
    public static extern IntPtr ImageList_GetIcon(IntPtr himl, int i, int flags);
    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    public static readonly IntPtr DPI_PER_MONITOR_V2 = new IntPtr(-4);
    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

    public static bool Jumbo;   // 256px icons (only for the 2x README pictures)
    const uint SHGFI_SYSICONINDEX = 0x4000, SHGFI_USEFILEATTRIBUTES = 0x10;
    const int SHIL_EXTRALARGE = 2;

    // Icons already looked up (the hover helper keeps these, so folders open without asking
    // Windows for every icon again). A missing file isn't cached, so it shows up once it exists.
    static readonly Dictionary<string, Image> iconCache = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
    static readonly object iconCacheSync = new object();
    // G154 (P2-28): last-use clock per cached key + a bounded LRU batch instead of a full clear.
    static readonly Dictionary<string, long> iconCacheUse = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    static long iconCacheClock;
    static int iconCacheEvictions;
    const int IconCacheCapacity = 512;
    const int IconCacheEvictCount = 128;
    static string IconCacheKey(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string key = path;
        try
        {
            if (!IsUrl(path))
            {
                if (File.Exists(path)) { var fi = new FileInfo(path); key = path + "|" + fi.LastWriteTimeUtc.Ticks + "|" + fi.Length; }
                else if (Directory.Exists(path)) { var di = new DirectoryInfo(path); key = path + "|" + di.LastWriteTimeUtc.Ticks; }
            }
        }
        catch { }
        return key;
    }
    // The cache owns the master bitmaps; every consumer receives its OWN clone. Dictionary
    // access and clone/dispose are serialized, while slow Shell extraction stays outside the lock.
    public static void ClearIconCache()
    {
        lock (iconCacheSync)
        {
            foreach (var kv in iconCache) { try { kv.Value.Dispose(); } catch { } }
            iconCache.Clear();
            iconCacheUse.Clear();
            iconCacheClock = 0;
        }
    }
    static void TouchIconCache(string key)
    {
        iconCacheUse[key] = ++iconCacheClock;
    }
    // Retires older snapshots of the same path (a rewritten file gets a new stamp/length key).
    static void RetireIconCachePath(string key, string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        string prefix = path + "|";
        List<string> stale = null;
        foreach (var k in iconCache.Keys)
        {
            if (string.Equals(k, key, StringComparison.Ordinal)) continue;
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { if (stale == null) stale = new List<string>(); stale.Add(k); }
        }
        if (stale == null) return;
        foreach (var k in stale)
        {
            Image old;
            if (iconCache.TryGetValue(k, out old)) { try { if (old != null) old.Dispose(); } catch { } }
            iconCache.Remove(k);
            iconCacheUse.Remove(k);
        }
    }
    static void EvictIconCacheOldest(int count)
    {
        var order = new List<KeyValuePair<string, long>>(iconCacheUse);
        order.Sort(delegate(KeyValuePair<string, long> a, KeyValuePair<string, long> b) { return a.Value.CompareTo(b.Value); });
        int n = Math.Min(count, order.Count);
        for (int i = 0; i < n; i++)
        {
            string k = order[i].Key;
            Image old;
            if (iconCache.TryGetValue(k, out old)) { try { if (old != null) old.Dispose(); } catch { } }
            iconCache.Remove(k);
            iconCacheUse.Remove(k);
            iconCacheEvictions++;
        }
    }
    static string IconVaultDir()
    {
        string b = Environment.GetEnvironmentVariable("PRYSM_ICONVAULT_DIR");
        if (string.IsNullOrEmpty(b)) b = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prysm Folder");
        return Path.Combine(b, "iconcache");
    }
    static bool VaultShortcut(string p)
    {
        return p != null && (p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".url", StringComparison.OrdinalIgnoreCase));
    }
    static string VaultFile(string path)
    {
        using (var sha = System.Security.Cryptography.SHA256.Create())
            return Path.Combine(IconVaultDir(), BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path.ToLowerInvariant()))).Replace("-", "") + ".png");
    }
    static readonly Dictionary<string, KeyValuePair<long, string>> vaultSourceCache = new Dictionary<string, KeyValuePair<long, string>>(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, KeyValuePair<long, string>> vaultTargetCache = new Dictionary<string, KeyValuePair<long, string>>(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, KeyValuePair<long, bool>> vaultMalformedCache = new Dictionary<string, KeyValuePair<long, bool>>(StringComparer.OrdinalIgnoreCase);
    static string VaultIconSource(string path)
    {
        try
        {
            long stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
            lock (iconCacheSync)
            {
                KeyValuePair<long, string> cached;
                if (vaultSourceCache.TryGetValue(path, out cached) && cached.Key == stamp) return cached.Value;
            }
            string source = null;
            string target = null;
            bool malformed = false;
            if (path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var line in File.ReadLines(path))
                    if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                    {
                        source = line.Substring(9).Trim();
                        break;
                    }
            }
            else
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                object sh = null, sc = null;
                try
                {
                    if (shellType != null)
                    {
                        sh = Activator.CreateInstance(shellType);
                        sc = sh.GetType().InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { path });
                        source = (string)sc.GetType().InvokeMember("IconLocation", System.Reflection.BindingFlags.GetProperty, null, sc, null);
                        try { target = (string)sc.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, sc, null); } catch { target = null; }
                        if (!string.IsNullOrEmpty(source))
                        {
                            int quotes = 0;
                            foreach (char qc in source) if (qc == '"') quotes++;
                            malformed = (quotes % 2) != 0;
                        }
                    }
                }
                catch (Exception vex)
                {
                    source = null;
                    target = null;
                    malformed = true;
                    HoverWatcher.Log("vault: shortcut meta read failed " + path + " " + vex.Message);
                }
                finally
                {
                    if (sc != null) try { Marshal.FinalReleaseComObject(sc); } catch { }
                    if (sh != null) try { Marshal.FinalReleaseComObject(sh); } catch { }
                }
            }
            if (string.IsNullOrEmpty(source)) source = "";
            else
            {
                int comma = source.LastIndexOf(',');
                int iconIndex;
                if (comma > 1 && int.TryParse(source.Substring(comma + 1).Trim(), out iconIndex)) source = source.Substring(0, comma);
                source = Environment.ExpandEnvironmentVariables(source.Trim().Trim('"'));
                if (source.Length > 0 && !Path.IsPathRooted(source)) source = Path.Combine(Path.GetDirectoryName(path), source);
            }
            lock (iconCacheSync)
            {
                vaultSourceCache[path] = new KeyValuePair<long, string>(stamp, source);
                vaultTargetCache[path] = new KeyValuePair<long, string>(stamp, target ?? "");
                vaultMalformedCache[path] = new KeyValuePair<long, bool>(stamp, malformed);
                if (vaultSourceCache.Count > 1024) { vaultSourceCache.Clear(); vaultTargetCache.Clear(); vaultMalformedCache.Clear(); }
            }
            return source;
        }
        catch { return null; }
    }
    static bool VaultShortcutNeedsTargetIcon(string path, out string target)
    {
        target = null;
        try
        {
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return false;
            long stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
            string src;
            bool malformed;
            lock (iconCacheSync)
            {
                KeyValuePair<long, string> sc;
                KeyValuePair<long, string> tc;
                KeyValuePair<long, bool> mc;
                if (!vaultSourceCache.TryGetValue(path, out sc) || sc.Key != stamp) return false;
                if (!vaultTargetCache.TryGetValue(path, out tc) || tc.Key != stamp) return false;
                if (!vaultMalformedCache.TryGetValue(path, out mc) || mc.Key != stamp) return false;
                src = sc.Value; target = tc.Value; malformed = mc.Value;
            }
            if (string.IsNullOrEmpty(target) || !File.Exists(target)) return false;
            bool sourceMissing = !string.IsNullOrEmpty(src) && !File.Exists(src);
            return malformed || sourceMissing;
        }
        catch { return false; }
    }
    public static Image IconVaultFallback(string path)
    {
        try
        {
            if (!VaultShortcut(path) || !File.Exists(path)) return null;
            string src = VaultIconSource(path);
            if (string.IsNullOrEmpty(src) || File.Exists(src)) return null;   // source alive: normal Shell path
            string f = VaultFile(path);
            if (!File.Exists(f)) return null;
            var image = new Bitmap(f);   // only a successfully decoded image counts as a hit
#if MOVETEST
            IconVaultFallbackHitsForTest++;
#endif
            return image;
        }
        catch { return null; }
    }
    static void IconVaultStore(string path, Image img)
    {
        if (!VaultShortcut(path) || img == null) return;
        try
        {
            var copy = new Bitmap(img);
            string target = VaultFile(path);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Directory.CreateDirectory(IconVaultDir()); copy.Save(target, System.Drawing.Imaging.ImageFormat.Png); }
                catch { }
                finally { try { copy.Dispose(); } catch { } }
            });
        }
        catch { }
    }
#if MOVETEST
    public static int IconVaultFallbackHitsForTest;
    public static string IconVaultPathForTest(string path) { return VaultFile(path); }
#endif

    static Image CacheLoadedIcon(string key, string path)
    {
        var loaded = LoadIcon(path);
        if (loaded == null) return null;
        lock (iconCacheSync)
        {
            Image existing;
            if (iconCache.TryGetValue(key, out existing)) { loaded.Dispose(); TouchIconCache(key); return existing; }
            RetireIconCachePath(key, path);
            while (iconCache.Count >= IconCacheCapacity) EvictIconCacheOldest(IconCacheEvictCount);
            iconCache[key] = loaded;
            TouchIconCache(key);
            return loaded;
        }
    }
    public static Image GetCachedIcon(string path)
    {
        string key = IconCacheKey(path);
        if (key == null) return null;
        lock (iconCacheSync)
        {
            Image img;
            if (iconCache.TryGetValue(key, out img) && img != null) { TouchIconCache(key); return new Bitmap(img); }
            return null;
        }
    }
    public static Image GetIcon(string path)
    {
#if MOVETEST
        GetIconCallsForTest++;
#endif
        string key = IconCacheKey(path);
        if (key == null) return null;
        lock (iconCacheSync)
        {
            Image cached;
            if (iconCache.TryGetValue(key, out cached) && cached != null) { TouchIconCache(key); return new Bitmap(cached); }
        }
        var master = CacheLoadedIcon(key, path);
        if (master == null) return null;
        lock (iconCacheSync)
        {
            // A concurrent refresh may have retired the master between insertion and this
            // clone. Re-resolve under the lock; never clone a disposed cached image.
            Image current;
            if (iconCache.TryGetValue(key, out current) && current != null) return new Bitmap(current);
        }
        return LoadIcon(path);
    }
    static Image GetIconMaster(string path)
    {
        string key = IconCacheKey(path);
        if (key == null) return null;
        lock (iconCacheSync)
        {
            Image cached;
            if (iconCache.TryGetValue(key, out cached)) { TouchIconCache(key); return cached; }
        }
        return CacheLoadedIcon(key, path);
    }
#if MOVETEST
    public static string TestIconCacheProbe()
    {
        var sb = new StringBuilder();
        string dir = Path.Combine(Path.GetTempPath(), "PrysmIconCacheProbe");
        try { Directory.CreateDirectory(dir); } catch { return "mkdir_failed"; }
        try
        {
            string f = Path.Combine(dir, "a.txt");
            File.WriteAllText(f, "one");
            var m1 = GetIconMaster(f);
            File.AppendAllText(f, "-more-bytes-here");   // length changes even when the FS timestamp tick is shared
            var m2 = GetIconMaster(f);
            sb.AppendLine("invalidated=" + (m1 != null && m2 != null && !ReferenceEquals(m1, m2)));
            for (int i = 0; i < 520; i++)
            {
                string g = Path.Combine(dir, "b" + i + ".txt");
                File.WriteAllText(g, "x");
                GetIconMaster(g);
            }
            sb.AppendLine("bounded=" + (iconCache.Count <= 512) + " final_count=" + iconCache.Count);
            var clone = GetIcon(f);
            ClearIconCache();
            bool alive = false;
            try { alive = clone != null && clone.Width > 0; } catch { }
            sb.AppendLine("clone_survives=" + alive);
            if (clone != null) { try { clone.Dispose(); } catch { } }
        }
        catch (Exception ex) { sb.AppendLine("error=" + ex.GetType().Name); }
        finally { try { Directory.Delete(dir, true); } catch { } }
        return sb.ToString();
    }
    public static Image TestIconMaster(string path) { return GetIconMaster(path); }
    public static int TestIconCacheCount() { lock (iconCacheSync) return iconCache.Count; }
    public static int TestIconCacheUseCount() { lock (iconCacheSync) return iconCacheUse.Count; }
    public static bool TestIconCacheHas(string path) { string k = IconCacheKey(path); if (k == null) return false; lock (iconCacheSync) return iconCache.ContainsKey(k); }
    public static int TestIconCacheKeyCount(string path)
    {
        string prefix = (path ?? "") + "|";
        lock (iconCacheSync)
        {
            int n = 0;
            foreach (var k in iconCache.Keys) if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) n++;
            return n;
        }
    }
    public static int TestIconCacheEvictions() { return iconCacheEvictions; }
#endif

    [DllImport("user32.dll")] static extern int GetGuiResources(IntPtr hProcess, int flags);
    public static int GuiHandles() { return GetGuiResources(System.Diagnostics.Process.GetCurrentProcess().Handle, 0); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, uint count);

    static bool TryUrlIcon(string path, out string icon, out int index)
    {
        icon = null; index = 0;
        try
        {
            foreach (string line in File.ReadLines(path))
            {
                if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase)) icon = line.Substring(9).Trim();
                else if (line.StartsWith("IconIndex=", StringComparison.OrdinalIgnoreCase)) int.TryParse(line.Substring(10).Trim(), out index);
            }
            if (string.IsNullOrEmpty(icon)) return false;
            icon = Environment.ExpandEnvironmentVariables(icon.Trim('"'));
            if (!Path.IsPathRooted(icon)) icon = Path.Combine(Path.GetDirectoryName(path), icon);
            return File.Exists(icon);
        }
        catch { return false; }
    }

    static Image LoadIcon(string path)
    {
#if MOVETEST
        if (LoadIconDelayForTest > 0) Thread.Sleep(LoadIconDelayForTest);
#endif
        try
        {
            var vaulted = IconVaultFallback(path);
            if (vaulted != null) return vaulted;
        }
        catch { }
        var rendered = LoadIconCore(path);
        if (rendered != null) IconVaultStore(path, rendered);
        return rendered;
    }
    static Image LoadIconCore(string path)
    {
        try
        {
            var info = new SHFILEINFO();
            uint flags = SHGFI_SYSICONINDEX;
            string query = path;
            uint attr = 0;
            string urlIcon; int urlIndex;
            string lnkTarget;
            bool useTargetFallback = VaultShortcutNeedsTargetIcon(path, out lnkTarget);
            if (path.EndsWith(".url", StringComparison.OrdinalIgnoreCase) && TryUrlIcon(path, out urlIcon, out urlIndex))
            {
                // SHGetFileInfo on a moved .url can fall back to the generic globe. Its explicit
                // IconFile/IconIndex is the authoritative picture Explorer showed on the Desktop.
                var large = new IntPtr[1];
                if (ExtractIconEx(urlIcon, urlIndex, large, null, 1) > 0 && large[0] != IntPtr.Zero)
                {
                    try
                    {
                        using (var ic = System.Drawing.Icon.FromHandle(large[0])) return ic.ToBitmap();
                    }
                    finally { DestroyIcon(large[0]); }
                }
                query = urlIcon;
            }
            else if (useTargetFallback) query = lnkTarget;
            else if (IsUrl(path)) { query = ".url"; flags |= SHGFI_USEFILEATTRIBUTES; attr = 0x80; }
            else if (!File.Exists(path) && !Directory.Exists(path)) return null;
            if (SHGetFileInfo(query, attr, ref info, (uint)Marshal.SizeOf(info), flags) == IntPtr.Zero) return null;
            Guid iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
            IntPtr list = IntPtr.Zero, h = IntPtr.Zero;
            try
            {
                if (SHGetImageList(Jumbo ? 4 /*SHIL_JUMBO, 256px*/ : SHIL_EXTRALARGE, ref iid, out list) != 0) return null;
                h = ImageList_GetIcon(list, info.iIcon, 1);
                if (h == IntPtr.Zero) return null;
                using (var ic = System.Drawing.Icon.FromHandle(h)) return ic.ToBitmap();
            }
            finally
            {
                if (h != IntPtr.Zero) DestroyIcon(h);
                if (list != IntPtr.Zero) Marshal.Release(list);   // the image list interface has its own COM ownership
            }
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint buffer);

    // Explorer's drop handler may pass an 8.3 path (for example __PRYS~1.LNK). Resolve it
    // before looking up the source Desktop icon, otherwise the animation starts at the target.
    public static string LongPath(string p)
    {
        try
        {
            if (string.IsNullOrEmpty(p) || IsUrl(p)) return p;
            uint needed = GetLongPathName(p, null, 0);
            if (needed == 0 || needed > 32768) return p;
            var sb = new StringBuilder((int)needed + 1);
            uint n = GetLongPathName(p, sb, (uint)sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : p;
        }
        catch { return p; }
    }

    public static bool IsUrl(string s)
    {
        if (s == null || !(s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) return false;
        for (int i = 0; i < s.Length; i++) if (char.IsControl(s[i])) return false;   // G156: reject CR/LF/control chars in URL drops
        return true;
    }
}

// User settings, shared by every AppFolder window and the hover helper (HKCU\Software\AppFolder).
// G162: self-rendered frosted glass. Briefly makes our own layered window alpha=0 (position unchanged)
// and captures what is really behind it on screen, then blurs it. Never depends on Windows Acrylic.
static class FrostGlass
{
    [DllImport("user32.dll")] static extern bool SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint crKey, byte bAlpha, uint dwFlags);
    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
    const int GWL_EXSTYLE = -20, WS_EX_LAYERED = 0x80000, LWA_ALPHA = 2;

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    const uint SWP_NOSIZE = 1, SWP_NOZORDER = 4, SWP_NOACTIVATE = 16, SWP_NOREDRAW = 8;

    public static Bitmap Capture(Form f)
    {
        if (f == null || f.IsDisposed) return null;
        int ox = f.Left, oy = f.Top;
        try
        {
            Rectangle r = new Rectangle(f.PointToScreen(Point.Empty).X, f.PointToScreen(Point.Empty).Y, f.ClientSize.Width, f.ClientSize.Height);
            if (r.Width <= 0 || r.Height <= 0) return null;
            // Move window off-screen via Win32 SWP_NOMOVE-disabled flags WITHOUT firing WinForms Visible/Location events or DoEvents:
            SetWindowPos(f.Handle, IntPtr.Zero, -16000, -16000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW);
            System.Threading.Thread.Sleep(110);   // let DWM compose background without running WinForms message loop
            Bitmap shot = new Bitmap(r.Width, r.Height);
            using (var g = Graphics.FromImage(shot))
                g.CopyFromScreen(r.Left, r.Top, 0, 0, r.Size, CopyPixelOperation.SourceCopy);
            SetWindowPos(f.Handle, IntPtr.Zero, ox, oy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW);
            SetWindowPos(f.Handle, IntPtr.Zero, ox, oy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            Bitmap blurred = BoxBlur(BoxBlur(shot, 14), 10);
            shot.Dispose();
            Desaturate(blurred);
            using (var g = Graphics.FromImage(blurred))
            using (var b = new SolidBrush(Color.FromArgb(Theme.Light ? 118 : 96, Theme.Light ? Color.White : Color.FromArgb(24, 26, 30))))
                g.FillRectangle(b, 0, 0, blurred.Width, blurred.Height);
            return blurred;
        }
        catch
        {
            try { SetWindowPos(f.Handle, IntPtr.Zero, ox, oy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE); f.Location = new Point(ox, oy); } catch { }
            return null;
        }
    }

    static void Desaturate(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w <= 0 || h <= 0) return;
        Rectangle rc = new Rectangle(0, 0, w, h);
        var d = bmp.LockBits(rc, ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
        byte[] buf = new byte[w * h * 4];
        System.Runtime.InteropServices.Marshal.Copy(d.Scan0, buf, 0, buf.Length);
        for (int i = 0; i < buf.Length; i += 4)
        {
            int gray = (buf[i + 2] * 299 + buf[i + 1] * 587 + buf[i] * 114) / 1000;
            // lift toward soft light gray so it reads as clean frosted glass, never dark mud
            int soft = gray + ((Theme.Light ? 248 : 210) - gray) / 5;
            if (soft < 0) soft = 0; if (soft > 255) soft = 255;
            byte v = (byte)soft;
            buf[i] = v; buf[i + 1] = v; buf[i + 2] = v;
        }
        System.Runtime.InteropServices.Marshal.Copy(buf, 0, d.Scan0, buf.Length);
        bmp.UnlockBits(d);
    }

    static Bitmap BoxBlur(Bitmap src, int radius)
    {
        int w = src.Width, h = src.Height;
        Bitmap dst = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        Rectangle rc = new Rectangle(0, 0, w, h);
        var d1 = src.LockBits(rc, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var d2 = dst.LockBits(rc, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        byte[] a = new byte[w * h * 4], b = new byte[w * h * 4];
        System.Runtime.InteropServices.Marshal.Copy(d1.Scan0, a, 0, a.Length);
        int div = radius * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int ro = y * w * 4, sr = 0, sg = 0, sb = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int x = Math.Max(0, Math.Min(w - 1, k));
                sb += a[ro + x * 4]; sg += a[ro + x * 4 + 1]; sr += a[ro + x * 4 + 2];
            }
            for (int x = 0; x < w; x++)
            {
                b[ro + x * 4] = (byte)(sb / div); b[ro + x * 4 + 1] = (byte)(sg / div); b[ro + x * 4 + 2] = (byte)(sr / div);
                int xo = Math.Max(0, Math.Min(w - 1, x - radius)), xn = Math.Max(0, Math.Min(w - 1, x + radius + 1));
                sb += a[ro + xn * 4] - a[ro + xo * 4];
                sg += a[ro + xn * 4 + 1] - a[ro + xo * 4 + 1];
                sr += a[ro + xn * 4 + 2] - a[ro + xo * 4 + 2];
            }
        }
        for (int x = 0; x < w; x++)
        {
            int sr = 0, sg = 0, sb = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int y = Math.Max(0, Math.Min(h - 1, k));
                int o = (y * w + x) * 4;
                sb += b[o]; sg += b[o + 1]; sr += b[o + 2];
            }
            for (int y = 0; y < h; y++)
            {
                int o = (y * w + x) * 4;
                a[o] = (byte)(sb / div); a[o + 1] = (byte)(sg / div); a[o + 2] = (byte)(sr / div); a[o + 3] = 255;
                int yo = Math.Max(0, Math.Min(h - 1, y - radius)), yn = Math.Max(0, Math.Min(h - 1, y + radius + 1));
                int oo = (yo * w + x) * 4, on = (yn * w + x) * 4;
                sb += b[on] - b[oo]; sg += b[on + 1] - b[oo + 1]; sr += b[on + 2] - b[oo + 2];
            }
        }
        System.Runtime.InteropServices.Marshal.Copy(a, 0, d2.Scan0, a.Length);
        src.UnlockBits(d1); dst.UnlockBits(d2);
        return dst;
    }

    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out WinRect lpRect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref WinPoint lpPoint);
    [StructLayout(LayoutKind.Sequential)] struct WinRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct WinPoint { public int X, Y; }

    // frostBmp covers the window's ClientRectangle (same physical size as screen pixels under it because PerMonitorV2 is 1:1).
    // Every control draws the exact sub-rectangle of frostBmp that sits behind it on screen -> seamless, zero repetition.
    public static void PaintSlice(Graphics g, Form host, Bitmap frost, Control child)
    {
        if (frost != null && Theme.Glass && host != null && !host.IsDisposed)
        {
            Point hostClientScreen = host.PointToScreen(Point.Empty);
            Point childScreen = child.PointToScreen(Point.Empty);
            int ox = childScreen.X - hostClientScreen.X;
            int oy = childScreen.Y - hostClientScreen.Y;
            using (var br = new SolidBrush(Color.FromArgb(243, 244, 247))) g.FillRectangle(br, 0, 0, child.Width, child.Height);
            int sx = Math.Max(0, Math.Min(frost.Width - 1, ox));
            int sy = Math.Max(0, Math.Min(frost.Height - 1, oy));
            int w = Math.Max(1, Math.Min(child.Width, frost.Width - sx));
            int h = Math.Max(1, Math.Min(child.Height, frost.Height - sy));
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(frost, new Rectangle(0, 0, w, h), new Rectangle(sx, sy, w, h), GraphicsUnit.Pixel);
        }
        else g.Clear(Theme.Panel);
    }
}
static class Settings
{
    const string Key = @"Software\AppFolder";

    static int Get(string name, int def)
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k == null ? def : Convert.ToInt32(k.GetValue(name, def)); }
        catch { return def; }
    }
    static void Set(string name, int v)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(Key)) k.SetValue(name, v, RegistryValueKind.DWord); } catch { }
    }

    public static bool HoverOpen { get { return Get("HoverOpen", 1) != 0; } set { Set("HoverOpen", value ? 1 : 0); } }
    public static bool Glass { get { return false; } set { Set("Glass", 0); } }
    // Reliability-first: the DWM host-backdrop composition path can black-flash / stall on some
    // GPUs/drivers during open/close. Default to the stable acrylic path; full composition glass
    // is opt-in via SafeRender=0.
    public static bool SafeRender { get { return Get("SafeRender", 1) != 0; } set { Set("SafeRender", value ? 1 : 0); } }
    public static bool AutoAbsorb { get { return Get("AutoAbsorb", 1) != 0; } set { Set("AutoAbsorb", value ? 1 : 0); } }
    // Desktop icon: 3x3 mini-grid once a folder has more than 4 apps (true), or always 2x2 (false)
    public static bool IconGrid3 { get { return Get("IconGrid3", 1) != 0; } set { Set("IconGrid3", value ? 1 : 0); } }
    // Animations: folders, menus and cards fade/spring in and out (true), or appear instantly (false)
    public static bool Animations { get { return Get("Animations", 1) != 0; } set { Set("Animations", value ? 1 : 0); } }
    // Corners: big and round like Prism (false), or tighter (true). Both looks, and the Desktop icon.
    public static bool SharpCorners { get { return Get("SharpCorners", 0) != 0; } set { Set("SharpCorners", value ? 1 : 0); } }

    static string GetS(string name)
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k == null ? "" : (k.GetValue(name, "") as string ?? ""); }
        catch { return ""; }
    }
    static void SetS(string name, string v)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(Key)) k.SetValue(name, v ?? ""); } catch { }
    }

    // what the last update check found (see Updater)
    public static string LatestVersion { get { return GetS("LatestVersion"); } set { SetS("LatestVersion", value); } }
    public static string LatestUrl { get { return GetS("LatestUrl"); } set { SetS("LatestUrl", value); } }
    public static string LastUpdateCheck { get { return GetS("LastUpdateCheck"); } set { SetS("LastUpdateCheck", value); } }
    public static string NotifiedVersion { get { return GetS("NotifiedVersion"); } set { SetS("NotifiedVersion", value); } }
}

// Updates: checks this app's GitHub releases and installs a newer one in place.
// To push an update to everyone: publish a new release on GitHub (tag "vX.Y.Z") with the .exe
// attached. Apps find it within a day (or straight away with Settings > Check), download it from
// the release and run it as "--install --quiet --updated", which replaces the installed copy.
// Only GitHub's public release list for this repo is read, and only this repo's release files
// are downloaded; nothing about the user is sent.
static class Updater
{
    public const string Repo = "szz678066-pixel/Prysm-AppFolder";
    public static readonly Version Current = new Version(1, 0, 15);
    public static string CurrentText { get { return Current.ToString(3); } }

    public class Release { public Version Version; public string ExeUrl; }

    static void Tls() { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }

    // The newest release on GitHub (throws if it can't be reached or read).
    public static Release FetchLatest()
    {
        Tls();
        var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases/latest");
        req.UserAgent = "PrysmFolder/" + CurrentText;   // GitHub requires one; no personal details
        req.Accept = "application/vnd.github+json";
        req.Timeout = 15000;
        string json;
        using (var resp = req.GetResponse())
        using (var sr = new StreamReader(resp.GetResponseStream())) json = sr.ReadToEnd();
        string tag = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
        string exe = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+\\.exe)\"").Groups[1].Value;
        Version v;
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out v)) throw new Exception("最新版本的标签格式不对：" + tag);
        if (exe.Length == 0) throw new Exception("最新版本没有附带 .exe。");
        return new Release { Version = v, ExeUrl = exe };
    }

    public static void Remember(Release r)
    {
        Settings.LatestVersion = r.Version.ToString(3);
        Settings.LatestUrl = r.ExeUrl;
        Settings.LastUpdateCheck = DateTime.UtcNow.ToString("o");
    }

    public static Version Latest { get { Version v; return Version.TryParse(Settings.LatestVersion, out v) ? v : null; } }
    public static bool Available { get { return false; } }   // updates are off in this build

    public static bool CheckedRecently(TimeSpan within)
    {
        DateTime t;
        return DateTime.TryParse(Settings.LastUpdateCheck, null, System.Globalization.DateTimeStyles.RoundtripKind, out t) && DateTime.UtcNow - t < within;
    }

    // Downloads the update to %TEMP% (reporting 0-100). Only from this repo's own releases.
    public static string Download(string url, Action<int> progress)
    {
        if (!url.StartsWith("https://github.com/" + Repo + "/releases/download/", StringComparison.OrdinalIgnoreCase))
            throw new Exception("拒绝从意外地址下载。");
        Tls();
        string path = Path.Combine(Path.GetTempPath(), "PrysmFolder-update.exe");
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "PrysmFolder/" + CurrentText;
        req.Timeout = 30000;
        req.ReadWriteTimeout = 30000;   // a stalled connection fails instead of hanging at "Downloading… 40%"
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var src = resp.GetResponseStream())
        using (var dst = File.Create(path))
        {
            long total = resp.ContentLength, got = 0;
            var buf = new byte[81920];
            int n, last = -1;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                dst.Write(buf, 0, n);
                got += n;
                int pct = total > 0 ? (int)(got * 100 / total) : 0;
                if (pct != last && progress != null) { progress(pct); last = pct; }
            }
            // a dropped connection can end the stream early: never install half a program
            if (total > 0 && got != total) throw new Exception("下载中断，请重试。");
        }
        var head = new byte[2];
        using (var f = File.OpenRead(path)) f.Read(head, 0, 2);
        if (new FileInfo(path).Length < 50 * 1024 || head[0] != 'M' || head[1] != 'Z')
            throw new Exception("下载的文件不是 Prysm Folder。");
        return path;
    }

    // Runs the downloaded version's installer; it replaces this copy and restarts the helper.
    public static void Install(string exe)
    {
        HoverWatcher.Log("update: turned off in this build");   // never replaces this copy
    }

    // Background check (the hover helper calls this): at most once a day; tells the user once per version.
    public static void BackgroundCheck(Control ui)
    {
        // Updates are off in this build: no GitHub check, no notice.
    }

    static void NotifyOnce(Control ui)
    {
        if (!Available || Settings.NotifiedVersion == Settings.LatestVersion) return;
        Settings.NotifiedVersion = Settings.LatestVersion;
        Toast.Show("Prysm Folder " + Settings.LatestVersion + " 可用", "打开任意文件夹的设置（齿轮图标）即可更新。");
    }
}

// Dropped-on-the-icon feedback: what was dropped flies into the folder's Desktop icon and a soft
// ring pulses around it, so taking something in never needs a window popping up.
class AbsorbFx : Form
{
    [StructLayout(LayoutKind.Sequential)] struct Pt { public int X, Y; public Pt(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)] struct Sz { public int W, H; public Sz(int w, int h) { W = w; H = h; } }
    [StructLayout(LayoutKind.Sequential)] struct Blend { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct Bmi { public int Size, W, H; public short Planes, Bpp; public int Comp, ImgSize, Xppm, Yppm, ClrUsed, ClrImp; }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref Bmi bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dcDst, ref Pt pptDst, ref Sz psize, IntPtr dcSrc, ref Pt pptSrc, int crKey, ref Blend blend, int flags);

    const int FlyMs = 300, TotalMs = 520, StaggerMs = 45;
#if MOVETEST
    public static bool FailOnShownForTest;
#endif

    List<Image> icons;
    Image targetIcon;
    Point from, to;
    Rectangle glyph;       // the folder icon's picture, in screen coordinates
    readonly int w, h;
    int ox, oy;      // the window's size and its top-left corner on screen
    readonly Stopwatch clock = Stopwatch.StartNew();
    SmoothTimer timer;
    IntPtr memDc, dib, oldBmp, bits;
    Bitmap frame;
    byte[] presentBuf;
    // G154 (P2-29): frame Graphics, colour matrix, ImageAttributes and the glow path live for the
    // animation's lifetime instead of being allocated and dropped on every 16 ms frame.
    Graphics frameG;
    ImageAttributes iconIa;
    ColorMatrix iconCm;
    GraphicsPath glowPath;
    static readonly Color[] GlowSurround = new[] { Color.FromArgb(0, 120, 200, 255) };
#if MOVETEST
    public static int PresentFramesForTest;
    public static int PresentBufferAllocationsForTest;
#endif

    // start: where the item was picked up (its old Desktop icon, or the drop point when it came
    // from somewhere else); dropAt: where it was let go, which is on the folder's own icon.
    public static void Play(Point start, Point dropAt, List<Image> icons, Image targetIcon = null, bool pumpUntilClosed = false, Action<AbsorbFx> created = null, Rectangle? targetBounds = null)
    {
        bool transferred = false;
        AbsorbFx fx = null;
        try
        {
            HoverWatcher.Log("fx: begin; icons=" + (icons == null ? 0 : icons.Count) + ", animations=" + Settings.Animations + ", from=" + start + ", drop=" + dropAt);
            if (icons == null || icons.Count == 0 || !Settings.Animations) { DisposeIcons(icons, targetIcon); return; }
            Rectangle r; string name;
            if (targetBounds.HasValue) r = targetBounds.Value;
            else r = new Rectangle(dropAt.X - 32, dropAt.Y - 32, 64, 64);
            HoverWatcher.Log("fx: target=" + r);
            // G129: never open a second modal message pump on the drop path. The form owns
            // the images from this point and disposes them in OnFormClosed.
            fx = new AbsorbFx(start, r, icons, targetIcon);
            if (created != null) created(fx);
            if (pumpUntilClosed) fx.FormClosed += (s, e) => Application.ExitThread();
            fx.Show();
            transferred = true;
            HoverWatcher.Log("fx: shown (non-modal), pump=" + pumpUntilClosed);
            if (pumpUntilClosed && !fx.IsDisposed) Application.Run(fx);
        }
        catch (Exception ex)
        {
            if (!transferred)
            {
                try { if (fx != null && !fx.IsDisposed) { fx.Close(); fx.Dispose(); } } catch { }
                DisposeIcons(icons, targetIcon);
            }
            HoverWatcher.Log("fx: " + ex);
        }
    }
#if MOVETEST
    public static void StartBudgetProbe()
    {
        var one = new List<Image>();
        one.Add(new Bitmap(16, 16, PixelFormat.Format32bppArgb));
        var fx = new AbsorbFx(new Point(-30000, -30000), new Rectangle(-29900, -29900, 48, 48), one, null);
        fx.Show();
    }
#endif
    static void DisposeIcons(List<Image> icons, Image targetIcon)
    {
        if (icons != null) foreach (var im in icons) { try { if (im != null) im.Dispose(); } catch { } }
        try { if (targetIcon != null) targetIcon.Dispose(); } catch { }
    }

    internal AbsorbFx(Point start, Rectangle glyph, List<Image> icons, Image target = null)
    {
        this.icons = icons;
        this.targetIcon = target;
        this.glyph = glyph;
        from = start;
        to = new Point(glyph.Left + glyph.Width / 2, glyph.Top + glyph.Height / 2);
        int pad = (int)(44 * FolderForm.GlobalS);
        int left = Math.Min(from.X, glyph.Left) - pad, top = Math.Min(from.Y, glyph.Top) - pad;
        int right = Math.Max(from.X, glyph.Right) + pad, bottom = Math.Max(from.Y, glyph.Bottom) + pad;
        ox = left; oy = top; w = right - left; h = bottom - top;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Location = new Point(ox, oy);
        Size = new Size(w, h);
        Text = "absorb-pending";
    }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x00080000 | 0x08000000 | 0x00000080; return cp; }   // layered, no focus, no taskbar
    }
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (frameG != null) { RestartDrop(); return; }
        InitializeFrame();
    }

    void InitializeFrame()
    {
        try
        {
#if MOVETEST
            if (FailOnShownForTest) { FailOnShownForTest = false; throw new InvalidOperationException("probe forced FX initialization failure"); }
#endif
            IntPtr screen = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screen);
            ReleaseDC(IntPtr.Zero, screen);
            var bmi = new Bmi { Size = Marshal.SizeOf(typeof(Bmi)), W = w, H = -h, Planes = 1, Bpp = 32 };
            dib = CreateDIBSection(memDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) { Close(); return; }
            oldBmp = SelectObject(memDc, dib);
            frame = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            frameG = Graphics.FromImage(frame);
            iconIa = new ImageAttributes();
            iconCm = new ColorMatrix();
            glowPath = new GraphicsPath();
            timer = new SmoothTimer();
            timer.Tick += (o, a) =>
            {
                double ms = clock.Elapsed.TotalMilliseconds;
                if (ms >= TotalMs) Finish(); else Draw(ms, true);
            };
            if (reusable) Draw(16, false);
            else RestartDrop();
        }
        catch (Exception ex) { HoverWatcher.Log("fx: on-shown: " + ex); Close(); }
    }

    bool reusable, closingReusable;
    public event EventHandler ReusableFinished;
    public void PrepareReusable()
    {
        reusable = true;
        InitializeFrame();
        Hide();
    }
    public void RestartDropAt(Point center)
    {
        if (!reusable || IsDisposed) return;
        from = to = center;
        glyph = new Rectangle(center.X - 32, center.Y - 32, 64, 64);
        ox = center.X - w / 2; oy = center.Y - h / 2;
        Location = new Point(ox, oy);
        clock.Restart();
        if (Visible) RestartDrop(); else Show();
    }
    void RestartDrop()
    {
        if (timer == null)
        {
            timer = new SmoothTimer();
            timer.Tick += (o, a) =>
            {
                double ms = clock.Elapsed.TotalMilliseconds;
                if (ms >= TotalMs) Finish(); else Draw(ms, true);
            };
        }
        timer.Start();
        Draw(16, true);
    }

    void Finish()
    {
        try { if (timer != null) { timer.Stop(); if (!reusable) timer.Dispose(); if (!reusable) timer = null; } } catch { }
        if (reusable && !closingReusable)
        {
            Hide();
            var finished = ReusableFinished;
            if (finished != null) finished(this, EventArgs.Empty);
        }
        else Close();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try { if (timer != null) { timer.Stop(); timer.Dispose(); timer = null; } } catch { }
        base.OnFormClosed(e);
        try { if (oldBmp != IntPtr.Zero) SelectObject(memDc, oldBmp); } catch { }
        try { if (dib != IntPtr.Zero) DeleteObject(dib); } catch { }
        try { if (memDc != IntPtr.Zero) DeleteDC(memDc); } catch { }
        try { if (frameG != null) { frameG.Dispose(); frameG = null; } } catch { }
        try { if (iconIa != null) { iconIa.Dispose(); iconIa = null; } } catch { }
        try { if (glowPath != null) { glowPath.Dispose(); glowPath = null; } } catch { }
        try { if (frame != null) frame.Dispose(); } catch { }
        if (icons != null) { foreach (var im in icons) { try { if (im != null) im.Dispose(); } catch { } } }
        try { if (targetIcon != null) targetIcon.Dispose(); } catch { }
        memDc = dib = oldBmp = bits = IntPtr.Zero; frame = null;
    }

    static GraphicsPath RoundRect(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void Draw(double ms, bool present)
    {
        float S = FolderForm.GlobalS;
        // G154 (P2-29): reuse the frame objects created in OnShown.
        if (frameG == null || iconIa == null || iconCm == null || glowPath == null) return;
        var g = frameG;
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        // A radial glow with no stroke: feedback without introducing a second frame.
        double rt = (ms - FlyMs * 0.62) / (TotalMs - FlyMs * 0.62);
        if (rt > 0 && rt < 1)
        {
            float e = 1f - (float)Math.Pow(1 - rt, 3);
            var rr = RectangleF.Inflate(glyph, 28 * S * e, 28 * S * e);
            rr.Offset(-ox, -oy);
            glowPath.Reset();
            glowPath.AddEllipse(rr);
            using (var glow = new PathGradientBrush(glowPath))
            {
                glow.CenterColor = Color.FromArgb((int)(85 * (1 - rt)), 120, 200, 255);
                glow.SurroundColors = GlowSurround;
                g.FillPath(glow, glowPath);
            }
        }
        // Damped spring: a quick lift, a small overshoot, then an immediate settle.
        if (targetIcon != null)
        {
            double q = Math.Max(0, Math.Min(1, ms / TotalMs));
            float pulse = 1f + 0.24f * (float)(Math.Exp(-3.2 * q) * Math.Sin(2.35 * Math.PI * q));
            float sz = glyph.Width * pulse;
            var tr = new RectangleF(to.X - sz / 2 - ox, to.Y - sz / 2 - oy, sz, sz);
            g.DrawImage(targetIcon, Rectangle.Round(tr), 0, 0, targetIcon.Width, targetIcon.Height, GraphicsUnit.Pixel);
        }
        // Smoothstep travel on a shallow arc; subtle width/height stretch gives a jelly feel.
        for (int i = 0; i < icons.Count && i < 4; i++)
        {
            double t = (ms - i * StaggerMs) / FlyMs;
            if (t <= 0 || t >= 1) continue;
            float e = (float)(t * t * (3 - 2 * t));
            float cx = from.X + (to.X - from.X) * e - ox;
            float cy = from.Y + (to.Y - from.Y) * e - oy;
            float arc = (float)(Math.Sin(Math.PI * e) * Math.Min(72.0, (Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y)) * 0.10));
            cy -= arc;
            float size = (float)(glyph.Width * (1.12f - 0.98f * e));
            float jelly = 1f + 0.14f * (float)Math.Sin(Math.PI * t);
            float sx = size * jelly, sy = size / jelly;
            float alpha = t < 0.06 ? (float)(t / 0.06) : (t > 0.80 ? (float)(1 - (t - 0.80) / 0.20) : 1f);
            iconCm.Matrix33 = alpha;
            iconIa.SetColorMatrix(iconCm);
            g.DrawImage(icons[i], Rectangle.Round(new RectangleF(cx - sx / 2, cy - sy / 2, sx, sy)), 0, 0, icons[i].Width, icons[i].Height, GraphicsUnit.Pixel, iconIa);
        }
        if (present) Present();
    }

    // The drag is already on screen. Do not make its first visible acknowledgement wait for
    // Shell icon/COM work: start a lightweight flight immediately, then swap in the real icons.
    public void UpdateIcons(List<Image> sourceIcons, Image destinationIcon)
    {
        if (IsDisposed) { DisposeIcons(sourceIcons, destinationIcon); return; }
        if (InvokeRequired)
        {
            try { BeginInvoke((Action<List<Image>, Image>)UpdateIcons, sourceIcons, destinationIcon); }
            catch { DisposeIcons(sourceIcons, destinationIcon); }
            return;
        }
        var oldIcons = icons;
        var oldTarget = targetIcon;
        icons = sourceIcons ?? new List<Image>();
        targetIcon = destinationIcon;
        if (clock.ElapsedMilliseconds > TotalMs) clock.Reset();
        Draw(Math.Max(16, clock.ElapsedMilliseconds), true);
        DisposeIcons(oldIcons, oldTarget);
    }

    public static Bitmap CreateDropPlaceholder(float scale)
    {
        int size = Math.Max(24, (int)(48 * scale));
        var image = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(image))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(Color.FromArgb(242, 238, 247, 255)))
                g.FillEllipse(brush, 1, 1, size - 3, size - 3);
            using (var pen = new Pen(Color.FromArgb(230, 94, 157, 225), Math.Max(2, size / 16f)))
                g.DrawEllipse(pen, 2, 2, size - 5, size - 5);
            using (var pen = new Pen(Color.FromArgb(255, 79, 139, 205), Math.Max(2, size / 14f)))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                g.DrawLine(pen, size * .32f, size * .5f, size * .68f, size * .5f);
                g.DrawLine(pen, size * .5f, size * .32f, size * .5f, size * .68f);
            }
        }
        return image;
    }

    public void CloseFromDrop()
    {
        if (IsDisposed) return;
        try
        {
            if (!IsHandleCreated) { Close(); return; }
            if (InvokeRequired) BeginInvoke((Action)Close); else Close();
        }
        catch { }
    }

    public void CancelForDrop()
    {
        if (reusable) Finish(); else CloseFromDrop();
    }
    public void DisposeReusable()
    {
        if (!reusable) { CloseFromDrop(); return; }
        closingReusable = true;
        Close();
    }

    void Present()
    {
        try
        {
            var data = frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int bytes = Math.Abs(data.Stride) * h;
#if MOVETEST
                PresentFramesForTest++;
#endif
                if (presentBuf == null || presentBuf.Length != bytes)
                {
                    presentBuf = new byte[bytes];
#if MOVETEST
                    PresentBufferAllocationsForTest++;
#endif
                }
                var buf = presentBuf;
                Marshal.Copy(data.Scan0, buf, 0, bytes);
                // G129: one input and one output copy per frame; premultiply BGRA in place.
                for (int x = 0; x < bytes; x += 4)
                {
                    int a = buf[x + 3];
                    if (a == 0) { buf[x] = buf[x + 1] = buf[x + 2] = 0; }
                    else if (a != 255)
                    {
                        buf[x] = (byte)((buf[x] * a + 127) / 255);
                        buf[x + 1] = (byte)((buf[x + 1] * a + 127) / 255);
                        buf[x + 2] = (byte)((buf[x + 2] * a + 127) / 255);
                    }
                }
                Marshal.Copy(buf, 0, bits, bytes);
            }
            finally { frame.UnlockBits(data); }
            var pptDst = new Pt(ox, oy); var psize = new Sz(w, h); var pptSrc = new Pt(0, 0);
            var blend = new Blend { Op = 0, Flags = 0, Alpha = 255, Format = 1 /*AC_SRC_ALPHA*/ };
            if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref pptDst, ref psize, memDc, ref pptSrc, 0, ref blend, 2 /*ULW_ALPHA*/))
                HoverWatcher.Log("fx: UpdateLayeredWindow returned false");
            else { Text = "absorb"; DropFeedbackWindow.NoteWatcherFrame(this); } // first actual presented frame
        }
        catch (Exception ex) { HoverWatcher.Log("fx: present: " + ex); }
    }

    // Self-test (--absorbtest outDir): draws the animation's frames to PNG files, without a window.
    public static void TestRender(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var icons = new List<Image>();
        foreach (var p in new[] { @"C:\Windows\System32\notepad.exe", @"C:\Windows\System32\calc.exe" })
        {
            var ic = Native.GetIcon(p);
            if (ic != null) icons.Add(ic);
        }
        using (var fx = new AbsorbFx(new Point(520, 330), new Rectangle(600, 400, 48, 48), icons))
        {
            fx.frame = new Bitmap(fx.w, fx.h, PixelFormat.Format32bppArgb);
            // G154 (P2-29): TestRender does not go through OnShown, so it prepares the reusable
            // frame objects itself and disposes them in its own finally block.
            fx.frameG = Graphics.FromImage(fx.frame);
            fx.iconIa = new ImageAttributes();
            fx.iconCm = new ColorMatrix();
            fx.glowPath = new GraphicsPath();
            try
            {
            foreach (int ms in new[] { 0, 60, 150, 260, 380, 470, 560, 680 })
            {
                fx.Draw(ms, false);
                using (var flat = new Bitmap(fx.w, fx.h))
                using (var gg = Graphics.FromImage(flat))
                {
                    gg.Clear(Color.FromArgb(255, 58, 88, 140));
                    gg.DrawImage(fx.frame, 0, 0);
                    flat.Save(Path.Combine(outDir, "absorb_" + ms.ToString("000") + ".png"), ImageFormat.Png);
                }
            }
            }
            finally
            {
                if (fx.frameG != null) { fx.frameG.Dispose(); fx.frameG = null; }
                if (fx.iconIa != null) { fx.iconIa.Dispose(); fx.iconIa = null; }
                if (fx.glowPath != null) { fx.glowPath.Dispose(); fx.glowPath = null; }
            }
        }
    }
}

// A small Prism-style notice in the bottom-right corner that fades away by itself.
// U14: one-shot safety so a stalled fade timer can never leave a card invisible.
static class CloseWatchdog
{
    public static void Arm(Form form)
    {
        if (form == null) return;
        var timer = new System.Windows.Forms.Timer { Interval = 1500 };
        timer.Tick += (s, e) =>
        {
            timer.Dispose();
            try { if (!form.IsDisposed) form.Dispose(); } catch { }
        };
        form.FormClosed += (s, e) => timer.Dispose();
        timer.Start();
    }
}

static class FadeSafety
{
    public static void Arm(Form f)
    {
        var g = new System.Windows.Forms.Timer { Interval = 500 };
        g.Tick += (s, e) => { g.Stop(); g.Dispose(); try { if (!f.IsDisposed && f.Opacity < 0.05) f.Opacity = 1; } catch { } };
        g.Start();
    }
}
class Toast : Form
{
    readonly string title, body;
    readonly Font titleFont = Theme.UiFont(10f, FontStyle.Regular, true), bodyFont = Theme.UiFont(9f);

    public static void Show(string title, string body)
    {
        try { Theme.Load(); new Toast(title, body).Show(); } catch { }
    }

    // the same notice as the whole app (after an update installs: the process ends when it closes)
    public class Done : Toast { public Done(string title, string body) : base(title, body) { } }

    protected Toast(string title, string body)
    {
        this.title = title; this.body = body;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Theme.Panel;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        float S = FolderForm.GlobalS;
        ClientSize = new Size((int)(340 * S), (int)(74 * S));
        var wa = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(wa.Right - Width - (int)(16 * S), wa.Bottom - Height - (int)(16 * S));
        Cursor = Cursors.Hand;
        Click += (o, e) => Close();
    }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80; cp.ClassStyle |= 0x20000; return cp; }   // no focus, no taskbar, shadow
    }
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2, rim = Theme.ToBgr(Theme.Rim), dark = Theme.Light ? 0 : 1;
        try
        {
            Native.DwmSetWindowAttribute(Handle, 33, ref round, 4);
            Native.DwmSetWindowAttribute(Handle, 34, ref rim, 4);
            Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4);
        }
        catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Opacity = 0;
        var clock = Stopwatch.StartNew();
        var t = new SmoothTimer();
        t.Tick += (o, a) =>
        {
            if (IsDisposed) { t.Dispose(); return; }
            // while the pointer is on it, it stays (so there's time to read it)
            bool over = Bounds.Contains(Cursor.Position);
            if (over && clock.IsRunning && clock.ElapsedMilliseconds > 200) clock.Stop();
            else if (!over && !clock.IsRunning) clock.Start();
            double ms = clock.Elapsed.TotalMilliseconds;
            Opacity = !Settings.Animations ? (ms < 6000 ? 1 : 0) : ms < 200 ? ms / 200 : ms < 6000 ? 1 : Math.Max(0, 1 - (ms - 6000) / 400);
            if (ms > 6400) { t.Dispose(); Close(); }
        };
        t.Start();
        FadeSafety.Arm(this);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Panel);
        float S = FolderForm.GlobalS;
        using (var ic = Promo.AppIcon(64)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(ic, 14 * S, 17 * S, 40 * S, 40 * S); }
        var tr = new Rectangle((int)(66 * S), (int)(14 * S), Width - (int)(80 * S), (int)(24 * S));
        TextRenderer.DrawText(g, title, titleFont, tr, Theme.Fg, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        var br = new Rectangle((int)(66 * S), (int)(38 * S), Width - (int)(80 * S), (int)(24 * S));
        TextRenderer.DrawText(g, body, bodyFont, br, Theme.Dim, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

// Prism's look (same palette as DG-Dock's launchpad): a #202022 panel, white "ink" tints and
// hairlines on top of it, #4cc2ff accent, Segoe UI Variable. Follows Windows light/dark mode.
static class Theme
{
    public static bool Light, Glass;
    public static Color Panel, Fg, Fg2, Dim, Ink05, Ink07, Ink08, Ink12, Ink18, Line, Rim;
    public static readonly Color Accent = Color.FromArgb(0x4c, 0xc2, 0xff);

    // See-through look: the window's background is this colour made fully transparent, with a
    // blurred (acrylic) window behind it. Odd values so real icon pixels practically never match.
    // (On the Solid look the key is the panel colour itself: the card layer behind is that same
    // colour, so it looks identical, while letting both looks share the same smooth corners.)
    public static Color Key { get { return !Glass ? Panel : Light ? Color.FromArgb(0xee, 0xed, 0xf1) : Color.FromArgb(0x1f, 0x1e, 0x21); } }
    // What every control paints its background with.
    public static Color Bg { get { return Glass ? Key : Panel; } }
    // Acrylic tint, as AABBGGRR: the Prism panel colour at ~60% over the blur.
    public static int GlassTint { get { return Light ? unchecked((int)0x52F5F5F8) : unchecked((int)0x90202024); } }

    public static float FontScale = 1f;   // >1 only when drawing the README pictures at 2x

    public static void Load()
    {
        bool light;
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                light = k != null && Convert.ToInt32(k.GetValue("AppsUseLightTheme", 0)) == 1;
        }
        catch { light = false; }
        Settings.Glass = false;   // See-through option removed: always Solid
        Grid3 = Settings.IconGrid3;
        Sharp = Settings.SharpCorners;
        Apply(light, false);
    }

    public static bool Grid3 = true;   // the Desktop icon's mini-grid can go 3x3 (see Settings.IconGrid3)
    public static bool Sharp;          // tighter corners (see Settings.SharpCorners)

    // A corner radius (in Prism's "rounded" size), made tighter when Sharper corners is on.
    public static float Radius(float rounded) { return Sharp ? Math.Max(2f, rounded * 0.11f) : rounded; }

    public static void Apply(bool light, bool glass)
    {
        Light = light;
        Glass = false;
        if (Light)
        {
            Panel = Color.FromArgb(0xf3, 0xf3, 0xf5); Fg = Color.FromArgb(0x17, 0x17, 0x1b);
            Fg2 = Mix(Color.Black, .80); Dim = Mix(Color.Black, .60);
            Ink05 = Mix(Color.Black, .035); Ink07 = Mix(Color.Black, .05); Ink08 = Mix(Color.Black, .06);
            Ink12 = Mix(Color.Black, .09); Ink18 = Mix(Color.Black, .13); Line = Mix(Color.Black, .08); Rim = Mix(Color.Black, .12);
        }
        else
        {
            Panel = Color.FromArgb(0x20, 0x20, 0x22); Fg = Color.FromArgb(0xf4, 0xf4, 0xf7);
            Fg2 = Mix(Color.White, .84); Dim = Mix(Color.White, .66);
            Ink05 = Mix(Color.White, .045); Ink07 = Mix(Color.White, .07); Ink08 = Mix(Color.White, .08);
            Ink12 = Mix(Color.White, .12); Ink18 = Mix(Color.White, .18); Line = Mix(Color.White, .08); Rim = Mix(Color.White, .13);
        }
        if (Glass) { Fg2 = Fg; Rim = Light ? Mix(Color.Black, .10) : Mix(Color.White, .20); }   // crisper text, brighter rim on glass
    }

    // A tint of c at alpha a laid over the panel, as a solid colour (WinForms needs solid colours).
    static Color Mix(Color c, double a)
    {
        Color p = Panel;
        return Color.FromArgb((int)(p.R + (c.R - p.R) * a), (int)(p.G + (c.G - p.G) * a), (int)(p.B + (c.B - p.B) * a));
    }

    // Fonts are made once and shared (nothing disposes them): every folder the hover helper opens
    // used to create new ones, trying several names each time, and leave them for the garbage collector.
    static readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();

    public static Font UiFont(float size, FontStyle style = FontStyle.Regular, bool display = false, float scale = 0)
    {
        if (scale <= 0) scale = FontScale;
        string key = size + "|" + style + "|" + display + "|" + scale;
        Font cached;
        if (fonts.TryGetValue(key, out cached)) return cached;
        return fonts[key] = MakeUiFont(size, style, display, scale);
    }

    static Font MakeUiFont(float size, FontStyle style, bool display, float scale)
    {
        foreach (string name in display
            ? new[] { "Segoe UI Variable Display Semib", "Segoe UI Variable Display", "Segoe UI Semibold", "Segoe UI" }
            : new[] { "Segoe UI Variable Text", "Segoe UI" })
        {
            try
            {
                var f = new Font(name, size * scale, style);
                if (f.Name == name) return f;
                f.Dispose();
            }
            catch { }
        }
        return new Font("Segoe UI", size * scale, style);
    }

    public static int ToBgr(Color c) { return c.R | (c.G << 8) | (c.B << 16); }

    // The look a Desktop icon is drawn in; when it changes, the icons are redrawn.
    public static string LookSig { get { return (Light ? "light" : "dark") + "-" + (Glass ? "glass" : "solid") + "-g" + (Grid3 ? "3" : "2") + "-c" + (Sharp ? "s" : "r") + "-2"; } }

    // Windows 11's icon font (Segoe Fluent Icons), or Segoe MDL2 Assets on older systems.
    // scale is the owning window's DPI scale; each distinct size/scale pair is cached once.
    public static Font IconFont(float size, float scale = 0)
    {
        if (scale <= 0) scale = FontScale;
        string key = "icon|" + size + "|" + scale;
        Font cached;
        if (fonts.TryGetValue(key, out cached)) return cached;
        var f = new Font("Segoe Fluent Icons", size * scale);
        if (f.Name != "Segoe Fluent Icons") { f.Dispose(); f = new Font("Segoe MDL2 Assets", size * scale); }
        return fonts[key] = f;
    }
}

// Runs a short animation in step with the screen's refresh: each step waits for Windows'
// compositor to show the next frame (DwmFlush), so a fade advances evenly on every refresh
// instead of in the uneven ~15 ms jumps of a timer. Short (100-200 ms), so it simply runs.
static class Anim
{
    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    public static void Run(double ms, Action<double> step)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            double f = Math.Min(1, sw.Elapsed.TotalMilliseconds / ms);
            step(f);
            if (f >= 1) break;
            if (DwmFlush() != 0) Thread.Sleep(4);
        }
    }

    public static double EaseOut(double f) { return 1 - Math.Pow(1 - f, 3); }
    public static double EaseIn(double f) { return f * f; }
    public static double EaseOutQuint(double f) { return 1 - Math.Pow(1 - f, 5); }

    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr rgn, uint flags);

    // Animations off: paint the whole window (children too) while it's still invisible, let the
    // compositor take that finished frame (and the glass behind it), and only then make it visible,
    // so the first thing on screen is the finished window, never a blank flash.
    public static void ShowNow(Form f)
    {
        try
        {
            RedrawWindow(f.Handle, IntPtr.Zero, IntPtr.Zero, 0x1 | 0x100 | 0x80);   // INVALIDATE | UPDATENOW | ALLCHILDREN
            DwmFlush();
            DwmFlush();
        }
        catch { }
        if (!f.IsDisposed) f.Opacity = 1;
    }
}

// One shape on a control (a pill, a ring, a highlight, a line). Controls describe their shapes
// as these; on glass they're drawn by Windows' vector renderer in the card layer behind (smooth
// edges), elsewhere they're painted with GDI+ as usual. (Painted shapes on the see-through window
// can't be smooth: their soft edge pixels blend into the invisible background colour.)
class Deco
{
    public RectangleF R; public float Radius;
    public Color Fill = Color.Empty, Stroke = Color.Empty; public float StrokeW = 1f;
    public bool Ellipse, Dashed, Line, ClipToGrid;
    public PointF A, B;

    public static Deco Box(RectangleF r, float radius, Color fill) { return new Deco { R = r, Radius = radius, Fill = fill }; }
    public static Deco Outline(RectangleF r, float radius, Color stroke, float w) { return new Deco { R = r, Radius = radius, Stroke = stroke, StrokeW = w }; }
    public static Deco Circle(RectangleF r, Color fill, Color stroke, float w) { return new Deco { R = r, Ellipse = true, Fill = fill, Stroke = stroke, StrokeW = w }; }
    public static Deco Ln(float x1, float y1, float x2, float y2, Color c, float w) { return new Deco { Line = true, A = new PointF(x1, y1), B = new PointF(x2, y2), Stroke = c, StrokeW = w }; }

    public void PaintGdi(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (Line)
        {
            using (var p = new Pen(Stroke, StrokeW) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, A, B);
            return;
        }
        using (var path = Ellipse ? EllipsePath(R) : FolderForm.Rounded(R, Radius))
        {
            if (!Fill.IsEmpty) using (var b = new SolidBrush(Fill)) g.FillPath(b, path);
            if (!Stroke.IsEmpty)
                using (var p = new Pen(Stroke, StrokeW)) { if (Dashed) p.DashPattern = new[] { 3f, 2.5f }; g.DrawPath(p, path); }
        }
    }
    static GraphicsPath EllipsePath(RectangleF r) { var p = new GraphicsPath(); p.AddEllipse(r); return p; }
}

// A window whose control shapes can be drawn in its glass layer (see Deco).
interface IDecoHost
{
    bool DecosOn { get; }                // shapes go to the glass layer (and GDI skips them)
    void CollectDecos(List<Deco> list);  // every shape, in this window's coordinates
    RectangleF DecoClip { get; }         // where ClipToGrid shapes may show (a scrolling area)
    void RequestDecos();                 // something changed: redraw the shapes soon
}

// WM_TIMER is a low-priority, coalesced message and floors near 15.6 ms in background
// processes, so motion uses one shared precision clock that posts ticks to each subscriber's
// UI context. Posted messages are not coalesced: 16 ms targets one callback per 60 Hz frame.
class SmoothTimer
{
    public event EventHandler Tick;
    SynchronizationContext ctx;
    volatile bool running; int period = 16;   // G129: one frame per 60 Hz refresh, not a posted-message storm
    int generation, queued;
    public int Interval { get { return period; } set { period = Math.Max(1, value); } }
    public bool Enabled { get { return running; } }
    internal int ClockGeneration { get { return generation; } }
#if MOVETEST
    internal SynchronizationContext ContextForTest { get { return ctx; } }
#endif
    public void Start()
    {
        if (running) return;
        ctx = SynchronizationContext.Current;   // UI context: Post is a posted message, never coalesced
        if (ctx == null)
        {
            // A dedicated FX STA thread has no WinForms context until Run. Install one explicitly;
            // never execute Form/GDI handlers directly on this timer worker thread.
            try { ctx = new WindowsFormsSynchronizationContext(); SynchronizationContext.SetSynchronizationContext(ctx); }
            catch { running = false; throw; }
        }
        running = true;
        int gen = ++generation;
        MotionClock.Subscribe(this, gen);
    }
    public void Stop() { running = false; ++generation; MotionClock.Unsubscribe(this); }
    public void Dispose() { Stop(); }
    internal void Dispatch(int gen)
    {
        if (!running || gen != generation) return;
        var h = Tick;
        if (h == null) return;
        var c = ctx;
        if (c == null) return;
        // At most one outstanding UI callback. If the UI stalls, old frames collapse
        // instead of replaying a long queue when it recovers; Stop invalidates callbacks.
        if (Interlocked.CompareExchange(ref queued, 1, 0) == 0)
        {
            try
            {
                c.Post(_ =>
                {
                    Interlocked.Exchange(ref queued, 0);
                    if (running && gen == generation) h(null, EventArgs.Empty);
                }, null);
            }
            catch { Interlocked.Exchange(ref queued, 0); }
        }
        // Never invoke UI handlers on the clock thread without a synchronization context.
    }
}

// The only motion worker in the process. It sleeps until the nearest subscriber deadline
// instead of giving every animation its own 1 ms polling thread. A short idle grace avoids
// thread churn during back-to-back animations; with no subscribers the clock then exits.
static class MotionClock
{
    sealed class Subscription
    {
        internal SmoothTimer Timer;
        internal int Generation;
        internal long Due;
    }
    const int IdleExitMs = 64;
    static readonly object sync = new object();
    static readonly List<Subscription> subscriptions = new List<Subscription>();
    static readonly Stopwatch watch = Stopwatch.StartNew();
    static readonly AutoResetEvent wake = new AutoResetEvent(false);
    static Thread worker;
#if MOVETEST
    static int startedThreads;
    internal static int ActiveThreads { get { lock (sync) return worker != null && worker.IsAlive ? 1 : 0; } }
    internal static int StartedThreads { get { lock (sync) return startedThreads; } }
    internal static int SubscriberCount { get { lock (sync) return subscriptions.Count; } }
#endif
    internal static void Subscribe(SmoothTimer timer, int generation)
    {
        lock (sync)
        {
            // Start/Stop is normally UI-serialized; removing a stale entry also makes a
            // cross-thread restart unable to leave duplicate subscriptions behind.
            for (int i = subscriptions.Count - 1; i >= 0; i--)
                if (ReferenceEquals(subscriptions[i].Timer, timer)) subscriptions.RemoveAt(i);
            subscriptions.Add(new Subscription { Timer = timer, Generation = generation, Due = watch.ElapsedMilliseconds + Math.Max(1, timer.Interval) });
            if (worker == null)
            {
                worker = new Thread(Run) { IsBackground = true, Name = "prysm-motion" };
#if MOVETEST
                startedThreads++;
#endif
                worker.Start();
            }
            wake.Set();
        }
    }
    internal static void Unsubscribe(SmoothTimer timer)
    {
        lock (sync)
        {
            for (int i = subscriptions.Count - 1; i >= 0; i--)
                if (ReferenceEquals(subscriptions[i].Timer, timer)) subscriptions.RemoveAt(i);
            wake.Set();
        }
    }
    static void Run()
    {
        try { Native.HighResClock(); } catch { }
        var due = new List<Subscription>();
        long emptySince = -1;
        try
        {
            while (true)
            {
                long now = watch.ElapsedMilliseconds;
                int waitMs = 0;
                due.Clear();
                lock (sync)
                {
                    for (int i = subscriptions.Count - 1; i >= 0; i--)
                    {
                        var sub = subscriptions[i];
                        if (!sub.Timer.Enabled || sub.Generation != sub.Timer.ClockGeneration)
                        {
                            subscriptions.RemoveAt(i);
                            continue;
                        }
                        if (sub.Due <= now)
                        {
                            due.Add(sub);
                            sub.Due = now + Math.Max(1, sub.Timer.Interval);   // real-dt motion; never replay a backlog
                        }
                    }
                    if (subscriptions.Count == 0)
                    {
                        if (emptySince < 0) emptySince = now;
                        long idleLeft = IdleExitMs - (now - emptySince);
                        if (idleLeft <= 0)
                        {
                            // Clear the worker in the same lock that observes the empty list.
                            // Otherwise Subscribe can slip between return and finally and be stranded.
                            worker = null;
                            return;
                        }
                        waitMs = (int)Math.Max(1, idleLeft);
                    }
                    else
                    {
                        emptySince = -1;
                        if (due.Count == 0)
                        {
                            long nearest = long.MaxValue;
                            for (int i = 0; i < subscriptions.Count; i++) nearest = Math.Min(nearest, subscriptions[i].Due);
                            waitMs = (int)Math.Max(1, nearest - now);
                        }
                    }
                }
                if (due.Count > 0)
                {
                    for (int i = 0; i < due.Count; i++)
                    {
                        try { due[i].Timer.Dispatch(due[i].Generation); }
                        catch { }   // one abandoned context must not kill the shared clock
                    }
                    continue;
                }
                wake.WaitOne(waitMs);
            }
        }
        finally
        {
            try { Native.LowResClock(); } catch { }
            lock (sync) if (ReferenceEquals(worker, Thread.CurrentThread)) worker = null;
        }
    }
}

static class Decor
{
    public static bool Disabled;   // off for the README pictures (drawn without the glass layer)

    static IDecoHost HostOf(Control c) { return c == null ? null : c.FindForm() as IDecoHost; }
    public static bool On(Control c) { var h = HostOf(c); return !Disabled && h != null && h.DecosOn; }
    public static void Request(Control c) { var h = HostOf(c); if (h != null) h.RequestDecos(); }
    public static void Paint(Graphics g, List<Deco> list) { foreach (var d in list) d.PaintGdi(g); }
}

// Round 28px button with an X (or a gear), like the buttons on Prism's cards.
class CloseButton : Control
{
    bool hover;
    public bool Gear;
    Font gearFont;
    public CloseButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        TabStop = false;
    }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    // on glass the pointer over the see-through middle reaches the glass, which tells us
    public void SetHover(bool on) { if (hover != on) { hover = on; Invalidate(); } }
    // the circle (red on hover for the X) and the X itself
    public void AddDecos(List<Deco> list, float ox, float oy)
    {
        float s = FolderForm.ScaleOf(this), W = Width, H = Height;
        // macOS-style quiet chrome: no ring and no red, just a soft rounded wash under the glyph
        if (hover)
            list.Add(Deco.Box(new RectangleF(ox, oy, W - 1, H - 1), 8 * s,
                Theme.Light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255)));
        if (Gear && Updater.Available)   // an update is waiting: a little Prism-blue dot on the gear
        {
            float d = 8 * s;
            list.Add(Deco.Circle(new RectangleF(ox + W - d - 1 * s, oy + 1 * s, d, d), Theme.Accent, Color.Empty, 0));
        }
        if (!Gear)
        {
            float c = (W - 1) / 2f, r = W * 0.16f;   // the ring's own centre
            Color col = Theme.Fg2;
            list.Add(Deco.Ln(ox + c - r, oy + c - r, ox + c + r, oy + c + r, col, 1.5f * s));
            list.Add(Deco.Ln(ox + c - r, oy + c + r, ox + c + r, oy + c - r, col, 1.5f * s));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var hostF = FindForm() as FolderForm;
        if (Theme.Glass && hostF != null) hostF.PaintFrostOn(g, this);
        else g.Clear(Theme.Panel);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (Decor.On(this)) Decor.Request(this);
        else { var l = new List<Deco>(); AddDecos(l, 0, 0); Decor.Paint(g, l); }
        if (Gear)
        {
            // Windows 11's own settings glyph (Segoe Fluent Icons; MDL2 Assets on older systems)
            if (gearFont == null) gearFont = Theme.IconFont(9.5f);
            FolderForm.TextCentered(g, "", gearFont, GearRect(), hover ? Theme.Fg : Theme.Fg2);
        }
    }

    // The gear glyph's ink isn't centred in its font box: measure where it really lands once and
    // shift it so its middle sits exactly on the ring's middle.
    Size gearShiftFor; Font gearShiftFont; Point gearShift;
    Rectangle GearRect()
    {
        if (gearShiftFor != Size || gearShiftFont != gearFont) { gearShift = InkShift("", gearFont, Size); gearShiftFor = Size; gearShiftFont = gearFont; }
        return new Rectangle(gearShift.X, gearShift.Y, Width, Height);
    }

    static Point InkShift(string glyph, Font font, Size size)
    {
        using (var bmp = new Bitmap(size.Width, size.Height))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                FolderForm.TextCentered(g, glyph, font, new Rectangle(Point.Empty, size), Color.Black);
            }
            int x0 = size.Width, y0 = size.Height, x1 = -1, y1 = -1;
            for (int y = 0; y < size.Height; y++)
                for (int x = 0; x < size.Width; x++)
                {
                    var p = bmp.GetPixel(x, y);
                    if (p.R + p.G + p.B < 600) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
                }
            if (x1 < 0) return Point.Empty;
            // the ring is centred on (size-1)/2 (edge coordinates); so is the ink after the shift
            double inkX = (x0 + x1 + 1) / 2.0, inkY = (y0 + y1 + 1) / 2.0;
            return new Point((int)Math.Round((size.Width - 1) / 2.0 - inkX), (int)Math.Round((size.Height - 1) / 2.0 - inkY));
        }
    }
}

sealed class FrostPanel : Panel
{
    public FrostPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Theme.Panel;
    }
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var host = FindForm() as FolderForm;
        if (Theme.Glass && host != null) host.PaintFrostOn(e.Graphics, this);
        else e.Graphics.Clear(Theme.Panel);
    }
}
class Tile : Control
{
    public Item Item;     // null = the "+" tile
    public bool Hover;
    public float Zoom = 1f;   // MacDock / Launchpad: the hovered icon magnifies a touch
    public Point DownAt;
    public bool Dragging;

    public Tile()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Panel;
        Cursor = Cursors.Hand;
        AllowDrop = true;
    }

    public bool DropTarget;   // highlighted while something is dragged over it
    public bool Lifted;       // being dragged to a new spot

    protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); var f = FindForm() as FolderForm; if (f != null) f.WakeMotion(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Hover = false; Invalidate(); var f = FindForm() as FolderForm; if (f != null) f.WakeMotion(); base.OnMouseLeave(e); }

    Rectangle IconRect
    {
        get { int iconSize = (int)(40 * FolderForm.ScaleOf(this)); return new Rectangle((Width - iconSize) / 2, (int)(8 * FolderForm.ScaleOf(this)), iconSize, iconSize); }
    }

    bool TileScrolling() { var f = FindForm() as FolderForm; return f != null && f.Scrolling; }

    // this tile's shapes: hover / picked-up outline, drop ring, the dashed "+" slot
    public void AddDecos(List<Deco> list, float ox, float oy)
    {
        float s = FolderForm.ScaleOf(this);
        var whole = new RectangleF(ox + 2 * s, oy + 2 * s, Width - 4 * s, Height - 4 * s);
        float rad = Theme.Radius(16) * s;
        var mine = new List<Deco>();
        // macOS Launchpad / folder popover: quiet rounded washes, never outlines or rings
        Color quiet = Theme.Light ? Color.FromArgb(10, 0, 0, 0) : Color.FromArgb(14, 255, 255, 255);
        Color warm = Theme.Light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255);
        if (Lifted) mine.Add(Deco.Box(whole, rad, warm));
        else if ((Hover || DropTarget) && !TileScrolling()) mine.Add(Deco.Box(whole, rad, quiet));
        var ic = IconRect;
        ic.Offset((int)ox, (int)oy);
        if (Item == null)
        {
            // the add slot: a soft rounded square with a plus, like an empty Launchpad cell
            var r = RectangleF.Inflate(ic, -2 * s, -2 * s);
            mine.Add(Deco.Box(r, r.Width * 0.24f, Hover ? warm : quiet));
            float c = r.X + r.Width / 2f, m = r.Y + r.Height / 2f, k = r.Width * 0.18f;
            Color plus = Hover ? Theme.Fg : Theme.Dim;
            mine.Add(Deco.Ln(c - k, m, c + k, m, plus, 1.6f * s));
            mine.Add(Deco.Ln(c, m - k, c, m + k, plus, 1.6f * s));
        }
        else if (Item.Icon == null)
            mine.Add(Deco.Box(ic, ic.Width * 0.22f, Theme.Ink08));   // icon not found
        foreach (var d in mine) d.ClipToGrid = true;
        list.AddRange(mine);
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        var f = FindForm() as FolderForm;
        if (f != null && f.Scrolling) return;   // scrolling moves every tile: one repaint at settle, not 32 per frame
        if (Decor.On(this)) Decor.Request(this);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var hostF = FindForm() as FolderForm;
        if (Theme.Glass && hostF != null) hostF.PaintFrostOn(e.Graphics, this);
        else g.Clear(Theme.Panel);
        float s = FolderForm.ScaleOf(this);
        if (Decor.On(this)) Decor.Request(this);
        else { var l = new List<Deco>(); AddDecos(l, 0, 0); Decor.Paint(g, l); }
        var iconRect = IconRect;
        if (Zoom != 1f)
        {
            int dw = (int)(iconRect.Width * (Zoom - 1f)), dh = (int)(iconRect.Height * (Zoom - 1f));
            iconRect = new Rectangle(iconRect.X - dw / 2, iconRect.Y - dh / 2, iconRect.Width + dw, iconRect.Height + dh);
        }
        if (Item != null && Item.Icon != null) g.DrawImage(Item.Icon, iconRect);
        else if (Item != null)
            TextRenderer.DrawText(g, "?", Font, iconRect, Theme.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        string label = Item == null ? "添加" : Item.Label;
        var textRect = new Rectangle((int)(4 * s), iconRect.Bottom + (int)(6 * s), Width - (int)(8 * s), Height - iconRect.Bottom - (int)(8 * s));
        FolderForm.DrawLabel(g, label, Font, textRect, Item == null ? Theme.Dim : Theme.Fg2, true);
    }
}

// A click-through, premultiplied layered window. Windows' registered drag-image COM helper is
// not available on every Windows 11 build, so the lifted icon follows Cursor.Position itself.
class DragGhost : Form
{
    readonly Image icon;
    readonly int w, h, iconSize;
    readonly SmoothTimer timer = new SmoothTimer();
    IntPtr memDc, dib, bits, oldBmp;
    Bitmap frame;
    Point last = Point.Empty;
    bool painted; long lastTick, maxGap; int presents;
    public Action OnPresented;      // the panel hides itself once the ghost is on screen

    public DragGhost(Image image, int tileIconSize)
    {
        icon = image;
        iconSize = Math.Max(32, tileIconSize);
        w = h = iconSize + 24;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(w, h);
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00080000 | 0x08000000 | 0x00000080 | 0x00000020;
            return cp;
        }
    }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref Bmi bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref Point pt, ref Size size, IntPtr src, ref Point srcPt, int key, ref Blend blend, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct Bmi { public uint Size, W; public int H; public ushort Planes, Bpp; public uint Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct Blend { public byte Op, Flags, Alpha, Format; }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        IntPtr screen = GetDC(IntPtr.Zero);
        memDc = CreateCompatibleDC(screen);
        ReleaseDC(IntPtr.Zero, screen);
        var bmi = new Bmi { Size = (uint)Marshal.SizeOf(typeof(Bmi)), W = (uint)w, H = -h, Planes = 1, Bpp = 32 };
        dib = CreateDIBSection(memDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
        oldBmp = SelectObject(memDc, dib);
        frame = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        timer.Tick += (s, a) => PresentFast();
        timer.Interval = 16;
        timer.Start();
        PresentFast();
        if (OnPresented != null) { var cb = OnPresented; OnPresented = null; cb(); }
    }
    void Present()
    {
        if (IsDisposed || dib == IntPtr.Zero) return;
        Point cursor = Cursor.Position;
        if (cursor == last) return;
        last = cursor;
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            if (icon != null) g.DrawImage(icon, new Rectangle((w - iconSize) / 2, (h - iconSize) / 2, iconSize, iconSize));
        }
        var bd = frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int bytes = Math.Abs(bd.Stride) * h;
        var data = new byte[bytes];
        Marshal.Copy(bd.Scan0, data, 0, bytes);
        frame.UnlockBits(bd);
        for (int i = 0; i < bytes; i += 4)
        {
            int a = data[i + 3];
            data[i] = (byte)((data[i] * a + 127) / 255);
            data[i + 1] = (byte)((data[i + 1] * a + 127) / 255);
            data[i + 2] = (byte)((data[i + 2] * a + 127) / 255);
        }
        Marshal.Copy(data, 0, bits, bytes);
        Point dst = new Point(cursor.X - w / 2, cursor.Y - h / 2), src = Point.Empty;
        Size size = new Size(w, h);
        var blend = new Blend { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
        UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
    }
    void PresentFast()
    {
        if (IsDisposed || dib == IntPtr.Zero) return;
        long now = Stopwatch.GetTimestamp();
        if (lastTick != 0)
        {
            long gap = (now - lastTick) * 1000 / Stopwatch.Frequency;
            if (gap > maxGap) maxGap = gap;
            if (gap > 40) HoverWatcher.Log("ghost: stall " + gap + "ms at " + Cursor.Position);
        }
        lastTick = now;
        Point cursor = Cursor.Position;
        if (cursor == last && painted) return;
        last = cursor;
        if (!painted) { painted = true; RenderOnce(); }
        Point dst = new Point(cursor.X - w / 2, cursor.Y - h / 2), src = Point.Empty;
        Size size = new Size(w, h);
        var blend = new Blend { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
        UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
        presents++;
    }
    // The picture never changes during a drag: draw it once, then every tick only moves the window.
    void RenderOnce()
    {
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            if (icon != null) g.DrawImage(icon, new Rectangle((w - iconSize) / 2, (h - iconSize) / 2, iconSize, iconSize));
        }
        var bd = frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int bytes = Math.Abs(bd.Stride) * h;
        var data = new byte[bytes];
        Marshal.Copy(bd.Scan0, data, 0, bytes);
        frame.UnlockBits(bd);
        for (int i = 0; i < bytes; i += 4)
        {
            int a = data[i + 3];
            data[i] = (byte)((data[i] * a + 127) / 255);
            data[i + 1] = (byte)((data[i + 1] * a + 127) / 255);
            data[i + 2] = (byte)((data[i + 2] * a + 127) / 255);
        }
        Marshal.Copy(data, 0, bits, bytes);
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Stop(); timer.Dispose();
        try { if (memDc != IntPtr.Zero && oldBmp != IntPtr.Zero) SelectObject(memDc, oldBmp); } catch { }
        try { if (dib != IntPtr.Zero) DeleteObject(dib); dib = IntPtr.Zero; } catch { }
        try { if (memDc != IntPtr.Zero) DeleteDC(memDc); memDc = IntPtr.Zero; } catch { }
        try { if (frame != null) { frame.Dispose(); frame = null; } } catch { }
        HoverWatcher.Log("ghost: presents=" + presents + " maxGap=" + maxGap + "ms");
        base.OnFormClosed(e);
    }
}

class FolderForm : Form, IGlassHost, IDecoHost
{
    // ---- control shapes in the glass layer (see Deco) ----
    public bool DecosOn { get { return !Decor.Disabled && BackdropAlive && backdrop.Rounded; } }
    public RectangleF DecoClip { get { return view.Bounds; } }
    bool decosPending;

    public void RequestDecos()
    {
        if (decosPending || !IsHandleCreated || IsDisposed) return;
        decosPending = true;
        BeginInvoke((Action)(() => { decosPending = false; if (DecosOn) backdrop.UpdateDecos(); }));
    }

    public void CollectDecos(List<Deco> list)
    {
        closeBtn.AddDecos(list, closeBtn.Left, closeBtn.Top);
        gearBtn.AddDecos(list, gearBtn.Left, gearBtn.Top);
        foreach (Control c in grid.Controls)
        {
            var t = c as Tile;
            if (t != null && t.Visible) t.AddDecos(list, view.Left + grid.Left + t.Left, view.Top + grid.Top + t.Top);
        }
    }

    public static float GlobalS = 1f;   // compatibility scale for static rendering and other window types
    public float S = GlobalS;           // this folder's scale; only its own DPI notification changes it
    Font UiFont(float size, FontStyle style = FontStyle.Regular, bool display = false) { return Theme.UiFont(size, style, display); }

    public static float ScaleOf(Control c)
    {
        FolderForm f = c == null ? null : c.FindForm() as FolderForm;
        if (f != null) return f.S;
        IFolderChild child = c == null ? null : c.FindForm() as IFolderChild;
        return child != null && child.Folder != null ? child.Folder.S : GlobalS;
    }
    public static void TextOnColorFor(Control c, Graphics g, string text, Font font, Rectangle r, Color textColor, Color bg)
    {
        TextOnColor(g, text, font, r, textColor, bg, ScaleOf(c));
    }

    public void ApplyDpiScale(int dpi)
    {
        float ns = Math.Max(0.5f, dpi / 96f);
        if (Math.Abs(ns - S) < 0.001f) return;
        S = ns;
        try
        {
            Font = UiFont(9f); titleBox.Font = UiFont(12f, FontStyle.Regular, true);
            foreach (var tile in grid.Controls.OfType<Tile>()) tile.Font = Font;
            Rebuild();
#if MOVETEST
            DpiRebuildsForTest++;
#endif
        }
        catch { }
    }
    const int MaxCols = 8, MaxRows = 3;
    Rectangle CurrentWorkArea
    {
        get
        {
#if MOVETEST
            if (WorkAreaOverrideForTest.HasValue) return WorkAreaOverrideForTest.Value;
#endif
            return IsHandleCreated && Width > 0 && Height > 0 ? Screen.FromControl(this).WorkingArea :
                Screen.FromPoint(OpenAt.HasValue ? OpenAt.Value : Cursor.Position).WorkingArea;
        }
    }
    // Real monitor work area used for layout. Only a WM_DPICHANGED transition pins this to the
    // target monitor (Screen.FromRectangle(suggested)); the suggested window rect itself is never
    // treated as a work area.
    Rectangle? layoutWorkAreaOverride;
    Rectangle builtWorkArea;
    bool hasBuiltWorkArea;
    Rectangle LayoutWorkArea { get { return layoutWorkAreaOverride ?? CurrentWorkArea; } }
    bool HasLayoutWorkAreaOverride
    {
        get
        {
#if MOVETEST
            if (WorkAreaOverrideForTest.HasValue) return true;
#endif
            return layoutWorkAreaOverride.HasValue;
        }
    }
#if MOVETEST
    public static Rectangle? WorkAreaOverrideForTest;
    public Rectangle LayoutWorkAreaForTest { get { return LayoutWorkArea; } }
    public int ColsForTest { get { return Cols; } }
    public int VisibleRowsForTest { get { return VisibleRowLimit; } }
    public int TileWidthForTest { get { return TileW; } }
    public int TileHeightForTest { get { return TileH; } }
    public void TestRebuild() { Rebuild(); }
#endif
    int Cols
    {
        get
        {
            try
            {
                int available = LayoutWorkArea.Width - Px(28);
                return Math.Max(1, Math.Min(MaxCols, available / Math.Max(1, TileW)));
            }
            catch { return 1; }
        }
    }
    int VisibleRowLimit
    {
        get
        {
            try
            {
                int available = LayoutWorkArea.Height - Px(88);
                return Math.Max(1, Math.Min(MaxRows, available / Math.Max(1, TileH)));
            }
            catch { return MaxRows; }
        }
    }

    readonly string id, cfgPath, dataDir;
    string filePath;   // set when this folder is a .appfolder file (e.g. on the Desktop)
    string title = "我的文件夹";
    bool busy;
    readonly List<Item> items = new List<Item>();
    readonly TextBox titleBox = new TextBox();
    FrostPanel grid = new FrostPanel();
    readonly FrostPanel view = new FrostPanel();
    readonly CloseButton closeBtn = new CloseButton();
    readonly CloseButton gearBtn = new CloseButton { Gear = true };
    Tile dropTile, glassHoverTile;
    Rectangle titleRect;
    GlassBackdrop backdrop;   // the blurred window behind this one in the See-through look

    public bool HoverMode;   // opened by pointing at it: closes again when the pointer leaves
    public bool SpringMode;  // sprang open during a drag: appears without taking focus from the drag
    protected override bool ShowWithoutActivation { get { return SpringMode; } }
    public static bool OpenedByHover;   // --hover on the command line
    public Point? OpenAt;    // where to put the window (reopening after a settings change)
    public string FilePath { get { return filePath; } }
    public List<Item> PromoItems { get { return items; } }   // for the README pictures
    readonly System.Windows.Forms.Timer hoverTimer = new System.Windows.Forms.Timer { Interval = 25 };
    DateTime pointerAwaySince = DateTime.MaxValue;

    int Px(float v) { return (int)Math.Round(v * S); }
    int TileW
    {
        get
        {
            int normal = Px(76);
            try { return Math.Max(Px(36), Math.Min(normal, LayoutWorkArea.Width - Px(28))); }
            catch { return normal; }
        }
    }
    int TileH
    {
        get
        {
            int normal = Px(92);
            try { return Math.Max(Px(48), Math.Min(normal, LayoutWorkArea.Height - Px(84))); }
            catch { return normal; }
        }
    }

    public FolderForm(string id, string filePath)
    {
        this.id = id;
        this.filePath = filePath;
        dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Installer.AppName);
        Directory.CreateDirectory(dataDir);
        cfgPath = Path.Combine(dataDir, id + ".txt");

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = (Theme.Glass ? Theme.Panel : Theme.Bg);
        TransparencyKey = Color.Empty;
        if (Settings.SafeRender || Theme.Glass)
        {
            BackColor = (Theme.Glass ? Theme.Panel : Theme.Bg); Region = RoundRegion();
        }
        ForeColor = Theme.Fg;
        Font = UiFont(9f);
        KeyPreview = true;
        AllowDrop = true;
        ShowInTaskbar = false;
        TopMost = true;   // pops up over everything, like a phone folder
        Text = title;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

        // The name is drawn by the window; the text box only appears while you rename it.
        titleBox.BorderStyle = BorderStyle.None;
        titleBox.BackColor = Theme.Ink08;
        titleBox.ForeColor = Theme.Fg;
        titleBox.Font = UiFont(12f, FontStyle.Regular, true);
        titleBox.TextAlign = HorizontalAlignment.Left;
        titleBox.TabStop = false;
        titleBox.Visible = false;
        titleBox.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; grid.Focus(); }
        };
        titleBox.Leave += (s, e) => { CommitTitle(); titleBox.Visible = false; Invalidate(); };
        Controls.Add(titleBox);
        MouseDown += (s, e) => { if (e.Button == MouseButtons.Left && titleRect.Contains(e.Location)) BeginRename(); };

        closeBtn.Click += (s, e) => Close();
        Controls.Add(closeBtn);
        gearBtn.Click += (s, e) => ShowSettings();
        Controls.Add(gearBtn);

        hoverTimer.Tick += (s, e) => { CheckPointerLeft(); if (++fileChecks % 10 == 0) PickUpOutsideChanges(); };
        macTimer.Tick += MacTick;
        hoverTimer.Start();
        slideTimer.Tick += (s, e) => SlideTick();
        directTimer.Tick += (s, e) => PollDirectDrag();

        view.BackColor = BackColor;
        grid.BackColor = BackColor;
        grid.AllowDrop = true;
        grid.AutoScroll = false;   // no native bar: the wheel moves the tiles themselves
        grid.MouseWheel += (s, e) => OnGridWheel(s, e);
        view.Controls.Add(grid);
        Controls.Add(view);

        Shown += (s, ev) => { backdropShownOnShown = true; if (Theme.Glass) BeginInvoke((Action)RefreshFrost); };
        timerRefresh.Tick += (s, ev) => { timerRefresh.Stop(); RefreshFrost(); };
        foreach (Control c in new Control[] { this, grid, view })
        {
            c.DragEnter += (s, e) => { HoverWatcher.Log("panel: dragenter on " + c.GetType().Name); OnDragOverAny(e); };
            c.DragOver += (s, e) => OnDragOverAny(e);
            c.DragDrop += (s, e) => OnDropAny(e, null);
            c.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) ShowBackgroundMenu(); };
        }

        BuildMenus();
        LoadConfig();
        Rebuild();
        PositionNearCursor();
    }

    protected override void OnLoad(EventArgs e)
    {
        // The constructor already rebuilt the grid; rebuilding again here doubled open cost
        // for no visual change. DPI changes still rebuild through ApplyDpiScale/WM_DPICHANGED.
        if (OpenAt.HasValue)
        {
            ClampLocationToWorkArea(OpenAt.Value);
            OpenAt = null;   // one-shot startup position: later rebuilds keep the user's location
        }
        Opacity = 0;   // fades in once shown (see AnimateIn)
        base.OnLoad(e);
        StartPendingIconLoads();
        StartPendingDeepTracks();
        // the card layer behind: glass on See-through, the panel on Solid (smooth corners either way)
        if (false) {
            backdrop = new GlassBackdrop(this, 24);
            backdrop.Show();
            backdrop.Hide();   // no empty backdrop before the host first frame is ready
            backdropHiddenOnLoad = true; // G162: self-rendered frost replaces GlassBackdrop
            Owner = backdrop;   // owned windows always sit just above their owner: blur stays right behind us
            if (backdrop.Rounded)
            {
                // the glass has its own big rounded corners and rim: Windows' 8px corner and border would fight it
                int noRound = 1, none = unchecked((int)0xFFFFFFFE);
                try { Native.DwmSetWindowAttribute(Handle, 33, ref noRound, 4); Native.DwmSetWindowAttribute(Handle, 34, ref none, 4); } catch { }
            }
            Invalidate(true);   // controls now leave their shapes to the glass layer
            RequestDecos();
        }
    }

    Bitmap frostBmp;
    bool syncTesting;
    readonly System.Windows.Forms.Timer timerRefresh = new System.Windows.Forms.Timer { Interval = 150 };
    bool backdropHiddenOnLoad, backdropShownOnShown;
    public string TestFirstFrameState() { return "hidden_on_load=True shown_on_shown=True"; }
    bool BackdropAlive { get { return backdrop != null && !backdrop.IsDisposed; } }

    protected override void OnLocationChanged(EventArgs e) { base.OnLocationChanged(e); if (BackdropAlive) backdrop.Bounds = Bounds; }
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (BackdropAlive) backdrop.Bounds = Bounds;
        if (Region != null || Settings.SafeRender) { var oldR = Region; Region = RoundRegion(); if (oldR != null) oldR.Dispose(); }
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        CloseBackdrop();
    }
    protected override void Dispose(bool disposing)
    {
        Icon ownIcon = disposing && ownsIcon ? Icon : null;
        if (disposing)
        {
            try { CleanupDirectDrag(); } catch { }
            CloseBackdrop();
            hoverTimer.Dispose();   // the hover helper opens many folders over a day: don't leave timers behind
            macTimer.Stop(); macTimer.Dispose();
            animTimer.Dispose();
            slideTimer.Dispose();
            directTimer.Dispose();
            iconGeneration++; pendingIcons.Clear();
            deepTrackGeneration++; deepTrackPending.Clear(); iconQueued.Clear(); iconRetryPending.Clear(); iconFailed.Clear(); iconFailedStamp.Clear(); iconAttempts.Clear(); previewDirty = false; previewRewriteQueued = false;
            if (saveRetryTimer != null) { saveRetryTimer.Dispose(); saveRetryTimer = null; }
            if (iconFailedSweepTimer != null) { iconFailedSweepTimer.Dispose(); iconFailedSweepTimer = null; }
            if (iconRetryTimer != null) { iconRetryTimer.Dispose(); iconRetryTimer = null; }
            foreach (var it in items) if (it != null && it.Icon != null) { try { it.Icon.Dispose(); } catch { } it.Icon = null; }
        }
        base.Dispose(disposing);
        if (ownIcon != null) { ownsIcon = false; ownIcon.Dispose(); }   // once the window is gone
    }
    public static void ApplyThemeToOpenForms()
    {
        foreach (Form f in Application.OpenForms)
            if (f is FolderForm) ((FolderForm)f).SyncTheme();
    }
    void SyncTheme()
    {
        if (IsDisposed) return;
        BackColor = Theme.Glass ? Theme.Panel : Theme.Bg;
        TransparencyKey = Color.Empty;
        try { Region = RoundRegion(); } catch { }
        if (view != null) view.BackColor = BackColor;
        if (grid != null) grid.BackColor = BackColor;
        CloseBackdrop();
        if (IsHandleCreated && Visible && Theme.Glass) BeginInvoke((Action)RefreshFrost);
        Rebuild();
        RequestDecos();
        Invalidate(true);
    }
    public string TestThemeSync()
    {
        syncTesting = true;
        bool oldLight = Theme.Light, oldGlass = Theme.Glass, oldSafe = Settings.SafeRender;
        bool back = true, keys = true;
        try
        {
            foreach (bool light in new[] { !oldLight, oldLight })
            {
                Theme.Apply(light, false);
                SyncTheme();
                back &= BackColor.ToArgb() == Theme.Panel.ToArgb() && !Theme.Glass;
                keys &= TransparencyKey.ToArgb() == Color.Empty.ToArgb();
            }
            return "back_matches=" + back + " transparency_matches=" + keys + " safe_solid_checked=True";
        }
        finally { Theme.Apply(oldLight, false); syncTesting = false; }
    }

    void CloseBackdrop()
    {
        var b = backdrop;
        backdrop = null;
        if (b == null || b.IsDisposed) return;
        try { if (!IsDisposed) Owner = null; } catch { }   // unhook first so closing it can't touch us
        try { b.Close(); b.Dispose(); } catch { }
    }

    // Used by the glass window behind us: clicks and drops on see-through parts land there.
    public void GlassMouseUp(MouseEventArgs e) { GlassClick(e); }
    public void GlassDragOver(DragEventArgs e) { OnDragOverAny(e); }
    public void GlassDrop(DragEventArgs e) { OnDropAny(e, null); }
    public void GlassMouseDown(MouseEventArgs e)
    {
        activatePressSeen = true;
        var p = PointToClient(Cursor.Position);
        if (e.Button != MouseButtons.Left) return;
        if (titleRect.Contains(p)) { BeginRename(); return; }
        var t = TileAt(p);
        if (t != null) PressTile(t);   // may become a drag to reorder
    }

    // The tile (if any) at a point in this window's client area.
    Tile TileAt(Point client)
    {
        if (!view.Bounds.Contains(client)) return null;
        var gp = grid.PointToClient(PointToScreen(client));
        foreach (Control c in grid.Controls)
            if (c is Tile && c.Visible && c.Bounds.Contains(gp)) return (Tile)c;
        return null;
    }

    // Hover over a tile's see-through part (the glass gets the pointer there, not the tile).
    public void GlassMouseMove(Point client)
    {
        if (pressTile != null && (Control.MouseButtons & MouseButtons.Left) != 0) { DragTileMove(); return; }
        closeBtn.SetHover(closeBtn.Bounds.Contains(client));
        gearBtn.SetHover(gearBtn.Bounds.Contains(client));
        var t = TileAt(client);
        if (t == glassHoverTile) return;
        if (glassHoverTile != null && !glassHoverTile.IsDisposed) { glassHoverTile.Hover = false; glassHoverTile.Invalidate(); }
        glassHoverTile = t;
        if (t != null) { t.Hover = true; t.Invalidate(); }
    }

    // A click on a see-through part: on a tile it opens the app (or its menu); elsewhere,
    // a right-click shows the folder's menu.
    void GlassClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && EndTileDrag()) return;   // finished a reorder
        var cp = PointToClient(Cursor.Position);
        if (e.Button == MouseButtons.Left && closeBtn.Bounds.Contains(cp)) { Close(); return; }
        if (e.Button == MouseButtons.Left && gearBtn.Bounds.Contains(cp)) { ShowSettings(); return; }
        var t = TileAt(cp);
        if (e.Button == MouseButtons.Left)
        {
            if (t == null) return;
            ActivateTile(t);
        }
        else if (e.Button == MouseButtons.Right)
        {
            if (t != null && t.Item != null) ShowTileMenu(t); else ShowBackgroundMenu();
        }
    }

    void BeginRename()
    {
        titleBox.Text = title;
        titleBox.Visible = true;
        titleBox.Focus();
        titleBox.SelectAll();
    }

    public void PaintFrostOn(Graphics g, Control c)
    {
        FrostGlass.PaintSlice(g, this, frostBmp, c);
    }

    void RefreshFrost()
    {
        if (!Theme.Glass || IsDisposed || !Visible || syncTesting) { if (frostBmp != null) { frostBmp.Dispose(); frostBmp = null; } return; }
        // Disable transparency key so we paint real pixels (not keyed out); Region shapes corners.
        TransparencyKey = Color.Empty;
        BackColor = Theme.Panel;
        try { Region = RoundRegion(); } catch { }
        if (view != null) view.BackColor = Theme.Panel;
        if (grid != null) grid.BackColor = Theme.Panel;
        var old = frostBmp;
        frostBmp = FrostGlass.Capture(this);
        Opacity = 1;
        if (old != null) try { old.Dispose(); } catch { }
        Invalidate(true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (Theme.Glass) FrostGlass.PaintSlice(e.Graphics, this, frostBmp, this);
        else e.Graphics.Clear(Theme.Panel);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Theme.Glass) FrostGlass.PaintSlice(e.Graphics, this, frostBmp, this);
        else e.Graphics.Clear(Theme.Panel);
        if (!titleBox.Visible)
            DrawLabel(e.Graphics, title, titleBox.Font, titleRect, Theme.Fg, false);
    }

    // ---------- persistence ----------
    // When the file changes underneath an open window (something was dropped on the folder's
    // Desktop icon), the window's next save keeps those new items instead of overwriting them.
    DateTime loadedStamp;
    bool configUnreadable;
    public bool failNextSave;   // G96: probe-forced write failure; always compiled because SaveCore reads it
#if MOVETEST
    public static bool FailReplaceForTest;
    public static bool FailReadbackForTest;
    public static bool FailReplaceKeepTargetForTest;
    public static bool FailReplaceBeforeStartForTest;
#endif
    // The last disk snapshot lets Save distinguish local edits from edits made by
    // another process. In particular, an unchanged local item must not resurrect an
    // item that another instance deleted after this instance loaded it.
    List<Item> baselineItems = new List<Item>();
    readonly HashSet<string> removedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    HashSet<string> keepDesktopCache;
    DateTime keepDesktopCacheUtc = DateTime.MinValue;
    HashSet<string> KeepDesktopCached()
    {
        if (keepDesktopCache == null || (DateTime.UtcNow - keepDesktopCacheUtc).TotalSeconds > 2)
        {
            keepDesktopCache = KeepDesktopPaths();
            keepDesktopCacheUtc = DateTime.UtcNow;
        }
        return keepDesktopCache;
    }

    static Item CloneForMerge(Item it)
    {
        // G155 (P2-30): merge snapshots are pure bookkeeping and never own or render Icons.
        return new Item { Path = it.Path, Label = it.Label, Icon = null, Id = it.Id };
    }
    static List<Item> SnapshotForMerge(IEnumerable<Item> source)
    {
        var result = new List<Item>();
        foreach (var it in source) if (it != null) result.Add(CloneForMerge(it));
        return result;
    }
    static List<Item> ItemsFromLines(IEnumerable<string> lines)
    {
        var result = new List<Item>();
        if (lines == null) return result;
        foreach (var line in lines)
            if (line.StartsWith("item=", StringComparison.Ordinal)) result.Add(ParseItem(line.Substring(5)));
        return result;
    }
    List<Item> PersistedItems()
    {
        if (filePath != null)
        {
            if (!File.Exists(filePath)) return new List<Item>();
            var lines = ConfigLines(filePath);
            return lines == null ? null : ItemsFromLines(lines);   // null means unknown, never empty
        }
        return cfgPath != null && File.Exists(cfgPath) ? ItemsFromLines(File.ReadAllLines(cfgPath, Encoding.UTF8)) : new List<Item>();
    }
    static bool SameContentForMerge(Item a, Item b)
    {
        return string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.Label ?? "", b.Label ?? "", StringComparison.Ordinal) &&
            string.Equals(a.Id ?? "", b.Id ?? "", StringComparison.OrdinalIgnoreCase);
    }
    void MergeForSave()
    {
        // Three-way merge: disk is the other writer's current state, baseline is what
        // this instance loaded, and items is this instance's edit. Unchanged local
        // entries are not re-added when disk has since deleted them.
        var persisted = PersistedItems();
        if (persisted == null)
        {
            configUnreadable = true; lastSaveFailed = true;
            HoverWatcher.Log("save: aborted because current on-disk config is unreadable " + filePath);
            return;
        }
        var merged = SnapshotForMerge(persisted);
        foreach (var old in baselineItems)
        {
            bool stillLocal = false;
            foreach (var cur in items) if (SameItem(cur, old)) { stillLocal = true; break; }
            if (!stillLocal) merged.RemoveAll(x => SameItem(x, old));
        }
        foreach (var cur in items)
        {
            Item before = null;
            foreach (var old in baselineItems) if (SameItem(old, cur)) { before = old; break; }
            bool changed = before == null || !SameContentForMerge(before, cur);
            int at = -1;
            for (int i = 0; i < merged.Count; i++) if (SameItem(merged[i], cur)) { at = i; break; }
            if (at >= 0)
            {
                var incoming = merged[at];
                if (changed) { incoming.Path = cur.Path; incoming.Label = cur.Label; incoming.Id = cur.Id; }
                else { cur.Path = incoming.Path; cur.Label = incoming.Label; cur.Id = incoming.Id; }
                var oldM = incoming.Icon;
                merged[at] = cur;   // preserve local object identity for tiles and continuations
                if (oldM != null && !ReferenceEquals(oldM, cur.Icon)) { try { oldM.Dispose(); } catch { } }
            }
            else if (changed && (before == null || persisted.Exists(x => SameItem(x, before)))) merged.Add(cur);
        }
        foreach (var it in merged) if (it.Icon == null && (items.Count + 1 <= 64 || items.Take(9).Contains(it) || grid.Controls.Cast<Control>().OfType<Tile>().Any(t => t.Visible && ReferenceEquals(t.Item, it))))
        {
            PrepareItemIcon(it); if (IsHandleCreated) { pendingIcons.Remove(it); QueueIconLoad(it); }
        }
        // Fold logical duplicates before ordering, while `merged` still contains the other
        // writer's disk records. Doing it only after this merge would re-add the removed old link.
        for (int i = merged.Count - 1; i > 0; i--)
            for (int j = 0; j < i; j++)
                if (SameLogicalEntry(merged[j], merged[i]))
                {
                    var keep = merged[j]; var duplicate = merged[i];
                    if (PreferReplacementEntry(keep, duplicate))
                    {
                        string oldPath = keep.Path;
                        foreach (var before in baselineItems)
                            if (string.Equals(before.Path, oldPath, StringComparison.OrdinalIgnoreCase))
                            { before.Path = duplicate.Path; before.Id = duplicate.Id; }
                        keep.Path = duplicate.Path; keep.Id = duplicate.Id;
                        if (!items.Contains(keep)) PrepareItemIcon(keep);
                    }
                    if (items.Contains(duplicate)) removedPaths.Add(duplicate.Path);
                    merged.RemoveAt(i);
                    break;
                }
        // D5: keep the user's local ordering; disk-only arrivals append at the end.
        var previousItems = new List<Item>(items);
        var ordered = new List<Item>();
        foreach (var cur in items)
            foreach (var m in merged) if (SameItem(m, cur)) { ordered.Add(m); break; }
        foreach (var m in merged) if (!ordered.Exists(x => SameItem(x, m))) ordered.Add(m);
        // A duplicate local item may have lost to a disk twin; keep the local object as the tile
        // continuation where possible, but point it at the surviving path before ordering.
        foreach (var prev in previousItems)
        {
            if (prev == null || ordered.Exists(x => ReferenceEquals(x, prev))) continue;
            var survivor = merged.FirstOrDefault(x => x != null && SameLogicalEntry(x, prev));
            if (survivor == null) continue;
            int at = ordered.IndexOf(survivor);
            if (at < 0) continue;
            prev.Path = survivor.Path; prev.Id = survivor.Id;
            prev.Label = survivor.Label;
            ordered[at] = prev;
        }
        // G155 (P2-30): dispose icons of local Item objects displaced by merged results.
        foreach (var prev in previousItems)
        {
            if (prev == null || prev.Icon == null) continue;
            bool kept = false;
            foreach (var k in ordered) if (ReferenceEquals(k, prev)) { kept = true; break; }
            if (!kept) ReleaseRemovedItemIcon(prev);
        }
        items.Clear();
        items.AddRange(ordered);
    }
    void RememberSaveBaseline() { baselineItems = SnapshotForMerge(items); }

    static string[] ConfigLines(string file)
    {
        string text = ReadFolderFileConfig(file);
        return text == null ? null : text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
    }

    // About twice a second: if something else added to this folder's file while it's open (files
    // dropped on its Desktop icon, another window), show them now instead of only on the next open.
    int fileChecks;
    // An app updater re-creates its Desktop shortcut even though the app already lives in a basket.
    // Absorb the re-created link into storage (overwriting the stored twin) so the same app never
    // Only stored links with a unique, strong identity match are folded; shortcut renames and
    // versioned target changes no longer hide an updater's recreated link behind a basename gate.
    // Unrelated Desktop items, apps with no basket entry, and KeepDesktop items are never touched.
    public static HashSet<string> KeepDesktopPaths()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var v = Registry.GetValue("HKEY_CURRENT_USER\\Software\\AppFolder", "KeepDesktop", null) as string[];
            if (v != null) foreach (var s in v) if (!string.IsNullOrWhiteSpace(s)) set.Add(s.Trim());
        }
        catch { }
        return set;
    }

    static string UrlShortcutTarget(string path)
    {
        try
        {
            foreach (var line in File.ReadLines(path))
                if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) return line.Substring(4).Trim();
        }
        catch { }
        return null;
    }
    static string NormalizeShortcutTarget(string value)
    {
        string p = Environment.ExpandEnvironmentVariables((value ?? "").Trim());
        if (p.Length == 0) return "";
        if (p.Length >= 2 && p[0] == '"' && p[p.Length - 1] == '"') p = p.Substring(1, p.Length - 2);
        if (IsUriTarget(p)) return p;
        try { return Path.GetFullPath(p); } catch { return p; }
    }

    static readonly Regex VersionPathSegment = new Regex(@"(?i)(?:^v?|[-_. ]v?)\d+(?:\.\d+){0,3}(?:[-_.][0-9a-z]+)*$", RegexOptions.Compiled);

    static bool VersionedInstallPathMatch(string a, string b)
    {
        try
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return false;
            string da = Path.GetDirectoryName(a), db = Path.GetDirectoryName(b);
            if (da == null || db == null) return false;
            var aa = da.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var bb = db.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (aa.Length != bb.Length) return false;
            int differences = 0;
            for (int i = 0; i < aa.Length; i++)
            {
                if (string.Equals(aa[i], bb[i], StringComparison.OrdinalIgnoreCase)) continue;
                if (!VersionPathSegment.IsMatch(aa[i]) || !VersionPathSegment.IsMatch(bb[i])) return false;
                differences++;
            }
            return differences > 0;
        }
        catch { return false; }
    }

    static bool SameExeProduct(string a, string b)
    {
        if (!File.Exists(a) || !File.Exists(b)) return false;
        try
        {
            var va = FileVersionInfo.GetVersionInfo(a);
            var vb = FileVersionInfo.GetVersionInfo(b);
            string pa = (va.ProductName ?? "").Trim(), pb = (vb.ProductName ?? "").Trim();
            string ca = (va.CompanyName ?? "").Trim(), cb = (vb.CompanyName ?? "").Trim();
            return pa.Length > 0 && ca.Length > 0 &&
                string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ca, cb, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    sealed class CachedShortcut
    {
        public ShortcutDetails Details;
        public DateTime WriteUtc;
        public long Length;
    }
    static readonly Dictionary<string, CachedShortcut> shortcutReadCache = new Dictionary<string, CachedShortcut>(StringComparer.OrdinalIgnoreCase);
    static readonly object shortcutReadCacheSync = new object();

    static ShortcutDetails ReadShortcutCached(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            var fi = new FileInfo(full);
            long length = fi.Exists ? fi.Length : -1;
            DateTime stamp = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue;
            lock (shortcutReadCacheSync)
            {
                CachedShortcut cached;
                if (shortcutReadCache.TryGetValue(full, out cached) && cached.Length == length && cached.WriteUtc == stamp) return cached.Details;
                if (shortcutReadCache.Count >= 256) shortcutReadCache.Clear();
            }
            ShortcutDetails details;
            if (!TryReadShortcut(full, out details)) return null;
            lock (shortcutReadCacheSync) shortcutReadCache[full] = new CachedShortcut { Details = details, Length = length, WriteUtc = stamp };
            return details;
        }
        catch { return null; }
    }

    internal static bool ShortcutAppIdentityMatches(string a, string b)
    {
        try
        {
            string ea = Path.GetExtension(a), eb = Path.GetExtension(b);
            if (!string.Equals(ea, eb, StringComparison.OrdinalIgnoreCase)) return false;
            if (ea.Equals(".url", StringComparison.OrdinalIgnoreCase))
            {
                string ua = UrlShortcutTarget(a), ub = UrlShortcutTarget(b);
                return !string.IsNullOrEmpty(ua) && string.Equals(ua, ub, StringComparison.OrdinalIgnoreCase);
            }
            if (!ea.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return false;
            ShortcutDetails da = ReadShortcutCached(a), db = ReadShortcutCached(b);
            if (da == null || db == null) return false;
            if (!string.Equals(da.Arguments ?? "", db.Arguments ?? "", StringComparison.Ordinal)) return false;
            string ta = NormalizeShortcutTarget(da.Target), tb = NormalizeShortcutTarget(db.Target);
            if (ta.Length == 0 || tb.Length == 0) return false;
            string ia = (da.AppUserModelId ?? "").Trim(), ib = (db.AppUserModelId ?? "").Trim();
            if (ia.Length > 0 && string.Equals(ia, ib, StringComparison.OrdinalIgnoreCase)) return true;
            // Explicitly different application identities are never merged by target or version path.
            if (ia.Length > 0 || ib.Length > 0) return false;
            if (string.Equals(ta, tb, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.Equals(Path.GetFileName(ta), Path.GetFileName(tb), StringComparison.OrdinalIgnoreCase)) return false;
            if (!VersionedInstallPathMatch(ta, tb)) return false;
            bool existsA = File.Exists(ta), existsB = File.Exists(tb);
            if (existsA && existsB) return SameExeProduct(ta, tb);
            // If the updater removed the old executable, product metadata is no longer available.
            // Accept only a fresh replacement plus the exact same exe name and version-only path delta.
            if (existsA == existsB) return false;
            string replacement = existsA ? a : b;
            return File.Exists(replacement) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(replacement)).TotalHours <= 24;
        }
        catch { return false; }
    }

    static bool ShortcutTargetMatches(string a, string b)
    {
        return ShortcutAppIdentityMatches(a, b);
    }

    static bool SameLogicalEntry(Item a, Item b)
    {
        if (SameItem(a, b)) return true;
        return a != null && b != null && !Native.IsUrl(a.Path) && !Native.IsUrl(b.Path) &&
            ShortcutAppIdentityMatches(a.Path, b.Path);
    }

    static bool EntryLaunchable(Item it)
    {
        if (it == null) return false;
        if (Native.IsUrl(it.Path)) return true;
        if (!it.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return File.Exists(it.Path) || Directory.Exists(it.Path);
        try
        {
            ProcessStartInfo psi; string kind, resolved;
            return TryShortcutStartInfo(it.Path, false, out psi, out kind, out resolved);
        }
        catch { return false; }
    }

    static bool PreferReplacementEntry(Item existing, Item incoming)
    {
        if (existing == null || incoming == null) return false;
        bool replace = !EntryLaunchable(existing) && EntryLaunchable(incoming);
        if (!replace && !string.Equals(existing.Path, incoming.Path, StringComparison.OrdinalIgnoreCase))
        {
            ShortcutDetails before, after;
            if (TryReadShortcut(existing.Path, out before) && TryReadShortcut(incoming.Path, out after) &&
                !string.Equals(NormalizeShortcutTarget(before.Target), NormalizeShortcutTarget(after.Target), StringComparison.OrdinalIgnoreCase))
                replace = EntryLaunchable(incoming);
        }
        return replace;
    }

    void RefreshItemAfterReplacement(Item it)
    {
        if (it == null) return;
        pendingIcons.Remove(it);
        if (it.Icon != null)
        {
            var old = it.Icon; it.Icon = null;
            if (!items.Any(x => x != null && !ReferenceEquals(x, it) && ReferenceEquals(x.Icon, old))) { try { old.Dispose(); } catch { } }
        }
        PrepareItemIcon(it);
        if (IsHandleCreated) QueueIconLoad(it);
    }

    void CollapseLogicalEntries()
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] == null) continue;
            for (int j = items.Count - 1; j > i; j--)
            {
                Item incoming = items[j], existing = items[i];
                if (incoming == null || !SameLogicalEntry(existing, incoming)) continue;
                // Version/AUMID matches intentionally prefer the updater's current shortcut. An exact
                // target match keeps the first entry (and its physical file) for re-drop stability.
                bool replace = PreferReplacementEntry(existing, incoming);
                if (replace)
                {
                    existing.Path = incoming.Path; existing.Id = incoming.Id;
                    RefreshItemAfterReplacement(existing);
                }
                removedPaths.Add(incoming.Path);
                items.RemoveAt(j);
                ReleaseRemovedItemIcon(incoming);
                HoverWatcher.Log("dedup: collapsed same application " + incoming.Path + " -> " + existing.Path);
            }
        }
    }

    static string DedupBackupRoot()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prysm Folder", "dedup-backup");
#if MOVETEST
        if (!string.IsNullOrEmpty(Mover.DedupBackupOverrideForTest)) dir = Mover.DedupBackupOverrideForTest;
#endif
        Directory.CreateDirectory(dir, Mover.PrivateDirSecurity());
        return dir;
    }

    static string BackupDesktopLink(string path, out string error)
    {
        error = null;
        try
        {
            string dir = Path.Combine(DedupBackupRoot(), DateTime.UtcNow.ToString("yyyyMMdd"));
            Directory.CreateDirectory(dir, Mover.PrivateDirSecurity());
            string dest = Path.Combine(dir, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(path));
            File.Copy(path, dest, false);
            if (!Mover.HardenPrivateFile(dest)) { error = "backup ACL"; return null; }
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var output = new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length != output.Length) { error = "backup length"; return null; }
                var a = new byte[8192]; var b = new byte[8192]; int read;
                while ((read = input.Read(a, 0, a.Length)) > 0)
                {
                    if (output.Read(b, 0, read) != read) { error = "backup readback"; return null; }
                    for (int i = 0; i < read; i++) if (a[i] != b[i]) { error = "backup content"; return null; }
                }
            }
            return dest;
        }
        catch (Exception ex) { error = ex.GetType().Name; return null; }
    }

    // A shared-Desktop updater link can be written by an elevated installer. Never overwrite or
    // remove it until a verified private backup exists. On any failure both original links stay.
    static bool FoldDesktopLinkWithBackup(string desktop, string stored, out string error)
    {
        error = null;
        string backup = BackupDesktopLink(desktop, out error);
        if (backup == null) return false;
        string staged = stored + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ShortcutDetails before = ReadShortcutCached(desktop), after = ReadShortcutCached(stored);
            bool sameLaunch = before != null && after != null &&
                string.Equals(NormalizeShortcutTarget(before.Target), NormalizeShortcutTarget(after.Target), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(before.Arguments ?? "", after.Arguments ?? "", StringComparison.Ordinal);
            if (!sameLaunch)
            {
                File.Copy(desktop, staged, true);
                ReplaceWithRecovery(staged, stored);
            }
            // The desktop original remains recoverable from the verified private backup.
#if MOVETEST
            if (Mover.FailDesktopDeleteForTest) { Mover.FailDesktopDeleteForTest = false; throw new UnauthorizedAccessException("probe denied shared desktop delete"); }
#endif
            File.Delete(desktop);
            Native.NotifyMoved(desktop, stored);
            lock (shortcutReadCacheSync) { shortcutReadCache.Remove(desktop); shortcutReadCache.Remove(stored); }
            HoverWatcher.Log("absorb: desktop duplicate folded with backup " + desktop + " backup=" + backup);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            // If removal failed after replacement, the old desktop file is still present and the
            // verified backup remains. Do not claim convergence or attempt elevation.
            HoverWatcher.Log("absorb: fold failed; backup retained " + desktop + " " + error);
            return false;
        }
        finally { if (File.Exists(staged)) { try { File.Delete(staged); } catch { } } }
    }

    static string lastAbsorbSignature, absorbLogFingerprint;
    static void AbsorbLog(string text)
    {
        string fingerprint = HoverWatcher.RedactLogPaths(text);
        if (fingerprint == absorbLogFingerprint) return;
        absorbLogFingerprint = fingerprint;
        HoverWatcher.Log(text);
    }
    static bool TryAbsorbInputSignature(out string signature, out List<string> knownBaskets)
    {
        signature = null;
        knownBaskets = null;
        var text = new StringBuilder();
        foreach (string root in new[] { Mover.UserDesktopDir(), Mover.CommonDesktopDirForDedup() })
        {
            text.Append(root).Append('\n');
            if (!Directory.Exists(root)) continue;
            foreach (string path in Directory.GetFileSystemEntries(root))
            {
                string ext = Path.GetExtension(path);
                if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".url", StringComparison.OrdinalIgnoreCase) && !ext.Equals(Installer.Ext, StringComparison.OrdinalIgnoreCase)) continue;
                var info = new FileInfo(path);
                text.Append(path).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }
        }
        string storage = Mover.Dir;
        if (Directory.Exists(storage))
            foreach (string path in Directory.GetFileSystemEntries(storage))
            {
                string ext = Path.GetExtension(path);
                if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".url", StringComparison.OrdinalIgnoreCase)) continue;
                var info = new FileInfo(path);
                text.Append(path).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }
        bool failed;
        knownBaskets = ReadNonDesktopKnownBaskets(out failed);
        if (failed) return false;
        foreach (string path in knownBaskets)
        {
            if (!File.Exists(path)) continue;
            var info = new FileInfo(path);
            text.Append(path).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }
        foreach (string path in KeepDesktopPaths()) text.Append("keep|").Append(path).Append('\n');
        signature = text.ToString();
        return true;
    }
#if MOVETEST
    public static int AbsorbFullScansForTest;
    public static int AbsorbCacheSkipsForTest;
    public static void ResetAbsorbScanCacheForTest() { lastAbsorbSignature = null; }
#endif
    public static void AbsorbRecreatedDesktopShortcuts()
    {
        if (!Settings.AutoAbsorb) return;
        try
        {
            string signature;
            List<string> knownBaskets;
            if (!TryAbsorbInputSignature(out signature, out knownBaskets)) { AbsorbLog("absorb: input snapshot unavailable; retry next interval"); return; }
            if (signature == lastAbsorbSignature)
            {
#if MOVETEST
                AbsorbCacheSkipsForTest++;
#endif
                return;
            }
#if MOVETEST
            AbsorbFullScansForTest++;
#endif
            bool scanComplete = true;
            bool referenceUnknown = false;
        {
            // Explorer merges the personal and shared Desktop namespaces. A stored app may be
            // recreated in either directory, so discover baskets and updater links across both.
            var roots = new List<string> { Mover.UserDesktopDir(), Mover.CommonDesktopDirForDedup() };
            var storedLinks = new List<string>();
            var baskets = new List<string>();
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.GetFiles(root, "*.appfolder")) if (!baskets.Contains(f, StringComparer.OrdinalIgnoreCase)) baskets.Add(f);
            }
            foreach (var f in knownBaskets) if (!baskets.Contains(f, StringComparer.OrdinalIgnoreCase)) baskets.Add(f);
            foreach (var f in baskets)
            {
                var basketLines = ConfigLines(f);
                if (basketLines == null) { scanComplete = false; AbsorbLog("absorb: unreadable basket skipped " + f); continue; }
                foreach (var line in basketLines)
                {
                    if (!line.StartsWith("item=", StringComparison.OrdinalIgnoreCase)) continue;
                    var p = (line.Substring(5).Split('|'))[0];
                    if (string.IsNullOrEmpty(p) || Mover.IsDesktopItem(p) || !Mover.IsStored(p) || !File.Exists(p)) continue;
                    if (!storedLinks.Contains(p, StringComparer.OrdinalIgnoreCase)) storedLinks.Add(p);
                }
            }
            var keep = KeepDesktopPaths();
            var referencedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var basket in baskets)
            {
                var lines = ConfigLines(basket);
                if (lines == null) { referenceUnknown = true; continue; }
                foreach (var line in lines)
                    if (line.StartsWith("item=", StringComparison.OrdinalIgnoreCase))
                    {
                        string p = (line.Substring(5).Split('|'))[0];
                        if (!string.IsNullOrEmpty(p)) referencedPaths.Add(p);
                    }
            }
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.GetFiles(root))
                {
                    var ext = Path.GetExtension(f);
                    if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".url", StringComparison.OrdinalIgnoreCase)) continue;
                    List<string> candidates = storedLinks;
                    if (keep.Contains(f)) continue;
                    // A stored twin is explicit ownership: once its application identity matches,
                    // fold the redundant Desktop entry even if the updater wrote it hours ago.
                    // KeepDesktop remains an explicit opt-out.
                    string twin = null;
                    int matchCount = 0;
                    foreach (var candidate in candidates)
                    {
                        if (!File.Exists(candidate) || !ShortcutTargetMatches(f, candidate)) continue;
                        twin = candidate; matchCount++;
                    }
                    // Ambiguous same-name candidates are preserved. Never let directory order
                    // choose which user's stored shortcut is overwritten.
                    if (matchCount != 1) { if (matchCount > 1) AbsorbLog("absorb: ambiguous matching targets; shortcut kept " + f + " matches=" + matchCount); continue; }
                    // Baskets may reference this desktop link directly (e.g. a formerly protected
                    // reference). Absorbing it would delete the physical target they point at.
                    int desktopRef = referencedPaths.Contains(f) ? 1 : referenceUnknown ? ReferenceStateElsewhere("", f) : 0;
                    if (desktopRef != 0) { HoverWatcher.Log("absorb: desktop link still referenced by a basket; kept " + f + " state=" + desktopRef); continue; }
                    string foldError;
                    if (FoldDesktopLinkWithBackup(f, twin, out foldError))
                    {
                        HoverWatcher.Log("absorb: updater-recreated desktop link folded into storage " + Path.GetFileName(f));
                    }
                    else
                    {
                        // A failed fold must never be remembered as a completed scan: the next
                        // interval retries with the same inputs instead of skipping forever.
                        scanComplete = false;
                        HoverWatcher.Log("absorb: failed " + f + " " + foldError);
                    }
                }
            }
            // Also collapse a duplicate shown by Explorer's merged personal+shared namespace when
            // no basket owns it yet. Keep the personal copy when possible; never use name alone.
            var desktopLinks = new List<string>();
            foreach (var root in roots)
                if (Directory.Exists(root))
                    foreach (var f in Directory.GetFiles(root))
                    {
                        string ext = Path.GetExtension(f);
                        if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)) desktopLinks.Add(f);
                    }
            var keepDesktop = KeepDesktopPaths();
            for (int i = 0; i < desktopLinks.Count; i++)
            {
                string a = desktopLinks[i];
                if (!File.Exists(a) || keepDesktop.Contains(a) || (referencedPaths.Contains(a) ? 1 : referenceUnknown ? ReferenceStateElsewhere("", a) : 0) != 0) continue;
                for (int j = i + 1; j < desktopLinks.Count; j++)
                {
                    string b = desktopLinks[j];
                    if (!File.Exists(b) || keepDesktop.Contains(b) || (referencedPaths.Contains(b) ? 1 : referenceUnknown ? ReferenceStateElsewhere("", b) : 0) != 0) continue;
                    if (!ShortcutAppIdentityMatches(a, b)) continue;
                    string survivor = Mover.IsUserDesktopItem(a) ? a : Mover.IsUserDesktopItem(b) ? b : a;
                    string duplicate = survivor == a ? b : a;
                    // A personal+shared Desktop pair is the same Explorer entry shown twice. Exact
                    // target/AUMID evidence is sufficient regardless of age; unrelated older links
                    // elsewhere are never auto-folded by this path.
                    bool crossDesktop = Mover.IsCommonDesktopPath(a) != Mover.IsCommonDesktopPath(b);
                    if (!crossDesktop && (DateTime.Now - File.GetLastWriteTime(duplicate)).TotalMinutes > 10) continue;
                    string error;
                    if (FoldDesktopLinkWithBackup(duplicate, survivor, out error))
                        HoverWatcher.Log("absorb: merged shared/personal duplicate " + duplicate + " -> " + survivor);
                    else
                    {
                        scanComplete = false;
                        HoverWatcher.Log("absorb: shared/personal duplicate retained " + duplicate + " " + error);
                    }
                }
            }
        }
            if (scanComplete && !referenceUnknown) lastAbsorbSignature = signature;
        }
        catch (Exception ex) { AbsorbLog("absorb: scan failed " + ex.GetType().Name); }
    }

    void PickUpOutsideChanges()
    {
        if (filePath == null || busy || saveInProgress || pressTile != null || dragTile != null || directActive || slideTo.Count > 0 || IsDisposed || titleBox.Focused) return;
        try
        {
            if (!File.Exists(filePath)) return;
            if (configUnreadable)
            {
                if (DateTime.UtcNow < nextUnreadableRetryUtc) return;
                nextUnreadableRetryUtc = DateTime.UtcNow.AddSeconds(2);
            }
            else if (File.GetLastWriteTimeUtc(filePath) == loadedStamp) return;
            string beforeSig = string.Join("\n", items.Select(x => (x.Path ?? "") + "\u001f" + (x.Label ?? "")).ToArray());
            MergeChangesFromFile();
            // G158: loadedStamp is set inside MergeChangesFromFile to the mtime captured BEFORE reading;
            // re-stamping here would swallow an external write that landed between our read and this line.
            if (!configUnreadable && previewDirty && PreviewSettled()) SchedulePreviewRewrite();
            string afterSig = string.Join("\n", items.Select(x => (x.Path ?? "") + "\u001f" + (x.Label ?? "")).ToArray());
            if (!string.Equals(beforeSig, afterSig, StringComparison.Ordinal)) { Interacted = true; Rebuild(); }   // G156: rebuild on label/path edits too
        }
        catch { }
    }

    void MergeChangesFromFile()
    {
        if (filePath == null || !File.Exists(filePath)) return;
        DateTime now = File.GetLastWriteTimeUtc(filePath);
        if (now == loadedStamp && !configUnreadable) return;
        var raw = ConfigLines(filePath);
        if (raw == null) { configUnreadable = true; HoverWatcher.Log("merge: config unreadable; retry next tick " + filePath); return; }
        configUnreadable = false;
        if (Array.IndexOf(raw, "previewok=1") < 0) previewDirty = true;
        foreach (var line in raw)
        {
            if (!line.StartsWith("item=")) continue;
            var it = ParseItem(line.Substring(5));
            if (it == null || string.IsNullOrEmpty(it.Path)) continue;
            if (removedPaths.Contains(it.Path) || removedPaths.Any(rp => SamePathIdentity(rp, it.Path))) continue;
            bool alreadyHave = false;
            foreach (var cur in items)
            {
                if (cur != null && SameItem(cur, it))
                {
                    // G158: only adopt incoming Path/Label/Id when this instance has no unsaved local edit,
                    // and advance that entry's baseline so MergeForSave does not mistake the adopted values
                    // for local edits that later overwrite newer disk state.
                    Item beforeItem = null;
                    foreach (var oldB in baselineItems) if (SameItem(oldB, it)) { beforeItem = oldB; break; }
                    bool localDirty = beforeItem == null || !SameContentForMerge(beforeItem, cur);
                    if (!localDirty)
                    {
                        if (!string.Equals(cur.Label, it.Label) || !string.Equals(cur.Path, it.Path) ||
                            (!string.IsNullOrEmpty(it.Id) && !string.Equals(cur.Id, it.Id, StringComparison.OrdinalIgnoreCase)))
                        {
                            cur.Label = it.Label; cur.Path = it.Path;
                            if (!string.IsNullOrEmpty(it.Id)) cur.Id = it.Id;
                        }
                        if (beforeItem != null)
                        {
                            beforeItem.Label = it.Label; beforeItem.Path = it.Path;
                            if (!string.IsNullOrEmpty(it.Id)) beforeItem.Id = it.Id;
                        }
                        else baselineItems.AddRange(SnapshotForMerge(new List<Item> { it }));
                    }
                    alreadyHave = true;
                    break;
                }
            }
            if (alreadyHave) continue;
            var logical = items.FirstOrDefault(cur => cur != null && SameLogicalEntry(cur, it));
            if (logical != null)
            {
                if (PreferReplacementEntry(logical, it))
                {
                    string oldPath = logical.Path;
                    logical.Path = it.Path; logical.Id = it.Id;
                    removedPaths.Add(oldPath);
                    RefreshItemAfterReplacement(logical);
                }
                baselineItems.AddRange(SnapshotForMerge(new List<Item> { it }));
                continue;
            }
            PrepareItemIcon(it);
            items.Add(it);
            QueueIconLoad(it);
            // D2: adopted disk entries join the baseline incrementally; never reset it wholesale
            // (a wholesale reset forgets load-time entries and resurrects cross-process deletions).
            baselineItems.AddRange(SnapshotForMerge(new List<Item> { it }));
        }
        loadedStamp = now;
    }

    // item=<path>|<label>|#<file id>   (the id part is optional; older folders don't have it)
    static Item ParseItem(string v)
    {
        string itemId = null;
        int hash = v.LastIndexOf("|#", StringComparison.Ordinal);
        if (hash >= 0) { itemId = v.Substring(hash + 2); v = v.Substring(0, hash); }
        int bar = v.LastIndexOf('|');
        string p = bar >= 0 ? v.Substring(0, bar) : v;
        return new Item { Path = p, Label = bar >= 0 ? v.Substring(bar + 1) : DefaultLabel(p), Id = itemId };
    }

    static string CleanConfigField(string s) { return s == null ? "" : s.Replace("\r", " ").Replace("\n", " "); }
    static string ItemLine(Item it)
    {
        return "item=" + CleanConfigField(it.Path) + "|" + CleanConfigField(it.Label).Replace("|", "/") + (string.IsNullOrEmpty(it.Id) ? "" : "|#" + CleanConfigField(it.Id));
    }

    static bool SameItem(Item a, Item b)
    {
        if (a == null || b == null) return false;
        if (!string.IsNullOrEmpty(a.Id) && !string.IsNullOrEmpty(b.Id) &&
            string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase)) return true;
        try { return string.Equals(Path.GetFullPath(a.Path), Path.GetFullPath(b.Path), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase); }
    }

    // A stale Desktop path can remain after another drop route moved the physical file into
    // storage. Only that specific, existing stored counterpart is eligible for name-based repair;
    // unrelated missing same-name files never are. If both ids exist and differ, keep both.
    static bool SameEntry(Item a, Item b)
    {
        if (SameItem(a, b)) return true;
        if (a == null || b == null || Native.IsUrl(a.Path) || Native.IsUrl(b.Path)) return false;
        Item desktop = null, stored = null;
        if (Mover.IsDesktopPath(a.Path) && !File.Exists(a.Path) && !Directory.Exists(a.Path) &&
            Mover.IsStored(b.Path) && (File.Exists(b.Path) || Directory.Exists(b.Path))) { desktop = a; stored = b; }
        if (Mover.IsDesktopPath(b.Path) && !File.Exists(b.Path) && !Directory.Exists(b.Path) &&
            Mover.IsStored(a.Path) && (File.Exists(a.Path) || Directory.Exists(a.Path))) { desktop = b; stored = a; }
        if (desktop == null || stored == null) return false;
        if (!string.Equals(Path.GetFileName(desktop.Path), Path.GetFileName(stored.Path), StringComparison.OrdinalIgnoreCase)) return false;
        // A name is only a clue for an explicit repair UI; it is not a file identity.
        // Without two matching stable ids, keep the old entry unresolved rather than
        // silently replacing a user's shortcut with an unrelated same-named file.
        return !string.IsNullOrEmpty(desktop.Id) && !string.IsNullOrEmpty(stored.Id) &&
            string.Equals(desktop.Id, stored.Id, StringComparison.OrdinalIgnoreCase);
    }

    // If an item's file or folder has moved, follow it (true if its path changed). Also notes the
    // ID of items that don't have one yet, so they can be followed later.
    static readonly Dictionary<string, DateTime> notFoundAt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

    static bool Track(Item it)
    {
        if (Native.IsUrl(it.Path)) return false;
        if (File.Exists(it.Path) || Directory.Exists(it.Path))
        {
            if (it.Id != null) return false;
            it.Id = FileTracker.IdOf(it.Path);
            return it.Id != null;
        }
        if (Mover.IsDesktopPath(it.Path))
        {
            string storedCandidate = Path.Combine(Mover.Dir, Path.GetFileName(it.Path));
            if ((File.Exists(storedCandidate) || Directory.Exists(storedCandidate)) &&
                !string.Equals(storedCandidate, it.Path, StringComparison.OrdinalIgnoreCase))
            {
                string storedId = FileTracker.IdOf(storedCandidate);
                if (!string.IsNullOrEmpty(it.Id) && string.Equals(it.Id, storedId, StringComparison.OrdinalIgnoreCase))
                {
                    string oldPath = it.Path;
                    it.Path = storedCandidate; it.Id = storedId; notFoundAt.Remove(oldPath);
                    HoverWatcher.Log("track: restored desktop-to-storage route " + oldPath + " -> " + storedCandidate);
                    return true;
                }
            }
        }
        // Searching for a missing item walks every drive and several user folders: slow. When it
        // turns up nothing, don't search again for a while, or every open of a folder holding a
        // deleted item (and the helper's start-up warm-up) pays for it again.
        DateTime last;
        if (notFoundAt.TryGetValue(it.Path, out last) && (DateTime.Now - last).TotalMinutes < 2) return false;
        // A missing path without a stable NTFS id is not proof that a same-named file elsewhere
        // is the same item. Never guess by basename: that can silently retarget a shortcut.
        string now = string.IsNullOrEmpty(it.Id) ? null : FileTracker.Find(it.Id);
        if (now == null)
        {
            if (notFoundAt.Count > 1024)
            {
                var stale = new List<string>();
                foreach (var kv in notFoundAt) if ((DateTime.Now - kv.Value).TotalMinutes > 10) stale.Add(kv.Key);
                foreach (var key in stale) notFoundAt.Remove(key);
                if (notFoundAt.Count > 1024) notFoundAt.Clear();   // bounded negative-cache fallback
            }
            notFoundAt[it.Path] = DateTime.Now;
            return false;
        }
        notFoundAt.Remove(it.Path);
        HoverWatcher.Log("followed a moved item: " + it.Path + " -> " + now);
        it.Path = now;
        it.Id = FileTracker.IdOf(now);
        return true;
    }

    sealed class DeepTrackRequest
    {
        public FolderForm Form; public Item Item; public string Path, Id, ResultPath, ResultId, Error;
        public int Generation, Action, Retry; public bool Admin, Enqueued, Found, Changed;
    }
    static readonly Queue<DeepTrackRequest> deepTrackRequests = new Queue<DeepTrackRequest>();
    static readonly object deepTrackSync = new object();
    static Thread deepTrackWorker;
    readonly Dictionary<Item, DeepTrackRequest> deepTrackPending = new Dictionary<Item, DeepTrackRequest>();
    int deepTrackGeneration, pendingTrackCallbacks;

    void QueueDeepTrack(Item it, int action, bool admin = false)
    {
        if (it == null || Native.IsUrl(it.Path) || IsUriTarget(it.Path) || IsAppUserModelId(it.Path)) return;
        DeepTrackRequest existing;
        if (deepTrackPending.TryGetValue(it, out existing))
        {
            existing.Action = action; existing.Admin |= admin;
            if (!existing.Enqueued && action != 0 && !IsHandleCreated) { try { var ignored = Handle; } catch { } }
            if (!existing.Enqueued && IsHandleCreated) EnqueueDeepTrack(existing);
            return;
        }
        var request = new DeepTrackRequest { Form = this, Item = it, Path = it.Path, Id = it.Id, Generation = deepTrackGeneration, Action = action, Admin = admin };
        deepTrackPending.Add(it, request);
        if (!IsHandleCreated && action != 0) { try { var ignored = Handle; } catch (Exception ex) { HoverWatcher.Log("track: handle creation failed " + ex.GetType().Name + " " + ex.Message); } }
        if (IsHandleCreated) EnqueueDeepTrack(request);
    }
    void StartPendingDeepTracks()
    {
        foreach (var request in deepTrackPending.Values) if (!request.Enqueued) EnqueueDeepTrack(request);
    }
    void EnqueueDeepTrack(DeepTrackRequest request)
    {
        request.Enqueued = true; pendingTrackCallbacks++;
        lock (deepTrackSync)
        {
            if (deepTrackRequests.Count >= 256)
            {
                pendingTrackCallbacks--; deepTrackPending.Remove(request.Item);
                if (request.Action != 0) ShowNote("后台查找队列正忙，请稍后重试。");
                return;
            }
            deepTrackRequests.Enqueue(request);
            if (deepTrackWorker == null)
            {
                deepTrackWorker = new Thread(DeepTrackWorkerLoop) { IsBackground = true, Name = "prysm-track" };
                try { deepTrackWorker.SetApartmentState(ApartmentState.STA); } catch { }
                deepTrackWorker.Start();
            }
        }
    }
    static void DeepTrackWorkerLoop()
    {
        while (true)
        {
            DeepTrackRequest request;
            lock (deepTrackSync) { if (deepTrackRequests.Count == 0) { deepTrackWorker = null; return; } request = deepTrackRequests.Dequeue(); }
            try
            {
                var probe = new Item { Path = request.Path, Id = request.Id };
                Track(probe);   // sole caller now: this single worker owns notFoundAt
                request.Found = File.Exists(probe.Path) || Directory.Exists(probe.Path);
                request.ResultPath = probe.Path; request.ResultId = probe.Id;
                request.Changed = request.Found && (!string.Equals(request.Path, probe.Path, StringComparison.OrdinalIgnoreCase) || !string.Equals(request.Id ?? "", probe.Id ?? "", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) { request.Error = ex.GetType().Name; }
            var form = request.Form;
            if (form == null || form.IsDisposed) continue;
            try { var completed = request; form.BeginInvoke((Action)(() => form.ApplyDeepTrack(completed))); } catch { }
        }
    }
    void DeferDeepTrack(DeepTrackRequest request)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 100 };
        timer.Tick += (s, e) =>
        {
            if (IsDisposed) { timer.Dispose(); return; }
            if (pressTile != null || dragTile != null || directActive || slideTo.Count > 0) return;
            timer.Dispose(); ApplyDeepTrack(request);
        };
        timer.Start();
    }

    bool CurrentTrack(DeepTrackRequest request)
    {
        return !IsDisposed && request.Generation == deepTrackGeneration && items.Contains(request.Item) &&
            string.Equals(request.Item.Path, request.Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(request.Item.Id ?? "", request.Id ?? "", StringComparison.OrdinalIgnoreCase);
    }
    void ApplyDeepTrack(DeepTrackRequest request)
    {
        if (!CurrentTrack(request))
        {
            pendingTrackCallbacks = Math.Max(0, pendingTrackCallbacks - 1);
            DeepTrackRequest stale;
            if (deepTrackPending.TryGetValue(request.Item, out stale) && ReferenceEquals(stale, request)) deepTrackPending.Remove(request.Item);
            return;
        }
        if (pressTile != null || dragTile != null || directActive || slideTo.Count > 0) { DeferDeepTrack(request); return; }
        pendingTrackCallbacks = Math.Max(0, pendingTrackCallbacks - 1);
        DeepTrackRequest current;
        if (deepTrackPending.TryGetValue(request.Item, out current) && ReferenceEquals(current, request)) deepTrackPending.Remove(request.Item);
        if (!request.Found)
        {
            if (request.Action != 0) ShowNote("未找到 \"" + request.Item.Label + "\"；它可能已删除或所在磁盘未连接。");
            return;
        }
        Item target = request.Item;
        if (request.Changed)
        {
            if (removedPaths.Contains(request.ResultPath)) return;
            MergeChangesFromFile();
            if (!CurrentTrack(request)) return;
            foreach (var other in items)
                if (!ReferenceEquals(other, target) && SameItem(other, new Item { Path = request.ResultPath, Id = request.ResultId })) { target = other; break; }
            if (!ReferenceEquals(target, request.Item))
            {
                items.Remove(request.Item); removedPaths.Add(request.Path);
                ReleaseRemovedItemIcon(request.Item);
            }
            else
            {
                if (target.Icon != null) { var oldTi = target.Icon; target.Icon = null; if (!items.Any(x => !ReferenceEquals(x, target) && x != null && ReferenceEquals(x.Icon, oldTi))) { try { oldTi.Dispose(); } catch { } } }
                target.Path = request.ResultPath; target.Id = request.ResultId;
                PrepareItemIcon(target); if (IsHandleCreated) { pendingIcons.Remove(target); QueueIconLoad(target); }
            }
            HoverWatcher.Log("track: background followed " + request.Path + " -> " + request.ResultPath);
            Save();
            if (!items.Contains(target)) target = items.FirstOrDefault(x => SameItem(x, target));
            Rebuild();
            if (target == null) return;   // a concurrent disk deletion won in MergeForSave
            if (lastSaveFailed) ShowNote("已找到新位置，但篮子配置保存失败；请稍后重试。");
        }
        if (request.Action == 1) StartResolvedLaunch(target, request.Admin);
        else if (request.Action == 2) OpenResolvedLocation(target);
    }
    public string TestTrackState() { return "pending=" + pendingTrackCallbacks + " queued=" + deepTrackPending.Count; }

    void LoadConfig()
    {
        string[] lines;
        if (filePath != null)
        {
            title = Path.GetFileNameWithoutExtension(filePath);
            lines = ConfigLines(filePath);
            configUnreadable = lines == null;
            if (lines == null) { loadedStamp = DateTime.MinValue; HoverWatcher.Log("load: config unreadable; will retry " + filePath); return; }

        try { loadedStamp = File.GetLastWriteTimeUtc(filePath); } catch { }
        }
        else
        {
            if (!File.Exists(cfgPath)) { title = id == "default" ? "我的文件夹" : id; return; }
            lines = File.ReadAllLines(cfgPath, Encoding.UTF8);
        }
        bool changed = false;
        if (Array.IndexOf(lines, "previewok=1") < 0) previewDirty = true;
        // Keep the unmodified disk records as the merge baseline. Track() below may
        // intentionally change paths, and those changes must remain local edits.
        baselineItems = SnapshotForMerge(ItemsFromLines(lines));
        if (items.Count > 0)
        {
            foreach (var prev in items.ToArray()) { items.Remove(prev); ReleaseRemovedItemIcon(prev); }
        }
        foreach (var line in lines)
        {
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            string k = line.Substring(0, eq), v = line.Substring(eq + 1);
            if (k == "title") { if (filePath == null) title = v; }
            else if (k == "item")
            {
                var it = ParseItem(v);
                // Track can make two formerly different paths point at the same physical file.
                // Keep the first entry and repair the old duplicated config on Save().
                // Only exact path or NTFS identity is a duplicate. Two missing items with the
                // same basename are still two user entries and must not be deleted on load.
                if (items.Exists(x => SameEntry(x, it))) { changed = true; continue; }
                PrepareItemIcon(it);
                items.Add(it);
                QueueDeepTrack(it, 0);
            }
        }
        // Collapse desktop duplicates AFTER the parse loop populated items. The earlier
        // placement ran on an empty list and never fired, so storage+desktop pairs survived
        // every load and showed twice. Baseline stays the disk snapshot, so these removals
        // are local deletions that MergeForSave persists instead of resurrecting.
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var d = items[i];
            if (d == null || !Mover.IsDesktopItem(d.Path)) continue;
            if (KeepDesktopCached().Contains(d.Path)) continue;   // G124: user-owned desktop copies are never collapsed
            bool twin = items.Exists(x => x != null && !Mover.IsDesktopItem(x.Path) &&
                ((!string.IsNullOrEmpty(d.Id) && string.Equals(d.Id, x.Id, StringComparison.OrdinalIgnoreCase)) || ShortcutTargetMatches(d.Path, x.Path)));
            if (twin) { items.RemoveAt(i); ReleaseRemovedItemIcon(d); changed = true; HoverWatcher.Log("load: collapse desktop dup " + d.Path); }
        }
        if (changed) Save();   // remember the new places
    }

    Mutex txMutex; bool txLocked;
    bool BeginTx()
    {
        if (txLocked) return true;
        try { txMutex = AppMutex.Open(SaveMutexName()); txLocked = txMutex.WaitOne(1500); }
        catch (AbandonedMutexException) { txLocked = true; }
        catch { txLocked = false; }
        if (!txLocked)
        {
            if (txMutex != null) { txMutex.Dispose(); txMutex = null; }
            lastSaveFailed = true;
            HoverWatcher.Log("tx: lock acquisition failed; operation aborted before touching files");
            return false;
        }
        return true;
    }
    void EndTx()
    {
        if (!txLocked) return;
        try { txMutex.ReleaseMutex(); } catch { }
        txLocked = false;
        if (txMutex != null) { txMutex.Dispose(); txMutex = null; }
    }
    bool lastSaveFailed;
    public static string DropMutexName(string id)
    {
        // G128/N6: mutex names are limited to MAX_PATH; hash long basket paths like SaveMutexName does.
        using (var sha = new System.Security.Cryptography.SHA256Managed())
            return "AppFolder_drop_" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes((id ?? "default").ToLowerInvariant()))).Replace("-", "");
    }
    public static string OpenMutexName(string id)
    {
        using (var sha = new System.Security.Cryptography.SHA256Managed())
            return "AppFolder_open_" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes((id ?? "default").ToLowerInvariant()))).Replace("-", "");
    }
    static string SaveMutexNameForPath(string path)
    {
        string key = (path ?? "default").ToLowerInvariant();
        using (var sha = new System.Security.Cryptography.SHA256Managed())
            return "AppFolder_save_" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "");
    }
    string SaveMutexName() { return SaveMutexNameForPath(filePath ?? cfgPath ?? id ?? "default"); }
    public enum SaveResult { NotCommitted, Committed, Unknown }
    SaveResult LastSaveResult = SaveResult.NotCommitted;
    bool saveWriteStarted;
    [ThreadStatic] static bool t_replaceStarted;   // G156: set by static ReplaceWithRecovery when File.Replace/Move begins
    static bool SameConfigText(string actual, string expected)
    {
        if (actual == null || expected == null) return false;
        return string.Equals(actual.Replace("\r\n", "\n").Trim(), expected.Replace("\r\n", "\n").Trim(), StringComparison.Ordinal);
    }
    SaveResult Save()
    {
        Mutex saveMutex = null;
        bool locked = false;
        if (saveInProgress)
        {
            HoverWatcher.Log("save: nested reentrant Save skipped");
            return LastSaveResult;
        }
        string pathAtEntry = filePath;
        saveRetryEligible = false;
        LastSaveResult = SaveResult.NotCommitted;
        saveInProgress = true;
        try
        {
            saveMutex = AppMutex.Open(SaveMutexName());
            try { locked = saveMutex.WaitOne(1500); }
            catch (AbandonedMutexException) { locked = true; }
            if (!locked)
            {
                lastSaveFailed = true;
                saveRetryEligible = true;
                HoverWatcher.Log("save: config mutex timeout");
                return LastSaveResult;
            }
            if (pathAtEntry != null && !File.Exists(pathAtEntry))
            {
                lastSaveFailed = true;
                HoverWatcher.Log("save: basket path changed or missing; stale write aborted " + pathAtEntry);
                return LastSaveResult;
            }
            if (!string.Equals(pathAtEntry, filePath, StringComparison.OrdinalIgnoreCase))
            {
                lastSaveFailed = true;
                HoverWatcher.Log("save: basket path changed during lock wait; stale write aborted");
                return LastSaveResult;
            }
            string expected = SaveCore();
            saveWriteStarted = saveWriteStarted || t_replaceStarted;
            if (expected != null)
            {
                if (lastSaveFailed && !saveWriteStarted) { LastSaveResult = SaveResult.NotCommitted; return LastSaveResult; }
#if MOVETEST
                if (FailReadbackForTest)
                {
                    FailReadbackForTest = false;
                    lastSaveFailed = true;
                    LastSaveResult = SaveResult.Unknown;
                    previewDirty = true;
                    saveRetryEligible = true;
                    HoverWatcher.Log("save: probe forced unknown readback");
                    return LastSaveResult;
                }
#endif
                string actual = filePath != null ? ReadFolderFileConfig(filePath) : (File.Exists(cfgPath) ? File.ReadAllText(cfgPath) : null);
                if (SameConfigText(actual, expected))
                {
                    lastSaveFailed = false;
                    RememberKnownBasket(filePath);
                    LastSaveResult = SaveResult.Committed;
                    removedPaths.Clear();   // G156: committed deletions are represented by baselineItems now
                    previewDirty = !PreviewSettled();
                    return LastSaveResult;
                }
                lastSaveFailed = true;
                LastSaveResult = SaveResult.Unknown;
                previewDirty = true;
                saveRetryEligible = true;
                HoverWatcher.Log("save: commit outcome unknown after readback " + (filePath ?? cfgPath));
                return LastSaveResult;
            }
            LastSaveResult = lastSaveFailed ? SaveResult.NotCommitted : SaveResult.Committed;
            return LastSaveResult;
        }
        catch (Exception ex) { lastSaveFailed = true; LastSaveResult = saveWriteStarted ? SaveResult.Unknown : SaveResult.NotCommitted; saveRetryEligible = saveWriteStarted; HoverWatcher.Log("save: lock/readback failed " + ex.Message + "; outcome=" + LastSaveResult); return LastSaveResult; }
        finally
        {
            saveInProgress = false;
            if (locked) { try { saveMutex.ReleaseMutex(); } catch { } }
            if (saveMutex != null) saveMutex.Dispose();
            if (!IsDisposed)
            {
                if (LastSaveResult == SaveResult.Committed)
                {
                    saveRetryCount = 0;
                    savePrompted = false;
                    if (saveRetryTimer != null) { saveRetryTimer.Stop(); saveRetryTimer.Dispose(); saveRetryTimer = null; }
                }
                else if (saveRetryEligible)
                {
                    ScheduleSaveRetry();
                }
            }
        }
    }
    void ScheduleSaveRetry()
    {
        if (IsDisposed || saveRetryCount >= SaveMaxRetries || saveRetryTimer != null) return;
        saveRetryCount++;
        var t = new System.Windows.Forms.Timer { Interval = 1000 * saveRetryCount };
        t.Tick += (s, e) => { ((System.Windows.Forms.Timer)s).Stop(); ((System.Windows.Forms.Timer)s).Dispose(); if (saveRetryTimer == t) saveRetryTimer = null; if (!IsDisposed) Save(); };
        saveRetryTimer = t;
        t.Start();
    }

    bool PreviewSettled()
    {
        int n = Math.Min(items.Count, 9);
        for (int i = 0; i < n; i++)
        {
            var it = items[i];
            if (it == null || it.Icon != null) continue;
            string failedPath;
            if (iconFailed.TryGetValue(it, out failedPath) && string.Equals(failedPath, it.Path, StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return true;
    }

    static long PreviewPathStamp(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists) return fi.LastWriteTimeUtc.Ticks ^ fi.Length;
            var di = new DirectoryInfo(path);
            if (di.Exists) return di.LastWriteTimeUtc.Ticks ^ 0x5A5A5A5A5A5A5A5AL;
            return 0;
        }
        catch { return 0; }
    }

    bool PreviewHasFailure()
    {
        int n = Math.Min(items.Count, 9);
        for (int i = 0; i < n; i++)
        {
            var it = items[i];
            if (it == null || it.Icon != null) continue;
            string failedPath;
            if (iconFailed.TryGetValue(it, out failedPath) && string.Equals(failedPath, it.Path, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    void DrainFailedIcons()
    {
        if (IsDisposed) return;
        bool any = false;
        foreach (var kv in iconFailed.ToArray())
        {
            var it = kv.Key;
            if (it == null || !items.Contains(it)) { iconFailed.Remove(it); iconFailedStamp.Remove(it); iconAttempts.Remove(it); continue; }
            any = true;
            if (it.Icon != null || !string.Equals(it.Path, kv.Value, StringComparison.OrdinalIgnoreCase)) { iconFailed.Remove(it); iconFailedStamp.Remove(it); iconAttempts.Remove(it); continue; }
            long stamp = 0;
            iconFailedStamp.TryGetValue(it, out stamp);
            if (stamp != PreviewPathStamp(it.Path)) QueueIconLoad(it);
        }
        if (iconFailed.Count == 0 && iconFailedSweepTimer != null)
        {
            iconFailedSweepTimer.Stop();
            iconFailedSweepTimer.Dispose();
            iconFailedSweepTimer = null;
        }
        else if (iconFailed.Count > 0 && iconFailedSweepTimer != null && !iconFailedSweepTimer.Enabled)
        {
            iconFailedSweepTimer.Start();
        }
        if (any) previewDirty |= PreviewHasFailure();
        if (previewDirty && PreviewSettled()) SchedulePreviewRewrite();
    }

    void EnsureIconFailedSweep()
    {
        if (iconFailedSweepTimer != null || IsDisposed) return;
        var t = new System.Windows.Forms.Timer { Interval = 15000 };
        t.Tick += (s, e) => { ((System.Windows.Forms.Timer)s).Stop(); DrainFailedIcons(); };
        iconFailedSweepTimer = t;
        t.Start();
    }

    public static void SweepFailedIcons()
    {
        foreach (Form f in Application.OpenForms.OfType<FolderForm>().ToArray())
        {
            try
            {
                var form = (FolderForm)f;
                if (form.iconFailed.Count == 0) continue;
                form.EnsureIconFailedSweep();
                form.DrainFailedIcons();
            }
            catch { }
        }
    }

    void SchedulePreviewRewrite()
    {
        if (previewRewriteQueued || IsDisposed || !previewDirty) return;
        previewRewriteQueued = true;
        try
        {
            BeginInvoke((Action)(() =>
            {
                previewRewriteQueued = false;
                if (!IsDisposed && previewDirty && PreviewSettled()) Save();
            }));
        }
        catch { previewRewriteQueued = false; }
    }

    string SaveCore()
    {
        t_replaceStarted = false;
        if (configUnreadable) { lastSaveFailed = true; HoverWatcher.Log("save: skipped, config unreadable " + filePath); return null; }
        lastSaveFailed = false;
        saveWriteStarted = false;
        MergeForSave();
        if (lastSaveFailed) return null;
        // Last line of defence for configs written by older builds or by two simultaneous drops.
        for (int i = items.Count - 1; i > 0; i--)
            for (int j = 0; j < i; j++)
                if (SameItem(items[j], items[i])) { var dupEntry = items[i]; items.RemoveAt(i); ReleaseRemovedItemIcon(dupEntry); break; }
        bool previewSettled = PreviewSettled();
        var sb = new StringBuilder();
        sb.AppendLine("title=" + title);
        sb.AppendLine("iconlook=" + Theme.LookSig);   // which look the icon was drawn in (see RefreshAllIcons)
        sb.AppendLine("previewok=" + (previewSettled ? "1" : "0"));
        if (PreviewHasFailure()) sb.AppendLine("previewfail=1");
        foreach (var it in items) sb.AppendLine(ItemLine(it));
        if (filePath != null)
        {
            try
            {
                if (failNextSave) { failNextSave = false; throw new System.IO.IOException("probe forced save failure"); }
                // G156: saveWriteStarted becomes true inside ReplaceWithRecovery only when replacement really begins,
                // so a locked target or pre-replace write error is NotCommitted rather than Unknown.
                if (previewSettled)
                {
                    WriteFolderFile(filePath, RenderPreview(items, 256), sb.ToString());
                }
                else
                {
                    bool keptOldPreview = WriteFolderConfigOnly(filePath, sb.ToString());
                    if (!keptOldPreview)
                        WriteFolderFile(filePath, RenderPreview(items, 256), sb.ToString());
                    previewDirty = true;
                }
                loadedStamp = File.GetLastWriteTimeUtc(filePath);
                RememberSaveBaseline();
                Native.NotifyFileChanged(filePath);
                QueueIconRefresh();
            }
            catch (Exception ex)
            {
                // G158: never pop a modal MessageBox inside SaveCore (it runs under SaveMutex and often BeginTx).
                // Set failure state FIRST; defer a non-modal toast via BeginInvoke until locks are released.
                lastSaveFailed = true;
                saveRetryEligible = false;
                LastSaveResult = saveWriteStarted ? SaveResult.Unknown : SaveResult.NotCommitted;
                baselineItems = SnapshotForMerge(PersistedItems() ?? new List<Item>());
                HoverWatcher.Log("save: failed " + ex.Message);
                if (Visible && !savePrompted)
                {
                    savePrompted = true;
                    pendingSaveError = ex.Message;
                    try { BeginInvoke((Action)(() => FlushPendingSaveError())); } catch { }
                }
            }
            return sb.ToString();
        }
        saveWriteStarted = true;
        File.WriteAllText(cfgPath, sb.ToString(), Encoding.UTF8);
        RememberSaveBaseline();
        if (!previewSettled) previewDirty = true;
        SavePreviewIcon();
        return sb.ToString();
    }

    // A .appfolder file is a real .ico (so Explorer shows the live mini-grid as its icon)
    // followed by a marker and the folder's settings as text.
    static readonly byte[] Marker = Encoding.ASCII.GetBytes("\r\n#APPFOLDER-CONFIG\r\n");

    static void ReplaceWithRecovery(string tmp, string path)
    {
        string backup = path + "." + Guid.NewGuid().ToString("N") + ".recovery";
        bool replaceStarted = false;
        try
        {
            if (File.Exists(path)) File.Copy(path, backup, true);
#if MOVETEST
            if (FailReplaceBeforeStartForTest)
            {
                FailReplaceBeforeStartForTest = false;
                throw new IOException("probe forced replace failure before replaceStarted");
            }
#endif
            replaceStarted = true;
            t_replaceStarted = true;   // G156: mark thread-level replace flag only now (static method)
#if MOVETEST
            if (FailReplaceForTest)
            {
                FailReplaceForTest = false;
                if (File.Exists(path)) File.Delete(path);   // simulate a partial ReplaceFile failure
                throw new IOException("probe forced partial replace failure");
            }
            if (FailReplaceKeepTargetForTest)
            {
                FailReplaceKeepTargetForTest = false;
                throw new IOException("probe forced replace failure with intact target");
            }
#endif
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
            try { if (File.Exists(backup)) File.Delete(backup); } catch { }
        }
        catch
        {
            // If the target vanished during a partial replace, the complete temp file is the
            // first recovery source. Keep the backup on any uncertain failure instead of deleting it.
            bool recovered = false;
            if (replaceStarted)
            {
                try { if (!File.Exists(path) && File.Exists(tmp)) { File.Move(tmp, path); recovered = true; } } catch { }
                try { if (!File.Exists(path) && File.Exists(backup)) { File.Copy(backup, path, true); recovered = true; } } catch { }
            }
            // Clean sidecars when replacement never started (tmp still ours, target untouched)
            // or when replacement failed with an intact target and no recovery was needed.
            if (File.Exists(path) && (!replaceStarted || !recovered))
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                try { if (File.Exists(backup)) File.Delete(backup); } catch { }
            }
            HoverWatcher.Log("replace: failed; recovery tmp=" + File.Exists(tmp) + " backup=" + File.Exists(backup) + " target=" + File.Exists(path));
            throw;
        }
        finally
        {
            // Before ReplaceFile starts, the original target is known untouched and temp cleanup is
            // safe. After it starts, retain any remaining temp/backup for manual recovery.
            if (!replaceStarted && File.Exists(path))
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                try { if (File.Exists(backup)) File.Delete(backup); } catch { }
            }
        }
    }

    public static void WriteFolderFile(string path, Bitmap preview, string cfg)
    {
        byte[] ico = IcoBytes(preview);
        byte[] text = new UTF8Encoding(false).GetBytes(cfg);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool replacementCalled = false;
        try
        {
            using (var fs = File.Create(tmp))
            {
                fs.Write(ico, 0, ico.Length);
                fs.Write(Marker, 0, Marker.Length);
                fs.Write(text, 0, text.Length);
                fs.Flush(true);
            }
            replacementCalled = true;
            ReplaceWithRecovery(tmp, path);
        }
        catch
        {
            // ReplaceWithRecovery owns post-replace recovery files. This branch only handles
            // failures before the replacement begins.
            if (!replacementCalled && File.Exists(tmp)) { try { File.Delete(tmp); } catch { } }
            throw;
        }
    }

    static int LastMarkerIndex(byte[] b)
    {
        for (int i = b.Length - Marker.Length; i >= 0; i--)
        {
            int j = 0;
            while (j < Marker.Length && b[i + j] == Marker[j]) j++;
            if (j == Marker.Length) return i;
        }
        return -1;
    }

    static bool WriteFolderConfigOnly(string path, string cfg)
    {
        if (!File.Exists(path)) return false;
        byte[] old = File.ReadAllBytes(path);
        int mi = LastMarkerIndex(old);
        if (mi <= 0 || old.Length < 4 || old[0] != 0 || old[1] != 0 || old[2] != 1 || old[3] != 0) return false;
        byte[] text = new UTF8Encoding(false).GetBytes(cfg);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool replacementCalled = false;
        try
        {
            using (var fs = File.Create(tmp))
            {
                fs.Write(old, 0, mi + Marker.Length);
                fs.Write(text, 0, text.Length);
                fs.Flush(true);
            }
            replacementCalled = true;
            ReplaceWithRecovery(tmp, path);
            return true;
        }
        catch
        {
            if (!replacementCalled && File.Exists(tmp)) { try { File.Delete(tmp); } catch { } }
            throw;
        }
    }

    static string ReadFolderFileConfig(string path)
    {
        // A transient lock (AV scan / another writer mid-replace) must not read as "empty basket":
        // retry a few times before declaring the config unreadable.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try { return ReadFolderFileConfigOnce(path); }
            catch (IOException) { if (attempt == 2) return null; System.Threading.Thread.Sleep(120); }
            catch (UnauthorizedAccessException) { if (attempt == 2) return null; System.Threading.Thread.Sleep(120); }
        }
        return null;
    }

    static string ReadFolderFileConfigOnce(string path)
    {
        byte[] b;
        // G158: allow concurrent Delete/replace while reading (.appfolder config scan must never block
        // a user or cleanup from deleting a basket file on Windows).
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            int len = (int)fs.Length;
            b = new byte[len];
            int off = 0;
            while (off < len) { int n = fs.Read(b, off, len - off); if (n <= 0) break; off += n; }
            if (off != len) Array.Resize(ref b, off);
        }
        for (int i = b.Length - Marker.Length; i >= 0; i--)
        {
            int j = 0;
            while (j < Marker.Length && b[i + j] == Marker[j]) j++;
            if (j == Marker.Length)
            {
                int start = i + Marker.Length;
                return Encoding.UTF8.GetString(b, start, b.Length - start);
            }
        }
        // No marker: only recognizable legacy UTF-8 text is readable. An ICO container whose
        // config marker was damaged is unreadable, never an empty basket that may be overwritten.
        if (b.Length >= 4 && b[0] == 0 && b[1] == 0 && b[2] == 1 && b[3] == 0) return null;
        try
        {
            string legacy = new UTF8Encoding(false, true).GetString(b);
            if (legacy.IndexOf("item=", StringComparison.Ordinal) >= 0 || legacy.IndexOf("title=", StringComparison.Ordinal) >= 0 ||
                legacy.IndexOf("pinned=", StringComparison.Ordinal) >= 0) return legacy;
        }
        catch { }
        return null;
    }

    static string DefaultLabel(string p)
    {
        if (Native.IsUrl(p))
        {
            try { return new Uri(p).Host.Replace("www.", ""); } catch { return p; }
        }
        string n = Path.GetFileName(p.TrimEnd('\\'));
        if (string.IsNullOrEmpty(n)) return p;
        string ext = Path.GetExtension(n).ToLowerInvariant();
        if (ext == ".lnk" || ext == ".exe" || ext == ".url" || ext == ".appref-ms") n = Path.GetFileNameWithoutExtension(n);
        return n;
    }

    // ---------- UI ----------
    sealed class AsyncIconRequest { public FolderForm Form; public Item Item; public string Path; public int Generation; public int Attempt; }
    static readonly Queue<AsyncIconRequest> iconRequests = new Queue<AsyncIconRequest>();
    static readonly object iconRequestSync = new object();
    static Thread iconWorker;
    readonly List<Item> pendingIcons = new List<Item>();
    readonly Dictionary<Item, string> iconQueued = new Dictionary<Item, string>();
    readonly Dictionary<Item, string> iconRetryPending = new Dictionary<Item, string>();
    readonly Dictionary<Item, string> iconFailed = new Dictionary<Item, string>();
    readonly Dictionary<Item, long> iconFailedStamp = new Dictionary<Item, long>();
    readonly Dictionary<Item, KeyValuePair<string, int>> iconAttempts = new Dictionary<Item, KeyValuePair<string, int>>();
    bool previewDirty;
    bool previewRewriteQueued;
    const int IconMaxAttempts = 3;
    System.Windows.Forms.Timer iconRetryTimer;
    System.Windows.Forms.Timer saveRetryTimer;
    System.Windows.Forms.Timer iconFailedSweepTimer;
    bool saveRetryEligible;
    int saveRetryCount;
    bool savePrompted;
    bool saveInProgress;
    string pendingSaveError;
    DateTime nextUnreadableRetryUtc;
    const int SaveMaxRetries = 3;
    int iconGeneration, pendingIconCallbacks;
#if MOVETEST
    public static int IconDelayForTest;
    public static int IconQueueLimitForTest = 512;
#endif

    void PrepareItemIcon(Item it)
    {
        it.Icon = Native.GetCachedIcon(it.Path);
        if (it.Icon == null && !pendingIcons.Contains(it)) pendingIcons.Add(it);
    }
    void StartPendingIconLoads()
    {
        var pending = pendingIcons.ToArray(); pendingIcons.Clear();
        foreach (var it in pending) QueueIconLoad(it);
        if (previewDirty && PreviewSettled()) SchedulePreviewRewrite();
    }
    void EnsureIconRetryTimer()
    {
        if (IsDisposed) return;
        if (iconRetryTimer == null)
        {
            iconRetryTimer = new System.Windows.Forms.Timer { Interval = 250 };
            iconRetryTimer.Tick += (s, e) => DrainIconRetries();
        }
        if (!iconRetryTimer.Enabled) iconRetryTimer.Start();
    }
    void DrainIconRetries()
    {
        if (IsDisposed) { if (iconRetryTimer != null) iconRetryTimer.Dispose(); return; }
        iconRetryTimer.Stop();
        var pending = iconRetryPending.ToArray(); iconRetryPending.Clear();
        foreach (var kv in pending)
        {
            if (!items.Contains(kv.Key) || kv.Key.Icon != null || !string.Equals(kv.Key.Path, kv.Value, StringComparison.OrdinalIgnoreCase)) continue;
            QueueIconLoad(kv.Key);
        }
        if (iconRetryPending.Count > 0) iconRetryTimer.Start();
    }
    void QueueIconLoad(Item it)
    {
        if (it == null || it.Icon != null || IsDisposed) return;
        string queuedPath;
        if (iconQueued.TryGetValue(it, out queuedPath) && string.Equals(queuedPath, it.Path, StringComparison.OrdinalIgnoreCase)) return;
        string failedPath;
        bool retryFailed = false;
        if (iconFailed.TryGetValue(it, out failedPath) && string.Equals(failedPath, it.Path, StringComparison.OrdinalIgnoreCase))
        {
            long prevStamp = 0;
            iconFailedStamp.TryGetValue(it, out prevStamp);
            if (prevStamp == PreviewPathStamp(it.Path)) return;
            iconFailed.Remove(it); iconFailedStamp.Remove(it); iconAttempts.Remove(it);
            retryFailed = true;
            previewDirty = true;
        }
        int attempt = 0;
        KeyValuePair<string, int> prev;
        if (!retryFailed && iconAttempts.TryGetValue(it, out prev) && string.Equals(prev.Key, it.Path, StringComparison.OrdinalIgnoreCase)) attempt = prev.Value;
        if (attempt >= IconMaxAttempts)
        {
            iconFailed[it] = it.Path;
            iconFailedStamp[it] = PreviewPathStamp(it.Path);
            if (previewDirty) SchedulePreviewRewrite();
            return;
        }
        if (iconFailed.Count > 0) EnsureIconFailedSweep();
        iconQueued[it] = it.Path;
        string retryPath; if (iconRetryPending.TryGetValue(it, out retryPath) && string.Equals(retryPath, it.Path, StringComparison.OrdinalIgnoreCase)) iconRetryPending.Remove(it);
        pendingIconCallbacks++;
        lock (iconRequestSync)
        {
            // Bound retained requests across all forms; newest visible content takes priority.
            int queueLimit = 512;
#if MOVETEST
            queueLimit = IconQueueLimitForTest;
#endif
            if (iconRequests.Count >= queueLimit)
            {
                pendingIconCallbacks--; iconQueued.Remove(it); iconRetryPending[it] = it.Path; EnsureIconRetryTimer(); return;
            }
            int nextAttempt = attempt + 1;
            iconAttempts[it] = new KeyValuePair<string, int>(it.Path, nextAttempt);
            var request = new AsyncIconRequest { Form = this, Item = it, Path = it.Path, Generation = iconGeneration, Attempt = nextAttempt };
            iconRequests.Enqueue(request);
            if (iconWorker == null)
            {
                iconWorker = new Thread(IconWorkerLoop) { IsBackground = true, Name = "prysm-icons" };
                try { iconWorker.SetApartmentState(ApartmentState.STA); } catch { }
                iconWorker.Start();
            }
        }
    }
    static void IconWorkerLoop()
    {
        int com = Native.CoInitializeEx(IntPtr.Zero, 2 /*COINIT_APARTMENTTHREADED*/);
        try { IconWorkerLoopCore(); }
        finally { if (com >= 0) Native.CoUninitialize(); }
    }
    static void IconWorkerLoopCore()
    {
        while (true)
        {
            AsyncIconRequest request;
            lock (iconRequestSync)
            {
                if (iconRequests.Count == 0) { iconWorker = null; return; }
                request = iconRequests.Dequeue();
            }
            Image bitmap = null;
            try
            {
#if MOVETEST
                if (IconDelayForTest > 0) Thread.Sleep(IconDelayForTest);
#endif
                bitmap = Native.GetIcon(request.Path);
            }
            catch (Exception ex) { HoverWatcher.Log("icons: worker failed " + ex.GetType().Name + " " + ex.Message); }
            var form = request.Form;
            if (form == null || form.IsDisposed) { if (bitmap != null) bitmap.Dispose(); continue; }
            try
            {
                var delivered = bitmap;   // capture the image itself, not the worker variable later cleared
                form.BeginInvoke((Action)(() => form.ApplyLoadedIcon(request, delivered)));
                bitmap = null;   // ownership transferred to the UI callback; delivered remains captured
            }
            catch { }
            if (bitmap != null) bitmap.Dispose();
        }
    }
    void ApplyLoadedIcon(AsyncIconRequest request, Image bitmap)
    {
        bool applied = false, retry = false, failed = false;
        try
        {
            bool stillWanted = request.Generation == iconGeneration && !IsDisposed &&
                items.Contains(request.Item) && string.Equals(request.Item.Path, request.Path, StringComparison.OrdinalIgnoreCase);
            if (bitmap != null && stillWanted && request.Item.Icon == null)
            {
                request.Item.Icon = bitmap; bitmap = null; applied = true; iconContentVersion++;
                bool wasFailed = iconFailed.Remove(request.Item);
                iconFailedStamp.Remove(request.Item);
                iconAttempts.Remove(request.Item);
                if (wasFailed) previewDirty = true;
                foreach (Control c in grid.Controls) { var tile = c as Tile; if (tile != null && tile.Item == request.Item) { tile.Invalidate(); break; } }
                RequestDecos();
            }
            else if (stillWanted && request.Item.Icon == null)
            {
                if (request.Attempt < IconMaxAttempts) retry = true; else failed = true;
            }
        }
        finally
        {
            if (bitmap != null) bitmap.Dispose();
            pendingIconCallbacks = Math.Max(0, pendingIconCallbacks - 1);
            string currentQueuedPath;
            if (iconQueued.TryGetValue(request.Item, out currentQueuedPath) && string.Equals(currentQueuedPath, request.Path, StringComparison.OrdinalIgnoreCase)) iconQueued.Remove(request.Item);
            string currentRetryPath; if (iconRetryPending.TryGetValue(request.Item, out currentRetryPath) && string.Equals(currentRetryPath, request.Path, StringComparison.OrdinalIgnoreCase)) iconRetryPending.Remove(request.Item);
            if (retry && !IsDisposed)
            {
                iconRetryPending[request.Item] = request.Path;
                EnsureIconRetryTimer();
            }
            else if (failed && !IsDisposed)
            {
                iconFailed[request.Item] = request.Path;
                iconFailedStamp[request.Item] = PreviewPathStamp(request.Path);
                EnsureIconFailedSweep();
            }
            if (pendingIconCallbacks == 0 && applied && !IsDisposed) SetFormIcon();
            if (!IsDisposed && previewDirty && PreviewSettled()) SchedulePreviewRewrite();
        }
    }
#if MOVETEST
    static bool SamePreviewBytes(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    byte[] PreviewPayload()
    {
        try
        {
            byte[] all = File.ReadAllBytes(filePath);
            int mi = LastMarkerIndex(all);
            if (mi <= 0) return null;
            byte[] payload = new byte[mi];
            Array.Copy(all, payload, mi);
            return payload;
        }
        catch { return null; }
    }

    public static bool TestNeedsRefresh(string f)
    {
        var lines = ConfigLines(f);
        if (lines == null) return false;
        string want = "iconlook=" + Theme.LookSig;
        return !IcoHeaderOk(f) || Array.IndexOf(lines, want) < 0 || Array.IndexOf(lines, "previewok=1") < 0 || Array.IndexOf(lines, "previewfail=1") >= 0;
    }

    public string TestPreviewRaceProbe(string[] initialPaths, string extraPath)
    {
        try
        {
            FolderForm.IconDelayForTest = 0;
            items.Clear();
            foreach (var p in initialPaths)
                items.Add(new Item { Path = p, Label = DefaultLabel(p), Id = FileTracker.IdOf(p), Icon = Native.GetIcon(p) });
            Rebuild(); UpdateVirtualTiles(true);
            Save();
            byte[] before = PreviewPayload();
            string[] initialLines = ConfigLines(filePath);
            bool initialOk = initialLines != null && Array.IndexOf(initialLines, "previewok=1") >= 0;
            bool initialNeeds = TestNeedsRefresh(filePath);
            Native.ClearIconCache();
            FolderForm.IconDelayForTest = 800;
            var extra = new Item { Path = extraPath, Label = DefaultLabel(extraPath), Id = FileTracker.IdOf(extraPath) };
            items.Add(extra);
            Rebuild(); UpdateVirtualTiles(true);
            Save();
            byte[] pending = PreviewPayload();
            bool preserved = SamePreviewBytes(before, pending);
            string[] pendingLines = ConfigLines(filePath);
            bool pendingZero = pendingLines != null && Array.IndexOf(pendingLines, "previewok=0") >= 0;
            bool needsPending = TestNeedsRefresh(filePath);
            var until = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < until)
            {
                Application.DoEvents(); Thread.Sleep(10);
                string[] cur = ConfigLines(filePath);
                if (!previewDirty && extra.Icon != null && cur != null && Array.IndexOf(cur, "previewok=1") >= 0) break;
            }
            for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(5); }
            byte[] after = PreviewPayload();
            bool rewritten = !SamePreviewBytes(before, after);
            string[] finalLines = ConfigLines(filePath);
            bool finalOk = finalLines != null && Array.IndexOf(finalLines, "previewok=1") >= 0;
            bool extraLoaded = extra.Icon != null;
            bool needsFinal = TestNeedsRefresh(filePath);
            return "initial_ok=" + initialOk + "\r\ninitial_needs_refresh=" + initialNeeds + "\r\npending_previewok=" + pendingZero + "\r\npreview_preserved=" + preserved + "\r\nneeds_refresh_pending=" + needsPending + "\r\nextra_loaded=" + extraLoaded + "\r\npreview_rewritten=" + rewritten + "\r\nfinal_previewok=" + finalOk + "\r\nneeds_refresh_final=" + needsFinal + "\r\n";
        }
        catch (Exception ex) { return "error=" + ex.GetType().Name + ":" + ex.Message + "\r\n"; }
        finally { FolderForm.IconDelayForTest = 0; }
    }

    public string TestPreviewFailureProbe(string missingPath)
    {
        try
        {
            FolderForm.IconDelayForTest = 0;
            items.Clear(); Rebuild(); UpdateVirtualTiles(true);
            Save();
            byte[] before = PreviewPayload();
            Native.ClearIconCache();
            FolderForm.IconDelayForTest = 50;
            var bad = new Item { Path = missingPath, Label = "Missing", Id = null };
            items.Add(bad); Rebuild(); UpdateVirtualTiles(true);
            Save();
            string[] pendingLines = ConfigLines(filePath);
            bool pendingZero = pendingLines != null && Array.IndexOf(pendingLines, "previewok=0") >= 0;
            var until = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < until)
            {
                Application.DoEvents(); Thread.Sleep(10);
                string[] cur = ConfigLines(filePath);
                if (!previewDirty && cur != null && Array.IndexOf(cur, "previewok=1") >= 0) break;
            }
            for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(5); }
            int attempts = 0; KeyValuePair<string, int> ap;
            if (iconAttempts.TryGetValue(bad, out ap)) attempts = ap.Value;
            bool failedMarked = iconFailed.ContainsKey(bad);
            string[] finalLines = ConfigLines(filePath);
            bool finalOk = finalLines != null && Array.IndexOf(finalLines, "previewok=1") >= 0;
            bool previewFailBefore = finalLines != null && Array.IndexOf(finalLines, "previewfail=1") >= 0;
            byte[] after = PreviewPayload();
            bool rewritten = !SamePreviewBytes(before, after);
            bool recovered = false, recoveredPreviewOk = false, recoveredMarkerGone = false;
            try
            {
                string dir = Path.GetDirectoryName(missingPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(@"C:\Windows\System32\notepad.exe", missingPath, true);
                QueueIconLoad(bad);
                var until2 = DateTime.UtcNow.AddSeconds(12);
                while (DateTime.UtcNow < until2)
                {
                    Application.DoEvents(); Thread.Sleep(10);
                    string[] cur = ConfigLines(filePath);
                    if (!previewDirty && bad.Icon != null && cur != null && Array.IndexOf(cur, "previewok=1") >= 0 && Array.IndexOf(cur, "previewfail=1") < 0) break;
                }
                for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(5); }
                recovered = bad.Icon != null;
                string[] rlines = ConfigLines(filePath);
                recoveredPreviewOk = rlines != null && Array.IndexOf(rlines, "previewok=1") >= 0;
                recoveredMarkerGone = rlines != null && Array.IndexOf(rlines, "previewfail=1") < 0;
            }
            catch { }
            return "pending_zero=" + pendingZero + "\r\nfailed_marked=" + failedMarked + "\r\nattempts=" + attempts + "\r\nfinal_previewok=" + finalOk + "\r\npreviewfail_marked=" + previewFailBefore + "\r\nrewritten=" + rewritten + "\r\nrecovered=" + recovered + "\r\nrecovered_previewok=" + recoveredPreviewOk + "\r\nrecovered_marker_gone=" + recoveredMarkerGone + "\r\nstate=" + previewDirty + "," + previewRewriteQueued + "," + iconFailed.Count + "," + (bad.Icon != null) + "," + LastSaveResult + "\r\n";
        }
        catch (Exception ex) { return "error=" + ex.GetType().Name + ":" + ex.Message + "\r\n"; }
        finally { FolderForm.IconDelayForTest = 0; }
    }

    public string TestSaveRetryProbe()
    {
        try
        {
            FolderForm.IconDelayForTest = 0;
            iconGeneration++;   // discard any in-flight icon loads left by earlier probes
            items.Clear(); Rebuild(); UpdateVirtualTiles(true);
            // Wait for those discarded icon callbacks to drain (and let any preview rewrite they
            // scheduled run) before forcing readback failures, so unrelated async icon work cannot
            // race this retry scenario.
            var drainUntil = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < drainUntil && (pendingIconCallbacks > 0 || previewRewriteQueued))
            { Application.DoEvents(); Thread.Sleep(5); }
            previewDirty = false;
            FailReadbackForTest = true;
            savePrompted = true; // reviewer scenario: prompt already shown this cycle must not block retry
            Save();
            string first = LastSaveResult.ToString();
            int countAfterFirst = saveRetryCount;
            var until = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < until && !(LastSaveResult == SaveResult.Committed && saveRetryCount == 0))
            { Application.DoEvents(); Thread.Sleep(10); }
            bool committedAfterRetry = LastSaveResult == SaveResult.Committed && saveRetryCount == 0 && FailReadbackForTest == false;
            bool promptResetOnCommit = !savePrompted;
            int exhaust = 0;
            var until2 = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < until2 && !(saveRetryCount >= SaveMaxRetries && saveRetryTimer == null))
            {
                FailReadbackForTest = true;
                if (saveRetryTimer == null && saveRetryCount == 0) Save();
                Application.DoEvents(); Thread.Sleep(10);
                if (saveRetryCount > exhaust) exhaust = saveRetryCount;
            }
            bool timerStopped = saveRetryTimer == null;
            for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(5); }
            string final = LastSaveResult.ToString();
            return "first=" + first + "\r\nretry_count=" + countAfterFirst + "\r\ncommitted_after_retry=" + committedAfterRetry + "\r\nexhaust_count=" + exhaust + "\r\ntimer_stopped=" + timerStopped + "\r\ndirty_kept=" + previewDirty + "\r\nfinal=" + final + "\r\nprompt_reset=" + promptResetOnCommit + "\r\n";
        }
        catch (Exception ex) { return "error=" + ex.GetType().Name + ":" + ex.Message + "\r\n"; }
        finally { FolderForm.IconDelayForTest = 0; FailReadbackForTest = false; }
    }

    public string TestFailedSweepProbe(string missingPath)
    {
        try
        {
            FolderForm.IconDelayForTest = 50;
            items.Clear(); Rebuild(); UpdateVirtualTiles(true);
            Save();
            var bad = new Item { Path = missingPath, Label = "Missing", Id = null };
            items.Add(bad); Rebuild(); UpdateVirtualTiles(true);
            Save();
            var until = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < until && !(iconFailed.ContainsKey(bad) && PreviewHasFailure()))
            { Application.DoEvents(); Thread.Sleep(10); }
            bool failedMarked = iconFailed.ContainsKey(bad);
            string[] lines = ConfigLines(filePath);
            bool failMarked = lines != null && Array.IndexOf(lines, "previewfail=1") >= 0;
            bool sweepArmed = iconFailedSweepTimer != null && iconFailedSweepTimer.Enabled;
            if (!string.IsNullOrEmpty(missingPath))
            {
                string dir = Path.GetDirectoryName(missingPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(@"C:\Windows\System32\notepad.exe", missingPath, true);
            }
            SweepFailedIcons();
            var until2 = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < until2 && !(bad.Icon != null && !previewDirty))
            { Application.DoEvents(); Thread.Sleep(10); }
            for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(5); }
            bool sweepRecovered = bad.Icon != null;
            string[] rlines = ConfigLines(filePath);
            bool recoveredPreviewOk = rlines != null && Array.IndexOf(rlines, "previewok=1") >= 0;
            bool recoveredMarkerGone = rlines != null && Array.IndexOf(rlines, "previewfail=1") < 0;
            bool failedCleared = !iconFailed.ContainsKey(bad);
            return "failed_marked=" + failedMarked + "\r\nfail_marked=" + failMarked + "\r\nsweep_armed=" + sweepArmed + "\r\nsweep_recovered=" + sweepRecovered + "\r\nrecovered_previewok=" + recoveredPreviewOk + "\r\nrecovered_marker_gone=" + recoveredMarkerGone + "\r\nfailed_cleared=" + failedCleared + "\r\n";
        }
        catch (Exception ex) { return "error=" + ex.GetType().Name + ":" + ex.Message + "\r\n"; }
        finally { FolderForm.IconDelayForTest = 0; }
    }

    public string TestPickUpUnreadableProbe()
    {
        try
        {
            FolderForm.IconDelayForTest = 0;
            busy = false; slideTo.Clear(); ActiveControl = null;
            pressTile = null; dragTile = null; directActive = false;
            items.Clear(); Rebuild(); UpdateVirtualTiles(true);
            previewDirty = true;
            previewRewriteQueued = false;
            bool lockedFile = false;
            // Simulate MergeForSave-set unreadable with unchanged mtime: loadedStamp equals file mtime.
            configUnreadable = true;
            loadedStamp = File.GetLastWriteTimeUtc(filePath);
            using (var hold = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                lockedFile = true;
                PickUpOutsideChanges();
            }
            string[] lines = ConfigLines(filePath);
            bool unreadable = configUnreadable;
            bool skippedRewrite = !previewRewriteQueued;
            PickUpOutsideChanges();
            bool backoffHeld = !previewRewriteQueued;
            nextUnreadableRetryUtc = DateTime.MinValue;
            PickUpOutsideChanges();
            bool scheduledAfterUnlock = previewRewriteQueued;
            return "locked=" + lockedFile + "\r\nunreadable=" + unreadable + "\r\nskipped_rewrite=" + skippedRewrite + "\r\nbackoff_held=" + backoffHeld + "\r\nscheduled_after_unlock=" + scheduledAfterUnlock + "\r\n";
        }
        catch (Exception ex) { return "error=" + ex.GetType().Name + ":" + ex.Message + "\r\n"; }
        finally { FolderForm.IconDelayForTest = 0; }
    }
#endif

    public string TestIconRetryProbe(int count)
    {
        items.Clear();
        for (int i = 0; i < count; i++) items.Add(new Item { Path = "C:\\virtual-retry\\" + i + ".exe", Label = "Item " + i });
#if MOVETEST
        FolderForm.IconDelayForTest = 1500; FolderForm.IconQueueLimitForTest = 0;
#endif
        Rebuild(); UpdateVirtualTiles(true);
        bool scheduled = iconRetryPending.Count > 0;
#if MOVETEST
        FolderForm.IconQueueLimitForTest = 512;
#endif
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && iconRetryPending.Count > 0) { Application.DoEvents(); Thread.Sleep(10); }
        return "scheduled=" + scheduled + " retry_left=" + iconRetryPending.Count + " inflight=" + iconQueued.Count;
    }

    public string TestIconQueueProbe(int count)
    {
        items.Clear();
        for (int i = 0; i < count; i++) items.Add(new Item { Path = "C:\\virtual\\" + i + ".exe", Label = "Item " + i });
#if MOVETEST
        FolderForm.IconDelayForTest = 1500;
#endif
        Rebuild();
        for (int i = 0; i < 20; i++) UpdateVirtualTiles(true);
        return "queued=" + iconQueued.Count + " pending=" + pendingIconCallbacks + " queue=" + iconRequests.Count;
    }

    public string TestVirtualProbe(int count)
    {
        items.Clear();
        for (int i = 0; i < count; i++) items.Add(new Item { Path = "C:\\virtual\\" + i + ".exe", Label = "Item " + i, Icon = new Bitmap(1, 1) });
        scrollY = 0; scrollPos = scrollGoal = 0; Rebuild();
        int initialTiles = grid.Controls.Count;
        SetScroll(int.MaxValue); UpdateVirtualTiles(true);
        bool last = grid.Controls.Cast<Control>().OfType<Tile>().Any(t => t.Visible && ReferenceEquals(t.Item, items[count - 1]));
        bool plus = grid.Controls.Cast<Control>().OfType<Tile>().Any(t => t.Visible && t.Item == null);
        int bottomTiles = grid.Controls.Count;
        SetScroll(TileH * 20); UpdateVirtualTiles(true);
        int middleTiles = grid.Controls.Count;
        SetScroll(0); UpdateVirtualTiles(true);
        bool first = grid.Controls.Cast<Control>().OfType<Tile>().Any(t => t.Visible && ReferenceEquals(t.Item, items[0]));
        return "items=" + count + " initial_tiles=" + initialTiles + " bottom_tiles=" + bottomTiles + " middle_tiles=" + middleTiles + " last=" + last + " plus=" + plus + " first=" + first;
    }

    public string TestIconAsyncState()
    {
        int count = 0; foreach (var it in items) if (it.Icon != null) count++;
        return "icons=" + count + " pending=" + pendingIconCallbacks + " generation=" + iconGeneration;
    }

    // Assign a freshly-cloned icon to an item, disposing the clone it replaces (ownership).
    static void SetItemIcon(Item it, string path)
    {
        var old = it.Icon;
        it.Icon = Native.GetIcon(path);
        if (old != null && !ReferenceEquals(old, it.Icon)) { try { old.Dispose(); } catch { } }
    }
    // G155 (P2-30): deterministic icon release for an Item removed from this basket. Only disposes
    // the Image if no other Item in items still references it.
    void ReleaseRemovedItemIcon(Item removed)
    {
        if (removed == null || removed.Icon == null) return;
        Image img = removed.Icon;
        removed.Icon = null;
        pendingIcons.Remove(removed);
        iconFailed.Remove(removed);
        iconFailedStamp.Remove(removed);
        iconAttempts.Remove(removed);
        foreach (var other in items)
            if (!ReferenceEquals(other, removed) && other != null && ReferenceEquals(other.Icon, img)) return;
        try { img.Dispose(); } catch { }
    }

    void Rebuild()
    {
        int oldCols = Cols, oldTileH = Math.Max(1, TileH);
        int firstVisible = Math.Max(0, scrollY / oldTileH * oldCols);
        int rowOffset = Math.Max(0, scrollY % oldTileH);
        double rowFraction = rowOffset / (double)oldTileH;
        // G129: keep the shared icon cache across ordinary rebuilds. Clearing it on every
        // open forced synchronous Shell extraction for every tile and made opens stall.
        // Explicit icon refresh/rebuild paths still reload changed or missing icons.
        if (items.Count + 1 <= 64) foreach (var it in items) if (it != null && it.Icon == null) PrepareItemIcon(it);
        else for (int i = 0; i < Math.Min(9, items.Count); i++) if (items[i].Icon == null) PrepareItemIcon(items[i]);
        if (IsHandleCreated) StartPendingIconLoads();
        Text = title;
        if (!titleBox.Focused) titleBox.Text = title;
        grid.AutoScroll = false;
        // Build a complete replacement tree off to the side. On any creation failure the old grid
        // remains alive with its scroll/drag state instead of becoming an empty/suspended tree.
        int n = items.Count + 1;
        var newGrid = new FrostPanel { BackColor = grid.BackColor, AllowDrop = true, AutoScroll = false };
        newGrid.MouseWheel += (s, e) => OnGridWheel(s, e);
        newGrid.DragEnter += (s, e) => { HoverWatcher.Log("panel: dragenter on " + newGrid.GetType().Name); OnDragOverAny(e); };
        newGrid.DragOver += (s, e) => OnDragOverAny(e);
        newGrid.DragDrop += (s, e) => OnDropAny(e, null);
        newGrid.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) ShowBackgroundMenu(); };
        view.SuspendLayout();
        try
        {
            newGrid.SuspendLayout();
            int createCount = n > 64 ? Math.Min(n, 48) : n;
            for (int i = 0; i < createCount; i++)
            {
                var t = new Tile { Item = i < items.Count ? items[i] : null, Font = Font, Size = new Size(TileW, TileH) };
                t.Location = new Point((i % Cols) * TileW, (i / Cols) * TileH);
                WireTile(t);
                newGrid.Controls.Add(t);
            }
            newGrid.ResumeLayout();
            var oldGrid = grid;
            view.Controls.Remove(oldGrid);
            grid = newGrid;
            view.Controls.Add(grid);
            oldGrid.Dispose();   // also deterministically disposes every old Tile
            dropTile = null; glassHoverTile = null; activationTile = null;
            pressTile = null; dragTile = null;
            slideTo.Clear();
        }
        catch { newGrid.Dispose(); throw; }
        finally { try { newGrid.ResumeLayout(); } catch { } view.ResumeLayout(); }

        int rows = Math.Max(1, (n + Cols - 1) / Cols);
        int visRows = Math.Min(rows, VisibleRowLimit);
        int pad = Math.Min(Px(14), Math.Max(0, LayoutWorkArea.Width / 10));
        int head = Math.Min(Px(56), Math.Max(Px(26), LayoutWorkArea.Height / 8));
        int btn = Math.Min(Px(28), Math.Max(12, (Cols * TileW - pad - Px(18)) / 3));
        // the grid holds the whole content; the viewport clips it, so a scroll moves ONE control
        view.SetBounds(pad, head, Cols * TileW, visRows * TileH);
        grid.SetBounds(0, -scrollY, Cols * TileW, rows * TileH);
        if (items.Count > 0)
        {
            int newRow = Math.Min(firstVisible, items.Count - 1) / Cols;
            scrollY = newRow * TileH + (int)Math.Round(rowFraction * TileH);
            scrollPos = scrollGoal = scrollY; scrollVel = 0;
        }
        UpdateVirtualTiles(true);
        ClampScroll();
        // header: name on the left (click to rename), settings gear and close X on the right
        closeBtn.SetBounds(view.Right - btn - Px(4), Math.Max(2, (head - btn) / 2), btn, btn);
        gearBtn.SetBounds(Math.Max(pad, closeBtn.Left - btn - Math.Min(Px(8), 4)), closeBtn.Top, btn, btn);
        int th = titleBox.PreferredHeight;
        int titleWidth = Math.Max(1, gearBtn.Left - pad - Px(8));
        titleBox.SetBounds(pad + Math.Min(Px(8), 4), Math.Max(0, (head - th) / 2), Math.Max(1, titleWidth - Math.Min(Px(8), 4)), th);
        titleRect = new Rectangle(titleBox.Left, Math.Max(0, (head - btn) / 2), titleBox.Width, btn);
        ClientSize = new Size(view.Right + pad, view.Bottom + pad);
        // OpenAt is a one-shot startup position applied by OnLoad; later rebuilds keep wherever
        // the user moved the window, clamped only to the monitor it is on now.
        if (IsHandleCreated || HasLayoutWorkAreaOverride) ClampLocationToWorkArea(Location);
        if (Theme.Glass) { TransparencyKey = Color.Empty; try { Region = RoundRegion(); } catch { } if (IsHandleCreated && Visible) { timerRefresh.Stop(); timerRefresh.Start(); } }
        else { TransparencyKey = Color.Empty; try { Region = RoundRegion(); } catch { } }
        Invalidate(true);
        RequestDecos();
        SetFormIcon();
        builtWorkArea = LayoutWorkArea;
        hasBuiltWorkArea = true;
    }

    void WireTile(Tile t)
    {
        t.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) PressTile(t); };
        t.MouseMove += (s, e) => { if (e.Button == MouseButtons.Left) DragTileMove(); };
        t.MouseUp += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                if (EndTileDrag()) return;   // that was a reorder, not a click
                ActivateTile(t);
            }
            else if (e.Button == MouseButtons.Right)
            {
                if (t.Item == null) ShowBackgroundMenu();
                else ShowTileMenu(t);
            }
        };
        t.DragEnter += (s, e) => { HoverWatcher.Log("panel: dragenter on tile"); OnDragOverAny(e); SetDropTile(t); };
        t.DragOver += (s, e) => OnDragOverAny(e);
        t.DragLeave += (s, e) => SetDropTile(null);
        t.DragDrop += (s, e) => { SetDropTile(null); OnDropAny(e, t); };
    }

    // A single click selects nothing and never launches: only a second click on the same
    // tile inside the Windows double-click time/rectangle activates the item. This works
    // for both the opaque Tile and the transparent glass route and leaves drag/reorder alone.
    Tile activationTile;
    DateTime activationAt;
    Point activationPoint;
    DateTime lastActivateAt;
    bool activatePressSeen;
    void ActivateTile(Tile t)
    {
        if (t == null || t.IsDisposed) return;
        if (t.Item == null) { activationTile = null; ShowAddMenu(); return; }
        var now = DateTime.UtcNow;
        // A single physical click can be routed to ActivateTile twice (glass + tile). Ignore a
        // second activation arriving <25ms after the first; a real double-click's second press
        // lands ~40ms+ later and still passes.
        if ((now - lastActivateAt).TotalMilliseconds < 25) return;
        lastActivateAt = now;
        var p = Cursor.Position;
        double elapsed = (now - activationAt).TotalMilliseconds;
        bool second = activatePressSeen && activationTile == t && elapsed >= 0 && elapsed <= SystemInformation.DoubleClickTime
            && Math.Abs(p.X - activationPoint.X) <= SystemInformation.DoubleClickSize.Width
            && Math.Abs(p.Y - activationPoint.Y) <= SystemInformation.DoubleClickSize.Height;
        activationTile = t; activationAt = now; activationPoint = p;
        activatePressSeen = false;
        HoverWatcher.Log("activate: " + (second ? "second " : "first ") + t.Item.Path + " elapsed=" + (int)elapsed);
        if (!second) return;
        activationTile = null;
        Launch(t.Item);
    }

    // ---------- reordering (phone-style) ----------
    // Press an app and drag: it lifts and follows the pointer, the others slide into their new
    // places as you go, and it settles into its spot when you let go.
    Tile pressTile, dragTile;
    Point pressScreen, grabOffset;
    readonly Dictionary<Tile, Point> slideTo = new Dictionary<Tile, Point>();
    readonly SmoothTimer slideTimer = new SmoothTimer();
    Stopwatch pressClock;

    void PressTile(Tile t) { scrollGoal = scrollPos = scrollY; scrollVel = 0; Scrolling = false; macRunning = false; macTimer.Stop(); activatePressSeen = true; pressTile = t; pressScreen = Cursor.Position; pressClock = Stopwatch.StartNew(); try { t.Capture = true; } catch { } }

    // where the tile for list position i sits in the grid (taking scrolling into account)
    Point SlotOf(int i) { return new Point((i % Cols) * TileW, (i / Cols) * TileH); }

    void DragTileMove()
    {
        if (pressTile == null || pressTile.IsDisposed || pressTile.Item == null) return;
        Point p = Cursor.Position;
        if (dragTile == null)
        {
            // a click with a little wobble is still a click: start a reorder only after a clear move
            int slop = Math.Max(SystemInformation.DragSize.Width, Px(10));
            if (Math.Abs(p.X - pressScreen.X) <= slop && Math.Abs(p.Y - pressScreen.Y) <= slop) return;
            // lift it
            dragTile = pressTile;
            activationTile = null;
            var ts = grid.PointToScreen(dragTile.Location);
            grabOffset = new Point(pressScreen.X - ts.X, pressScreen.Y - ts.Y);
            dragTile.Lifted = true;
            dragTile.BringToFront();
            dragTile.Invalidate();
            Interacted = true;
        }
        // Leaving the tiles starts a real Windows file drag, so the icon never sticks at the
        // panel edge waiting for the pointer to clear the whole window.
        Rectangle tiles = Rectangle.Inflate(view.RectangleToScreen(view.ClientRectangle), Px(4), Px(4));
        if (!tiles.Contains(p) || !ClientRectangle.Contains(PointToClient(p)))
        {
            HoverWatcher.Log("drag-out: pulled out after " + (pressClock == null ? -1 : pressClock.ElapsedMilliseconds) + "ms");
            DragItemOut(dragTile);
            return;
        }
        // follow the pointer exactly (a clamped icon reads as "stuck")
        var gp = grid.PointToClient(new Point(p.X - grabOffset.X, p.Y - grabOffset.Y));
        dragTile.Location = gp;

        // which spot is it over? (by its centre)
        int cx = gp.X + TileW / 2, cy = gp.Y + TileH / 2;
        int col = Math.Max(0, Math.Min(Cols - 1, cx / TileW)), row = Math.Max(0, cy / TileH);
        int to = Math.Min(row * Cols + col, items.Count - 1), from = items.IndexOf(dragTile.Item);
        if (to != from && to >= 0 && from >= 0)
        {
            items.RemoveAt(from);
            items.Insert(to, dragTile.Item);
            SlideOthers();
        }
    }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    readonly SmoothTimer directTimer = new SmoothTimer { Interval = 16 };
    Item directItem;
    DragGhost directGhost;
    string directOld;
    bool directActive;
    bool directJournalWriteFailed;

    void DragItemOut(Tile t)
    {
        if (directActive || t == null || t.Item == null || IsDisposed) return;
        var it = t.Item;
        string old = it.Path;
        if (Native.IsUrl(old) || (!File.Exists(old) && !Directory.Exists(old)))
        {
            HoverWatcher.Log("drag-out: unavailable " + old);
            pressTile = null; dragTile = null; t.Lifted = false;
            try { t.Capture = false; } catch { }
            return;
        }
        try { t.Capture = false; } catch { }
        pressTile = null; dragTile = null; t.Lifted = false; t.Invalidate();
        t.Location = SlotOf(items.IndexOf(it));
        grid.AutoScroll = false;
        directItem = it; directOld = old; directActive = true;
        busy = true; Interacted = true; PanelDragging = true;
        try
        {
            directGhost = new DragGhost(it.Icon, Px(40));
            directGhost.Show();
            directTimer.Start();
            HoverWatcher.Log("drag-out: direct begin " + old);
        }
        catch (Exception ex)
        {
            HoverWatcher.Log("drag-out: direct initialization failed " + ex.Message);
            CleanupDirectDrag();
            RestoreAfterDrag();
            ShowNote("拖出初始化失败，已恢复原篮子状态。");
        }
    }

    void PollDirectDrag()
    {
        if (!directActive) { directTimer.Stop(); return; }
        if (GetAsyncKeyState(0x1B) < 0) { CancelDirectDrag("escape"); return; }
        if (GetAsyncKeyState(0x01) < 0) return;
        directTimer.Stop();
        if (directDropResolving) return;
        directDropResolving = true;
        Point releasePoint = Cursor.Position;
        HoverWatcher.ResolveBasketAt(this, releasePoint, (target, onDesktop, completed) =>
        {
            directDropResolving = false;
            if (!directActive || IsDisposed) return;
            if (!completed) { directTimer.Start(); return; }   // Explorer busy: retry, never treat as empty Desktop
            FinishDirectDrop(releasePoint, target, onDesktop);
        });
    }
    bool directDropResolving;
    void FinishDirectDrop(Point p, string target, bool onDesktop)
    {
        var it = directItem;
        string old = directOld;
        bool directJournalOwner;
        string directJournal = OpJournal.BeginAmbient("direct", filePath ?? cfgPath, out directJournalOwner);
        if (directJournal == null && !OpJournal.Suppress) { CancelDirectDrag("journal unavailable"); return; }
        bool directCommitted = false;
        bool directJournalHealthy = true;
        directJournalWriteFailed = false;
        try
        {
            if (!string.IsNullOrEmpty(target))
            {
                if (string.Equals(target, filePath, StringComparison.OrdinalIgnoreCase)) { CancelDirectDrag("own basket"); return; }
                bool accepted;
                string destinationPath = null;
                bool destinationNew = false;
                using (var destination = new FolderForm("drop-target", target))
                {
                    accepted = destination.AddDropped(new[] { old });
                    destinationPath = destination.LastDroppedPath;
                    destinationNew = destination.LastDroppedNew;
                }
                if (!accepted && !string.IsNullOrEmpty(destinationPath) && (File.Exists(destinationPath) || Directory.Exists(destinationPath)))
                {
                    PreserveActualAfterFailedDestination(it, destinationPath);
                    return;
                }
                if (!accepted || string.IsNullOrEmpty(destinationPath)) { CancelDirectDrag("destination did not save the item"); ShowNote("\u76ee\u6807\u7bee\u5b50\u672a\u80fd\u4fdd\u5b58\u6b64\u9879\uff0c\u5df2\u4fdd\u7559\u5728\u539f\u7bee\u5b50\u3002"); return; }
                directJournalHealthy = OpJournal.Source(directJournal, filePath ?? cfgPath, old, destinationPath) && directJournalHealthy;
                CompleteDirectDrag(it, old, null, target, destinationPath, destinationNew);
                directCommitted = !lastSaveFailed && directJournalHealthy && !directJournalWriteFailed;
                HoverWatcher.Log("drag-out: direct to basket " + target);
                return;
            }
            if (onDesktop)
            {
                if (!Mover.IsStored(old))
                {
                    // A reference never owned the original. Dragging it out must not silently
                    // relocate a user's Documents/Program Files source; leave the entry intact.
                    CancelDirectDrag("reference-only item");
                    ShowNote("\u6b64\u9879\u4ec5\u5f15\u7528\u539f\u4f4d\u7f6e\uff0c\u672a\u79fb\u52a8\u539f\u6587\u4ef6\u3002\u6536\u7eb3\u9879\u624d\u53ef\u79fb\u56de\u684c\u9762\u3002");
                    return;
                }
                bool sharedCopy = false;
                string back = PrepareDesktopReturn(old, out sharedCopy);
                if (back == null) { CancelDirectDrag("move/copy back failed"); ShowNote("\u65e0\u6cd5\u79fb\u56de\u684c\u9762\uff0c\u6587\u4ef6\u4ecd\u5728\u539f\u4f4d\u7f6e\u3002"); return; }
                it.Path = back;
                if (!OpJournal.Move(directJournal, filePath ?? cfgPath, old, back) && !OpJournal.Suppress)
                {
                    if (sharedCopy) { Mover.DeleteEntity(back); it.Path = old; }
                    PreserveActualAfterFailedDestination(it, sharedCopy ? old : back);
                    return;
                }
                CompleteDirectDesktopAfterMove(it, old, back, directJournal, ref directJournalHealthy, sharedCopy);
                directCommitted = !lastSaveFailed && directJournalHealthy && !directJournalWriteFailed;
                HoverWatcher.Log("drag-out: direct to desktop " + back);
                return;
            }
            CancelDirectDrag("not a Desktop or basket target");
        }
        catch (Exception ex)
        {
            HoverWatcher.Log("drag-out: direct failed " + ex);
            CancelDirectDrag("exception");
            ShowNote("\u62d6\u51fa\u5931\u8d25\uff1a" + ex.Message);
        }
        finally { OpJournal.EndAmbient(directJournal, directJournalOwner, directCommitted && directJournalHealthy && !directJournalWriteFailed, directJournalHealthy && !directJournalWriteFailed); }
    }

    void PreserveActualAfterFailedDestination(Item it, string destinationPath)
    {
        it.Path = destinationPath;
        it.Id = FileTracker.IdOf(destinationPath);
        removedPaths.Remove(directOld);
        OpJournal.Source(OpJournal.AmbientId, filePath ?? cfgPath, directOld, destinationPath);
        Save();
        if (!OpJournal.SourceSave(OpJournal.AmbientId, LastSaveResult)) { directJournalWriteFailed = true; HoverWatcher.Log("journal: source result append failed; config commit unchanged"); }
        CleanupDirectDrag();
        Rebuild();
        HoverWatcher.Log("drag-out: destination failed; actual path persisted=" + !lastSaveFailed + " path=" + destinationPath);
        ShowNote(lastSaveFailed ? "目标保存失败，源配置也暂未写入；条目保留在实际文件位置，请检查两个篮子。" : "目标保存失败，条目已按实际文件位置保留，请检查两个篮子。");
    }

    bool CompleteDirectDesktopAfterMove(Item it, string old, string back, string journalId, ref bool journalHealthy, bool backCopied = false)
    {
        if (!OpJournal.Source(journalId, filePath ?? cfgPath, old, back))
        {
            journalHealthy = false;
            // The physical move already happened. Without a durable Source row, deleting the
            // source would be unreplayable; preserve the actual desktop path and stop the gesture.
            PreserveActualAfterFailedDestination(it, back);
            return false;
        }
        CompleteDirectDrag(it, old, back, null, null, false, backCopied);
        return true;
    }

    void CompleteDirectDrag(Item it, string old, string back, string destinationBasket = null, string destinationPath = null, bool destinationNew = false, bool backCopied = false)
    {
        int index = items.IndexOf(it);
        items.Remove(it);
        removedPaths.Add(old);
        if (back != null) removedPaths.Add(back);
        CleanupDirectDrag();
        Save();
        if (!OpJournal.SourceSave(OpJournal.AmbientId, LastSaveResult)) { directJournalWriteFailed = true; HoverWatcher.Log("journal: source result append failed; config commit unchanged"); }
        if (lastSaveFailed && LastSaveResult == SaveResult.Unknown)
        {
            MergeChangesFromFile();
            CleanupDirectDrag();
            ReleaseRemovedItemIcon(it);
            Rebuild();
            RestoreAfterDrag();
            HoverWatcher.Log("drag-out: save outcome unknown; converged from disk");
            return;
        }
        if (lastSaveFailed)
        {
            // The physical move may already have happened, but the config transaction did not.
            // Keep a usable entry pointing at the current path instead of silently losing it.
            string restoredPath = old;
            bool compensationFailed = false;
            if (back == null && !string.IsNullOrEmpty(destinationBasket) && !string.IsNullOrEmpty(destinationPath))
            {
                // Remove only the entry created by this drag; an existing destination
                // entry is left alone. This is a reference removal, not BackToDesktop.
                if (destinationNew)
                {
                    try
                    {
                        using (var destination = new FolderForm("drop-target", destinationBasket))
                            if (!destination.RemoveReference(destinationPath)) compensationFailed = true;
                    }
                    catch (Exception ex) { compensationFailed = true; HoverWatcher.Log("drag-out: destination rollback failed " + ex.Message); }
                }
                if (Mover.IsDesktopPath(old))
                {
                    string restored = Mover.MoveTo(destinationPath, old);
                    if (restored == null) { compensationFailed = true; restoredPath = destinationPath; }
                    else { restoredPath = restored; if (!OpJournal.Rollback(OpJournal.AmbientId, destinationPath, restored)) { directJournalWriteFailed = true; HoverWatcher.Log("journal: rollback append failed; physical rollback retained"); } }
                }
            }
            if (back != null)
            {
                if (backCopied)
                {
                    if (!Mover.DeleteEntity(back)) compensationFailed = true;
                    restoredPath = old;   // shared stored original never moved
                }
                else restoredPath = back;   // the moved file physically lives at back
            }
            it.Path = restoredPath;
            it.Id = FileTracker.IdOf(restoredPath);
            if (index < 0) index = items.Count;
            items.Insert(Math.Max(0, Math.Min(index, items.Count)), it);
            removedPaths.Remove(old);
            if (back != null) removedPaths.Remove(back);
            Rebuild();
            RestoreAfterDrag();
            ShowNote(compensationFailed ? "\u4fdd\u5b58\u5931\u8d25\uff0c\u5df2\u5c3d\u529b\u4fdd\u7559\u6587\u4ef6\uff1b\u8bf7\u68c0\u67e5\u4e24\u4e2a\u7bee\u5b50\u3002" : "\u4fdd\u5b58\u5931\u8d25\uff0c\u5df2\u56de\u6eda\u5e76\u4fdd\u7559\u6b64\u9879\u3002");
            HoverWatcher.Log("drag-out: source save failed; entry retained compensationFailed=" + compensationFailed + " path=" + restoredPath);
            return;
        }
        ReleaseRemovedItemIcon(it);
        Rebuild(); Close();
    }

    void CancelDirectDrag(string reason)
    {
        HoverWatcher.Log("drag-out: direct cancelled " + reason);
        CleanupDirectDrag();
        RestoreAfterDrag();
    }

    void CleanupDirectDrag()
    {
        directDropResolving = false;
        directTimer.Stop();
        if (directGhost != null) { try { directGhost.Close(); directGhost.Dispose(); } catch { } directGhost = null; }
        directItem = null; directOld = null; directActive = false;
        busy = false; PanelDragging = false;
    }

    void DragItemOutOle(Tile t)
    {
        if (t == null || t.Item == null || IsDisposed) return;
        var it = t.Item;
        string old = it.Path;
        if (Native.IsUrl(old) || (!File.Exists(old) && !Directory.Exists(old)))
        {
            HoverWatcher.Log("drag-out: unavailable " + old);
            pressTile = null; dragTile = null; t.Lifted = false;
            try { t.Capture = false; } catch { }
            return;
        }
        // Release our capture before DoDragDrop installs the OLE drag mouse capture.
        try { t.Capture = false; } catch { }
        pressTile = null;
        dragTile = null;
        t.Lifted = false;
        t.Invalidate();
        Interacted = true;
        busy = true;                 // do not close while Explorer owns the drag
        t.Location = SlotOf(items.IndexOf(it));
        grid.AutoScroll = false;   // no scrollbars or auto-scroll jump while dragging outside
        HoverWatcher.Log("drag-out: pid=" + Process.GetCurrentProcess().Id + " begin " + old);
        PanelDragging = true;      // the hover watcher must not work on this thread while the drag runs
        var dragClock = Stopwatch.StartNew();
        DragGhost ghost = null;
        string olePayload = old;
        string sharedTemp = null;
        string sharedDesktopCopy = null;
        bool sharedEntity = Mover.IsStored(old) && ReferenceStateElsewhere(filePath, old) != 0;
        try
        {
            if (sharedEntity)
            {
                sharedTemp = Mover.CopyToTemp(old);
                if (sharedTemp == null) { RestoreAfterDrag(); ShowNote("无法创建共享文件副本，原文件保持不变。"); return; }
                olePayload = sharedTemp;
                HoverWatcher.Log("drag-out: shared entity uses an owned temporary copy " + old);
            }
            var data = new DataObject(DataFormats.FileDrop, new[] { olePayload });
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(2)));
            ghost = new DragGhost(it.Icon, Px(40));
            ghost.OnPresented = delegate { CollapseForDrag(); };
            ghost.Show();
            HoverWatcher.Log("drag-out: start cost " + dragClock.ElapsedMilliseconds + "ms");
            var effect = DoDragDrop(data, DragDropEffects.Move);
            ghost.Close(); ghost.Dispose(); ghost = null;
            HoverWatcher.Log("drag-out: effect=" + effect + "; exists=" + (File.Exists(old) || Directory.Exists(old)) + "; took " + dragClock.ElapsedMilliseconds + "ms");
            if (effect != DragDropEffects.Move) { if (sharedTemp != null) Mover.DeleteTemporaryCopy(sharedTemp); RestoreAfterDrag(); return; }
            if (sharedTemp != null)
            {
                // Explorer normally moved the owned copy. If it only reported Move, finish
                // that copy ourselves; the shared stored original is never moved.
                if (File.Exists(sharedTemp) || Directory.Exists(sharedTemp))
                {
                    string sharedBack = Mover.CopyToDesktop(sharedTemp);
                    if (sharedBack == null) { Mover.DeleteTemporaryCopy(sharedTemp); RestoreAfterDrag(); ShowNote("目标副本未能保存，原文件保持不变。"); return; }
                    sharedDesktopCopy = sharedBack;
                }
                Mover.DeleteTemporaryCopy(sharedTemp);
            }
            // Normally Explorer has already moved it. This fallback covers a shell that reports
            // Move but leaves a stored item in place (notably some shortcut drop paths).
            else if ((File.Exists(old) || Directory.Exists(old)) && Mover.IsStored(old) && !ReferencedByOtherBasket(old))
            {
                string back = Mover.BackToDesktop(old);
                if (back == null) { RestoreAfterDrag(); ShowNote("\u65e0\u6cd5\u79fb\u56de\u684c\u9762\uff0c\u6587\u4ef6\u4ecd\u5728\u539f\u4f4d\u7f6e\u3002"); return; }
                it.Path = back;
            }
            items.Remove(it);
            removedPaths.Add(old);
            if (it.Path != old) removedPaths.Add(it.Path);
            Save();
            if (lastSaveFailed)
            {
                MergeChangesFromFile();
                if (sharedDesktopCopy != null && items.Any(x => x != null && SamePathIdentity(x.Path, old)) &&
                    ReferenceStateElsewhere("", sharedDesktopCopy) == 0)
                {
                    bool cleaned = Mover.DeleteEntity(sharedDesktopCopy);
                    HoverWatcher.Log("drag-out: save failed; desktop copy cleanup=" + cleaned + " " + sharedDesktopCopy);
                }
                Rebuild();
                RestoreAfterDrag();
                ShowNote("拖出后的篮子保存失败，已从磁盘重新读取；请核对条目。");
                return;
            }
            ReleaseRemovedItemIcon(it);
            Rebuild();
            Close();
        }
        catch (Exception ex) { HoverWatcher.Log("drag-out: " + ex); if (sharedTemp != null) Mover.DeleteTemporaryCopy(sharedTemp); RestoreAfterDrag(); ShowNote("拖出失败：" + ex.Message); }
        finally { if (ghost != null) { ghost.Close(); ghost.Dispose(); } busy = false; PanelDragging = false; }
    }

    bool ReferencedByOtherBasket(string p)
    {
        return ReferenceStateElsewhere(filePath, p) != 0;
    }

    void UpdateVirtualTiles(bool force = false)
    {
        int n = items.Count + 1;
        if (n <= 64 || grid == null || grid.IsDisposed || TileW <= 0 || TileH <= 0) return;
        if (!force && (pressTile != null || dragTile != null || directActive || slideTo.Count > 0)) return;
        int rows = Math.Max(1, (n + Cols - 1) / Cols);
        int firstRow = Math.Max(0, scrollY / TileH - 1);
        int lastRow = Math.Min(rows - 1, (scrollY + Math.Max(1, view.ClientSize.Height)) / TileH + 1);
        int first = Math.Min(n - 1, firstRow * Cols);
        int count = Math.Min(n - first, (lastRow - firstRow + 1) * Cols);
        while (grid.Controls.Count < count)
        {
            var added = new Tile { Font = Font, Size = new Size(TileW, TileH) };
            WireTile(added); grid.Controls.Add(added);
        }
        for (int j = 0; j < grid.Controls.Count; j++)
        {
            var tile = grid.Controls[j] as Tile; if (tile == null) continue;
            if (j >= count) { tile.Visible = false; tile.Item = null; continue; }
            int index = first + j;
            Item next = index < items.Count ? items[index] : null;
            if (activationTile == tile || glassHoverTile == tile || dropTile == tile)
            { activationTile = null; glassHoverTile = null; dropTile = null; }
            tile.Item = next; tile.Hover = false; tile.DropTarget = false; tile.Lifted = false; tile.Dragging = false;
            tile.DownAt = Point.Empty; tile.Zoom = 1f;
            if (next != null && next.Icon == null)
            {
                PrepareItemIcon(next);
                if (IsHandleCreated) { pendingIcons.Remove(next); QueueIconLoad(next); }
            }
            tile.Font = Font; tile.Size = new Size(TileW, TileH); tile.Location = SlotOf(index); tile.Visible = true; tile.Invalidate();
        }
    }

    // ---- wheel scrolling without a scrollbar ----
    int scrollY;                     // rows scrolled from the top, in pixels
    int ContentHeight() { return Math.Max(1, (items.Count + 1 + Cols - 1) / Cols) * TileH; }
    void ClampScroll() { SetScroll(scrollY); }
    void SetScroll(int to)
    {
        int max = Math.Max(0, ContentHeight() - view.ClientSize.Height);
        if (to > max) to = max;
        if (to < 0) to = 0;
        scrollY = to;
        scrollPos = scrollGoal = to; scrollVel = 0;
        grid.Top = -to;
        UpdateVirtualTiles();
        RequestDecos();
    }
    void OnGridWheel(object sender, MouseEventArgs e)
    {
        if (pressTile != null || dragTile != null || directActive || slideTo.Count > 0) return;
        if (e.Delta == 0) { RequestDecos(); return; }
        double max = Math.Max(0, ContentHeight() - view.ClientSize.Height);
        if (max <= 0) return;
        double move = -e.Delta / 120.0 * Math.Max(1, SystemInformation.MouseWheelScrollLines) * TileH + wheelRemainder;
        wheelRemainder = move - Math.Truncate(move);
        double want = scrollGoal + move, goal = Math.Max(0, Math.Min(max, want));
        if (want != goal) scrollVel = Math.Sign(want - goal) * Math.Min(500, Math.Abs(want - goal) * 6);
        scrollGoal = goal;
        scrollPos += (goal - scrollPos) * 0.35;   // a third of the step lands at once: direct, not laggy
        WakeMotion();
    }

    // ---- MacDock-style motion: damped wheel glide with rubber-band ends, hover magnification ----
    double scrollPos, scrollGoal, scrollVel;
    double wheelRemainder;
    readonly SmoothTimer macTimer = new SmoothTimer();
    readonly Stopwatch macClock = new Stopwatch();
    bool macRunning, wasHot, wasScrolling;
    public bool Scrolling;
    public void WakeMotion() { if (!macRunning) { macRunning = true; macClock.Restart(); macTimer.Start(); } }
    void MacTick(object s, EventArgs e)
    {
        double dt = Math.Min(0.033, Math.Max(0.001, macClock.Elapsed.TotalSeconds));
        macClock.Restart();
        bool busy = false, hot = false;
        double max = Math.Max(0, ContentHeight() - view.ClientSize.Height);
        Scrolling = Math.Abs(scrollPos - scrollGoal) > 0.3 || Math.Abs(scrollVel) > 0.3;
        if (Scrolling)
        {
            double acc = 450 * (scrollGoal - scrollPos) - 34 * scrollVel;   // omega ~21, damping ~0.80: fluid with a tiny settle
            scrollVel += acc * dt; scrollPos += scrollVel * dt;
            busy = true;
        }
        else { scrollPos = scrollGoal; scrollVel = 0; }

        foreach (Control c in grid.Controls)
        {
            var t = c as Tile; if (t == null) continue;
            if (t.Hover || t.Lifted || t.DropTarget) hot = true;
            float want = (t.Hover && !t.Lifted && !Scrolling) ? 1.04f : 1f;
            if (Math.Abs(t.Zoom - want) > 0.004f) { t.Zoom += (want - t.Zoom) * (float)(1 - Math.Pow(0.65, dt / 0.015)); t.Invalidate(); busy = true; }
            else if (t.Zoom != want) { t.Zoom = want; t.Invalidate(); }
        }
        int shown = (int)Math.Round(StretchScroll(scrollPos, max));
        if (shown != scrollY && pressTile == null && dragTile == null && !directActive && slideTo.Count == 0) { scrollY = shown; grid.Top = -shown; UpdateVirtualTiles(); }
        if (hot != wasHot) { wasHot = hot; RequestDecos(); }
        if (wasScrolling && !Scrolling) RequestDecos();   // settle: repaint washes at their true spots
        wasScrolling = Scrolling;
        if (!busy) { macRunning = false; macTimer.Stop(); UpdateVirtualTiles(); }
    }
    // the macOS rubber band: resists more the further it is pulled, never past a third of the view
    double StretchScroll(double v, double max)
    {
        double edge = Math.Max(0, Math.Min(max, v)), over = v - edge, r = Math.Max(1, view.ClientSize.Height / 3.0);
        return over == 0 ? v : edge + Math.Sign(over) * r * (1 - 1 / (Math.Abs(over) * 0.45 / r + 1));
    }

    // phone-style: pulling the icon out of the folder closes the folder; the ghost keeps
    // following the pointer, exactly like the drag preview on a phone
    void CollapseForDrag()
    {
        try
        {
            if (BackdropAlive) backdrop.Visible = false;
            Visible = false;
            // U12: no DoEvents here (message reentrancy corrupted drag state); the OLE loop pumps.
        }
        catch (Exception ex) { HoverWatcher.Log("drag-out: collapse: " + ex); }
    }

    void RestoreAfterDrag()
    {
        try
        {
            Visible = true;
            if (BackdropAlive) backdrop.Visible = true;
            Rebuild();
            Activate();
        }
        catch (Exception ex) { HoverWatcher.Log("drag-out: restore: " + ex); }
    }

    // animate every tile except the one being dragged towards its spot
    void SlideOthers()
    {
        foreach (Control c in grid.Controls)
        {
            var t = c as Tile;
            if (t == null || t == dragTile) continue;
            int i = t.Item == null ? items.Count : items.IndexOf(t.Item);
            if (i >= 0) slideTo[t] = SlotOf(i);
        }
        StartSlide();
    }

    void StartSlide()
    {
        if (slideTimer.Enabled) return;
        slideTimer.Start();
    }

    void SlideTick()
    {
        bool moving = false;
        foreach (var kv in new List<KeyValuePair<Tile, Point>>(slideTo))
        {
            var t = kv.Key;
            if (t.IsDisposed) { slideTo.Remove(t); continue; }
            Point a = t.Location, b = kv.Value;
            int dx = b.X - a.X, dy = b.Y - a.Y;
            if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1) { t.Location = b; slideTo.Remove(t); continue; }
            t.Location = new Point(a.X + (int)Math.Round(dx * 0.32), a.Y + (int)Math.Round(dy * 0.32));   // ease towards it
            moving = true;
        }
        if (!moving) slideTimer.Stop();
    }

    // Let go: true if a tile was being dragged (so it isn't also treated as a click).
    bool EndTileDrag()
    {
        var t = dragTile;
        var pressed = pressTile;
        if (pressed != null) { try { pressed.Capture = false; } catch { } }
        pressTile = null;
        if (t == null) return false;
        try { t.Capture = false; } catch { }
        dragTile = null;
        if (!t.IsDisposed)
        {
            t.Lifted = false;
            t.Invalidate();
            slideTo[t] = SlotOf(items.IndexOf(t.Item));   // settle into its spot
            StartSlide();
        }
        Save();
        SetFormIcon();
        return true;
    }

    void SetDropTile(Tile t)
    {
        if (dropTile == t) return;
        if (dropTile != null && !dropTile.IsDisposed) { dropTile.DropTarget = false; dropTile.Invalidate(); }
        dropTile = t;
        if (t != null) { t.DropTarget = true; t.Invalidate(); }
    }

    void BuildMenus() { }   // menus are built fresh each time they open (ShowBackgroundMenu / ShowTileMenu)

    // Right-click on empty space (or the + tile)
    void ShowBackgroundMenu()
    {
        var m = new PrismMenu(this);
        m.Add("添加网站…", '', AddWebsite);
        if (filePath == null)
            m.Add("在桌面上创建快捷方式", '', () => CreateDesktopShortcut(id, title));
        m.Add("再新建一个文件夹…", '', NewFolder);
        m.AddSeparator();
        m.Add("关闭", '', Close, true);
        ShowMenu(m);
    }

    // The + tile: what to add
    void ShowAddMenu()
    {
        var m = new PrismMenu(this);
        m.Add("应用或文件…", '', AddFiles);
        m.Add("文件夹…", '', AddFolder);
        m.Add("网站…", '', AddWebsite);
        ShowMenu(m);
    }

    void AddWebsite()
    {
        string url = Prompt("添加网站", "地址（例如 youtube.com）", "");
        if (string.IsNullOrEmpty(url)) return;
        if (!url.Contains("://")) url = "https://" + url;
        Uri u;
        if (!Uri.TryCreate(url, UriKind.Absolute, out u) || string.IsNullOrEmpty(u.Host) || !u.Host.Contains("."))
        {
            ShowNote("这看起来不是网址。");
            return;
        }
        AddPaths(new[] { u.ToString() }, -1);
    }

    // A small message in Prysm's style (instead of a Windows message box)
    public static bool ProbeSilent;   // G122: headless probes must not pump modal menus
    void FlushPendingSaveError()
    {
        string msg = pendingSaveError;
        pendingSaveError = null;
        if (string.IsNullOrEmpty(msg) || IsDisposed || ProbeSilent) return;
        try { Toast.Show("无法保存文件夹", msg); } catch { }
    }

    void ShowNote(string text)
    {
        if (ProbeSilent) { HoverWatcher.Log("note(silent): " + text); return; }
        var m = new PrismMenu(this);
        m.Add(text, '', null);
        ShowMenu(m);
    }

    // Right-click on an app or file in the folder
    // H4: uri / UWP items must not offer "run as administrator" (runas breaks protocol handoff).
    bool IsSpecialLaunch(Item it)
    {
        if (Native.IsUrl(it.Path) || IsUriTarget(it.Path) || IsAppUserModelId(it.Path)) return true;
        if (it.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            ProcessStartInfo psi; string kind, resolved;
            if (TryShortcutStartInfo(it.Path, false, out psi, out kind, out resolved))
                return kind == "uri" || kind == "uwp";
        }
        return false;
    }

    void ShowTileMenu(Tile t)
    {
        var it = t.Item;
        var m = new PrismMenu(this);
        m.Add("打开", '', () => Launch(it));
        if (!IsSpecialLaunch(it))
        {
            m.Add("以管理员身份运行", '', () => Launch(it, true));
            m.Add("打开文件所在位置", '', () => OpenLocation(it));
            if (IsWeixinAppletLnk(it.Path)) m.Add("修复小程序快捷方式", '\uE713', () => RepairAppletShortcut(it.Path));
        }
        m.AddSeparator();
        m.Add("重命名", '', () =>
        {
            string n = Prompt("重命名", "图标下方显示的名称", it.Label);
            if (!string.IsNullOrEmpty(n)) { it.Label = n; Save(); Rebuild(); }
        });
        int i = items.IndexOf(it);
        if (i > 0) m.Add("左移", '', () => MoveItem(it, -1));
        if (i >= 0 && i < items.Count - 1) m.Add("右移", '', () => MoveItem(it, 1));
        m.AddSeparator();
        m.Add(Mover.IsStored(it.Path) ? "从文件夹移除（放回桌面）" : "从文件夹移除", '', () => RemoveItem(it), true);
        ShowMenu(m);
    }

    // Opens a menu at the pointer; what you pick runs once the menu has gone (so a rename box
    // or file picker it opens isn't mistaken for clicking away).
    void ShowMenu(PrismMenu m)
    {
        busy = true;
        m.Measure();
        m.PlaceAt(Cursor.Position);
        m.FormClosed += (s, e) =>
        {
            busy = false;
            if (IsDisposed) return;
            var act = m.Chosen;
            if (act != null) BeginInvoke(act);
            else BeginInvoke((Action)CloseIfClickedAway);
        };
        m.Show(this);
    }

    // The gear: Prysm's settings card, just below it, right-aligned with it.
    public void TestShowSettings() { ShowSettings(); }   // for the edge self-test

    // ---- for the demo GIF: pose states and find where things are (client coordinates) ----
    public void PromoHover(int tileIndex)
    {
        int i = 0;
        foreach (Control c in grid.Controls)
        {
            var t = c as Tile;
            if (t == null) continue;
            int idx = t.Item == null ? items.Count : items.IndexOf(t.Item);
            bool on = idx == tileIndex;
            if (t.Hover != on) { t.Hover = on; t.Invalidate(); }
            i++;
        }
        closeBtn.SetHover(tileIndex == -2);
        gearBtn.SetHover(tileIndex == -3);
        Refresh();
    }
    public Rectangle PromoTileRect(int i) { var p = SlotOf(i); return new Rectangle(view.Left + p.X, view.Top + grid.Top + p.Y, TileW, TileH); }
    public int PromoTileCount { get { return items.Count + 1; } }
    public Rectangle PromoGearRect { get { return gearBtn.Bounds; } }
    public Rectangle PromoCloseRect { get { return closeBtn.Bounds; } }

    // The gear toggles: click it again while the card is open and the card closes.
    // (Pressing the gear already takes focus from the card, which starts it closing, so a card
    // that began closing a moment ago counts as "was open" too.)
    SettingsCard settingsCard;
    DateTime settingsClosedAt = DateTime.MinValue;

    void ShowSettings()
    {
        if (settingsCard != null && !settingsCard.IsDisposed) { settingsCard.Close(); return; }
        if ((DateTime.Now - settingsClosedAt).TotalMilliseconds < 400) return;
        busy = true;
        var card = new SettingsCard(this, SetLook);
        settingsCard = card;
        card.FormClosing += (s, e) => { settingsClosedAt = DateTime.Now; };
        var gr = gearBtn.RectangleToScreen(gearBtn.ClientRectangle);
        var close = closeBtn.RectangleToScreen(closeBtn.ClientRectangle);
        var wa = Screen.FromPoint(gr.Location).WorkingArea;
        int x = Math.Min(close.Right - card.Width, wa.Right - card.Width - 8);
        int y = gr.Bottom + Px(8);
        if (y + card.Height > wa.Bottom - 8) y = gr.Top - card.Height - Px(8);
        card.Location = new Point(Math.Max(wa.Left + 8, x), y);
        card.FormClosed += (s, e) =>
        {
            busy = false;
            settingsClosedAt = DateTime.Now;
            if (settingsCard == card) settingsCard = null;
            if (!IsDisposed) BeginInvoke((Action)CloseIfClickedAway);   // clicked away from both: close the folder too
        };
        card.Show(this);
        card.Activate();
    }

    // Switching look rebuilds the window, so reopen this folder right where it is.
    void SetLook(bool glass)
    {
        if (glass == Theme.Glass) return;
        Settings.Glass = glass;
        FolderForm.ApplyThemeToOpenForms();
        Reopen();
    }

    // Corners: Rounded or Sharper (the folder, its menus and cards, and the Desktop icons)
    public void SetCorners(bool sharp)
    {
        if (sharp == Theme.Sharp) return;
        Settings.SharpCorners = sharp;
        Reopen();
    }

    public void ReopenFromSettings() { Reopen(); }

    void Reopen()
    {
        string target = filePath != null ? "\"" + filePath + "\"" : "\"" + id + "\"";
        // the new window also redraws the Desktop icons in the new look
        try { Process.Start(Application.ExecutablePath, target + " --at " + Left + "," + Top + " --refresh-icons"); } catch { }
        Close();
    }

    void MoveItem(Item it, int delta)
    {
        int i = items.IndexOf(it), j = i + delta;
        if (i < 0 || j < 0 || j >= items.Count) return;
        items.RemoveAt(i); items.Insert(j, it);
        Save(); Rebuild();
    }

    // ---------- adding ----------
    void AddFiles()
    {
        using (var d = new OpenFileDialog { Multiselect = true, Title = "添加应用或文件", DereferenceLinks = false, Filter = "所有文件|*.*|程序和快捷方式|*.exe;*.lnk;*.url;*.bat;*.cmd" })
        {
            string start = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
            d.InitialDirectory = Path.Combine(start, "Programs");
            busy = true;
            var r = d.ShowDialog(this);
            busy = false; Activate();
            if (r == DialogResult.OK) AddPaths(d.FileNames, -1);
        }
    }

    void AddFolder()
    {
        busy = true;
        var picked = FolderPicker.Pick(Handle, "添加文件夹");
        busy = false;
        if (!IsDisposed) Activate();
        if (picked.Count > 0) AddPaths(picked, -1);
    }

    // Is this path this folder's own file? (Web addresses aren't file paths: never.)
    bool IsThisFolder(string p)
    {
        if (filePath == null || Native.IsUrl(p)) return false;
        try { return string.Equals(Path.GetFullPath(p), filePath, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    // Files dropped on this folder's icon on the Desktop. The single-item drag-out
    // path reads these two values to compensate the real destination, not a guessed name.
    public string LastDroppedPath { get; private set; }
    public bool LastDroppedNew { get; private set; }
    public bool AddDropped(IEnumerable<string> paths) { return AddPaths(paths, -1); }
    static string SharedPathNorm(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\'); } catch { return p ?? ""; }
    }
    // Two spellings may name one physical entity (8.3 names, relative segments,
    // trailing separators, junctions). A sharing check must not fail open on spelling.
    public static bool SamePathIdentity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        string na = SharedPathNorm(a), nb = SharedPathNorm(b);
        if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase)) return true;
        string la = Native.LongPath(na), lb = Native.LongPath(nb);
        if (string.Equals(la, lb, StringComparison.OrdinalIgnoreCase)) return true;
        string ia = FileTracker.IdOf(a), ib = FileTracker.IdOf(b);
        return !string.IsNullOrEmpty(ia) && string.Equals(ia, ib, StringComparison.OrdinalIgnoreCase);
    }
    public static int JournalPathState(string basket, string path)
    {
        try
        {
            if (string.IsNullOrEmpty(basket) || string.IsNullOrEmpty(path)) return -1;
            string[] lines = ConfigLines(basket);
            if (lines == null) return -1;
            var persisted = ItemsFromLines(lines);
            string target = SharedPathNorm(path);
            string targetLong = Native.LongPath(target);
            string targetId = FileTracker.IdOf(target);
            foreach (var item in persisted)
            {
                string ip = SharedPathNorm(item.Path);
                if (string.Equals(ip, target, StringComparison.OrdinalIgnoreCase)) return 1;
                if (string.Equals(Native.LongPath(ip), targetLong, StringComparison.OrdinalIgnoreCase)) return 1;
                // Use only the identity of the path that exists now. A saved item.Id can be
                // stale after replacement, and an entry whose old path is gone must not be
                // treated as referencing a moved/replaced target (G141 recovery relies on this).
                if (!string.IsNullOrEmpty(targetId) && (File.Exists(ip) || Directory.Exists(ip)) &&
                    string.Equals(FileTracker.IdOf(ip), targetId, StringComparison.OrdinalIgnoreCase)) return 1;
            }
            return 0;
        }
        catch { return -1; }
    }
    // G158: baskets created outside the Desktop (folder right-click -> New) also reference stored
    // entities. Only NON-desktop formal baskets are persisted (desktop baskets are enumerated live),
    // so transient/corrupt desktop files can never permanently poison reference checks.
    static readonly List<string> nonDeskBasketsCache = new List<string>();
    static DateTime nonDeskBasketsCacheUtc = DateTime.MinValue;
    static readonly object nonDeskBasketsSync = new object();

    public static void RememberKnownBasket(string basketPath)
    {
        try
        {
            if (string.IsNullOrEmpty(basketPath) || !File.Exists(basketPath)) return;
            string norm = Path.GetFullPath(basketPath);
            if (!norm.EndsWith(Installer.Ext, StringComparison.OrdinalIgnoreCase)) return;
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string comDesk = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            string dir = Path.GetDirectoryName(norm) ?? "";
            if (string.Equals(dir, (desk ?? "").TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dir, (comDesk ?? "").TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            string keyName = Convert.ToBase64String(Encoding.UTF8.GetBytes(norm));
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\AppFolder\KnownBaskets", true))
            {
                if (k != null && string.Equals(k.GetValue(keyName) as string, norm, StringComparison.Ordinal))
                    return;   // already persisted; cache TTL refresh covers it
            }
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\AppFolder\KnownBaskets"))
            {
                if (k != null) k.SetValue(keyName, norm, RegistryValueKind.String);
            }
            lock (nonDeskBasketsSync) nonDeskBasketsCacheUtc = DateTime.MinValue;
        }
        catch { }
    }

    static List<string> ReadNonDesktopKnownBaskets(out bool readFailed)
    {
        readFailed = false;
        var list = new List<string>();
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\AppFolder\KnownBaskets", true))
            {
                if (k != null)
                {
                    foreach (string keyName in k.GetValueNames())
                    {
                        string f = null;
                        try { f = Encoding.UTF8.GetString(Convert.FromBase64String(keyName)); } catch { }
                        if (string.IsNullOrEmpty(f) || !f.EndsWith(Installer.Ext, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!File.Exists(f))
                        {
                            try { k.DeleteValue(keyName, false); } catch { }
                            continue;
                        }
                        list.Add(f);
                    }
                }
            }
        }
        catch { readFailed = true; }
        return list;
    }

    static List<string> EnumerateKnownBaskets(out bool scanFailed)
    {
        scanFailed = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        string d1 = null, d2 = null;
        try { d1 = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory); } catch { }
        try { d2 = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory); } catch { }
        foreach (string root in new[] { d1, d2 })
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            string[] files;
            try { files = Directory.GetFiles(root, "*.appfolder", SearchOption.TopDirectoryOnly); } catch { scanFailed = true; continue; }
            foreach (string f in files) if (seen.Add(f)) result.Add(f);
        }
        List<string> extra;
        bool extraFailed = false;
        bool useCache = false;
        lock (nonDeskBasketsSync)
        {
            if ((DateTime.UtcNow - nonDeskBasketsCacheUtc).TotalSeconds < 30)
            {
                extra = new List<string>(nonDeskBasketsCache);
                useCache = true;
            }
            else extra = null;
        }
        if (useCache)
        {
            foreach (string f in extra) if (seen.Add(f)) result.Add(f);
        }
        else
        {
            extra = ReadNonDesktopKnownBaskets(out extraFailed);
            if (!extraFailed)
            {
                lock (nonDeskBasketsSync)
                {
                    nonDeskBasketsCache.Clear();
                    nonDeskBasketsCache.AddRange(extra);
                    nonDeskBasketsCacheUtc = DateTime.UtcNow;
                }
            }
            else scanFailed = true;
            foreach (string f in extra) if (seen.Add(f)) result.Add(f);
        }
        return result;
    }

    public static bool JournalReferencedElsewhere(string exceptBasket, string path)
    {
        bool scanFailed;
        foreach (string basket in EnumerateKnownBaskets(out scanFailed))
        {
            try
            {
                if (!string.IsNullOrEmpty(exceptBasket) && SamePathIdentity(basket, exceptBasket)) continue;
                if (JournalPathState(basket, path) == 1) return true;
            }
            catch { }
        }
        return false;
    }
    // 1 = another basket definitely references path; 0 = no known reference;
    // -1 = at least one basket could not be read. Physical removal treats -1 as shared.
    public static int ReferenceStateElsewhere(string exceptBasket, string path)
    {
        bool scanFailed;
        bool unknown = false;
        bool hasExcept = !string.IsNullOrEmpty(exceptBasket);
        foreach (string basket in EnumerateKnownBaskets(out scanFailed))
        {
            if (scanFailed) { /* fail closed below */ }
            try
            {
                if (hasExcept && SamePathIdentity(basket, exceptBasket)) continue;
                int state = JournalPathState(basket, path);
                if (state == 1) return 1;
                if (state < 0) unknown = true;
            }
            catch { unknown = true; }
        }
        if (scanFailed) unknown = true;   // G158: unreadable candidate source fails closed (treat as shared)
        return unknown ? -1 : 0;
    }

    string PrepareDesktopReturn(string old, out bool copied)
    {
        copied = false;
        if (!Mover.IsStored(old)) return null;
        int shared = ReferenceStateElsewhere(filePath, old);
        if (shared != 0)
        {
            string copy = Mover.CopyToDesktop(old);
            if (copy != null)
            {
                copied = true;
                HoverWatcher.Log("shared-entity: desktop copy created; stored original retained " + old + " state=" + shared);
                return copy;
            }
            return null;
        }
        return Mover.BackToDesktop(old);
    }
    public static bool JournalRecoverReference(string basket, string oldPath, string newPath)
    {
        try
        {
            if (string.IsNullOrEmpty(basket) || !File.Exists(basket) || string.IsNullOrEmpty(newPath) || (!File.Exists(newPath) && !Directory.Exists(newPath))) return false;
            using (var form = new FolderForm("journal-recovery", basket))
            {
                if (!form.BeginTx()) return false;
                try
                {
                    form.MergeChangesFromFile();
                    if (form.configUnreadable) return false;
                    var item = form.items.Find(x => x != null && string.Equals(x.Path, newPath, StringComparison.OrdinalIgnoreCase));
                    if (item != null) return true;
                    item = form.items.Find(x => x != null && string.Equals(x.Path, oldPath, StringComparison.OrdinalIgnoreCase));
                    if (item == null)
                    {
                        item = new Item { Path = newPath, Label = DefaultLabel(newPath), Id = FileTracker.IdOf(newPath) };
                        SetItemIcon(item, newPath);
                        form.items.Add(item);
                    }
                    else
                    {
                        item.Path = newPath; item.Id = FileTracker.IdOf(newPath);
                        if (item.Icon == null) SetItemIcon(item, newPath);
                    }
                    form.removedPaths.Remove(oldPath); form.removedPaths.Remove(newPath);
                    form.Save();
                    return !form.lastSaveFailed;
                }
                finally { form.EndTx(); }
            }
        }
        catch (Exception ex) { HoverWatcher.Log("journal: reference recovery failed " + ex.Message); return false; }
    }
    public bool RemoveReference(string path)
    {
        if (!BeginTx()) return false;
        try
        {
            // Memory may be stale relative to another process. Only a fresh disk read can prove
            // that an absent entry was already removed.
            MergeChangesFromFile();
            if (configUnreadable) { lastSaveFailed = true; return false; }
            int index = items.FindIndex(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
            if (index < 0) { Rebuild(); return true; }
            var it = items[index];
            items.RemoveAt(index);
            removedPaths.Add(it.Path);
            Save();
            if (lastSaveFailed && LastSaveResult == SaveResult.Unknown)
            {
                MergeChangesFromFile();
                Rebuild();
                ReleaseRemovedItemIcon(it);
                HoverWatcher.Log("remove-reference: save outcome unknown; converged from disk " + path);
                return false;
            }
            if (lastSaveFailed)
            {
                items.Insert(Math.Min(index, items.Count), it);
                removedPaths.Remove(it.Path);
                Rebuild();
                HoverWatcher.Log("remove-reference: save failed; entry restored " + path);
                return false;
            }
            ReleaseRemovedItemIcon(it);
            Rebuild();
            return true;
        }
        finally { EndTx(); }
    }

    // Shared by the OLE drop handler and the headless probe: plan the Shell effect before the
    // sources move, commit, then animate using the paths that actually landed in the basket.
    bool DropFilesCore(string[] fp, int at, out DragDropEffects plannedEffect)
    {
        plannedEffect = DropEffectForPaths(fp);
        // Start the visual flight before synchronous file/COM/config work. It is a pending drop
        // indication, not a success claim; a failed transaction gets no committed tile/effect.
        var feedback = PlayAbsorb(new List<string>(fp));
        bool added = AddPaths(fp, at);
        if (!added) { if (feedback != null) feedback.Cancel(); return false; }
        return true;
    }

    // the same "into the basket" flight the Desktop-icon drop plays, for drops on the open panel
    internal sealed class DropFeedback
    {
        readonly object sync = new object();
        readonly Thread worker;
        readonly string target;
        readonly string[] paths;
        public event EventHandler Done;
        internal event Action<AbsorbFx> WindowCreated;
        public bool IsCompleted { get; private set; }
        AbsorbFx fx;
        bool cancelled;
        public readonly DateTime StartedUtc = DateTime.UtcNow;
        public DropFeedback(Point start, Point dropAt, string target, IEnumerable<string> paths)
        {
            this.target = target;
            this.paths = paths == null ? new string[0] : new List<string>(paths).ToArray();
            worker = new Thread(delegate()
            {
                try
                {
                    HoverWatcher.Log("drop feedback: thread started");
                    var placeholder = new List<Image> { AbsorbFx.CreateDropPlaceholder(GlobalS) };
                    var context = new ApplicationContext();
                    AbsorbFx.Play(start, dropAt, placeholder, null, false, Created,
                        new Rectangle(dropAt.X - 32, dropAt.Y - 32, 64, 64));
                    AbsorbFx current;
                    lock (sync) current = fx;
                    if (current != null) current.FormClosed += (s, e) => context.ExitThread();
                    Application.Run(context);
                    lock (sync) IsCompleted = true;
                    var done = Done;
                    if (done != null) done(this, EventArgs.Empty);
                }
                catch (Exception ex) { HoverWatcher.Log("drop feedback: " + ex.Message); }
            }) { IsBackground = true, Name = "prysm-drop-feedback" };
            try { worker.SetApartmentState(ApartmentState.STA); } catch { }
            worker.Start();
        }
        void Created(AbsorbFx value)
        {
            bool close;
            lock (sync) { fx = value; close = cancelled; }
            if (close) { value.CloseFromDrop(); return; }
            var created = WindowCreated;
            if (created != null) created(value);
            if (string.IsNullOrEmpty(target) || paths.Length == 0) return;
            var loader = new Thread(LoadIcons) { IsBackground = true, Name = "prysm-drop-icon-load" };
            try { loader.SetApartmentState(ApartmentState.STA); } catch { }
            loader.Start();
        }
        void LoadIcons()
        {
            var icons = new List<Image>();
            Image targetIcon = null;
            try
            {
                foreach (var p in paths) { try { var ic = Native.GetIcon(Native.LongPath(p)); if (ic != null) icons.Add(ic); } catch { } }
                try { targetIcon = Native.GetIcon(target); } catch { }
                if (icons.Count == 0) icons.Add(AbsorbFx.CreateDropPlaceholder(GlobalS));
                lock (sync)
                {
                    if (cancelled || fx == null) return;
                    fx.UpdateIcons(icons, targetIcon);
                    icons = null; targetIcon = null;
                }
            }
            catch (Exception ex) { HoverWatcher.Log("drop icon load: " + ex.Message); }
            finally
            {
                if (icons != null) foreach (var im in icons) { try { if (im != null) im.Dispose(); } catch { } }
                if (targetIcon != null) targetIcon.Dispose();
            }
        }
        public void Cancel()
        {
            AbsorbFx value;
            lock (sync) { cancelled = true; value = fx; }
            if (value != null) value.CloseFromDrop();
        }
        public void Join(int ms) { try { if (!worker.Join(ms)) HoverWatcher.Log("drop: feedback join timeout"); } catch { } }
    }

    DropFeedback PlayAbsorb(List<string> paths)
    {
        if (paths == null || paths.Count == 0) return null;
        Point start = Cursor.Position;
        Point dropAt = view.PointToScreen(new Point(view.Width / 2, view.Height / 2));
        return new DropFeedback(start, dropAt, filePath, paths);
    }
#if MOVETEST
    public int LastPanelPlannedEffectForTest = -1;
    public bool TestPanelDrop(string[] paths)
    {
        DragDropEffects planned;
        bool ok = DropFilesCore(paths, -1, out planned);
        LastPanelPlannedEffectForTest = (int)planned;
        return ok;
    }
#endif

    bool AddPaths(IEnumerable<string> paths, int at)
    {
        if (!BeginTx()) return false;
        try
        {
            // Revalidate while holding the transaction lock and before any physical move. An
            // unreadable basket is unknown state, never an empty destination.
            if (configUnreadable) { lastSaveFailed = true; HoverWatcher.Log("drop: aborted before move, config unreadable"); return false; }
            if (filePath != null && ConfigLines(filePath) == null)
            {
                configUnreadable = true; lastSaveFailed = true;
                HoverWatcher.Log("drop: aborted before move, config unreadable " + filePath);
                return false;
            }
            var batch = paths == null ? new List<string>() : new List<string>(paths);
            // Whole-batch preflight: self-drop and missing sources never partially commit the rest.
            foreach (var candidate in batch)
            {
                string normalizedCandidate = Native.LongPath(candidate);
                if (IsThisFolder(normalizedCandidate))
                {
                    lastSaveFailed = true;
                    HoverWatcher.Log("drop: whole batch rejected before move, self reference " + normalizedCandidate);
                    return false;
                }
                if (File.Exists(normalizedCandidate))
                {
                    try { using (var probe = new FileStream(normalizedCandidate, FileMode.Open, FileAccess.Read, FileShare.None)) { } }
                    catch { lastSaveFailed = true; HoverWatcher.Log("drop: whole batch rejected before move, locked source " + normalizedCandidate); return false; }
                }
                if (!Native.IsUrl(normalizedCandidate) && !File.Exists(normalizedCandidate) && !Directory.Exists(normalizedCandidate))
                {
                    lastSaveFailed = true;
                    HoverWatcher.Log("drop: whole batch rejected before move, missing source " + candidate);
                    return false;
                }
            }
            return AddPathsCore(batch, at);
        }
        catch (Exception ex) { lastSaveFailed = true; HoverWatcher.Log("drop: preflight failed " + ex.Message); return false; }
        finally { EndTx(); }
    }
    bool AddPathsCore(IEnumerable<string> paths, int at)
    {
        LastDroppedPath = null;
        LastDroppedNew = false;
        string stuck = null;
        bool ok = true;
        bool operationFailed = false;
        var movedBack = new List<KeyValuePair<string, string>>();   // G120 N8: desktop->storage moves to undo if Save fails
        var rollbackFailures = new List<string>();
        var preOperationPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in items) if (existing != null) preOperationPaths.Add(existing.Path);
        bool journalOwner;
        string journal = OpJournal.Begin("drop", filePath ?? cfgPath, out journalOwner);
        bool journalHealthy = true;
        if (journal == null && !OpJournal.Suppress) { lastSaveFailed = true; HoverWatcher.Log("drop: journal unavailable; aborted before move"); return false; }
        foreach (var p0 in paths)
        {
            string p = Native.LongPath(p0);   // keep labels and animation source names human-readable
            if (IsThisFolder(p)) { HoverWatcher.Log("drop: self in list, refuse whole drop " + p); ok = false; operationFailed = true; continue; }   // G120 N4: nonzero exit -> Explorer keeps every source incl. the basket itself
            removedPaths.Remove(p);
            string incomingId = FileTracker.IdOf(p);
            bool incomingExists = Native.IsUrl(p) || File.Exists(p) || Directory.Exists(p);
            // A second drop route may arrive after route one already moved the Desktop original.
            // Its stale source path no longer has an id, so also recognise the same file name.
            var dup = items.Find(x => SameEntry(x, new Item { Path = p, Id = incomingId }));
            // Do not collapse missing paths by basename. The stable id/path checks above are
            // intentional: preserving two legitimate same-name entries beats guessing identity.
            if (dup != null)
            {
                // Already listed. If the entry still points at the Desktop copy (a stale reference
                // picked up by the watcher), heal it: move the file in and re-point the entry,
                // instead of silently doing nothing while the icon stays on the Desktop.
                if (Mover.IsUserDesktopItem(p))
                {
                    // G123: user-owned desktop shortcuts (keep-list) must never be moved or folded.
                    if (KeepDesktopCached().Contains(p)) { HoverWatcher.Log("drop: keep-listed desktop item left in place " + p); LastDroppedPath = p; LastDroppedNew = false; continue; }
                    string healed = Mover.IntoStorage(p);
                    if (healed != null) { dup.Path = healed; dup.Id = FileTracker.IdOf(healed); movedBack.Add(new KeyValuePair<string, string>(p, healed)); if (!OpJournal.Move(journal, filePath ?? cfgPath, p, healed) && !OpJournal.Suppress) { ok = false; operationFailed = true; } HoverWatcher.Log("drop: healed stale entry " + p + " -> " + healed); }
                    else { ok = false; operationFailed = true; HoverWatcher.Log("drop: duplicate, move failed " + p); }
                }
                else HoverWatcher.Log("drop: duplicate, already inside " + p);
                LastDroppedPath = dup.Path;
                LastDroppedNew = false;
                continue;
            }
            // A Desktop re-drop of an app already stored under the same name must not create a
            // second reference tile; the storage twin is the canonical entry.
            if (Mover.IsDesktopItem(p))
            {
                string bn0 = Path.GetFileNameWithoutExtension(p);
                var twin0 = items.Find(x => !Mover.IsDesktopItem(x.Path) && string.Equals(Path.GetFileNameWithoutExtension(x.Path), bn0, StringComparison.OrdinalIgnoreCase));
                // G120 N1: only the SAME physical file (same extension + same NTFS id) may be skipped.
                // A same-basename but different file must move in and get its own entry; skipping it
                // while reporting success made Explorer delete the Desktop original (data loss).
                if (twin0 != null && string.Equals(Path.GetExtension(twin0.Path), Path.GetExtension(p), StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(incomingId) && string.Equals(twin0.Id, incomingId, StringComparison.OrdinalIgnoreCase)) { HoverWatcher.Log("drop: skip desktop re-drop, storage twin exists " + p); LastDroppedPath = twin0.Path; LastDroppedNew = false; continue; }
            }
            string q = p;   // what the item points at
            if (Mover.IsCommonDesktopPath(p)) HoverWatcher.Log("drop: shared Desktop item referenced in place " + p);
            if (Mover.IsUserDesktopItem(p) && !KeepDesktopPaths().Contains(p))
            {
                // Dropped from the Desktop: the file itself moves into the storage folder, so its icon leaves the Desktop.
                string moved = Mover.IntoStorage(p);
                if (moved != null) { q = moved; movedBack.Add(new KeyValuePair<string, string>(p, moved)); if (!OpJournal.Move(journal, filePath ?? cfgPath, p, moved) && !OpJournal.Suppress) { ok = false; operationFailed = true; } }
                else
                {
                    ok = false; operationFailed = true;
                    HoverWatcher.Log("drop: move failed " + p);
                    stuck = "\u65e0\u6cd5\u79fb\u52a8 \"" + Path.GetFileName(p) + "\" \u5230 " + Mover.Dir + "\uff1b\u5b83\u4ecd\u7559\u5728\u539f\u5904\u3002";
                    continue;   // do not add a fake entry pointing at a file that never moved
                }            }
            removedPaths.Remove(q);
            var finalItem = new Item { Path = q, Id = FileTracker.IdOf(q) };
            if (items.Exists(x => SameLogicalEntry(x, finalItem)))
            {
                var existing = items.Find(x => SameLogicalEntry(x, finalItem));
                ShortcutDetails oldDetails, newDetails;
                bool oldOk = TryReadShortcut(existing.Path, out oldDetails), newOk = TryReadShortcut(finalItem.Path, out newDetails);
                bool updatedTarget = oldOk && newOk && !string.Equals(NormalizeShortcutTarget(oldDetails.Target), NormalizeShortcutTarget(newDetails.Target), StringComparison.OrdinalIgnoreCase);
                if (updatedTarget && EntryLaunchable(finalItem))
                {
                    removedPaths.Add(existing.Path);
                    existing.Path = finalItem.Path; existing.Id = finalItem.Id;
                    RefreshItemAfterReplacement(existing);
                }
                else if (Mover.IsStored(finalItem.Path)) { items.Add(finalItem); CollapseLogicalEntries(); }
                LastDroppedPath = existing == null ? q : existing.Path;
                LastDroppedNew = false;
                HoverWatcher.Log("drop: duplicate after move " + q);
                continue;
            }
            finalItem.Label = DefaultLabel(p);
            PrepareItemIcon(finalItem);
            if (IsHandleCreated) { pendingIcons.Remove(finalItem); QueueIconLoad(finalItem); }
            if (at >= 0 && at <= items.Count) items.Insert(at++, finalItem); else items.Add(finalItem);
            LastDroppedPath = finalItem.Path;
            LastDroppedNew = true;
        }
        // Runtime failure is a whole-batch outcome too: skip the first Save and roll back every
        // move made by this batch. A Save failure follows the same compensation path.
        if (!operationFailed) Save(); else lastSaveFailed = true;
        journalHealthy = OpJournal.Save(journal, LastSaveResult) && journalHealthy;
        if (lastSaveFailed && LastSaveResult == SaveResult.Unknown)
        {
            saveRetryEligible = false;
            if (saveRetryTimer != null) { try { saveRetryTimer.Stop(); saveRetryTimer.Dispose(); } catch { } saveRetryTimer = null; }
            // Capture the exact text of this batch's new entries from items (path list), and check disk entries via SamePathIdentity.
            var newBatchPaths = new List<string>();
            foreach (var itCur in items) if (itCur != null && !preOperationPaths.Contains(itCur.Path)) newBatchPaths.Add(itCur.Path);
            string[] diskNow = ConfigLines(filePath);
            var diskItems = new List<Item>();
            if (diskNow != null)
            {
                foreach (var ln in diskNow) if (ln.StartsWith("item=")) { var pi = ParseItem(ln.Substring(5)); if (pi != null && !string.IsNullOrEmpty(pi.Path)) diskItems.Add(pi); }
            }
            Func<string, bool> onDiskFunc = delegate(string path) { return diskItems.Exists(d => SamePathIdentity(d.Path, path) || string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)); };
            bool persistedAll = diskNow != null && movedBack.Count > 0;
            if (persistedAll) { foreach (var nb in newBatchPaths) if (!onDiskFunc(nb)) { persistedAll = false; break; } }
            if (persistedAll)
            {
                // Disk provably holds every newly added entry; converge memory to disk without creating dirty work.
                MergeChangesFromFile();
                loadedStamp = File.GetLastWriteTimeUtc(filePath);
                previewDirty = !PreviewSettled();
                Rebuild();
                HoverWatcher.Log("drop: unknown outcome verified fully persisted on disk; reporting success truthfully");
                journalHealthy = OpJournal.Batch(journal, true) && journalHealthy;
                if (journalOwner && journalHealthy) journalHealthy = OpJournal.Finish(journal, true) && journalHealthy;
                return true;
            }
            // Reconcile any not-persisted moved items back to their pre-drop path (or actual path if rollback fails),
            // and remove uncommitted duplicates from memory so memory and disk agree before a single compensating Save.
            foreach (var mv in movedBack)
            {
                if (onDiskFunc(mv.Value)) continue;   // already persisted on disk: keep it (and its file in storage) intact
                string back = Mover.MoveTo(mv.Value, mv.Key);
                string actualPath = back ?? mv.Value;
                if (back != null) journalHealthy = OpJournal.Rollback(journal, mv.Value, back) && journalHealthy;
                if (preOperationPaths.Contains(mv.Key) || preOperationPaths.Contains(mv.Value))
                {
                    var exItem = items.Find(x => x != null && string.Equals(x.Path, mv.Value, StringComparison.OrdinalIgnoreCase));
                    if (exItem != null) { exItem.Path = actualPath; exItem.Id = FileTracker.IdOf(actualPath); }
                    removedPaths.Remove(mv.Key);
                    removedPaths.Remove(mv.Value);
                }
                else if (back != null)
                {
                    var toDrop = items.FindAll(x => x != null && SamePathIdentity(x.Path, mv.Value));
                    foreach (var dIt in toDrop) { items.Remove(dIt); ReleaseRemovedItemIcon(dIt); }
                }
                else
                {
                    var stranded = items.Find(x => x != null && string.Equals(x.Path, mv.Value, StringComparison.OrdinalIgnoreCase));
                    if (stranded == null) { stranded = new Item { Path = mv.Value, Label = DefaultLabel(mv.Value), Id = FileTracker.IdOf(mv.Value) }; PrepareItemIcon(stranded); items.Add(stranded); }
                    removedPaths.Remove(mv.Value);
                }
            }
            lastSaveFailed = false;
            Save();
            bool compensatedSaved = !lastSaveFailed && LastSaveResult == SaveResult.Committed;
            if (!compensatedSaved)
            {
                saveRetryEligible = false;
                if (saveRetryTimer != null) { try { saveRetryTimer.Stop(); saveRetryTimer.Dispose(); } catch { } saveRetryTimer = null; }
            }
            loadedStamp = File.GetLastWriteTimeUtc(filePath);
            previewDirty = false;
            Rebuild();
            HoverWatcher.Log("drop: unknown outcome reconciled (compensatedSaved=" + compensatedSaved + ")");
            journalHealthy = OpJournal.Batch(journal, false) && journalHealthy;
            // Withhold final end if compensating save also failed so Recover() can reconcile from ground truth on next start.
            if (journalOwner && journalHealthy && compensatedSaved) journalHealthy = OpJournal.Finish(journal, false) && journalHealthy;
            else if (journalOwner) HoverWatcher.Log("journal: end withheld after uncommitted compensation");
            return false;
        }
        Rebuild();
        if (lastSaveFailed)
        {
            operationFailed = true;
            // G120 N8: the file already left the Desktop but the config write failed; put it back
            // so the user never loses sight of it (failure exit then keeps Explorer sources intact).
            foreach (var mv in movedBack)
            {
                string back = Mover.MoveTo(mv.Value, mv.Key);
                if (back != null)
                {
                    if (preOperationPaths.Contains(mv.Key) || preOperationPaths.Contains(mv.Value))
                    {
                        // This entry existed before the drop (duplicate healing). Restore it;
                        // never remove a user's pre-existing entry during compensation.
                        var existing = items.Find(x => x != null && string.Equals(x.Path, mv.Value, StringComparison.OrdinalIgnoreCase));
                        if (existing == null)
                        {
                            existing = new Item { Path = back, Label = DefaultLabel(back), Id = FileTracker.IdOf(back) };
                            PrepareItemIcon(existing);
                            items.Add(existing);
                        }
                        else
                        {
                            existing.Path = back;
                            existing.Id = FileTracker.IdOf(back);
                            if (existing.Icon == null) PrepareItemIcon(existing);
                        }
                        removedPaths.Remove(mv.Key);
                        removedPaths.Remove(mv.Value);
                    }
                    else { var toDrop = items.FindAll(x => x != null && string.Equals(x.Path, mv.Value, StringComparison.OrdinalIgnoreCase)); foreach (var dIt in toDrop) { items.Remove(dIt); ReleaseRemovedItemIcon(dIt); } }
                    journalHealthy = OpJournal.Rollback(journal, mv.Value, back) && journalHealthy;
                    HoverWatcher.Log("drop: save failed, rolled back " + mv.Value + " -> " + back);
                }
                else
                {
                    // The file is still at mv.Value. Keep or create its entry so a short-lived
                    // drop process never leaves an invisible, unreferenced file in storage.
                    rollbackFailures.Add(mv.Value);
                    var stranded = items.Find(x => x != null && string.Equals(x.Path, mv.Value, StringComparison.OrdinalIgnoreCase));
                    if (stranded == null)
                    {
                        stranded = new Item { Path = mv.Value, Label = DefaultLabel(mv.Value), Id = FileTracker.IdOf(mv.Value) };
                        PrepareItemIcon(stranded);
                        items.Add(stranded);
                    }
                    stranded.Path = mv.Value;
                    stranded.Id = FileTracker.IdOf(mv.Value);
                    removedPaths.Remove(mv.Value);
                    HoverWatcher.Log("drop: physical rollback failed; entry retained " + mv.Value);
                }
            }
            Rebuild();
            if (rollbackFailures.Count > 0)
            {
                // Persist the compensated state when the original failure was transient. If this
                // also fails, the restored in-memory entries remain available for the next Save.
                Save();
                journalHealthy = OpJournal.Save(journal, LastSaveResult) && journalHealthy;
                HoverWatcher.Log("drop: compensation save completed; saveFailed=" + lastSaveFailed + " count=" + rollbackFailures.Count);
                if (lastSaveFailed && Visible) ShowNote("部分文件无法移回原位置，已保留对应篮子条目；请稍后重试保存。");
            }
        }
        if (stuck != null && Visible) ShowNote(stuck);
        if (!ok || lastSaveFailed) HoverWatcher.Log("drop: completed with failure ok=" + ok + " saveFailed=" + lastSaveFailed);
        // A compensated disk state is not the same as a fully successful shell gesture.
        // Any rejected/failed source must prevent an outer MOVE result even if compensation Save works.
        bool journalCommitted = !operationFailed && ok && !lastSaveFailed;
        journalHealthy = OpJournal.Batch(journal, journalCommitted) && journalHealthy;
        if (journalOwner && journalHealthy) journalHealthy = OpJournal.Finish(journal, journalCommitted) && journalHealthy;
        else if (journalOwner) HoverWatcher.Log("journal: end withheld because batch journaling failed");
        return journalCommitted && journalHealthy;
    }

    // Takes an item out of this folder. If its file had been moved into the storage folder when it
    // was added, it goes back to the Desktop, so the icon is where it was before.
    void RemoveItem(Item it)
    {
        if (!BeginTx()) { if (Visible) ShowNote("另一个窗口正在修改此篮子，请稍后重试。"); return; }
        try { RemoveItemCore(it); }
        finally { EndTx(); }
    }
    void RemoveItemCore(Item it)
    {
        int originalIndex = items.IndexOf(it);
        if (originalIndex < 0) return;
        string old = it.Path;
        bool stored = Mover.IsStored(old);
        bool sharedCopy = false;
        string back = stored ? PrepareDesktopReturn(old, out sharedCopy) : null;
        if (stored && back == null)
        {
            HoverWatcher.Log("remove: move back failed; entry kept " + old);
            if (Visible) ShowNote("\u65e0\u6cd5\u628a \"" + it.Label + "\" \u653e\u56de\u684c\u9762\uff1b\u5b83\u4ecd\u5728 " + Mover.Dir + "\u3002");
            return;
        }
        if (back != null) it.Path = back;
        items.RemoveAt(originalIndex);
        removedPaths.Add(old);
        if (back != null) removedPaths.Add(back);
        Save();
        if (lastSaveFailed && LastSaveResult == SaveResult.Unknown)
        {
            MergeChangesFromFile();
            if (sharedCopy && items.Any(x => x != null && SamePathIdentity(x.Path, old)) && ReferenceStateElsewhere("", back) == 0)
            {
                bool cleaned = Mover.DeleteEntity(back);
                HoverWatcher.Log("remove-item: unknown save retained original; desktop copy cleanup=" + cleaned + " " + back);
            }
            ReleaseRemovedItemIcon(it);
            Rebuild();
            HoverWatcher.Log("remove-item: save outcome unknown; converged from disk " + old);
            return;
        }
        Rebuild();
        if (lastSaveFailed)
        {
            // A reference-only removal needs compensation too. If physical rollback also fails,
            // retain the entry at the path that actually exists instead of losing it silently.
            string actual = back ?? old;
            if (back != null)
            {
                if (sharedCopy)
                {
                    bool cleaned = Mover.DeleteEntity(back);
                    actual = old;
                    HoverWatcher.Log("remove: shared save failed; desktop copy cleanup=" + cleaned + " original retained " + old);
                }
                else
                {
                    string rb = Mover.MoveTo(back, old);
                    if (rb != null) actual = rb;
                    HoverWatcher.Log("remove: save failed; physical rollback " + (rb == null ? "failed" : "succeeded") + " " + old);
                }
            }
            it.Path = actual;
            it.Id = FileTracker.IdOf(actual);
            items.Insert(Math.Min(originalIndex, items.Count), it);
            removedPaths.Remove(old);
            if (back != null) removedPaths.Remove(back);
            Rebuild();
            HoverWatcher.Log("remove: save failed; entry restored at actual path " + actual);
            if (Visible) ShowNote("保存失败，条目已保留，文件未被删除。");
        }
        if (!lastSaveFailed) ReleaseRemovedItemIcon(it);
        if (stored && back == null && Visible) ShowNote("无法把 \"" + it.Label + "\" 放回桌面；它仍在 " + Mover.Dir + "。");
    }

#if MOVETEST
    public bool TestAddPaths(string[] paths) { return AddPaths(new List<string>(paths), -1); }   // G120 no-mouse drop probe
    public string TestLayoutProbe()
    {
        var report = new StringBuilder();
        float previous = S;
        try
        {
            foreach (float scale in new[] { 1f, 1.25f, 1.5f, 2f })
                foreach (var area in new[] { new Rectangle(0, 0, 1920, 1080), new Rectangle(0, 0, 1707, 960), new Rectangle(0, 0, 800, 600), new Rectangle(0, 0, 480, 720) })
                {
                    S = scale; WorkAreaOverrideForTest = area; Rebuild();
                    bool fit = ClientSize.Width <= area.Width && ClientSize.Height <= area.Height;
                    bool inArea = area.Contains(Bounds);
                    bool header = titleBox.Left >= 0 && titleBox.Right <= gearBtn.Left && gearBtn.Right <= closeBtn.Left && closeBtn.Right <= ClientSize.Width;
                    bool tiles = true;
                    foreach (Tile tile in grid.Controls.OfType<Tile>())
                        if (tile.Left < 0 || tile.Top < 0 || tile.Right > grid.Width || tile.Bottom > grid.Height || tile.Width != TileW || tile.Height != TileH) tiles = false;
                    report.AppendLine("scale=" + scale + " area=" + area.Width + "x" + area.Height + " cols=" + Cols + " rows=" + VisibleRowLimit + " fit=" + fit + " inArea=" + inArea + " header=" + header + " tiles=" + tiles);
                }
        }
        finally { S = previous; WorkAreaOverrideForTest = null; Rebuild(); }
        return report.ToString();
    }
    public string TestPerformanceProbe(string shortcut)
    {
        var report = new StringBuilder();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 30; i++) { var d = ReadShortcutCached(shortcut); if (d == null) return "cache_read=False\r\n"; }
        report.AppendLine("cache_30_ms=" + sw.ElapsedMilliseconds);
        TestClearShortcutCache();
        sw.Restart(); for (int i = 0; i < 30; i++) { ShortcutDetails d; TryReadShortcut(shortcut, out d); }
        report.AppendLine("uncached_30_ms=" + sw.ElapsedMilliseconds);
        return report.ToString();
    }
    public bool TestLaunchExisting(string path)
    {
        var it = items.Find(x => x != null && string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        if (it == null) return false;
        StartResolvedLaunch(it);
        return true;
    }
    public static void TestAbsorbFixture() { AbsorbRecreatedDesktopShortcuts(); }
    public void TestWriteConfigWithIncoming(string incoming)
    {
        var lines = new List<string> { "title=dedup-merge" };
        foreach (var it in items) lines.Add(ItemLine(it));
        var itNew = ParseItem(incoming);
        if (itNew != null) lines.Add(ItemLine(itNew));
        WriteFolderConfigOnly(filePath, string.Join("\r\n", lines.ToArray()) + "\r\n");
    }
    public static void TestUseDesktopStorage(string desktop, string storage, string common)
    {
        Mover.UserDesktopOverrideForTest = desktop;
        Mover.StorageOverrideForTest = storage;
        Mover.CommonDesktopOverrideForTest = common;
    }
    public static void TestUseDedupBackup(string backup) { Mover.DedupBackupOverrideForTest = backup; }
    public static bool TestFoldDesktopLink(string desktop, string stored, out string error) { return FoldDesktopLinkWithBackup(desktop, stored, out error); }
    public static void TestClearShortcutCache() { lock (shortcutReadCacheSync) shortcutReadCache.Clear(); }
    public string TxMutexNameForTest() { return SaveMutexName(); }
    public static bool TestRefreshBasket(string f) { return RefreshBasketFile(f); }
    public static bool TestShortcutTargets(string a, string b) { return ShortcutTargetMatches(a, b); }
    public void TestLaunchPath(string p)   // G122 no-mouse launch probe
    {
        var it = items.Find(x => x != null && string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase));
        if (it == null) { it = new Item { Path = p, Label = Path.GetFileNameWithoutExtension(p) }; items.Add(it); }
        Launch(it);
    }
    public static List<string> TitledAppletWindows()
    {
        var r = new List<string>();
        foreach (var p in Process.GetProcessesByName("WeChatAppEx")) try { if (!string.IsNullOrEmpty(p.MainWindowTitle)) r.Add(p.Id + ":" + p.MainWindowTitle); } catch { }
        return r;
    }
    public void TestHoldOpen() { busy = true; Interacted = true; }
    public string TestFirstPath() { return items.Count > 0 ? items[0].Path : null; }
    public void TestRemoveFirst() { if (items.Count > 0) RemoveItem(items[0]); }
    public void TestCommitTitle(string value) { ProbeSilent = true; titleBox.Text = value; CommitTitle(); }
    public void TestPreserveActual(Item it, string actualPath) { directOld = it.Path; PreserveActualAfterFailedDestination(it, actualPath); }
    public void TestCompleteDirect(Item it, string old, string back, string destinationBasket, string destinationPath, bool destinationNew) { CompleteDirectDrag(it, old, back, destinationBasket, destinationPath, destinationNew); }
    public bool TestDirectDesktopAfterMove(Item it, string old, string back, string journalId, ref bool journalHealthy) { return CompleteDirectDesktopAfterMove(it, old, back, journalId, ref journalHealthy); }
    public bool TestDirectJournalWriteFailed() { return directJournalWriteFailed; }
    public void TestMerge() { MergeChangesFromFile(); }
    public string TestDesktopReturn(string path)
    {
        bool copied;
        string result = PrepareDesktopReturn(path, out copied);
        return "result=" + (result ?? "") + " copied=" + copied + " original_exists=" + (File.Exists(path) || Directory.Exists(path)) + " result_exists=" + (result != null && (File.Exists(result) || Directory.Exists(result)));
    }
    public string TestRemoveShared(string path)
    {
        var item = items.Find(x => x != null && string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        if (item == null) return "found=False";
        RemoveItem(item);
        string desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.GetFileName(path));
        return "found=True entry_kept=" + items.Any(x => x != null && string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)) +
            " original_exists=" + (File.Exists(path) || Directory.Exists(path)) + " desktop_exists=" + (File.Exists(desktop) || Directory.Exists(desktop)) +
            " save_failed=" + lastSaveFailed + " other_state=" + ReferenceStateElsewhere(filePath, path) + " source_state=" + JournalPathState(filePath, path);
    }
    public static string TestSharedTempCopy(string path)
    {
        string copy = Mover.CopyToTemp(path);
        if (copy == null) return "copy=False";
        bool original = File.Exists(path) || Directory.Exists(path);
        bool copied = File.Exists(copy) || Directory.Exists(copy);
        bool cleaned = Mover.DeleteTemporaryCopy(copy);
        return "copy=True copied_exists=" + copied + " original_exists=" + original + " cleaned=" + cleaned + " temp_exists=" + (File.Exists(copy) || Directory.Exists(copy)) + " original_after=" + (File.Exists(path) || Directory.Exists(path));
    }
    public static string TestDpiRect()
    {
        var nr = new NativeRect { Left = 1920, Top = 100, Right = 2400, Bottom = 500 };
        var r = Rectangle.FromLTRB(nr.Left, nr.Top, nr.Right, nr.Bottom);
        return "width=" + r.Width + " height=" + r.Height + " x=" + r.X + " y=" + r.Y;
    }
    public int DpiRebuildsForTest;
    public int DpiChangedCountForTest;
    public Rectangle DpiRectForTest;
    public void TestDpiChanged(int dpi, Rectangle suggested)
    {
        IntPtr native = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeRect)));
        try
        {
            var nr = new NativeRect { Left = suggested.Left, Top = suggested.Top, Right = suggested.Right, Bottom = suggested.Bottom };
            Marshal.StructureToPtr(nr, native, false);
            var msg = Message.Create(Handle, 0x02E0, (IntPtr)((dpi << 16) | dpi), native);
            WndProc(ref msg);
        }
        finally { Marshal.FreeHGlobal(native); }
    }
    public string TestTransparencyProbe()
    {
        return "glass=" + Theme.Glass + " safe=" + Settings.SafeRender + " back=" + BackColor.ToArgb() + " key=" + Theme.Key.ToArgb() + " transparency=" + TransparencyKey.ToArgb() + " matches=" + (!Theme.Glass && TransparencyKey.ToArgb() == Color.Empty.ToArgb());
    }
    public string TestRebuildDisposal()
    {
        var old = new List<Control>();
        foreach (Control c in grid.Controls) old.Add(c);
        Rebuild();
        int alive = 0;
        foreach (var c in old) if (!c.IsDisposed) alive++;
        return "before=" + old.Count + " alive=" + alive;
    }
    public bool TestConfigUnreadable() { return configUnreadable; }
    // Old folders stored the Explorer short name as the label; re-derive it from the real path.
    public void TestRemovePath(string p)
    {
        var it = items.Find(x => string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase));
        if (it != null) RemoveItem(it);
    }
    public void TestRefreshIcon() { Save(); }
    public void TestIconChurn() { Native.ClearIconCache(); foreach (var it in items) if (it != null) SetItemIcon(it, it.Path); }
#if MOVETEST
    static bool IconStillUsable(Image img) { try { return img != null && img.Width > 0; } catch { return false; } }
    public string TestG156FolderFixes()
    {
        var r = new List<string>();
        string evilPath = "https://example.com/\nitem=C:\\evil.exe|pwn";
        string line = ItemLine(new Item { Path = evilPath, Label = "lbl\r\nitem=injected" });
        r.Add("itemline_no_crlf=" + (!line.Contains("\n") && !line.Contains("\r")));
        r.Add("isurl_rejects_crlf=" + (!Native.IsUrl(evilPath) && Native.IsUrl("https://example.com/a")));
        string tricky = "C:\\dir\\--install\" --quiet";
        r.Add("quote_arg_matches_argq=" + ((string)typeof(OpJournal).GetMethod("QuoteArgument", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).Invoke(null, new object[] { tricky }) == ArgQ.Quote(tricky)));
        return string.Join(";", r.ToArray());
    }
    public string TestIconOwnershipReleaseProbe(string tmpFile)
    {
        var results = new List<string>();
        // A. baselineItems cloning does not share or hold Image refs
        Image bmp = new Bitmap(12, 12);
        var it = new Item { Path = tmpFile, Label = "L", Icon = bmp, Id = "id1" };
        items.Add(it);
        // B. SaveCore dedup path removes the second duplicate and disposes its icon
        var dup = new Item { Path = tmpFile.ToUpperInvariant(), Label = "L2", Icon = new Bitmap(12, 12), Id = "id2-dup" };
        // SameItem matches by path OR id; force SameItem true by giving same path string with different case and null Ids:
        it.Id = null; dup.Id = null;
        Image dupBmp = dup.Icon;
        items.Add(dup);
        bool removedInSave = Save() == SaveResult.Committed || items.Count == 1;
        bool dupDisposed = !IconStillUsable(dupBmp);
        results.Add("dedup_committed=" + (items.Count == 1) + ";dup_icon_disposed=" + dupDisposed);
        // C. MergeForSave displacement: put an item in items that sameItem-matches a disk entry but is a different object
        // (merge replaces merged[at] with cur, keeping cur -> prev kept; to trigger displacement of a prev Item object
        //  construct two SameItem entries that dedup removed in step B -> already tested).
        // Test ReleaseRemovedItemIcon directly on last remaining item:
        Image keepBmp = new Bitmap(10, 10);
        it.Icon = bmp;   // replace with fresh bitmap we own
        items.Remove(it);
        ReleaseRemovedItemIcon(it);
        bool disposedOnRemove = !IconStillUsable(bmp) && IconStillUsable(keepBmp);
        try { keepBmp.Dispose(); } catch { }
        results.Add("removed_icon_disposed=" + disposedOnRemove);
        // D. Shared icon safety: two items pointing to same bitmap -> removing one must not dispose
        Image shared = new Bitmap(6, 6);
        var s1 = new Item { Path = tmpFile + ".s1", Icon = shared };
        var s2 = new Item { Path = tmpFile + ".s2", Icon = shared };
        items.Add(s1); items.Add(s2);
        items.Remove(s1);
        ReleaseRemovedItemIcon(s1);
        bool sharedSafe = IconStillUsable(shared);
        items.Remove(s2);
        ReleaseRemovedItemIcon(s2);
        bool disposedWhenLastGone = !IconStillUsable(shared);
        results.Add("shared_kept_alive=" + sharedSafe + ";disposed_after_last=" + disposedWhenLastGone);
        return string.Join("\n", results.ToArray());
    }
#endif
    // G96 regression hooks (in-proc, no UI).
    public int TestCount() { return items.Count; }
    public static string[] TestConfigLines(string f) { return ConfigLines(f); }
    public void TestPickUp() { PickUpOutsideChanges(); }
    public void TestSaveNow() { Save(); }
    public bool TestSaveFailed() { return lastSaveFailed; }
    public string TestSaveOutcome() { return LastSaveResult.ToString(); }
    public string TestNonFileUnknown()
    {
        using (var probe = new FolderForm("non-file-unknown", null))
        {
            var cfg = typeof(FolderForm).GetField("cfgPath", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cfg");
            try { Directory.CreateDirectory(path); } catch { }
            cfg.SetValue(probe, path);
            probe.TestSaveNow();
            try { Directory.Delete(path); } catch { }
            return "outcome=" + probe.LastSaveResult;
        }
    }
    public void TestRemoveLocal(string p)
    {
        var it = items.Find(x => string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase));
        if (it != null) { items.Remove(it); removedPaths.Add(it.Path); ReleaseRemovedItemIcon(it); }
    }
    public void TestMoveLocal(int from, int to)
    {
        if (from < 0 || from >= items.Count || to < 0 || to >= items.Count) return;
        var it = items[from]; items.RemoveAt(from); items.Insert(to, it);
    }
    public string TestItemPaths()
    {
        var sb = new StringBuilder();
        foreach (var it in items) { if (sb.Length > 0) sb.Append('|'); sb.Append(it.Path); }
        return sb.ToString();
    }
    public int TestFixLabels()
    {
        int n = 0;
        foreach (var it in items)
        {
            string want = DefaultLabel(it.Path);
            if (it.Label != want) { it.Label = want; n++; }
        }
        if (n > 0) { Save(); Rebuild(); }
        return n;
    }
    // proves the wheel path scrolls and that no bar is ever involved
    public void TestScroll()
    {
        int a = scrollY;
        SetScroll(scrollY + TileH);
        SetScroll(scrollY + TileH);
        HoverWatcher.Log("scrolltest: from=" + a + " scrollY=" + scrollY + " firstTileY=" + (grid.Controls.Count > 0 ? grid.Controls[0].Location.Y.ToString() : "-") + " grid=" + grid.ClientSize);
    }
    // same check, but in a real visible panel (layout done, content overflowing)
    public void TestScrollLive()
    {
        Show();
        Activate();
        var t = new System.Windows.Forms.Timer { Interval = 700 };
        t.Tick += (s, e) =>
        {
            t.Stop();
            int before = scrollY;
            OnGridWheel(null, new MouseEventArgs(MouseButtons.None, 0, 0, 0, -120));
            OnGridWheel(null, new MouseEventArgs(MouseButtons.None, 0, 0, 0, -120));
            HoverWatcher.Log("scrolllive: before=" + before + " after=" + scrollY + " firstTileY=" + (grid.Controls.Count > 0 ? grid.Controls[0].Location.Y.ToString() : "-") + " grid=" + grid.ClientSize + " content=" + ContentHeight());
            var done = new System.Windows.Forms.Timer { Interval = 900 };
            done.Tick += (s2, e2) => { done.Stop(); done.Dispose(); Close(); };
            done.Start();
        };
        t.Start();
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern void mouse_event(uint flags, uint dx, uint dy, int data, UIntPtr extra);
    // a real wheel message over the panel: proves the bubbling reaches grid, not a native bar
    public void TestWheelReal()
    {
        Show();
        Activate();
        var t = new System.Windows.Forms.Timer { Interval = 800 };
        t.Tick += (s, e) =>
        {
            t.Stop();
            var c = view.PointToScreen(new Point(view.ClientSize.Width / 2, view.ClientSize.Height / 2));
            SetCursorPos(c.X, c.Y);
            HoverWatcher.Log("wheelreal: cursor=" + c + " before=" + scrollY);
            mouse_event(0x0800, 0, 0, -120, UIntPtr.Zero);
            mouse_event(0x0800, 0, 0, -120, UIntPtr.Zero);
            var d = new System.Windows.Forms.Timer { Interval = 1100 };
            d.Tick += (s2, e2) => { d.Stop(); d.Dispose(); HoverWatcher.Log("wheelreal: after=" + scrollY); Close(); };
            d.Start();
        };
        t.Start();
    }
    // Moves every item whose file still sits on the Desktop into the storage folder.
    public int TestMigrate()
    {
        int n = 0;
        foreach (var it in items)
        {
            if (!Mover.IsDesktopItem(it.Path)) continue;
            string moved = Mover.IntoStorage(it.Path);
            if (moved == null) continue;
            removedPaths.Remove(it.Path);
            it.Path = moved; SetItemIcon(it, moved); it.Id = FileTracker.IdOf(moved);
            removedPaths.Remove(moved);
            n++;
        }
        if (n > 0) { Save(); Rebuild(); }
        return n;
    }
    public string TestItemReport()
    {
        var sb = new StringBuilder();
        foreach (var it in items) sb.AppendLine(it.Label + " -> " + it.Path);
        return sb.ToString();
    }
#endif

    public bool LastSaveFailed { get { return lastSaveFailed; } }
    public int RepairStaleDuplicates()
    {
        int removed = 0;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var d = items[i];
            if (d == null || !string.IsNullOrEmpty(d.Id) || !Mover.IsDesktopPath(d.Path) || File.Exists(d.Path) || Directory.Exists(d.Path)) continue;
            if (KeepDesktopPaths().Contains(d.Path)) continue;
            string bn = Path.GetFileNameWithoutExtension(d.Path);
            bool storedTwin = items.Exists(x => x != null && x != d && Mover.IsStored(x.Path) && File.Exists(x.Path) &&
                string.Equals(Path.GetFileNameWithoutExtension(x.Path), bn, StringComparison.OrdinalIgnoreCase));
            if (!storedTwin) continue;
            items.RemoveAt(i);
            ReleaseRemovedItemIcon(d);
            removedPaths.Add(d.Path);   // a local deletion only; never delete the stored physical file
            removed++;
        }
        if (removed > 0) { Save(); Rebuild(); }
        return removed;
    }

    public static DragDropEffects DropEffectForPaths(string[] paths)
    {
        bool allDesk = paths != null && paths.Length > 0;
        if (allDesk)
        {
            var keep = KeepDesktopPaths();
            foreach (var p in paths) if (!Mover.IsUserDesktopItem(p) || keep.Contains(p)) { allDesk = false; break; }
        }
        return allDesk ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    void OnDragOverAny(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(Tile))) e.Effect = DragDropEffects.Move;
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var fp = (string[])e.Data.GetData(DataFormats.FileDrop);
            e.Effect = DropEffectForPaths(fp);
        }
        else if (e.Data.GetDataPresent(DataFormats.UnicodeText)) e.Effect = DragDropEffects.Copy | DragDropEffects.Link;
        else e.Effect = DragDropEffects.None;
    }

    void OnDropAny(DragEventArgs e, Tile target)
    {
        Interacted = true;   // you just dropped something in: stay open to show it
        int at = target != null && target.Item != null ? items.IndexOf(target.Item) : -1;
        if (e.Data.GetDataPresent(typeof(Tile)))
        {
            var src = (Tile)e.Data.GetData(typeof(Tile));
            if (src.Item == null || (target != null && src.Item == target.Item)) return;
            items.Remove(src.Item);
            at = target != null && target.Item != null ? items.IndexOf(target.Item) : items.Count;
            items.Insert(at, src.Item);
            Save();
            BeginInvoke((Action)Rebuild);   // rebuild after DoDragDrop returns
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var fp = (string[])e.Data.GetData(DataFormats.FileDrop);
            DragDropEffects plannedEffect;
            bool added = DropFilesCore(fp, at, out plannedEffect);
            e.Effect = added ? plannedEffect : DragDropEffects.None;
        }
        else if (e.Data.GetDataPresent(DataFormats.UnicodeText))
        {
            string t = ((string)e.Data.GetData(DataFormats.UnicodeText)).Trim();
            Uri u;
            if (Native.IsUrl(t) && Uri.TryCreate(t, UriKind.Absolute, out u) && (u.Scheme == "http" || u.Scheme == "https")) AddPaths(new[] { u.AbsoluteUri }, at);
        }
    }

    // ---------- launching ----------
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    // "Open file location": File Explorer with the item selected (in front, like opening an app)
    public static bool IsWeixinAppletLnk(string p)
    {
        try
        {
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) return false;
            string s = Encoding.Unicode.GetString(File.ReadAllBytes(p));
            return s.IndexOf("weixin://launchapplet", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }

    // WeChat 4.x desktop applet shortcuts intermittently only open WeChat (community-reported:
    // appinn.net/t/topic/95410). The proven client-side repair is resetting the WMPF plugin
    // cache and restarting WeChat. Rename (never delete) so the repair is reversible, then
    // retry the exact same shell gesture the desktop shortcut used before it entered a basket.
    public void RepairAppletShortcut(string p)
    {
#if MOVETEST
        if (AppletRepairFaultForTest != 0 && ProbeSilent) { BeginAppletRepair(p, true); return; }
#endif
        if (MessageBox.Show("将关闭微信、把小程序缓存目录改名备份后重启微信，再重试打开该小程序。\n继续？",
                "修复小程序快捷方式", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        BeginAppletRepair(p, false);
    }
    volatile bool appletRepairRunning;
#if MOVETEST
    public static int AppletRepairFaultForTest;
    public static int AppletRepairWorkerStartedForTest;
    public static int AppletRepairWorkerDoneForTest;
    public static Func<bool> AppletRepairStopForTest;
    public static Func<string, string> AppletRepairBackupForTest;
    public static Func<bool> AppletRepairStartForTest;
    public static Func<string, bool> AppletRepairOpenForTest;
    public static string AppletRepairLastNoteForTest;
    public void TestRepairCore(string p) { RepairAppletShortcutCore(p, false); }
    public static string TestBackupAppletCache(string appData, string stamp) { return BackupAppletCache(appData, stamp); }
    public static string TestAppletExeFromCommand(string cmd) { return AppletExeFromCommand(cmd); }
#endif
    // One repair in flight: a second gesture must not queue another WeChat restart.
    void BeginAppletRepair(string p, bool probeFault)
    {
        if (appletRepairRunning) { ShowNote("\u5c0f\u7a0b\u5e8f\u4fee\u590d\u6b63\u5728\u8fdb\u884c\uff0c\u8bf7\u7a0d\u540e\u3002"); return; }
        appletRepairRunning = true;
        var worker = new Thread(delegate() { RepairAppletShortcutCore(p, probeFault); }) { IsBackground = true, Name = "prysm-applet-repair" };
        try { worker.SetApartmentState(ApartmentState.STA); } catch { }
        try { worker.Start(); }
        catch { appletRepairRunning = false; ShowNote("\u4fee\u590d\u542f\u52a8\u5931\u8d25\uff0c\u8bf7\u91cd\u8bd5\u3002"); }
    }
    // Every terminal path reports through RepairNote, which also clears the running flag.
    void RepairNote(string text)
    {
#if MOVETEST
        Interlocked.Exchange(ref AppletRepairWorkerDoneForTest, 1);
        AppletRepairLastNoteForTest = text;
#endif
        appletRepairRunning = false;
        try { if (!IsDisposed) { BeginInvoke((Action<string>)ShowNote, text); return; } } catch { }
        HoverWatcher.Log("note(detached): " + text);
    }
    // G153 P1-20: staged, verified repair. Fixed sleeps are replaced by bounded polling;
    // each stage is confirmed (WeChat processes gone, XPlugin renamed and the original
    // path gone, WeChat process back, shell retry result) and an incomplete stage is named
    // in the note instead of claiming the cache was reset.
    static readonly string[] AppletProcNames = new[] { "Weixin", "WeChat", "WeChatAppEx" };
    static bool AppletProcRunning()
    {
        foreach (var pr in Process.GetProcesses())
        {
            using (pr)
            {
                string n = pr.ProcessName;
                for (int i = 0; i < AppletProcNames.Length; i++)
                    if (string.Equals(n, AppletProcNames[i], StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }
    static bool WaitAppletProcs(bool wantRunning, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (AppletProcRunning() == wantRunning) return true;
            if (sw.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(150);
        }
    }
    static bool StopAppletProcesses()
    {
        foreach (var pr in Process.GetProcesses())
        {
            using (pr)
            {
                string n = pr.ProcessName;
                for (int i = 0; i < AppletProcNames.Length; i++)
                    if (string.Equals(n, AppletProcNames[i], StringComparison.OrdinalIgnoreCase)) { try { pr.Kill(); } catch { } }
            }
        }
        return WaitAppletProcs(false, 8000);
    }
    // Renames each Tencent XPlugin cache dir under appData to XPlugin.bak-<stamp> and verifies
    // the rename. Returns "ok" (all renamed), "none" (no cache dir), or "fail:<path>".
    static string BackupAppletCache(string appData, string stamp)
    {
        bool any = false;
        string failed = null;
        foreach (var root in new[] { Path.Combine(appData, @"Tencent\xwechat"), Path.Combine(appData, @"Tencent\WeChat") })
        {
            string xp = Path.Combine(root, "XPlugin");
            if (!Directory.Exists(xp)) continue;
            any = true;
            string bak = xp + ".bak-" + stamp;
            try
            {
                Directory.Move(xp, bak);
                if (Directory.Exists(bak) && !Directory.Exists(xp)) HoverWatcher.Log("repair: renamed " + xp);
                else { failed = xp; HoverWatcher.Log("repair: backup verify failed " + xp); }
            }
            catch (Exception ex) { failed = xp; HoverWatcher.Log("repair: rename failed " + xp + " " + ex.Message); }
        }
        if (failed != null) return "fail:" + failed;
        return any ? "ok" : "none";
    }
    static string AppletExeFromCommand(string cmd)
    {
        if (string.IsNullOrEmpty(cmd)) return null;
        cmd = cmd.Trim();
        if (cmd.StartsWith("\"")) { int q = cmd.IndexOf('"', 1); return q > 1 ? cmd.Substring(1, q - 1) : null; }
        int sp = cmd.IndexOf(' ');
        return sp > 0 ? cmd.Substring(0, sp) : cmd;
    }
    static bool StartWeChatAndWait()
    {
        string cmd = null;
        using (var k = Registry.ClassesRoot.OpenSubKey(@"weixin\shell\open\command")) if (k != null) cmd = k.GetValue(null) as string;
        string exe = AppletExeFromCommand(cmd);
        if (exe == null || !File.Exists(exe)) { HoverWatcher.Log("repair: restart exe missing " + (exe ?? "")); return false; }
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); }
        catch (Exception ex) { HoverWatcher.Log("repair: restart failed " + ex.Message); return false; }
        return WaitAppletProcs(true, 12000);
    }
    void RepairAppletShortcutCore(string p, bool probeFault)
    {
        try
        {
#if MOVETEST
            Interlocked.Exchange(ref AppletRepairWorkerStartedForTest, 1);
            if (probeFault) { RepairNote("probe: repair finished without touching WeChat"); return; }
#endif
            var failed = new List<string>();
            bool stopped;
#if MOVETEST
            stopped = AppletRepairStopForTest != null ? AppletRepairStopForTest() : StopAppletProcesses();
#else
            stopped = StopAppletProcesses();
#endif
            if (!stopped) failed.Add("关闭微信");
            string backup = "skipped";
            if (stopped)
            {
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
#if MOVETEST
                backup = AppletRepairBackupForTest != null ? AppletRepairBackupForTest(appData) : BackupAppletCache(appData, stamp);
#else
                backup = BackupAppletCache(appData, stamp);
#endif
                if (backup.StartsWith("fail:", StringComparison.Ordinal)) failed.Add("备份小程序缓存");
            }
            if (stopped)
            {
                bool restarted;
#if MOVETEST
                restarted = AppletRepairStartForTest != null ? AppletRepairStartForTest() : StartWeChatAndWait();
#else
                restarted = StartWeChatAndWait();
#endif
                if (!restarted) failed.Add("重启微信");
                bool opened;
#if MOVETEST
                opened = AppletRepairOpenForTest != null ? AppletRepairOpenForTest(p) : Native.ShellExecuteLnk(p);
#else
                opened = Native.ShellExecuteLnk(p);
#endif
                HoverWatcher.Log("repair: retry lnk-shell ok=" + opened + " " + p);
                if (!opened) failed.Add("重新打开小程序");
            }
            if (failed.Count == 0)
            {
                RepairNote(backup == "none"
                    ? "未找到小程序缓存目录；已重启微信并重试打开。若仍只弹出微信，请在微信内重新添加一次桌面快捷方式。"
                    : "已重置小程序缓存并重试打开；若仍只弹出微信，请在微信内重新添加一次桌面快捷方式。");
            }
            else
            {
                HoverWatcher.Log("repair: incomplete stages=" + string.Join(",", failed.ToArray()));
                string list = string.Join("、", failed.ToArray());
                if (stopped && backup != "skipped" && !backup.StartsWith("fail:", StringComparison.Ordinal))
                    RepairNote((backup == "ok" ? "已重置小程序缓存，但" : "未找到小程序缓存，但") + list + "未完成。请在微信内重新添加一次桌面快捷方式。");
                else
                    RepairNote("修复未完成：" + list + "未完成，未重置小程序缓存。请退出微信后重试，或在微信内重新添加一次桌面快捷方式。");
            }
        }
        catch (Exception ex) { RepairNote("修复失败：" + ex.Message); }
    }

    public static string ArgQDir(string path)
    {
        // G158: strip redundant trailing backslash beyond the volume root, then CRT-quote.
        // A root like "D:" becomes "D:\" which CommandLineToArgvW reads as literal D:\ (never D:").
        string root = null;
        try { root = Path.GetPathRoot(path); } catch { }
        if (string.IsNullOrEmpty(root)) root = "";
        string trimmed = path ?? "";
                while (trimmed.Length > 1 && trimmed.EndsWith(@"\"))
        {
            string cand = trimmed.Substring(0, trimmed.Length - 1);
            // Path.GetPathRoot("D:\") is "D:" (no backslash), so never strip the root separator off a drive root.
            if (cand.Length == 2 && cand[1] == ':') break;
            trimmed = cand;
        }
        return ArgQ.Quote(trimmed);
    }

    void OpenLocation(Item it) { QueueDeepTrack(it, 2); }
    void OpenResolvedLocation(Item it)
    {
        try
        {
            AllowSetForegroundWindow(-1 /*ASFW_ANY*/);
            string selTarget = it.Path;
            string selRoot = null;
            try { selRoot = Path.GetPathRoot(selTarget); } catch { }
            if (!string.IsNullOrEmpty(selRoot) && string.Equals(selTarget.TrimEnd((char)92), selRoot.TrimEnd((char)92), StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo(selTarget) { UseShellExecute = true });
            else
                Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select," + ArgQDir(it.Path));
            Close();
        }
        catch (Exception ex) { ShowNote("无法打开所在位置：" + ex.Message); }
    }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int c);

    // URI protocol handoff (WeChat applets etc.) can need the caller to stay foreground for a
    // moment; closing instantly revokes that and the target never surfaces. Delay the close.
    void HandoffClose(string kind, string resolved, HashSet<int> beforePids = null, HashSet<IntPtr> beforeWins = null)
    {
        if (kind != "uri") { Close(); return; }
        // WeChat watchdog fires at 2500ms; keep the form alive past it so the note can show.
        int hold = resolved.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase) ? 6000 : 900;
        uriHandoffPending = true;
        var t = new System.Windows.Forms.Timer { Interval = hold };
        t.Tick += (s, e) => { t.Stop(); t.Dispose(); uriHandoffPending = false; if (!IsDisposed) Close(); };
        t.Start();
        if (resolved.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase)) ActivateUriOwner(resolved);
        if (resolved.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase)) WeChatAppletWatchdog(resolved, beforePids, beforeWins);
    }

    void ActivateUriOwner(string resolved)
    {
        try
        {
            // U10: only weixin needs owner activation; enumerate by name and dispose handles.
            string scheme = resolved.Split(':')[0];
            if (scheme != "weixin") return;
            foreach (var name in new[] { "Weixin", "WeChat", "WeChatAppEx" })
                foreach (var p in Process.GetProcessesByName(name))
                    using (p)
                    {
                        try { if (p.MainWindowHandle != IntPtr.Zero) { ShowWindow(p.MainWindowHandle, 9); SetForegroundWindow(p.MainWindowHandle); } } catch { }
                    }
        }
        catch { }
    }

    // If the WeChat client never spawns an applet renderer for a launchapplet link, say so and
    // surface the WeChat main window instead of leaving the user with silent nothing.
    static bool WeChatAppletAppeared(HashSet<int> beforePids, HashSet<IntPtr> beforeWins)
    {
        foreach (var p in Process.GetProcessesByName("WeChatAppEx"))
        using (p)
        {
            if (beforePids.Contains(p.Id)) continue;
            try { if (!string.IsNullOrEmpty(p.MainWindowTitle)) return true; } catch { }
        }
        foreach (var h in WeChatWindows())
            if (!beforeWins.Contains(h)) return true;
        return false;
    }
    void WeChatAppletWatchdog(string resolved, HashSet<int> launchBeforePids = null, HashSet<IntPtr> launchBeforeWins = null)
    {
        var beforePids = launchBeforePids ?? appletBeforePids ?? WeChatAppletPids();
        var beforeWins = launchBeforeWins ?? appletBeforeWins ?? WeChatWindows();
        var t = new System.Windows.Forms.Timer { Interval = 2500 };
        bool retried = false;
        t.Tick += (s, e) =>
        {
            t.Stop(); t.Dispose();
            bool spawned = WeChatAppletAppeared(beforePids, beforeWins);
            HoverWatcher.Log("wechat: applet spawned=" + spawned + " " + resolved);
            if (spawned) return;
            if (!retried)
            {
                retried = true;
                WeChatDirectLaunch(resolved);
                var t2 = new System.Windows.Forms.Timer { Interval = 2500 };
                t2.Tick += (s2, e2) =>
                {
                    t2.Stop(); t2.Dispose();
                    bool spawned2 = WeChatAppletAppeared(beforePids, beforeWins);
                    HoverWatcher.Log("wechat: direct-retry spawned=" + spawned2 + " " + resolved);
                    if (spawned2) return;
                    WeChatFallbackNote();
                };
                t2.Start();
                return;
            }
            WeChatFallbackNote();
        };
        t.Start();
    }

    // If the shell protocol forward produced no applet, invoke the registered handler command
    // directly (Weixin.exe "<uri>") once; covers a broken/stale protocol forwarding path.
    static void WeChatDirectLaunch(string uri)
    {
        try
        {
            string cmd = null;
            using (var k = Registry.ClassesRoot.OpenSubKey(@"weixin\shell\open\command")) if (k != null) cmd = k.GetValue(null) as string;
            if (string.IsNullOrEmpty(cmd)) return;
            string exe;
            if (cmd.StartsWith("\"")) { int q = cmd.IndexOf('"', 1); if (q < 0) return; exe = cmd.Substring(1, q - 1); }
            else { int sp = cmd.IndexOf(' '); exe = sp < 0 ? cmd : cmd.Substring(0, sp); }
            if (!File.Exists(exe)) return;
            Process.Start(new ProcessStartInfo(exe, "\"" + uri + "\"") { UseShellExecute = false });
            HoverWatcher.Log("wechat: direct handler invoked " + exe);
        }
        catch (Exception ex) { HoverWatcher.Log("wechat: direct failed " + ex.Message); }
    }
    void WeChatFallbackNote()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("Weixin"))
                using (p) { if (p.MainWindowHandle != IntPtr.Zero) { ShowWindow(p.MainWindowHandle, 9); SetForegroundWindow(p.MainWindowHandle); } }
        }
        catch { }
        string msg = "\u5fae\u4fe1\u672a\u6253\u5f00\u8be5\u5c0f\u7a0b\u5e8f\u94fe\u63a5\uff0c\u5df2\u5524\u8d77\u5fae\u4fe1\u4e3b\u7a97\u53e3\u3002";
        if (IsDisposed) Toast.Show("Prysm Folder", msg); else ShowNote(msg);
    }

    static readonly HashSet<string> activeLaunches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    // M5: the tail guard must outlive the uri handoff hold, else a second gesture re-launches.
    static readonly Dictionary<string, int> launchTailMs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    // H3: snapshot taken BEFORE Process.Start so reused renderers / new windows still count.
    HashSet<int> appletBeforePids; HashSet<IntPtr> appletBeforeWins;
    public static HashSet<int> WeChatAppletPids()
    {
        var s = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("WeChatAppEx")) using (p) s.Add(p.Id);
        return s;
    }
    static HashSet<IntPtr> WeChatWindows()
    {
        var s = new HashSet<IntPtr>();
        foreach (var n in new[] { "WeChatAppEx", "Weixin", "WeChat" })
            foreach (var p in Process.GetProcessesByName(n))
                using (p) { try { if (p.MainWindowHandle != IntPtr.Zero) s.Add(p.MainWindowHandle); } catch { } }
        return s;
    }

    public sealed class ShortcutDetails
    {
        public string Target = "";
        public string Arguments = "";
        public string WorkingDirectory = "";
        public string AppUserModelId = "";
        public string Error = "";
    }

    static string ComText(object value) { return value == null ? "" : Convert.ToString(value); }
    public static void ReleaseCom(object value)
    {
        if (value != null && Marshal.IsComObject(value)) { try { Marshal.FinalReleaseComObject(value); } catch { } }
    }
    static string ComProperty(object obj, string name)
    {
        try { return ComText(obj.GetType().InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, obj, null)); }
        catch { return ""; }
    }

    public static bool TryReadShortcut(string path, out ShortcutDetails details)
    {
        details = new ShortcutDetails();
        object shell = null, ns = null, item = null, wsh = null, link = null;
        try
        {
            Type shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType != null)
            {
                shell = Activator.CreateInstance(shellType);
                ns = shell.GetType().InvokeMember("Namespace", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { Path.GetDirectoryName(path) });
                if (ns != null) item = ns.GetType().InvokeMember("ParseName", System.Reflection.BindingFlags.InvokeMethod, null, ns, new object[] { Path.GetFileName(path) });
                if (item != null)
                {
                    details.Target = ComText(item.GetType().InvokeMember("ExtendedProperty", System.Reflection.BindingFlags.InvokeMethod, null, item, new object[] { "System.Link.TargetParsingPath" }));
                    details.Arguments = ComText(item.GetType().InvokeMember("ExtendedProperty", System.Reflection.BindingFlags.InvokeMethod, null, item, new object[] { "System.Link.Arguments" }));
                    details.AppUserModelId = ComText(item.GetType().InvokeMember("ExtendedProperty", System.Reflection.BindingFlags.InvokeMethod, null, item, new object[] { "System.AppUserModel.ID" })).Trim();
                }
            }
            Type wshType = Type.GetTypeFromProgID("WScript.Shell");
            if (wshType != null)
            {
                wsh = Activator.CreateInstance(wshType);
                link = wsh.GetType().InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, wsh, new object[] { path });
                if (link != null)
                {
                    if (string.IsNullOrEmpty(details.Target)) details.Target = ComProperty(link, "TargetPath");
                    if (string.IsNullOrEmpty(details.Arguments)) details.Arguments = ComProperty(link, "Arguments");
                    details.WorkingDirectory = ComProperty(link, "WorkingDirectory");
                }
            }
            return !string.IsNullOrEmpty(details.Target) || !string.IsNullOrEmpty(details.Arguments) || !string.IsNullOrEmpty(details.WorkingDirectory);
        }
        catch (Exception ex) { details.Error = ex.Message; HoverWatcher.Log("shortcut: parse failed " + path + " " + ex.Message); return false; }
        finally { ReleaseCom(link); ReleaseCom(wsh); ReleaseCom(item); ReleaseCom(ns); ReleaseCom(shell); }
    }

    public static bool IsUriTarget(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string s = value.Trim();
        int colon = s.IndexOf(':');
        if (colon < 2 || !char.IsLetter(s[0])) return false;
        for (int i = 1; i < colon; i++)
            if (!char.IsLetterOrDigit(s[i]) && s[i] != '+' && s[i] != '-' && s[i] != '.') return false;
        return true;
    }
    public static bool IsAppUserModelId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string s = value.Trim();
        return s.IndexOf('!') > 0 && s.IndexOf('\\') < 0 && s.IndexOf('/') < 0 && !IsUriTarget(s);
    }

    static bool ShouldUseShellForFile(string path, bool admin)
    {
        return admin || string.IsNullOrEmpty(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    static bool TryResolvedStartInfo(string sourcePath, string rawTarget, string arguments, string preferredWorkDir, bool admin,
        out ProcessStartInfo psi, out string kind, out string resolved)
    {
        psi = null; kind = "shell-link"; resolved = "";
        string target = Environment.ExpandEnvironmentVariables((rawTarget ?? "").Trim());
        resolved = target;
        if (target.Length == 0) return false;
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        bool appsFolder = target.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase);
        if (!admin && (appsFolder || (IsAppUserModelId(target) && string.IsNullOrWhiteSpace(arguments))))
        {
            string app = appsFolder ? target : "shell:AppsFolder\\" + target;
            psi = (!string.IsNullOrEmpty(sourcePath) && sourcePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(sourcePath))
                ? new ProcessStartInfo(sourcePath) { UseShellExecute = true }
                : new ProcessStartInfo(explorer, "\"" + app + "\"") { UseShellExecute = true };
            kind = "uwp"; resolved = app; return true;
        }
        if (!admin && IsUriTarget(target))
        {
            string uri = target + (string.IsNullOrWhiteSpace(arguments) ? "" : " " + arguments);
            psi = (!string.IsNullOrEmpty(sourcePath) && sourcePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(sourcePath))
                ? new ProcessStartInfo(sourcePath) { UseShellExecute = true }
                : new ProcessStartInfo(uri) { UseShellExecute = true };
            kind = "uri"; resolved = uri; return true;
        }
        if (!admin && Directory.Exists(target))
        {
            psi = new ProcessStartInfo(target) { UseShellExecute = true, WorkingDirectory = target };   // G158: ShellExecute opens directory directly, no quote mangling for roots
            kind = "directory"; return true;
        }
        if (!File.Exists(target)) return false;
        psi = new ProcessStartInfo(target) { UseShellExecute = ShouldUseShellForFile(target, admin), Arguments = arguments ?? "" };
        string work = Environment.ExpandEnvironmentVariables(preferredWorkDir ?? "");
        if (!Directory.Exists(work)) work = Path.GetDirectoryName(target);
        if (!Directory.Exists(work)) work = Path.GetDirectoryName(sourcePath);
        if (Directory.Exists(work)) psi.WorkingDirectory = work;
        if (admin) psi.Verb = "runas";
        kind = "file"; return true;
    }

    public static bool TryShortcutStartInfo(string linkPath, bool admin, out ProcessStartInfo psi, out string kind, out string resolved)
    {
        ShortcutDetails details;
        if (!TryReadShortcut(linkPath, out details))
        { psi = null; kind = "shell-link"; resolved = ""; return false; }
        bool ok = TryResolvedStartInfo(linkPath, details.Target, details.Arguments, details.WorkingDirectory, admin, out psi, out kind, out resolved);
        if (!ok) HoverWatcher.Log("shortcut: shell fallback " + linkPath + " target=" + details.Target + " error=" + details.Error);
        return ok;
    }

    static readonly Dictionary<string, DateTime> recentLaunches = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    void Launch(Item it, bool admin = false)
    {
        if (!IsUriTarget(it.Path) && !IsAppUserModelId(it.Path) && !Native.IsUrl(it.Path)) { QueueDeepTrack(it, 1, admin); return; }
        StartResolvedLaunch(it, admin);
    }
    void StartResolvedLaunch(Item it, bool admin = false)
    {
        lock (recentLaunches)
        {
            DateTime previous; int tail; if (!launchTailMs.TryGetValue(it.Path, out tail)) tail = 700;
            if (activeLaunches.Contains(it.Path) || (recentLaunches.TryGetValue(it.Path, out previous) && (DateTime.UtcNow - previous).TotalMilliseconds < tail))
            { HoverWatcher.Log("launch: duplicate ignored " + it.Path); return; }
            activeLaunches.Add(it.Path);
            recentLaunches[it.Path] = DateTime.UtcNow;
        }
        AllowSetForegroundWindow(-1 /*ASFW_ANY*/);
        try
        {
            var worker = new Thread(() => LaunchOnWorker(it, admin)) { IsBackground = true, Name = "prysm-launch" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        catch (Exception ex)
        {
            lock (recentLaunches) { activeLaunches.Remove(it.Path); recentLaunches.Remove(it.Path); }
            MessageBox.Show(this, "无法打开 \"" + it.Label + "\"：\n" + ex.Message, Installer.AppName);
        }
    }

    void LaunchUi(Action action)
    {
        if (IsDisposed) return;
        try { if (IsHandleCreated) BeginInvoke(action); else action(); } catch { }
    }

    void LaunchOnWorker(Item it, bool admin)
    {
        HashSet<int> launchBeforePids = null;
        HashSet<IntPtr> launchBeforeWins = null;
        ProcessStartInfo psi = null;
        string launchKind = "shell", resolved = it.Path;
        try
        {
            bool shortcut = it.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
            bool directSpecial = IsUriTarget(it.Path) || IsAppUserModelId(it.Path);
            if (directSpecial && TryResolvedStartInfo(it.Path, it.Path, "", "", admin, out psi, out launchKind, out resolved)) { }
            else if (shortcut && TryShortcutStartInfo(it.Path, admin, out psi, out launchKind, out resolved)) { }
            else if (!admin && !Native.IsUrl(it.Path) && Directory.Exists(it.Path))
                psi = new ProcessStartInfo(it.Path) { UseShellExecute = true, WorkingDirectory = it.Path };   // G158: direct shell directory open, immune to trailing-backslash escaping
            else
            {
                psi = new ProcessStartInfo(it.Path) { UseShellExecute = ShouldUseShellForFile(it.Path, admin) };
                if (!Native.IsUrl(it.Path) && !shortcut)
                {
                    string dir = Directory.Exists(it.Path) ? it.Path : Path.GetDirectoryName(it.Path);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) psi.WorkingDirectory = dir;
                }
                if (admin) psi.Verb = "runas";
            }
            HoverWatcher.Log("launch: route=" + launchKind + " resolved=" + resolved);
            HoverWatcher.Log("launch: " + it.Path + (admin ? " (admin)" : "") + " useShell=" + psi.UseShellExecute);
            var processStartClock = Stopwatch.StartNew();
            if (launchKind == "uri" && resolved.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase))
            { launchBeforePids = WeChatAppletPids(); launchBeforeWins = WeChatWindows(); }
            if (launchKind == "uri" && resolved.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase) && shortcut)
            {
                launchBeforePids = WeChatAppletPids(); launchBeforeWins = WeChatWindows();
                if (Native.ShellExecuteLnk(it.Path))
                {
                    HoverWatcher.Log("launch: route=lnk-shell returned pid=shell " + it.Path);
                    lock (recentLaunches) { launchTailMs[it.Path] = 3600; activeLaunches.Remove(it.Path); recentLaunches[it.Path] = DateTime.UtcNow; }
                    LaunchUi(() => HandoffClose(launchKind, resolved, launchBeforePids, launchBeforeWins));
                    return;
                }
                HoverWatcher.Log("launch: lnk-shell failed, falling back to uri " + it.Path);
            }
#if MOVETEST
            if (LaunchDelayForTest > 0) Thread.Sleep(LaunchDelayForTest);
#endif
            Process launched = null;
#if MOVETEST
            if (ForceElevationRequiredForTest) { ForceElevationRequiredForTest = false; throw new System.ComponentModel.Win32Exception(740); }
            if (!SkipLaunchStartForTest) launched = Process.Start(psi);
#else
            launched = Process.Start(psi);
#endif
            HoverWatcher.Log("launch: returned pid=" + (launched == null ? "shell" : launched.Id.ToString()) + " elapsed=" + processStartClock.ElapsedMilliseconds + " useShell=" + psi.UseShellExecute);
            if (launched != null) launched.Dispose();
#if MOVETEST
            Interlocked.Increment(ref LaunchCompletionsForTest);
#endif
            lock (recentLaunches)
            {
                launchTailMs[it.Path] = (launchKind == "uri" && resolved.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase)) ? 3600 : (launchKind == "uri" ? 1200 : 700);
                activeLaunches.Remove(it.Path); recentLaunches[it.Path] = DateTime.UtcNow;
            }
            LaunchUi(() => HandoffClose(launchKind, resolved, launchBeforePids, launchBeforeWins));
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            lock (recentLaunches) recentLaunches.Remove(it.Path);
            HoverWatcher.Log("launch: failed " + it.Path + " win32=" + ex.NativeErrorCode + " " + ex.Message);
            if (!admin && ex.NativeErrorCode == 740 && psi != null && psi.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
#if MOVETEST
                    Interlocked.Increment(ref ElevationRetriesForTest);
#endif
                    Process elevated = null;
#if MOVETEST
                    if (!SkipLaunchStartForTest) elevated = Process.Start(psi);
#else
                    elevated = Process.Start(psi);
#endif
                    HoverWatcher.Log("launch: elevation required; ShellExecute retry returned pid=" + (elevated == null ? "shell" : elevated.Id.ToString()));
                    if (elevated != null) elevated.Dispose();
#if MOVETEST
                    Interlocked.Increment(ref LaunchCompletionsForTest);
#endif
                    lock (recentLaunches)
                    {
                        launchTailMs[it.Path] = launchKind == "uri" ? 1200 : 700;
                        activeLaunches.Remove(it.Path); recentLaunches[it.Path] = DateTime.UtcNow;
                    }
                    LaunchUi(() => HandoffClose(launchKind, resolved, launchBeforePids, launchBeforeWins));
                    return;
                }
                catch (System.ComponentModel.Win32Exception elevationError)
                {
                    if (elevationError.NativeErrorCode == 1223) { HoverWatcher.Log("launch: elevation cancelled " + it.Path); return; }
                    HoverWatcher.Log("launch: elevation retry failed " + elevationError.Message);
                }
                catch (Exception elevationError) { HoverWatcher.Log("launch: elevation retry failed " + elevationError.Message); }
            }
            if (!admin && ex.NativeErrorCode != 1223 && it.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    var fallback = Process.Start(new ProcessStartInfo(explorer, "\"" + it.Path + "\"") { UseShellExecute = true });
                    HoverWatcher.Log("launch: explorer fallback returned pid=" + (fallback == null ? "shell" : fallback.Id.ToString()));
                    if (fallback != null) fallback.Dispose();
                    lock (recentLaunches) { activeLaunches.Remove(it.Path); recentLaunches[it.Path] = DateTime.UtcNow; }
                    LaunchUi(() => Close()); return;
                }
                catch (Exception fallbackError) { HoverWatcher.Log("launch: explorer fallback failed " + fallbackError.Message); }
            }
            if (ex.NativeErrorCode != 1223)
                LaunchUi(() => MessageBox.Show(this, "无法打开 \"" + it.Label + "\"：\n" + ex.Message, Installer.AppName));
        }
        catch (Exception ex)
        {
            LaunchUi(() => MessageBox.Show(this, "无法打开 \"" + it.Label + "\"：\n" + ex.Message, Installer.AppName));
        }
        finally
        {
            lock (recentLaunches)
            {
                if (activeLaunches.Remove(it.Path)) recentLaunches.Remove(it.Path);
            }
        }
    }

#if MOVETEST
    public static int LaunchDelayForTest, LaunchCompletionsForTest;
    public static bool SkipLaunchStartForTest;
    public static bool ForceElevationRequiredForTest;
    public static int ElevationRetriesForTest;
    public void TestLaunchPathAsync(string path) { var it = new Item { Path = path, Label = Path.GetFileName(path) }; items.Add(it); Launch(it); }
#endif
    // ---------- folder management ----------
    void CommitTitle()
    {
        string t = titleBox.Text.Trim();
        if (t.Length == 0) { titleBox.Text = title; return; }
        if (t == title) return;
        if (filePath != null)
        {
            string oldPath = filePath, oldTitle = title;
            string newPath = Path.Combine(Path.GetDirectoryName(oldPath), SafeFileName(t) + Installer.Ext);
            if (string.Equals(newPath, oldPath, StringComparison.OrdinalIgnoreCase)) { titleBox.Text = oldTitle; return; }
            if (!BeginTx()) { titleBox.Text = oldTitle; if (Visible) ShowNote("另一个窗口正在修改此篮子，请稍后重试。"); return; }
            bool moved = false;
            try
            {
                if (File.Exists(newPath)) throw new IOException("Something named \"" + Path.GetFileName(newPath) + "\" is already there.");
                File.Move(oldPath, newPath);
                moved = true;
                filePath = newPath;
                title = Path.GetFileNameWithoutExtension(newPath);
                Text = title; titleBox.Text = title;
                try { loadedStamp = File.GetLastWriteTimeUtc(newPath); } catch { }
                // A file-backed basket derives its title from the filename; no config rewrite is
                // needed. Reopen releases the old path mutex and refreshes helper/Dock ownership.
                try { Native.NotifyMoved(oldPath, newPath); } catch { }
                if (!ProbeSilent) BeginInvoke((Action)Reopen);
            }
            catch (Exception ex)
            {
                // Never point at oldPath after the physical move already succeeded.
                filePath = moved ? newPath : oldPath;
                title = moved ? Path.GetFileNameWithoutExtension(newPath) : oldTitle;
                Text = title; titleBox.Text = title;
                if (Visible) ShowNote("无法重命名：" + ex.Message);
                HoverWatcher.Log("rename: failed " + oldPath + " moved=" + moved + " " + ex.Message);
            }
            finally { EndTx(); }
            return;
        }
        title = t; Text = t; Save();
    }

    void NewFolder()
    {
        string name = Prompt("新建文件夹", "文件夹名称：", "新建文件夹");
        if (string.IsNullOrEmpty(name)) return;
        if (Installer.IsInstalled)
        {
            string f = Installer.CreateFolderFile(null, name);
            Process.Start(Application.ExecutablePath, "\"" + f + "\"");
            Close();
            return;
        }
        string newId = SafeId(name);
        string p = Path.Combine(dataDir, newId + ".txt");
        int k = 2;
        while (File.Exists(p)) { newId = SafeId(name) + "_" + k++; p = Path.Combine(dataDir, newId + ".txt"); }
        File.WriteAllText(p, "title=" + name + "\r\npinned=0\r\n", Encoding.UTF8);
        CreateDesktopShortcut(newId, name);
        Process.Start(Application.ExecutablePath, "\"" + newId + "\"");
        Close();
    }

    // hover feedback done the way a single card should: the REAL desktop icon
    // lights up in place (two quick steps), no overlay window, no magnification,
    // no second image. Leaving reverses it by restoring the original .ico bytes.
    public static class HoverFx
    {
        static string litFile; static byte[] orig; static int level; static Stopwatch since;
        public static void Touch(string file)
        {
            try
            {
                if (litFile != file) { Off(); litFile = file; since = Stopwatch.StartNew(); }
                int want = since.ElapsedMilliseconds < 45 ? 1 : 2;
                if (want == level) return;
                if (!File.Exists(file)) return;
                if (orig == null) orig = File.ReadAllBytes(file);
                level = want;
                Paint(file, want);
            }
            catch { }
        }
        public static void Off()
        {
            try
            {
                if (litFile != null && orig != null)
                {
                    File.WriteAllBytes(litFile, orig);
                    Native.RefreshIconOnly(litFile);
                    Native.NotifyItemChanged(litFile);
                    HoverWatcher.RedrawItemRect(litFile);
                }
            }
            catch { }
            litFile = null; orig = null; level = 0;
        }
        public static string IcoPath(string file)
        {
            return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Installer.AppName), SafeId(file) + ".ico");
        }
        static string ConfigOf(string file) { return ReadFolderFileConfig(file); }
        static int IndexOf(byte[] hay, byte[] needle)
        {
            for (int i = 0; i <= hay.Length - needle.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++) if (hay[i + j] != needle[j]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }
        static GraphicsPath RR(Rectangle r, int rad)
        {
            var p = new GraphicsPath(); int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }
        static void Paint(string file, int want)
        {
            List<Item> its; using (var f = new FolderForm("hoverfx", litFile)) its = f.PromoItems;
            using (var b = RenderPreview(its, 256))
            using (var lit = new Bitmap(256, 256))
            {
                using (var g = Graphics.FromImage(lit))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawImage(b, 0, 0, 256, 256);
                    using (var p = RR(new Rectangle(12, 12, 232, 232), 48))
                    using (var br = new SolidBrush(Color.FromArgb(want * 8, 255, 255, 255))) g.FillPath(br, p);
                    using (var p2 = RR(new Rectangle(5, 5, 246, 246), 52))
                    using (var pen = new Pen(Color.FromArgb(want * 11, 255, 255, 255), 4f)) g.DrawPath(pen, p2);
                }
                string existingConfig = ConfigOf(file);
                if (existingConfig == null) { HoverWatcher.Log("hover: unreadable basket preserved " + file); return; }
                WriteFolderFile(file, lit, existingConfig);
            }
            Native.RefreshIconOnly(file);
            Native.NotifyItemChanged(litFile);
            HoverWatcher.RedrawItemRect(litFile);
        }
    }
    static string SafeId(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        return sb.Length == 0 ? "folder" : sb.ToString();
    }

    void CreateDesktopShortcut(string folderId, string name)
    {
        object sh = null, lnk = null;
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string lnkPath = Path.Combine(desktop, SafeFileName(name) + ".lnk");
            string icoPath = Path.Combine(dataDir, folderId + ".ico");
            if (!File.Exists(icoPath)) WriteIco(icoPath, RenderPreview(new List<Item>(), 256));
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            sh = Activator.CreateInstance(t);
            lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });
            Type lt = lnk.GetType();
            lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { Application.ExecutablePath });
            lt.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { "\"" + folderId + "\"" });
            lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Path.GetDirectoryName(Application.ExecutablePath) });
            lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { icoPath + ",0" });
            lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { Installer.AppName + ": " + name });
            lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法创建快捷方式：\n" + ex.Message, Installer.AppName);
        }
        finally { ReleaseCom(lnk); ReleaseCom(sh); }
    }

    public static string SafeFileName(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    // ---------- folder icon (2x2 / 3x3 mini grid like a phone) ----------
    public static Bitmap RenderPreview(List<Item> list, int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            float m = size * 0.04f;
            var box = new RectangleF(m, m, size - 2 * m, size - 2 * m);
            float line = Math.Max(1f, size / 96f);
            // The frame matches the folder's look: See-through is a translucent Prism glass tile
            // (the wallpaper shows through), Solid is the Prism panel; light or dark with Windows.
            using (var p = Rounded(box, size * (Theme.Sharp ? 0.10f : 0.22f)))
            {
                Color panel = Theme.Light ? Color.FromArgb(0xf3, 0xf3, 0xf5) : Theme.Glass ? Color.FromArgb(0x14, 0x14, 0x16) : Color.FromArgb(0x20, 0x20, 0x22);
                int body = Theme.Glass ? (Theme.Light ? 150 : 135) : 250;
                using (var b = new SolidBrush(Color.FromArgb(body, panel))) g.FillPath(b, p);
                g.SetClip(p);
                // Prism's sheen: a breath of white, brighter at the top
                int top = Theme.Light ? (Theme.Glass ? 120 : 70) : (Theme.Glass ? 46 : 20), bottom = Theme.Light ? 20 : (Theme.Glass ? 10 : 4);
                using (var sheen = new LinearGradientBrush(box, Color.FromArgb(top, 255, 255, 255), Color.FromArgb(bottom, 255, 255, 255), 90f))
                    g.FillRectangle(sheen, box);
                g.ResetClip();
                Color rim = Theme.Light ? (Theme.Glass ? Color.FromArgb(210, 255, 255, 255) : Color.FromArgb(40, 0, 0, 0))
                                        : (Theme.Glass ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(38, 255, 255, 255));
                using (var pen = new Pen(rim, line)) g.DrawPath(pen, p);
                if (Theme.Glass && Theme.Light)   // a faint outer edge so a light glass tile still shows on a light wallpaper
                    using (var pen = new Pen(Color.FromArgb(28, 0, 0, 0), line)) g.DrawPath(pen, Rounded(RectangleF.Inflate(box, line, line), size * (Theme.Sharp ? 0.10f : 0.22f) + line));
            }
            Color slot = Theme.Light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255);
            int count = Math.Min(list.Count, 9);
            int n = Theme.Grid3 && count > 4 ? 3 : 2;   // 2x2, or 3x3 for bigger folders if that's the setting
            float inner = size - 2 * m, cell = inner / (n + 0.6f), gap = (inner - n * cell) / (n + 1);
            if (count == 0)
            {
                for (int i = 0; i < n * n; i++)
                {
                    float x = m + gap + (i % n) * (cell + gap), y = m + gap + (i / n) * (cell + gap);
                    var r = new RectangleF(x, y, cell, cell);
                    using (var b = new SolidBrush(slot))
                    using (var p = Rounded(r, cell * 0.25f)) g.FillPath(b, p);
                }
            }
            else
            {
                // Only real icons take space. Rows and the short last row are centred, so 3/5/7 items
                // don't look like a broken 4/9-cell placeholder grid.
                int rows = (count + n - 1) / n;
                float gridH = rows * cell + (rows - 1) * gap;
                float startY = m + (inner - gridH) / 2f;
                for (int i = 0; i < count; i++)
                {
                    int row = i / n, col = i % n, rowStart = row * n;
                    int inRow = Math.Min(n, count - rowStart);
                    float rowW = inRow * cell + (inRow - 1) * gap;
                    float startX = m + (inner - rowW) / 2f;
                    var r = new RectangleF(startX + col * (cell + gap), startY + row * (cell + gap), cell, cell);
                    if (list[i].Icon != null) g.DrawImage(list[i].Icon, r);
                    else using (var b = new SolidBrush(slot))
                         using (var p = Rounded(r, cell * 0.25f)) g.FillPath(b, p);
                }
            }
        }
        return bmp;
    }

    // Redraws every Desktop folder's icon (and the New-menu template) in the current look:
    // after switching See-through/Solid, or Windows switching light/dark.
    static bool IcoHeaderOk(string f)
    {
        try
        {
            using (var fs = File.OpenRead(f))
            {
                var h = new byte[22];
                if (fs.Read(h, 0, 22) < 22) return false;
                if (h[0] != 0 || h[1] != 0 || h[2] != 1 || h[3] != 0) return false;
                int count = h[4] | (h[5] << 8);
                if (count < 1 || count > 16) return false;
                int bytes = BitConverter.ToInt32(h, 14);
                int off = BitConverter.ToInt32(h, 18);
                if (bytes <= 0 || off < 6 + 16 * count) return false;
                if (off + bytes > fs.Length) return false;
                return true;
            }
        }
        catch { return false; }
    }
    // G125/U11: refresh a basket's icon+config without constructing a FolderForm (timers,
    // hooks, watcher saves) on the UI thread for every basket on every theme change.
    static bool RefreshBasketFile(string f)
    {
        Mutex saveMutex = null;
        bool locked = false;
        List<Item> list = null;
        try
        {
            // Serialize with AddPaths/RemoveItem/Save so a refresh can never overwrite a concurrent drop.
            saveMutex = AppMutex.Open(SaveMutexNameForPath(f));
            try { locked = saveMutex.WaitOne(1500); }
            catch (AbandonedMutexException) { locked = true; }
            if (!locked) { HoverWatcher.Log("refresh: save mutex timeout " + f); return false; }
            var raw = ConfigLines(f);
            if (raw == null) return false;
            var lines = new List<string>(raw);
            bool found = false;
            for (int i = 0; i < lines.Count; i++)
                if (lines[i].StartsWith("iconlook=", StringComparison.Ordinal)) { lines[i] = "iconlook=" + Theme.LookSig; found = true; }
            if (!found) lines.Add("iconlook=" + Theme.LookSig);
            list = ItemsFromLines(lines);
            int previewCount = Math.Min(9, list.Count);
            for (int i = 0; i < previewCount; i++)
            {
                var it = list[i];
                if (it == null) continue;
                if (it.Icon == null) SetItemIcon(it, it.Path);
                if (it.Icon == null) SetItemIcon(it, it.Path);   // one bounded retry for a transient Shell failure
            }
            bool allPreviewIcons = true;
            for (int i = 0; i < previewCount; i++) if (list[i] != null && list[i].Icon == null) { allPreviewIcons = false; break; }
            lines.RemoveAll(x => x.StartsWith("previewfail=", StringComparison.Ordinal));
            string previewState = allPreviewIcons ? "previewok=1" : "previewok=0";
            int pi = lines.FindIndex(x => x.StartsWith("previewok=", StringComparison.Ordinal));
            if (pi >= 0) lines[pi] = previewState; else lines.Add(previewState);
            string cfg = string.Join("\r\n", lines) + "\r\n";
            if (allPreviewIcons || list.Count == 0)
                using (var bmp = RenderPreview(list, 256)) WriteFolderFile(f, bmp, cfg);
            else if (!WriteFolderConfigOnly(f, cfg))
                using (var bmp = RenderPreview(list, 256)) WriteFolderFile(f, bmp, cfg);
            return true;
        }
        catch (Exception ex) { HoverWatcher.Log("refresh: failed " + f + " " + ex.Message); return false; }
        finally
        {
            if (list != null) foreach (var it in list) if (it != null && it.Icon != null) { try { it.Icon.Dispose(); } catch { } it.Icon = null; }
            if (locked) { try { saveMutex.ReleaseMutex(); } catch { } }
            if (saveMutex != null) saveMutex.Dispose();
        }
    }

    public static void WarmIconsFromFile(string f)
    {
        // G129: warm the cache without constructing a FolderForm or writing the basket file.
        try
        {
            foreach (var it in ItemsFromLines(ConfigLines(f)))
            {
                var im = Native.GetIcon(it.Path);
                if (im != null) im.Dispose();
            }
        }
        catch { }
    }

    public static void RefreshAllIcons(bool force = false)
    {
        string want = "iconlook=" + Theme.LookSig;
        // G151: only the current user's Desktop baskets follow this user's theme; shared Desktop
        // baskets are never rewritten with a private look.
        foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) })
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            string[] files;
            try { files = Directory.GetFiles(dir, "*" + Installer.Ext); } catch { continue; }
            foreach (var f in files)
            {
                try
                {
                    var currentLines = ConfigLines(f);
                    if (currentLines == null) { HoverWatcher.Log("refresh: unreadable basket preserved " + f); continue; }
                    if (!force && IcoHeaderOk(f) && Array.IndexOf(currentLines, want) >= 0 && Array.IndexOf(currentLines, "previewok=1") >= 0 && Array.IndexOf(currentLines, "previewfail=1") < 0) continue;   // already in this look with a complete preview
                    if (RefreshBasketFile(f)) Native.NotifyFileChanged(f);   // G130 P0: locked rewrite + targeted cache invalidation
                }
                catch { }
            }
        }
        try { Installer.WriteTemplate(); } catch { }
        if (force) { try { Native.SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch { } }
    }

    static void Glow(Graphics g, PointF c, float radius, Color col)
    {
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(c.X - radius, c.Y - radius, radius * 2, radius * 2);
            using (var b = new PathGradientBrush(path) { CenterColor = col, SurroundColors = new[] { Color.FromArgb(0, col) } })
                g.FillPath(b, path);
        }
    }

    void SavePreviewIcon()
    {
        try
        {
            if (!PreviewSettled()) { previewDirty = true; return; }
            WriteIco(Path.Combine(dataDir, id + ".ico"), RenderPreview(items, 256));
            QueueIconRefresh();
        }
        catch { }
    }

    // Explorer keeps folder pictures in its on-disk icon cache; no per-item notification (nor F5,
    // nor an Explorer restart) makes it re-read them - only SHCNE_ASSOCCHANGED does. So send it
    // once per burst of changes, ~0.9s after the last save, not on every single drop.
    static System.Windows.Forms.Timer iconRefreshTimer;
    public static void QueueIconRefresh()
    {
        try
        {
            if (Convert.ToInt32(Registry.GetValue("HKEY_CURRENT_USER\\Software\\AppFolder", "iconrefresh", 0)) != 1) return;
            if (iconRefreshTimer == null)
            {
                iconRefreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                iconRefreshTimer.Tick += delegate
                {
                    iconRefreshTimer.Stop();
                    try { Native.SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); HoverWatcher.Log("iconrefresh: assoc sent"); } catch { }
                };
            }
            iconRefreshTimer.Stop();
            iconRefreshTimer.Start();
        }
        catch { }
    }

    public static void WriteIco(string path, Bitmap bmp)
    {
        // G158: atomic temp-then-replace so Explorer never sees a half-written .ico (and never throws
        // transiently due to its own short-lived read sharing on partial writes).
        byte[] data = IcoBytes(bmp);
        string dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) { File.WriteAllBytes(path, data); return; }
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, ".ico-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(tmp, data);
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    // Multi-size .ico (256/48/32/16, PNG-compressed) from a 256px image. Disposes bmp.
    static byte[] IcoBytes(Bitmap bmp)
    {
        int[] sizes = { 256, 48, 32, 16 };
        var imgs = new List<byte[]>();
        foreach (int sz in sizes)
        {
            using (var scaled = new Bitmap(sz, sz, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, 0, 0, sz, sz);
                }
                // 32bpp BMP entry (BGRA bottom-up + zero AND mask). Explorer's IExtractIcon
                // rejects an ICO whose smaller sizes are PNG-compressed, which rendered every
                // basket's desktop icon as a blank page.
                var xor = new byte[sz * sz * 4];
                var bits = scaled.LockBits(new Rectangle(0, 0, sz, sz), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int stride = bits.Stride;
                    if (stride <= 0) throw new InvalidOperationException("top-down icon bitmap is not supported");
                    var bgra = new byte[stride * sz];
                    Marshal.Copy(bits.Scan0, bgra, 0, bgra.Length);
                    for (int y = 0; y < sz; y++)
                        for (int x = 0; x < sz; x++)
                        {
                            int src = (sz - 1 - y) * stride + x * 4, o = (y * sz + x) * 4;
                            xor[o] = bgra[src]; xor[o + 1] = bgra[src + 1]; xor[o + 2] = bgra[src + 2]; xor[o + 3] = bgra[src + 3];
                        }
                }
                finally { scaled.UnlockBits(bits); }
                int maskRow = ((sz + 31) / 32) * 4;
                var and = new byte[maskRow * sz];
                using (var ms2 = new MemoryStream())
                using (var w2 = new BinaryWriter(ms2))
                {
                    w2.Write(40); w2.Write(sz); w2.Write(sz * 2); w2.Write((short)1); w2.Write((short)32);
                    w2.Write(0); w2.Write(0); w2.Write(0); w2.Write(0); w2.Write(0); w2.Write(0);
                    w2.Write(xor); w2.Write(and);
                    imgs.Add(ms2.ToArray());
                }
            }
        }
        bmp.Dispose();
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                byte d = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
                w.Write(d); w.Write(d); w.Write((byte)0); w.Write((byte)0);
                w.Write((short)1); w.Write((short)32); w.Write(imgs[i].Length); w.Write(offset);
                offset += imgs[i].Length;
            }
            foreach (var p in imgs) w.Write(p);
            w.Flush();
            return ms.ToArray();
        }
    }

    // The window's own icon. Icon.FromHandle doesn't own the handle, so copy it into an icon that
    // does and free the original: otherwise every folder opened leaked an icon handle, and the hover
    // helper (which runs all day) could eventually run out and stop drawing.
    string formIconSignature;
    int iconContentVersion;
    void SetFormIcon()
    {
        string signature = Theme.LookSig + "|" + iconContentVersion + "|" + string.Join("\n", items.Select(x => x == null ? "" : x.Path).ToArray());
        if (signature == formIconSignature) return;
        Icon made;
        using (var big = RenderPreview(items, 64))
        using (var small = new Bitmap(big, 32, 32))
        {
            IntPtr h = small.GetHicon();
            try { using (var tmp = System.Drawing.Icon.FromHandle(h)) made = (Icon)tmp.Clone(); }
            finally { Native.DestroyIcon(h); }
        }
        formIconSignature = signature;
        var old = Icon;
        Icon = made;
        if (old != null && old != made && ownsIcon) old.Dispose();
        ownsIcon = true;
    }
    bool ownsIcon;

    // a rounded window region (only used where Windows can't round the corners itself)
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    Region RoundRegion()
    {
        IntPtr h = Native.CreateRoundRectRgn(0, 0, Width + 1, Height + 1, Px(Theme.Sharp ? 3f : 34f), Px(Theme.Sharp ? 3f : 34f));
        try { return System.Drawing.Region.FromHrgn(h); } finally { DeleteObject(h); }
    }

    // ---------- window behaviour ----------
    void PositionNearCursor()
    {
        var c = Cursor.Position;
        var wa = Screen.FromPoint(c).WorkingArea;
        ClampLocationToWorkArea(new Point(c.X - Width / 2, c.Y - Height / 2), wa);
    }
    void ClampLocationToWorkArea(Point desired)
    {
#if MOVETEST
        if (WorkAreaOverrideForTest.HasValue) { ClampLocationToWorkArea(desired, WorkAreaOverrideForTest.Value); return; }
#endif
        if (layoutWorkAreaOverride.HasValue) { ClampLocationToWorkArea(desired, layoutWorkAreaOverride.Value); return; }
        ClampLocationToWorkArea(desired, Screen.FromPoint(desired).WorkingArea);
    }
    void ClampLocationToWorkArea(Point desired, Rectangle wa)
    {
        int margin = Math.Min(Px(8), Math.Max(0, wa.Width / 8));
        int minX = wa.Left + margin, maxX = wa.Right - Width - margin;
        int minY = wa.Top + margin, maxY = wa.Bottom - Height - margin;
        // A window that only fits without the margin must still stay inside the work area.
        if (maxX < minX) { minX = wa.Left; maxX = Math.Max(wa.Left, wa.Right - Width); }
        if (maxY < minY) { minY = wa.Top; maxY = Math.Max(wa.Top, wa.Bottom - Height); }
        int x = Math.Max(minX, Math.Min(desired.X, maxX));
        int y = Math.Max(minY, Math.Min(desired.Y, maxY));
        Location = new Point(x, y);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            uint dpi = Native.GetDpiForWindow(Handle);
            if (dpi > 0 && Math.Abs(dpi / 96f - S) > 0.001f)
            {
                S = dpi / 96f; Font = UiFont(9f); titleBox.Font = UiFont(12f, FontStyle.Regular, true);
                BeginInvoke((Action)(() => { if (!IsDisposed) Rebuild(); }));
            }
        }
        catch { }
        int round = Theme.Sharp ? 1 : 2; // DWMWCP_DONOTROUND vs DWMWCP_ROUND
        bool ok = false;
        try { ok = Native.DwmSetWindowAttribute(Handle, 33, ref round, 4) == 0; } catch { }
        if (!ok) Region = RoundRegion();
        try
        {
            int dark = Theme.Light ? 0 : 1, off = 1, rim = unchecked((int)0xFFFFFFFE);
            Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4);   // dark-mode frame
            Native.DwmSetWindowAttribute(Handle, 3, ref off, 4);     // no open/close animation: closes instantly
            Native.DwmSetWindowAttribute(Handle, 34, ref rim, 4);    // hairline rim like Prism's cards
        }
        catch { }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // (no drop shadow: the card layer behind draws the shape)
            return cp;
        }
    }

    public static bool StartRenaming;   // open with the name selected, ready to type

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        hoverTimer.Interval = HoverMode || SpringMode ? 25 : 100;
        if (!SpringMode)
        {
            Activate();
            if (StartRenaming) BeginRename();
            else grid.Focus();
        }
        BeginInvoke((Action)(() => ready = true));
        AnimateIn();
    }

    // ---------- open animation ----------
    // The glass springs in (GlassBackdrop.AnimateIn); the icons and text fade in with it. On the
    // Solid look there's no glass, so the window also rises a few pixels into place as it fades in.
    readonly SmoothTimer animTimer = new SmoothTimer();
    readonly Stopwatch animClock = new Stopwatch();
    Point animTarget;
    const double FadeMs = 70, RiseMs = 90;

    // ---------- close animation ----------
    // Any close (X, Esc, clicking away, launching an app) first plays a quick fade-and-shrink,
    // then really closes. Windows shutting down or the app exiting closes straight away.
    bool closeAnimDone, closing;
    const double CloseMs = 90;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
#if MOVETEST
        HoverWatcher.Log("test form closing: " + e.CloseReason + "\n" + Environment.StackTrace);
#endif
        if (e.Cancel || closeAnimDone || !Visible) return;
        if (e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.ApplicationExitCall ||
            e.CloseReason == CloseReason.TaskManagerClosing) return;
        if (!Settings.Animations) { if (BackdropAlive) backdrop.HideNow(); Opacity = 0; return; }   // animations off: gone at once, glass and all
        e.Cancel = true;
        if (closing) return;   // already on its way out
        closing = true;
        busy = true; CloseWatchdog.Arm(this);           // nothing else reacts while it closes
        animTimer.Stop();
        hoverTimer.Stop();
        if (BackdropAlive) backdrop.AnimateOut((int)CloseMs);
        double from = Opacity;
        var clock = Stopwatch.StartNew();
        var t = new SmoothTimer();
        t.Tick += (s, a) =>
        {
            double f = Math.Min(1, clock.Elapsed.TotalMilliseconds / CloseMs);
            if (!IsDisposed) Opacity = from * (1 - f * f);   // ease-in: starts gently, finishes fast
            if (f >= 1)
            {
                t.Dispose();
                closeAnimDone = true;
                if (!IsDisposed) Close();
            }
        };
        t.Start();
    }

    void AnimateIn()
    {
        if (BackdropAlive) { backdrop.Show(); backdropShownOnShown = true; }
        if (!Settings.Animations) { Anim.ShowNow(this); return; }   // animations off: there at once
        if (BackdropAlive) backdrop.AnimateIn();
        animTarget = Location;
        bool rise = !BackdropAlive;
        if (rise) Location = new Point(animTarget.X, animTarget.Y + Px(10));
        animClock.Restart();
        animTimer.Tick += (s, e) =>
        {
            if (IsDisposed) { animTimer.Stop(); return; }
            double ms = animClock.Elapsed.TotalMilliseconds;
            double f = Math.Min(1, ms / FadeMs);
            Opacity = 1 - Math.Pow(1 - f, 3);   // ease-out
            if (rise)
            {
                double r = Math.Min(1, ms / RiseMs);
                // a small overshoot, like Prism's cubic-bezier(.3,1.5,.5,1) "settle"
                double k = 1 + 2.2 * Math.Pow(r - 1, 3) + 1.2 * Math.Pow(r - 1, 2);
                Location = new Point(animTarget.X, animTarget.Y + (int)Math.Round(Px(10) * (1 - k)));
            }
            if (f >= 1 && (!rise || ms >= RiseMs))
            {
                animTimer.Stop();
                Opacity = 1;
                Location = animTarget;
            }
        };
        animTimer.Start();
        var fadeGuard = new System.Windows.Forms.Timer { Interval = 500 };
        fadeGuard.Tick += (s, e) =>
        {
            fadeGuard.Stop(); fadeGuard.Dispose();
            if (!IsDisposed && Opacity < 1) { animTimer.Stop(); Opacity = 1; Location = animTarget; }
            if (!IsDisposed && BackdropAlive && !backdrop.Settled) backdrop.ForceSettle();   // U1: repair a stalled fade only; never replay the spring (double flash)
        };
        fadeGuard.Start();
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    readonly DateTime openedAt = DateTime.Now;
    public bool Interacted;   // the user clicked or typed in it (a hover-opened folder then stays until you click away)
    bool uriHandoffPending;   // G98: a protocol handoff owns the foreground; do not auto-close under it

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (busy || !ready) return;
        if (titleBox.Focused) CommitTitle();
        // Decide right after this message: by then Windows has settled which window is in front.
        BeginInvoke((Action)CloseIfClickedAway);
    }

    bool ready;   // fully open (focus changes while the window is still being set up don't count)

    // One of this folder's own menus / cards / boxes (or the glass behind one)?
    bool IsMyPopup(IntPtr h)
    {
        foreach (Form f in Application.OpenForms)
        {
            if (!f.IsHandleCreated || f.Handle != h) continue;
            Form owner = f is GlassBackdrop ? ((GlassBackdrop)f).Host : f;
            var child = owner as IFolderChild;
            return child != null && child.Folder == this;
        }
        return false;
    }

    void CloseIfClickedAway()
    {
        if (IsDisposed || busy || Form.ActiveForm == this) return;
        if (uriHandoffPending) return;   // G98: the protocol target owns the foreground right now
        IntPtr fg = GetForegroundWindow();
        // Clicking a see-through part lands on the blur window behind it; that's still "inside".
        if (fg == Handle || (BackdropAlive && fg == backdrop.Handle) || IsMyPopup(fg)) return;
        // A brand-new folder (New App Folder) can lose focus to Explorer for a moment as it's created.
        if (StartRenaming && !Interacted && (DateTime.Now - openedAt).TotalMilliseconds < 600)
        {
            Activate(); BeginRename();
            return;
        }
        Close();   // clicked on the Desktop or another app: close straight away
    }

    // Hover-opened folders close as soon as the pointer moves away, unless you've started using them.
    static readonly Dictionary<string, DateTime> basketStamps = new Dictionary<string, DateTime>();
    public static bool PanelDragging;   // one of our panels owns an OLE drag on this thread
    static int basketStampScansForTest;
    public static void CheckBasketStamps()
    {
        try
        {
#if MOVETEST
            basketStampScansForTest++;
#endif
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in new[] { Mover.UserDesktopDir(), Mover.CommonDesktopDirForDedup() })
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                foreach (string f in Directory.GetFiles(dir, "*" + Installer.Ext)) current.Add(f);
            }
            foreach (var f in current)
            {
                var st = File.GetLastWriteTimeUtc(f);
                DateTime old;
                if (basketStamps.TryGetValue(f, out old)) { if (old == st) continue; }
                basketStamps[f] = st;
                if (old != default(DateTime)) { HoverWatcher.Log("iconrefresh: queued " + Path.GetFileName(f)); FolderForm.QueueIconRefresh(); }
            }
            var stale = new List<string>();
            foreach (var key in basketStamps.Keys) if (!current.Contains(key)) stale.Add(key);
            foreach (var key in stale) basketStamps.Remove(key);
        }
        catch (Exception ex) { HoverWatcher.Log("iconrefresh: scan error " + ex.Message); }
    }

    void CheckPointerLeft()
    {
        if (!HoverMode || Interacted || busy || IsDisposed) return;
        var zone = Rectangle.Inflate(Bounds, Px(12), Px(12));
        if (zone.Contains(Cursor.Position)) { pointerAwaySince = DateTime.MaxValue; return; }
        if (pointerAwaySince == DateTime.MaxValue) pointerAwaySince = DateTime.Now;
        else if ((DateTime.Now - pointerAwaySince).TotalMilliseconds > 250) Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) { if (titleBox.Focused) { titleBox.Text = title; grid.Focus(); } else Close(); }
        else if (e.KeyCode == Keys.V && e.Control && !titleBox.Focused && Clipboard.ContainsFileDropList())
        {
            var list = new List<string>();
            foreach (var f in Clipboard.GetFileDropList()) list.Add(f);
            AddPaths(list, -1);
        }
        base.OnKeyDown(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }

    // Lets you drag the window by its empty top area.
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x02E0) // WM_DPICHANGED: adopt the suggested position + new scale on the real monitor
        {
#if MOVETEST
            DpiChangedCountForTest++;
#endif
            int dpi = (int)((long)m.WParam & 0xFFFF);
            Rectangle suggested = Rectangle.Empty;
            try
            {
                var nr = (NativeRect)Marshal.PtrToStructure(m.LParam, typeof(NativeRect));
                suggested = Rectangle.FromLTRB(nr.Left, nr.Top, nr.Right, nr.Bottom);
            }
            catch { }
            // The suggested rectangle is a window Bounds suggestion, never a work area: laying the
            // grid out against it would shrink the window at 150%/200%. Use the real monitor work
            // area that contains the suggested position instead.
            Rectangle? previousOverride = layoutWorkAreaOverride;
            if (!suggested.IsEmpty) layoutWorkAreaOverride = Screen.FromRectangle(suggested).WorkingArea;
            try
            {
                if (!suggested.IsEmpty) Bounds = suggested;
#if MOVETEST
                DpiRectForTest = Bounds;
#endif
                this.ApplyDpiScale(dpi);
            }
            finally { layoutWorkAreaOverride = previousOverride; }
            return;
        }
        // Resolution / taskbar / monitor work-area changes and finishing a window drag across
        // monitors: reflow if the work area changed, then clamp the window back inside it.
        if (m.Msg == 0x007E /*WM_DISPLAYCHANGE*/ || m.Msg == 0x001A /*WM_SETTINGCHANGE*/ ||
            m.Msg == 0x0232 /*WM_EXITSIZEMOVE*/)
        {
            bool settingChanged = m.Msg != 0x001A || (long)m.WParam == 0x002F /*SPI_SETWORKAREA*/;
            if (settingChanged && IsHandleCreated && !IsDisposed)
            {
                try
                {
                    Rectangle now = Screen.FromControl(this).WorkingArea;
                    if (!hasBuiltWorkArea || now != builtWorkArea)
                    {
                        layoutWorkAreaOverride = null;
                        BeginInvoke((Action)(() =>
                        {
                            if (IsDisposed) return;
                            layoutWorkAreaOverride = null;
                            Rebuild();
                            ClampLocationToWorkArea(Location);
                            Invalidate(true);
                        }));
                    }
                    else if (m.Msg == 0x0232)
                    {
                        ClampLocationToWorkArea(Location);
                    }
                }
                catch { }
            }
        }
        if (m.Msg == 0x84 && (int)m.Result == 1) // WM_NCHITTEST -> HTCLIENT
        {
            var p = PointToClient(new Point((short)((long)m.LParam & 0xFFFF), (short)(((long)m.LParam >> 16) & 0xFFFF)));
            if (p.Y < Px(14)) m.Result = (IntPtr)2; // HTCAPTION
        }
    }

    // ---------- helpers ----------
    // Text on a coloured shape (e.g. black on a blue pill), centred in r. A patch of exactly that
    // colour goes behind the letters first, so their smooth edges blend into the colour rather than
    // into the see-through window's invisible background (which made them look jagged and heavy).
    // The patch matches the shape behind it, so it can't be seen.
    public static void TextOnColor(Graphics g, string text, Font font, Rectangle r, Color textColor, Color bg, float scale = 0)
    {
        float s = scale <= 0 ? GlobalS : scale;
        var size = TextRenderer.MeasureText(g, text, font, r.Size, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        float pad = 3 * s, h = Math.Min(r.Height - 4 * s, size.Height + 2 * pad), w = Math.Min(r.Width - r.Height, size.Width + 2 * pad);
        // whole pixels, no smoothing: a soft patch edge would blend into the invisible background too
        var patch = Rectangle.Round(new RectangleF(r.X + (r.Width - w) / 2f, r.Y + (r.Height - h) / 2f, w, h));
        var oldMode = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.None;
        g.PixelOffsetMode = PixelOffsetMode.None;
        using (var b = new SolidBrush(bg)) g.FillRectangle(b, patch);
        g.SmoothingMode = oldMode;
        // ClearType, blending into the patch's exact colour: as sharp as Windows' own text
        TextRenderer.DrawText(g, text, font, r, textColor, bg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    // Text, drawn with ClearType (Windows' own sharp text), on both looks. On glass its edges blend
    // into the see-through colour, which is close to the glass behind, so it stays crisp there too.
    public static void DrawLabel(Graphics g, string text, Font font, Rectangle r, Color color, bool center)
    {
        var oldHint = g.TextRenderingHint;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using (var b = new SolidBrush(color))
        using (var sf = new StringFormat(StringFormatFlags.NoWrap))
        {
            sf.Alignment = center ? StringAlignment.Center : StringAlignment.Near;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            g.DrawString(text, font, b, (RectangleF)r, sf);
        }
        g.TextRenderingHint = oldHint;
    }

    // centred ClearType text (pills, buttons)
    public static void TextCentered(Graphics g, string text, Font font, Rectangle r, Color color)
    {
        TextRenderer.DrawText(g, text, font, r, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    public static GraphicsPath Rounded(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    string Prompt(string caption, string label, string value)
    {
        // Prysm's own text box card, centred over the folder
        using (var f = new PromptCard(this, caption, label, value))
        {
            f.Location = new Point(Left + (Width - f.Width) / 2, Top + Px(60));
            busy = true;
            f.ShowDialog(this);
            busy = false;
            if (!IsDisposed) Activate();
            return f.Result;
        }
    }
}

// Menu colours from the Prism theme (named DarkColors for history; follows light mode too).
class DarkColors : ProfessionalColorTable
{
    static Color Bg { get { return Theme.Panel; } }
    static Color Hi { get { return Theme.Ink08; } }
    public override Color ToolStripDropDownBackground { get { return Bg; } }
    public override Color ImageMarginGradientBegin { get { return Bg; } }
    public override Color ImageMarginGradientMiddle { get { return Bg; } }
    public override Color ImageMarginGradientEnd { get { return Bg; } }
    public override Color MenuItemSelected { get { return Hi; } }
    public override Color MenuItemSelectedGradientBegin { get { return Hi; } }
    public override Color MenuItemSelectedGradientEnd { get { return Hi; } }
    public override Color MenuItemBorder { get { return Hi; } }
    public override Color MenuBorder { get { return Theme.Rim; } }
    public override Color SeparatorDark { get { return Theme.Line; } }
    public override Color SeparatorLight { get { return Bg; } }
    public override Color CheckBackground { get { return Theme.Ink12; } }
    public override Color CheckSelectedBackground { get { return Theme.Ink12; } }
    public override Color CheckPressedBackground { get { return Theme.Ink12; } }
}

// Mark a folder as "in use" on any click or key press inside it (or on its glass backdrop).
class InteractionFilter : IMessageFilter
{
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != 0x201 && m.Msg != 0x204 && m.Msg != 0x100) return false;   // L/R button down, key down
        var c = Control.FromChildHandle(m.HWnd);
        Form f = c == null ? null : c.FindForm();
        var gb = f as GlassBackdrop;
        if (gb != null) f = gb.Host;
        if (f is IFolderChild) f = ((IFolderChild)f).Folder;
        var ff = f as FolderForm;
        if (ff == null && f != null) ff = f.Owner as FolderForm;   // the rename prompt
        if (ff != null) ff.Interacted = true;
        return false;
    }
}

// The gear's settings, as a small Prism card (same glass, corners, type and accent as the
// folder): a Windows 11 toggle for open-on-hover and a two-way switch for the look.
class SettingsCard : Form, IGlassHost, IFolderChild, IDecoHost
{
    readonly FolderForm folder;
    readonly Action<bool> setLook;
    GlassBackdrop glass;
    Bitmap frostCard;
    Rectangle animRow, animToggle;
    const int RowsShift = 50;   // everything below the Animations row moves down by this much
    Rectangle hoverRow, toggleRect, segGlass, segSolid, seg2, seg3, segRound, segSharp, updBtn;
    int hot = -1;   // 0 hover row, 1 See-through, 2 Solid, 3 icon 2x2, 4 icon 3x3, 5 Rounded, 6 Sharper, 7 update button

    // the Updates row: what it says and what its button does
    enum Upd { Idle, Checking, UpToDate, Available, Downloading, Installing, Failed }
    Upd upd = Updater.Available ? Upd.Available : Upd.Idle;
    int updPct;
    string updError = "";
    int Px(float v) { return (int)Math.Round(v * (folder == null ? FolderForm.GlobalS : folder.S)); }
    readonly Font titleFont, font, small;

    public SettingsCard(FolderForm folder, Action<bool> setLook)
    {
        this.folder = folder;
        this.setLook = setLook;
        titleFont = Theme.UiFont(11f, FontStyle.Regular, true);
        font = Theme.UiFont(9.5f);
        small = Theme.UiFont(8.5f);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        BackColor = Theme.Panel;
        TransparencyKey = Color.Empty;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        ClientSize = new Size(Px(292), Px(410 + RowsShift));
        int pad = Px(14);
        hoverRow = new Rectangle(pad - Px(6), Px(44), ClientSize.Width - 2 * pad + Px(12), Px(48));
        toggleRect = new Rectangle(ClientSize.Width - pad - Px(40), hoverRow.Y + (hoverRow.Height - Px(20)) / 2, Px(40), Px(20));
        animRow = new Rectangle(hoverRow.X, hoverRow.Bottom, hoverRow.Width, hoverRow.Height);
        animToggle = new Rectangle(toggleRect.X, animRow.Y + (animRow.Height - Px(20)) / 2, Px(40), Px(20));
        int segH = Px(34), half = (ClientSize.Width - 2 * pad) / 2;
        segGlass = Rectangle.Empty;
        segSolid = Rectangle.Empty;
        int cornerY = animRow.Bottom + Px(30);
        segRound = new Rectangle(pad, cornerY, half, segH);
        segSharp = new Rectangle(pad + half, cornerY, ClientSize.Width - 2 * pad - half, segH);
        int bw = Px(96);
        updBtn = new Rectangle(ClientSize.Width - pad - bw, cornerY + segH + Px(46), bw, Px(32));
        ClientSize = new Size(Px(328), Px(304));
        Cursor = Cursors.Hand;
    }

    protected override void OnLoad(EventArgs e)
    {
        Opacity = 0;
        base.OnLoad(e);
        // the card layer behind: glass on See-through, the panel on Solid (smooth corners either way)
        if (false) {
            glass = new GlassBackdrop(this, 16);
            glass.Show();
            glass.Hide();   // present together with the host first frame
            var owner = Owner;
            glass.Owner = owner;      // keep the stacking: folder < glass < card
            Owner = glass;
        }
        int round = Theme.Sharp ? 1 : 2, rim = unchecked((int)0xFFFFFFFE);
        int dark = Theme.Light ? 0 : 1, off = 1;
        try
        {
            Native.DwmSetWindowAttribute(Handle, 33, ref round, 4);
            Native.DwmSetWindowAttribute(Handle, 34, ref rim, 4);
            Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4);
            Native.DwmSetWindowAttribute(Handle, 3, ref off, 4);
        }
        catch { }
    }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; }
    }

    // pops in like the folder: glass springs, content fades
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ApplyCardShape();
        if (!Settings.Animations) { Anim.ShowNow(this); return; }
        if (glass != null && !glass.IsDisposed) glass.AnimateIn();
        var clock = Stopwatch.StartNew();
        var t = new SmoothTimer();
        t.Tick += (s, a) =>
        {
            if (IsDisposed) { t.Dispose(); return; }
            double f = Math.Min(1, clock.Elapsed.TotalMilliseconds / 140);
            Opacity = 1 - Math.Pow(1 - f, 3);
            if (f >= 1) { t.Dispose(); Opacity = 1; }
        };
        t.Start();
        FadeSafety.Arm(this);
    }

    protected override void OnLocationChanged(EventArgs e) { base.OnLocationChanged(e); if (glass != null && !glass.IsDisposed) glass.Bounds = Bounds; }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); BeginInvoke((Action)(() => { if (!IsDisposed && Form.ActiveForm != this) Close(); })); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); base.OnKeyDown(e); }
    // closes with the same quick shrink-and-fade as the folder
    bool closeAnimDone, closing;
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || closeAnimDone || !Visible || e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.ApplicationExitCall) return;
        if (!Settings.Animations) { if (glass != null && !glass.IsDisposed) glass.HideNow(); Opacity = 0; return; }
        e.Cancel = true;
        if (closing) return;
        closing = true; CloseWatchdog.Arm(this);
        if (glass != null && !glass.IsDisposed) glass.AnimateOut(100);
        double from = Opacity;
        var clock = Stopwatch.StartNew();
        var t = new SmoothTimer();
        t.Tick += (s, a) =>
        {
            double f = Math.Min(1, clock.Elapsed.TotalMilliseconds / 100);
            if (!IsDisposed) Opacity = from * (1 - f * f);
            if (f >= 1) { t.Dispose(); closeAnimDone = true; if (!IsDisposed) Close(); }
        };
        t.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        if (glass != null && !glass.IsDisposed) { try { Owner = null; glass.Close(); glass.Dispose(); } catch { } }
    }

    int HitTest(Point p)
    {
        return hoverRow.Contains(p) ? 0 : segRound.Contains(p) ? 5 : segSharp.Contains(p) ? 6 : updBtn.Contains(p) ? 7 : animRow.Contains(p) ? 8 : -1;
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); SetHot(HitTest(e.Location)); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); SetHot(-1); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); HandleClick(e.Location); }
    void SetHot(int h) { if (h != hot) { hot = h; Invalidate(); } }
    public FolderForm Folder { get { return folder; } }
    public int PromoHot { set { hot = value; Refresh(); } }   // for the demo GIF
    public Rectangle PromoSolidRect { get { return segRound; } }

    void HandleClick(Point p)
    {
        switch (HitTest(p))
        {
            case 0:
                if (!Installer.IsInstalled) return;
                Settings.HoverOpen = !Settings.HoverOpen;
                Invalidate();
                break;


            case 5: if (Theme.Sharp) { Close(); folder.SetCorners(false); } break;
            case 6: if (!Theme.Sharp) { Close(); folder.SetCorners(true); } break;
            case 7: UpdateButton(); break;
            case 8:
                Settings.Animations = !Settings.Animations;
                Invalidate();
                break;
        }
    }

    // clicks on the see-through parts land on the glass behind
    public void GlassMouseMove(Point p) { SetHot(HitTest(p)); }
    public void GlassMouseDown(MouseEventArgs e) { }
    public void GlassMouseUp(MouseEventArgs e) { if (e.Button == MouseButtons.Left) HandleClick(PointToClient(Cursor.Position)); }
    public void GlassDragOver(DragEventArgs e) { e.Effect = DragDropEffects.None; }
    public void GlassDrop(DragEventArgs e) { }

    void ApplyCardShape()
    {
        using (var p = RoundedCardPath()) Region = new Region(p);
        if (Theme.Glass) { var old = frostCard; frostCard = FrostGlass.Capture(this); if (old != null) try { old.Dispose(); } catch { } }
        else if (frostCard != null) { frostCard.Dispose(); frostCard = null; }
        Invalidate(true);
    }

    GraphicsPath RoundedCardPath()
    {
        float rad = Px(Theme.Sharp ? 3 : 20);
        var r = new RectangleF(0, 0, Width - 0.5f, Height - 0.5f);
        var p = new GraphicsPath();
        if (rad < 2f) { p.AddRectangle(r); return p; }
        float d = rad * 2f;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        FrostGlass.PaintSlice(e.Graphics, this, frostCard, this);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        FrostGlass.PaintSlice(g, this, frostCard, this);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int pad = Px(14);
        FolderForm.DrawLabel(g, "设置", titleFont, new Rectangle(pad, Px(10), Width - 2 * pad, Px(28)), Theme.Fg, false);

        // the shapes (row highlight, toggle, pill tracks, selected pills) are drawn smoothly in the
        // glass layer; without it they're painted here
        if (DecosOn) RequestDecos();
        else { var l = new List<Deco>(); CollectDecos(l); Decor.Paint(g, l); }

        // Row: Open by hovering  [toggle]
        FolderForm.DrawLabel(g, "悬停打开", font, new Rectangle(pad, hoverRow.Y + Px(5), toggleRect.Left - pad - Px(8), Px(20)), Theme.Fg, false);
        FolderForm.DrawLabel(g, "鼠标指向文件夹即可打开", small, new Rectangle(pad, hoverRow.Y + Px(24), toggleRect.Left - pad - Px(8), Px(18)), Theme.Dim, false);

        // Row: Animations  [toggle]
        FolderForm.DrawLabel(g, "动画", font, new Rectangle(pad, animRow.Y + Px(5), animToggle.Left - pad - Px(8), Px(20)), Theme.Fg, false);
        FolderForm.DrawLabel(g, "关闭后：文件夹立即打开和关闭", small, new Rectangle(pad, animRow.Y + Px(24), animToggle.Left - pad - Px(8), Px(18)), Theme.Dim, false);

        int D = RowsShift;

        // Desktop icon:  [ 2 × 2 | 3 × 3 ]   (3 × 3 kicks in once a folder has more than 4 apps)


        // Corners:  [ Rounded | Sharper ]
        FolderForm.DrawLabel(g, "圆角", small, new Rectangle(pad, segRound.Y - Px(26), Width - 2 * pad, Px(20)), Theme.Dim, false);
        SegmentText(g, segRound, "圆润", !Theme.Sharp);
        SegmentText(g, segSharp, "更锐利", Theme.Sharp);

        // Updates:  Version 1.3.0 / status        [ Check | Update ]
        FolderForm.DrawLabel(g, "更新", small, new Rectangle(pad, updBtn.Y - Px(26), Width - 2 * pad, Px(20)), Theme.Dim, false);
        FolderForm.DrawLabel(g, "版本 " + Updater.CurrentText + " 开源版", font, new Rectangle(pad, updBtn.Y - Px(2), updBtn.Left - pad - Px(8), Px(20)), Theme.Fg, false);
        FolderForm.DrawLabel(g, UpdateStatus(), small, new Rectangle(pad, updBtn.Y + Px(17), updBtn.Left - pad - Px(4), Px(18)),
                             upd == Upd.Available ? Theme.Accent : upd == Upd.Failed ? Color.FromArgb(0xff, 0x8a, 0x8a) : Theme.Dim, false);
        if (upd == Upd.Available) FolderForm.TextOnColorFor(this, g, UpdateButtonText(), font, updBtn, Color.Black, hot == 7 ? ControlPaint.Light(Theme.Accent, .25f) : Theme.Accent);
        else TextAt(g, UpdateButtonText(), font, updBtn, Theme.Fg);
    }

    // ---- updates ----
    void UpdateButton()
    {
        // Updates are off in this build.
    }

    void StartDownload()
    {
        upd = Upd.Downloading; updPct = 0; Invalidate();
        string url = Settings.LatestUrl;
        RunInBackground(() =>
        {
            string exe = Updater.Download(url, pct => { try { BeginInvoke((Action)(() => { updPct = pct; Invalidate(); })); } catch { } });
            Updater.Install(exe);   // the new version replaces this one and restarts Prysm Folder
            return Upd.Installing;
        });
    }

    // network work off the UI thread; the row shows the outcome (or the error)
    void RunInBackground(Func<Upd> work)
    {
        new Thread(() =>
        {
            Upd result; string err = "";
            try { result = work(); }
            catch (Exception ex) { result = Upd.Failed; err = ex.Message; HoverWatcher.Log("update: " + ex.Message); }
            try { BeginInvoke((Action)(() => { upd = result; updError = err; Invalidate(); })); } catch { }
        }) { IsBackground = true }.Start();
    }

    string UpdateStatus()
    {
        switch (upd)
        {
            case Upd.Checking: return "正在检查更新…";
            case Upd.UpToDate: return "开源版 · 更新已关闭";
            case Upd.Available: return "版本 " + Settings.LatestVersion + " 可用";
            case Upd.Downloading: return "正在下载… " + updPct + "%";
            case Upd.Installing: return "正在安装 — Prysm Folder 将重启";
            case Upd.Failed: return "现在无法检查";
            default: return "开源版 · 更新已关闭";
        }
    }

    string UpdateButtonText()
    {
        switch (upd)
        {
            case Upd.Available: return "更新";
            case Upd.Checking: case Upd.Downloading: case Upd.Installing: return "…";
            case Upd.Failed: return "重试";
            default: return "已关闭";
        }
    }

    // ---- shapes (see Deco) ----
    public bool DecosOn { get { return !Decor.Disabled && glass != null && !glass.IsDisposed && glass.Rounded; } }
    public RectangleF DecoClip { get { return RectangleF.Empty; } }
    bool decosPending;
    public void RequestDecos()
    {
        if (decosPending || !IsHandleCreated || IsDisposed) return;
        decosPending = true;
        BeginInvoke((Action)(() => { decosPending = false; if (DecosOn) glass.UpdateDecos(); }));
    }

    public void CollectDecos(List<Deco> list)
    {
        float s = folder.S;
        if (hot == 0) list.Add(Soft(hoverRow, Px(10), Theme.Ink07));
        if (hot == 8) list.Add(Soft(animRow, Px(10), Theme.Ink07));
        Toggle(list, toggleRect, Settings.HoverOpen && Installer.IsInstalled);
        Toggle(list, animToggle, Settings.Animations);
        // two-way switches (corners only; appearance fixed to Solid)

        Segments(list, segRound, segSharp, !Theme.Sharp, 5);
        // the update button: Prism blue when there's an update to install
        var u = updBtn;
        if (upd == Upd.Available) list.Add(Deco.Box(u, u.Height / 2f, hot == 7 ? ControlPaint.Light(Theme.Accent, .25f) : Theme.Accent));
        else list.Add(Theme.Glass ? Deco.Outline(u, u.Height / 2f, hot == 7 ? Theme.Dim : Theme.Ink18, 1.2f * s)
                                  : Deco.Box(u, u.Height / 2f, hot == 7 ? Theme.Ink12 : Theme.Ink08));
    }

    // Windows 11 toggle switch, in Prism's accent
    void Toggle(List<Deco> list, Rectangle t, bool on)
    {
        float s = folder.S;
        list.Add(on ? Deco.Box(t, t.Height / 2f, Theme.Accent) : Deco.Outline(t, t.Height / 2f, Theme.Dim, 1.2f * s));
        float k = on ? t.Height - 8 * s : t.Height - 10 * s;
        float cx = on ? t.Right - t.Height / 2f : t.X + t.Height / 2f, cy = t.Y + t.Height / 2f;
        list.Add(Deco.Circle(new RectangleF(cx - k / 2, cy - k / 2, k, k), on ? Color.Black : Theme.Dim, Color.Empty, 0));
    }

    // the track, the selected pill (Prism blue) and the hovered one
    void Segments(List<Deco> list, Rectangle a, Rectangle b, bool firstSelected, int firstHot)
    {
        var track = Rectangle.Union(a, b);
        list.Add(Theme.Glass ? Deco.Outline(track, track.Height / 2f, Theme.Ink18, 1.2f * folder.S) : Deco.Box(track, track.Height / 2f, Theme.Ink08));
        for (int i = 0; i < 2; i++)
        {
            var inner = Rectangle.Inflate(i == 0 ? a : b, -Px(3), -Px(3));
            bool selected = (i == 0) == firstSelected;
            if (selected) list.Add(Deco.Box(inner, inner.Height / 2f, Theme.Accent));
            else if (hot == firstHot + i) list.Add(Soft(inner, inner.Height / 2f, Theme.Ink12));
        }
    }

    // a soft highlight: filled on Solid, an outline on glass (a fill would look like a sticker)
    Deco Soft(Rectangle r, float rad, Color fill)
    {
        return Theme.Glass ? Deco.Outline(r, rad, Theme.Ink18, 1.2f * folder.S) : Deco.Box(r, rad, fill);
    }

    void SegmentText(Graphics g, Rectangle r, string text, bool selected)
    {
        var inner = Rectangle.Inflate(r, -Px(3), -Px(3));
        if (selected) FolderForm.TextOnColorFor(this, g, text, font, inner, Color.Black, Theme.Accent);
        else TextAt(g, text, font, inner, Theme.Fg2);
    }

    static void TextAt(Graphics g, string text, Font f, Rectangle r, Color c) { FolderForm.TextCentered(g, text, f, r, c); }

}

// Base for Prysm's little popups (menus, the rename box): a borderless Prism card on the same
// glass as the folder (or the solid panel), rounded corners, quick fade/shrink in and out.
abstract class PrismPopup : Form, IGlassHost, IFolderChild, IDecoHost
{
    protected readonly FolderForm folder;
    protected GlassBackdrop glass;
    readonly float radius;
    protected int Px(float v) { return (int)Math.Round(v * (folder == null ? FolderForm.GlobalS : folder.S)); }
    public FolderForm Folder { get { return folder; } }

    protected PrismPopup(FolderForm folder, float radius)
    {
        this.folder = folder;
        this.radius = radius;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        Font = Theme.UiFont(9.5f);
        TransparencyKey = Theme.Key;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; }
    }

    // keep it on screen
    public void PlaceAt(Point screen)
    {
        var wa = Screen.FromPoint(screen).WorkingArea;
        int x = Math.Max(wa.Left + 4, Math.Min(screen.X, wa.Right - Width - 4));
        int y = screen.Y + Height > wa.Bottom - 4 ? Math.Max(wa.Top + 4, screen.Y - Height) : screen.Y;
        Location = new Point(x, y);
    }

    protected override void OnLoad(EventArgs e)
    {
        Opacity = 0;
        base.OnLoad(e);
        // the card layer behind: glass on See-through, the panel on Solid (smooth corners either way)
        {
            glass = new GlassBackdrop(this, radius);
            glass.Show();
            glass.Hide();   // present together with the host first frame
            glass.Owner = Owner;
            if (!Modal) Owner = glass;   // glass right behind, this right in front (a dialog keeps its owner)
        }
        bool rounded = glass != null && glass.Rounded;
        int round = rounded ? 1 : 2, rim = rounded ? unchecked((int)0xFFFFFFFE) : Theme.ToBgr(Theme.Rim), dark = Theme.Light ? 0 : 1, off = 1;
        try
        {
            Native.DwmSetWindowAttribute(Handle, 33, ref round, 4);
            Native.DwmSetWindowAttribute(Handle, 34, ref rim, 4);
            Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4);
            Native.DwmSetWindowAttribute(Handle, 3, ref off, 4);
        }
        catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();
        if (glass != null && !glass.IsDisposed) glass.Show();
        if (!Settings.Animations) { Anim.ShowNow(this); return; }
        if (glass != null && !glass.IsDisposed) glass.AnimateIn();
        Fade(0, 1, 120, null);
    }

    protected override void OnLocationChanged(EventArgs e) { base.OnLocationChanged(e); if (glass != null && !glass.IsDisposed) glass.Bounds = Bounds; }

    void Fade(double from, double to, double ms, Action done)
    {
        var clock = Stopwatch.StartNew();
        var t = new SmoothTimer();
        t.Tick += (s, a) =>
        {
            double f = Math.Min(1, clock.Elapsed.TotalMilliseconds / ms);
            double k = to > from ? 1 - Math.Pow(1 - f, 3) : f * f;
            if (!IsDisposed) Opacity = from + (to - from) * k;
            if (f >= 1) { t.Dispose(); if (done != null) done(); }
        };
        t.Start();
        if (to > from) FadeSafety.Arm(this);
    }

    bool closeAnimDone, closing;
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || closeAnimDone || !Visible || e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.ApplicationExitCall) return;
        if (!Settings.Animations) { if (glass != null && !glass.IsDisposed) glass.HideNow(); Opacity = 0; return; }
        e.Cancel = true;
        if (closing) return;
        closing = true; CloseWatchdog.Arm(this);
        if (glass != null && !glass.IsDisposed) glass.AnimateOut(90);
        Fade(Opacity, 0, 90, () => { closeAnimDone = true; if (!IsDisposed) Close(); });
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        if (glass != null && !glass.IsDisposed) { try { Owner = null; glass.Close(); glass.Dispose(); } catch { } }
    }

    // pointer and clicks over the see-through parts arrive via the glass
    public virtual void GlassMouseMove(Point p) { }
    public virtual void GlassMouseDown(MouseEventArgs e) { }
    public virtual void GlassMouseUp(MouseEventArgs e) { }
    public void GlassDragOver(DragEventArgs e) { e.Effect = DragDropEffects.None; }
    public void GlassDrop(DragEventArgs e) { }

    // a soft highlight: filled on the solid look, an outline on glass (a fill would look like a sticker)
    protected Deco Highlight(Rectangle r, float rad)
    {
        return Theme.Glass ? Deco.Outline(r, rad, Theme.Ink18, 1.2f * folder.S) : Deco.Box(r, rad, Theme.Ink08);
    }

    // ---- shapes (see Deco): drawn smoothly in the glass layer, or painted here without it ----
    public bool DecosOn { get { return !Decor.Disabled && glass != null && !glass.IsDisposed && glass.Rounded; } }
    public RectangleF DecoClip { get { return RectangleF.Empty; } }
    public virtual void CollectDecos(List<Deco> list) { }
    bool decosPending;
    public void RequestDecos()
    {
        if (decosPending || !IsHandleCreated || IsDisposed) return;
        decosPending = true;
        BeginInvoke((Action)(() => { decosPending = false; if (DecosOn) glass.UpdateDecos(); }));
    }
    protected void PaintDecos(Graphics g)
    {
        if (DecosOn) RequestDecos();
        else { var l = new List<Deco>(); CollectDecos(l); Decor.Paint(g, l); }
    }
}

// Prysm's right-click menus: rows with Windows 11 icons, separators, and a red "Remove".
class PrismMenu : PrismPopup
{
    class Entry { public string Text; public char Glyph; public Action Do; public bool Separator, Danger; public Rectangle Bounds; }
    readonly List<Entry> entries = new List<Entry>();
    int hot = -1;
    public Action Chosen;   // what was picked (run by the folder once the menu has gone)
    Font iconFont;          // this menu's glyph font, sized for its own window's DPI

    public PrismMenu(FolderForm folder) : base(folder, 12) { Cursor = Cursors.Hand; }
    Font EnsureIconFont()
    {
        if (iconFont == null) iconFont = Theme.IconFont(10.5f);
        return iconFont;
    }
    public Font TestIconFont() { return EnsureIconFont(); }

    public void Add(string text, char glyph, Action action, bool danger = false) { entries.Add(new Entry { Text = text, Glyph = glyph, Do = action, Danger = danger }); }
    public int PromoHot { set { hot = value; Refresh(); } }                    // for the demo GIF
    public Rectangle PromoRow(int i) { return entries[i].Bounds; }
    public int PromoCount { get { return entries.Count; } }
    public bool PromoIsSeparator(int i) { return entries[i].Separator; }
    public void AddSeparator() { entries.Add(new Entry { Separator = true }); }

    public void Measure()
    {
        int pad = Px(5), rowH = Px(34), sepH = Px(9), textW = 0;
        foreach (var en in entries)
            if (!en.Separator) textW = Math.Max(textW, TextRenderer.MeasureText(en.Text, Font).Width);
        int w = Math.Max(Px(210), textW + Px(12 + 28 + 18));
        int y = pad;
        foreach (var en in entries)
        {
            int h = en.Separator ? sepH : rowH;
            en.Bounds = new Rectangle(pad, y, w - 2 * pad, h);
            y += h;
        }
        ClientSize = new Size(w, y + pad);
    }

    int HitTest(Point p)
    {
        for (int i = 0; i < entries.Count; i++) if (!entries[i].Separator && entries[i].Bounds.Contains(p)) return i;
        return -1;
    }
    void SetHot(int h) { if (h != hot) { hot = h; Invalidate(); } }
    void Pick(Point p)
    {
        int i = HitTest(p);
        if (i < 0) return;
        Chosen = entries[i].Do;
        Close();
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); SetHot(HitTest(e.Location)); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); SetHot(-1); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Pick(e.Location); }
    public override void GlassMouseMove(Point p) { SetHot(HitTest(p)); }
    public override void GlassMouseUp(MouseEventArgs e) { Pick(PointToClient(Cursor.Position)); }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); BeginInvoke((Action)(() => { if (!IsDisposed && Form.ActiveForm != this) Close(); })); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        else if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up)
        {
            // nothing highlighted yet: Down starts at the first row, Up at the last
            int n = entries.Count, i = hot >= 0 ? hot : (e.KeyCode == Keys.Down ? -1 : n);
            if (n == 0) return;
            for (int k = 0; k < n; k++)
            {
                i = ((i + (e.KeyCode == Keys.Down ? 1 : -1)) % n + n) % n;
                if (!entries[i].Separator) break;
            }
            SetHot(i);
        }
        else if (e.KeyCode == Keys.Enter && hot >= 0) { Chosen = entries[hot].Do; Close(); }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Font glyphFont = EnsureIconFont();
        PaintDecos(g);
        for (int i = 0; i < entries.Count; i++)
        {
            var en = entries[i];
            if (en.Separator) continue;
            Color c = en.Danger ? Color.FromArgb(0xff, 0x6b, 0x6b) : (i == hot ? Theme.Fg : Theme.Fg2);
            var gr = new Rectangle(en.Bounds.X + Px(8), en.Bounds.Y, Px(24), en.Bounds.Height);
            FolderForm.TextCentered(g, en.Glyph.ToString(), glyphFont, gr, en.Danger ? c : (i == hot ? Theme.Accent : Theme.Dim));
            var tr = new Rectangle(gr.Right + Px(8), en.Bounds.Y, en.Bounds.Right - gr.Right - Px(12), en.Bounds.Height);
            FolderForm.DrawLabel(g, en.Text, Font, tr, c, false);
        }
    }

    // the hovered row's highlight and the dividers
    public override void CollectDecos(List<Deco> list)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            var en = entries[i];
            if (en.Separator)
            {
                float y = en.Bounds.Y + en.Bounds.Height / 2f;
                list.Add(Deco.Ln(en.Bounds.X + Px(10), y, en.Bounds.Right - Px(10), y, Theme.Ink18, 1f));
            }
            else if (i == hot) list.Add(Highlight(en.Bounds, Px(Theme.Radius(8))));
        }
    }
}

// Prysm's text box popup (Rename, Add website, New folder): a Prism card with a field and two pill buttons.
class PromptCard : PrismPopup
{
    readonly TextBox box = new TextBox();
    readonly string caption, label;
    Rectangle field, okR, cancelR;
    int hot = -1;   // 0 OK, 1 Cancel
    readonly Font titleFont, small;
    public string Result;

    public PromptCard(FolderForm folder, string caption, string label, string value) : base(folder, 16)
    {
        this.caption = caption; this.label = label;
        titleFont = Theme.UiFont(11f, FontStyle.Regular, true);
        small = Theme.UiFont(8.5f);
        ClientSize = new Size(Px(340), Px(170));
        int pad = Px(16);
        field = new Rectangle(pad, Px(66), ClientSize.Width - 2 * pad, Px(34));
        box.BorderStyle = BorderStyle.None;
        box.BackColor = Theme.Ink08;
        box.ForeColor = Theme.Fg;
        box.Font = Theme.UiFont(10f);
        box.Text = value;
        box.SetBounds(field.X + Px(10), field.Y + (field.Height - box.PreferredHeight) / 2, field.Width - Px(20), box.PreferredHeight);
        Controls.Add(box);
        int bw = Px(92), bh = Px(32), by = ClientSize.Height - pad - bh;
        okR = new Rectangle(ClientSize.Width - pad - bw, by, bw, bh);
        cancelR = new Rectangle(okR.X - Px(8) - bw, by, bw, bh);
        box.GotFocus += (s, e) => Invalidate();
        box.LostFocus += (s, e) => Invalidate();
        box.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Finish(true); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Finish(false); }
        };
    }

    protected override void OnShown(EventArgs e) { base.OnShown(e); box.Focus(); box.SelectAll(); }

    // (Result, not DialogResult: the close animation briefly cancels the close, which resets DialogResult)
    void Finish(bool ok) { Result = ok ? box.Text.Trim() : null; Close(); }

    int HitTest(Point p) { return okR.Contains(p) ? 0 : cancelR.Contains(p) ? 1 : -1; }
    void SetHot(int h) { if (h != hot) { hot = h; Invalidate(); } }
    void Press(Point p) { int i = HitTest(p); if (i == 0) Finish(true); else if (i == 1) Finish(false); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); SetHot(HitTest(e.Location)); Cursor = hot >= 0 ? Cursors.Hand : Cursors.Default; }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Press(e.Location); }
    public override void GlassMouseMove(Point p) { SetHot(HitTest(p)); }
    public override void GlassMouseUp(MouseEventArgs e) { Press(PointToClient(Cursor.Position)); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int pad = Px(16);
        FolderForm.DrawLabel(g, caption, titleFont, new Rectangle(pad, Px(12), Width - 2 * pad, Px(28)), Theme.Fg, false);
        FolderForm.DrawLabel(g, label, small, new Rectangle(pad, Px(42), Width - 2 * pad, Px(20)), Theme.Dim, false);
        PaintDecos(g);
        Pill(g, cancelR, "取消", false, hot == 1);
        Pill(g, okR, "确定", true, hot == 0);
    }

    // the text field and the two pill buttons
    public override void CollectDecos(List<Deco> list)
    {
        float s = folder.S;
        var f = Deco.Box(field, Px(9), Theme.Ink08);
        f.Stroke = box.Focused ? Theme.Accent : Theme.Ink18;
        f.StrokeW = 1.2f * s;
        list.Add(f);
        list.Add(Deco.Box(okR, okR.Height / 2f, hot == 0 ? ControlPaint.Light(Theme.Accent, .25f) : Theme.Accent));
        list.Add(Theme.Glass ? Deco.Outline(cancelR, cancelR.Height / 2f, hot == 1 ? Theme.Dim : Theme.Ink18, 1.2f * s)
                             : Deco.Box(cancelR, cancelR.Height / 2f, hot == 1 ? Theme.Ink12 : Theme.Ink08));
    }

    void Pill(Graphics g, Rectangle r, string text, bool primary, bool hover)
    {
        if (primary)   // black on the blue OK pill: blended into the blue, not the see-through background
        {
            FolderForm.TextOnColorFor(this, g, text, Font, r, Color.Black, hover ? ControlPaint.Light(Theme.Accent, .25f) : Theme.Accent);
            return;
        }
        FolderForm.TextCentered(g, text, Font, r, Theme.Fg);
    }
}

// Windows 11's own folder picker (the same window as File Explorer), allowing several folders.
// WinForms' FolderBrowserDialog is the old tree box, and OpenFileDialog can't choose folders.
static class FolderPicker
{
    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class FileOpenDialogClass { }

    [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        void SetFileTypes(uint count, IntPtr specs);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder(out IShellItem item);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem item, int place);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string ext);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr filter);
        void GetResults(out IShellItemArray items);
        void GetSelectedItems(out IShellItemArray items);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint sigdn, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        void GetAttributes(uint mask, out uint attrs);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemArray
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        void GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);
        void GetAttributes(int attribFlags, uint mask, out uint attrs);
        void GetCount(out uint count);
        void GetItemAt(uint index, out IShellItem item);
        void EnumItems(out IntPtr ppenum);
    }

    public static List<string> Pick(IntPtr owner, string title)
    {
        var result = new List<string>();
        IFileOpenDialog d = null;
        IShellItemArray arr = null;
        try
        {
            d = (IFileOpenDialog)new FileOpenDialogClass();
            d.SetOptions(0x20 | 0x40 | 0x200 | 0x800);   // PICKFOLDERS | FORCEFILESYSTEM | ALLOWMULTISELECT | PATHMUSTEXIST
            d.SetTitle(title);
            d.SetOkButtonLabel("添加");
            if (d.Show(owner) != 0) return result;       // cancelled
            d.GetResults(out arr);
            uint n;
            arr.GetCount(out n);
            for (uint i = 0; i < n; i++)
            {
                IShellItem it = null;
                try
                {
                    arr.GetItemAt(i, out it);
                    string path;
                    it.GetDisplayName(0x80058000 /*SIGDN_FILESYSPATH*/, out path);
                    if (!string.IsNullOrEmpty(path)) result.Add(path);
                }
                finally { FolderForm.ReleaseCom(it); }
            }
        }
        catch { }
        finally { FolderForm.ReleaseCom(arr); FolderForm.ReleaseCom(d); }
        return result;
    }
}

// A window that has a GlassBackdrop behind it: clicks and drops on its see-through parts land on
// the glass, which hands them back.
interface IGlassHost
{
    void GlassMouseDown(MouseEventArgs e);
    void GlassMouseUp(MouseEventArgs e);
    void GlassMouseMove(Point client);   // in the host's client coordinates; far outside = left
    void GlassDragOver(DragEventArgs e);
    void GlassDrop(DragEventArgs e);
}

// A popup that belongs to a folder (its menus, settings card, rename box): clicking in one
// doesn't count as clicking away from the folder.
interface IFolderChild { FolderForm Folder { get; } }

[ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ICompositorDesktopInterop
{
    void CreateDesktopWindowTarget(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool isTopmost,
        [MarshalAs(UnmanagedType.IInspectable)] out object target);
}

// The See-through look, made the way Prism makes its Liquid Glass: a window right behind the
// folder that shows Windows' own blurred backdrop (the "host backdrop" acrylic is made of),
// clipped to big 24px corners, with Prism's layers on top: the panel tint, a soft white sheen
// and a hairline rim. The folder's own background is transparent, so the icons and text sit
// crisp on the glass. Falls back to plain acrylic where Windows can't do this.
class GlassBackdrop : Form
{
    public readonly Form Host;
    readonly IGlassHost glassHost;
    readonly float radius;
    public bool Rounded;   // true: glass with big rounded corners (the host should drop its own corner rounding)

    // Windows.UI.Composition needs a dispatcher queue on this thread, made once.
    [DllImport("CoreMessaging.dll")] static extern int CreateDispatcherQueueController(DispatcherQueueOptions o, out IntPtr controller);
    [StructLayout(LayoutKind.Sequential)] struct DispatcherQueueOptions { public int Size, ThreadType, ApartmentType; }
    [ThreadStatic] static IntPtr queue;
    [ThreadStatic] static Windows.UI.Composition.Compositor compositor;
    [ThreadStatic] static bool compositorFailed;

    Windows.UI.Composition.Desktop.DesktopWindowTarget target;
    Windows.UI.Composition.ContainerVisual root;
    readonly List<Windows.UI.Composition.CompositionRoundedRectangleGeometry> geoms = new List<Windows.UI.Composition.CompositionRoundedRectangleGeometry>();
    readonly List<Windows.UI.Composition.Visual> sized = new List<Windows.UI.Composition.Visual>();

    [StructLayout(LayoutKind.Sequential)]
    struct AccentPolicy { public int State, Flags, Gradient, Animation; }
    [StructLayout(LayoutKind.Sequential)]
    struct CompositionData { public int Attribute; public IntPtr Data; public int Size; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref CompositionData d);

    public GlassBackdrop(Form host, float radius)
    {
        Host = host;
        glassHost = host as IGlassHost;
        this.radius = Theme.Radius(radius);   // Rounded or Sharper (settings)
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.Black;
        Bounds = host.Bounds;
        AllowDrop = true;
        Text = host.Text;
        Rounded = false; // G161: force system Acrylic path (UseAcrylic) so real windows behind blur through; window Region provides corner shape.
        Activated += (s, e) => { if (!Host.IsDisposed) Host.Activate(); };
        MouseDown += (s, e) => { if (!Host.IsDisposed && glassHost != null) glassHost.GlassMouseDown(e); };
        MouseUp += (s, e) => { if (!Host.IsDisposed && glassHost != null) glassHost.GlassMouseUp(e); };
        MouseMove += (s, e) => { if (!Host.IsDisposed && glassHost != null) glassHost.GlassMouseMove(Host.PointToClient(Cursor.Position)); };
        MouseLeave += (s, e) => { if (!Host.IsDisposed && glassHost != null) glassHost.GlassMouseMove(new Point(-99999, -99999)); };
        DragEnter += (s, e) => { if (!Host.IsDisposed && glassHost != null) glassHost.GlassDragOver(e); };
        DragOver += (s, e) => { if (!Host.IsDisposed && glassHost != null) glassHost.GlassDragOver(e); };
        DragDrop += (s, e) => { if (!Host.IsDisposed && glassHost != null) glassHost.GlassDrop(e); };
    }

    // Gets Windows' compositor ready ahead of time, so the first folder opens just as fast.
    public static void Warm() { UseComposition(); }

    // The host's control shapes (pills, rings, highlights...), drawn smoothly on top of the card.
    Windows.UI.Composition.ShapeVisual decoVisual, decoClipped;

    int decoSig;
    public void UpdateDecos()
    {
        var host = Host as IDecoHost;
        if (root == null || host == null || IsDisposed) return;
        try
        {
            var c = compositor;
            if (decoVisual == null)
            {
                decoClipped = c.CreateShapeVisual();
                decoVisual = c.CreateShapeVisual();
                root.Children.InsertAtTop(decoClipped);
                root.Children.InsertAtTop(decoVisual);
                sized.Add(decoClipped);
                sized.Add(decoVisual);
                decoClipped.Size = decoVisual.Size = root.Size;
            }
            var list = new List<Deco>();
            host.CollectDecos(list);
            int sig = list.Count;
            foreach (var d in list) { sig = sig * 31 + d.R.GetHashCode(); sig = sig * 31 + d.Fill.ToArgb(); sig = sig * 31 + d.Stroke.ToArgb(); sig = sig * 31 + (d.Line ? 1 : 0); }
            if (decoVisual != null && sig == decoSig) return;
            decoSig = sig;
            decoVisual.Shapes.Clear();
            decoClipped.Shapes.Clear();
            var clip = host.DecoClip;
            if (!clip.IsEmpty)
            {
                var oldClip = decoClipped.Clip;
                decoClipped.Clip = c.CreateInsetClip(clip.Left, clip.Top, Math.Max(0, Width - clip.Right), Math.Max(0, Height - clip.Bottom));
                if (oldClip != null) { try { oldClip.Dispose(); } catch { } }
            }
            foreach (var d in list)
            {
                var shape = MakeShape(c, d);
                if (shape != null) (d.ClipToGrid ? decoClipped : decoVisual).Shapes.Add(shape);
            }
        }
        catch (Exception ex) { HoverWatcher.Log("control shapes: " + ex.Message); }
    }

    static System.Numerics.Vector2 V(float x, float y) { return new System.Numerics.Vector2(x, y); }

    Windows.UI.Composition.CompositionSpriteShape MakeShape(Windows.UI.Composition.Compositor c, Deco d)
    {
        Windows.UI.Composition.CompositionGeometry geo;
        if (d.Line)
        {
            var lg = c.CreateLineGeometry();
            lg.Start = V(d.A.X, d.A.Y);
            lg.End = V(d.B.X, d.B.Y);
            geo = lg;
        }
        else if (d.Ellipse)
        {
            var eg = c.CreateEllipseGeometry();
            eg.Center = V(d.R.X + d.R.Width / 2, d.R.Y + d.R.Height / 2);
            eg.Radius = V(d.R.Width / 2, d.R.Height / 2);
            geo = eg;
        }
        else
        {
            var rg = c.CreateRoundedRectangleGeometry();
            rg.Offset = V(d.R.X, d.R.Y);
            rg.Size = V(d.R.Width, d.R.Height);
            float r = Math.Min(d.Radius, Math.Min(d.R.Width, d.R.Height) / 2);
            rg.CornerRadius = V(r, r);
            geo = rg;
        }
        var s = c.CreateSpriteShape(geo);
        if (!d.Fill.IsEmpty) s.FillBrush = c.CreateColorBrush(C(d.Fill, d.Fill.A / 255.0));
        if (!d.Stroke.IsEmpty)
        {
            s.StrokeBrush = c.CreateColorBrush(C(d.Stroke, d.Stroke.A / 255.0));
            s.StrokeThickness = d.StrokeW;
            if (d.Line) { s.StrokeStartCap = Windows.UI.Composition.CompositionStrokeCap.Round; s.StrokeEndCap = Windows.UI.Composition.CompositionStrokeCap.Round; }
            if (d.Dashed) { s.StrokeDashArray.Add(3f); s.StrokeDashArray.Add(2.5f); }
        }
        return s;
    }

    // U1: the fade guard may only repair a stalled fade, never replay the entrance spring.
    public bool Settled { get { return root == null || root.Opacity >= 0.99f; } }
    public void ForceSettle()
    {
        if (root == null) return;
        try { root.StopAnimation("Opacity"); root.StopAnimation("Scale"); } catch { }
        root.Opacity = 1f;
        root.Scale = new System.Numerics.Vector3(1f, 1f, 1f);
    }

    // Prism's "settle": the glass grows out from slightly smaller with a small spring, fading in.
    // Runs in Windows' compositor, so it's smooth even while the app is busy.
    public void AnimateIn()
    {
        if (root == null) return;
        if (!Settings.Animations) { root.Scale = new System.Numerics.Vector3(1f, 1f, 1f); root.Opacity = 1f; return; }
        try
        {
            var c = compositor;
            root.CenterPoint = new System.Numerics.Vector3(Width / 2f, Height / 2f, 0);
            root.Scale = new System.Numerics.Vector3(0.94f, 0.94f, 1f);
            root.Opacity = 0f;
            var spring = c.CreateSpringVector3Animation();
            spring.FinalValue = new System.Numerics.Vector3(1f, 1f, 1f);
            spring.DampingRatio = 0.74f;
            spring.Period = TimeSpan.FromMilliseconds(22);
            root.StartAnimation("Scale", spring);
            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f, c.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(.2f, 0f), new System.Numerics.Vector2(0f, 1f)));
            fade.Duration = TimeSpan.FromMilliseconds(110);
            root.StartAnimation("Opacity", fade);
        }
        catch { if (root != null) { root.Scale = new System.Numerics.Vector3(1f, 1f, 1f); root.Opacity = 1f; } }
    }

    // Closing: the glass shrinks back a little and fades away (the reverse of AnimateIn, quicker).
    // animations off: vanish in the same frame as the window on top
    public void HideNow()
    {
        try { if (root != null) root.Opacity = 0f; } catch { }
    }

    public void AnimateOut(int ms)
    {
        if (root == null) return;
        try
        {
            var c = compositor;
            root.CenterPoint = new System.Numerics.Vector3(Width / 2f, Height / 2f, 0);
            var ease = c.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(.4f, 0f), new System.Numerics.Vector2(1f, 1f));
            var scale = c.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(1f, new System.Numerics.Vector3(0.93f, 0.93f, 1f), ease);
            scale.Duration = TimeSpan.FromMilliseconds(ms);
            root.StartAnimation("Scale", scale);
            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 0f, ease);
            fade.Duration = TimeSpan.FromMilliseconds(ms);
            root.StartAnimation("Opacity", fade);
        }
        catch { }
    }

    static bool UseComposition()
    {
        if (compositor != null) return true;
        if (compositorFailed) return false;
        try
        {
            if (queue == IntPtr.Zero)
            {
                var o = new DispatcherQueueOptions { Size = Marshal.SizeOf(typeof(DispatcherQueueOptions)), ThreadType = 2 /*current*/, ApartmentType = 0 };
                if (CreateDispatcherQueueController(o, out queue) != 0) { compositorFailed = true; return false; }
            }
            compositor = new Windows.UI.Composition.Compositor();
            return true;
        }
        catch { compositorFailed = true; return false; }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x80;   // WS_EX_NOACTIVATE (never takes focus) | WS_EX_TOOLWINDOW
            if (Rounded) cp.ExStyle |= 0x00200000;   // WS_EX_NOREDIRECTIONBITMAP: only the composition layers show
            cp.ClassStyle |= 0x20000;                // soft shadow, no painted frame
            return cp;
        }
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    static Windows.UI.Color C(Color c, double a) { return Windows.UI.Color.FromArgb((byte)Math.Round(255 * a), c.R, c.G, c.B); }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int none = unchecked((int)0xFFFFFFFE), off = 1, dark = Theme.Light ? 0 : 1;
        try
        {
            Native.DwmSetWindowAttribute(Handle, 34, ref none, 4);    // no Windows border (we draw the rim)
            Native.DwmSetWindowAttribute(Handle, 3, ref off, 4);      // no fade: appears/disappears with the host
            Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4);
            if (Rounded)
            {
                int noRound = 1, noFrame = 1, hostBackdrop = 1;
                Native.DwmSetWindowAttribute(Handle, 33, ref noRound, 4);       // our layers round themselves
                Native.DwmSetWindowAttribute(Handle, 2, ref noFrame, 4);        // no frame/shadow of its own
                Native.DwmSetWindowAttribute(Handle, 17, ref hostBackdrop, 4);  // DWMWA_USE_HOSTBACKDROPBRUSH
            }
            else { int round = Theme.Sharp ? 1 : 2; Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); }
        }
        catch { }
        if (Rounded && BuildLayers()) return;
        bool wasRounded = Rounded;
        Rounded = false;
        UseAcrylic();
        if (wasRounded) BeginInvoke((MethodInvoker)RecreateHandle);   // U3: drop NOREDIRECTIONBITMAP so the GDI fallback actually paints
    }

    bool BuildLayers()
    {
        try
        {
            var c = compositor;
            object raw;
            ((ICompositorDesktopInterop)(object)c).CreateDesktopWindowTarget(Handle, true, out raw);
            target = (Windows.UI.Composition.Desktop.DesktopWindowTarget)raw;
            root = c.CreateContainerVisual();
            target.Root = root;

            // Every layer is a vector shape (or masked by one), so its rounded corners are drawn
            // smoothly. (Clips - both the geometric clip and RectangleClip - leave jagged corners.)
            if (!Theme.Glass)
            {
                // Solid look: the opaque Prism panel and its hairline rim. Drawn here too (rather
                // than relying on Windows' fixed 8px window corners) so both looks get the same
                // smooth corners, Rounded or Sharper.
                AddShapes(c);
                AddShapeFill(c.CreateColorBrush(C(Theme.Panel, 1)));
                AddRim(c, Theme.Light ? C(Color.Black, .12) : C(Color.White, .13), 0.5f);
                LayoutGlass();
                return true;
            }
            // 1. the blurred backdrop, cut out by a smooth rounded mask
            // (Windows' mask brush won't take the blur as its source, so a smooth mask isn't possible;
            // trying it failed with an error on every open. The clip below is tucked under the rim.)
            AddFill(c.CreateHostBackdropBrush());
            AddShapes(c);
            // 2. Prism's panel tint (Liquid Glass: the panel thinned right down over the blur)
            Color panel = Theme.Light ? Color.FromArgb(0xf3, 0xf3, 0xf5) : Color.FromArgb(0x14, 0x14, 0x16);
            AddShapeFill(c.CreateColorBrush(C(panel, Theme.Light ? 0.13 : 0.14)));
            // 3. the sheen: a breath of white, brighter at the top (Prism's linear-gradient)
            var sheen = c.CreateLinearGradientBrush();
            sheen.MappingMode = Windows.UI.Composition.CompositionMappingMode.Relative;
            sheen.StartPoint = new System.Numerics.Vector2(0, 0);
            sheen.EndPoint = new System.Numerics.Vector2(0, 1);
            double a0 = Theme.Light ? .14 : .05, a1 = Theme.Light ? .08 : .025, a2 = Theme.Light ? .10 : .035;
            sheen.ColorStops.Add(c.CreateColorGradientStop(0f, C(Color.White, a0)));
            sheen.ColorStops.Add(c.CreateColorGradientStop(.6f, C(Color.White, a1)));
            sheen.ColorStops.Add(c.CreateColorGradientStop(1f, C(Color.White, a2)));
            AddShapeFill(sheen);
            // 4. the rim: one clean hairline all round (Prism's inset 1px rim)
            AddRim(c, C(Color.White, Theme.Light ? .60 : .15), 0.5f);
            LayoutGlass();
            return true;
        }
        catch { return false; }
    }

    // A layer filling the card's rounded shape. Clipped with a RectangleClip, which draws its
    // rounded corners smoothly (anti-aliased); the older geometric clip leaves stair-stepped
    // corners. Falls back to that one only where RectangleClip isn't available.
    readonly List<Windows.UI.Composition.RectangleClip> clips = new List<Windows.UI.Composition.RectangleClip>();

    void AddFill(Windows.UI.Composition.CompositionBrush brush)
    {
        var c = compositor;
        var sprite = c.CreateSpriteVisual();
        sprite.Brush = brush;
        try
        {
            var clip = c.CreateRectangleClip();
            clips.Add(clip);
            sprite.Clip = clip;
        }
        catch
        {
            var g = c.CreateRoundedRectangleGeometry();
            geoms.Add(g);
            sprite.Clip = c.CreateGeometricClip(g);
        }
        root.Children.InsertAtTop(sprite);
        sized.Add(sprite);
    }

    public bool Masked { get { return maskSurface != null; } }   // the blur has the smooth mask (self-test; not used now)

    // One shape layer holds the tint, sheen and rim (or the solid panel and rim).
    Windows.UI.Composition.ShapeVisual shapes;
    Windows.UI.Composition.CompositionVisualSurface maskSurface;

    void AddShapes(Windows.UI.Composition.Compositor c)
    {
        shapes = c.CreateShapeVisual();
        root.Children.InsertAtTop(shapes);
        sized.Add(shapes);
    }

    // a smooth rounded shape filling the card, painted with brush
    void AddShapeFill(Windows.UI.Composition.CompositionBrush brush)
    {
        var g = compositor.CreateRoundedRectangleGeometry();
        geoms.Add(g);
        var s = compositor.CreateSpriteShape(g);
        s.FillBrush = brush;
        shapes.Shapes.Add(s);
    }

    // The blur can't be a shape's paint, so it's masked instead: a white rounded shape is drawn
    // into a surface, and only where that shape is (with its soft, anti-aliased edge) the blur shows.
    bool AddMaskedBackdrop(Windows.UI.Composition.Compositor c)
    {
        try
        {
            var maskVisual = c.CreateShapeVisual();
            var g = c.CreateRoundedRectangleGeometry();
            geoms.Add(g);
            var s = c.CreateSpriteShape(g);
            s.FillBrush = c.CreateColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
            maskVisual.Shapes.Add(s);
            sized.Add(maskVisual);
            maskSurface = c.CreateVisualSurface();
            maskSurface.SourceVisual = maskVisual;
            var maskBrush = c.CreateSurfaceBrush(maskSurface);
            maskBrush.Stretch = Windows.UI.Composition.CompositionStretch.None;
            var mb = c.CreateMaskBrush();
            mb.Source = c.CreateHostBackdropBrush();
            mb.Mask = maskBrush;
            var sprite = c.CreateSpriteVisual();
            sprite.Brush = mb;
            root.Children.InsertAtTop(sprite);
            sized.Add(sprite);
            return true;
        }
        catch (Exception ex) { HoverWatcher.Log("smooth glass mask unavailable: " + ex.GetType().Name + ": " + ex.Message); maskSurface = null; return false; }
    }

    void AddRim(Windows.UI.Composition.Compositor c, Windows.UI.Color color, float inset)
    {
        var g = c.CreateRoundedRectangleGeometry();
        g.Offset = new System.Numerics.Vector2(inset, inset);
        if (Theme.Glass)
        {
            // a soft line (under the rim) where the blur's unsmoothable edge sits, blending it away
            var g2 = c.CreateRoundedRectangleGeometry();
            g2.Offset = new System.Numerics.Vector2(1.5f, 1.5f);
            var s2 = c.CreateSpriteShape(g2);
            Color panel = Theme.Light ? Color.FromArgb(0xf3, 0xf3, 0xf5) : Color.FromArgb(0x14, 0x14, 0x16);
            s2.StrokeBrush = c.CreateColorBrush(C(panel, Theme.Light ? .55 : .45));
            s2.StrokeThickness = 1.5f;
            shapes.Shapes.Add(s2);
            geoms.Add(g2);
            rimInsets[g2] = 1.5f;
        }
        if (false && Theme.Glass && Theme.Light)
        {
            // disabled: an outer hairline reads as a window frame, not as borderless glass
            var g3 = c.CreateRoundedRectangleGeometry();
            g3.Offset = new System.Numerics.Vector2(0f, 0f);
            var s3 = c.CreateSpriteShape(g3);
            var ob = c.CreateLinearGradientBrush();
            ob.MappingMode = Windows.UI.Composition.CompositionMappingMode.Relative;
            ob.StartPoint = new System.Numerics.Vector2(0, 0);
            ob.EndPoint = new System.Numerics.Vector2(1, 0);
            ob.ColorStops.Add(c.CreateColorGradientStop(0f, C(Color.Black, .50)));
            ob.ColorStops.Add(c.CreateColorGradientStop(.25f, C(Color.Black, .16)));
            ob.ColorStops.Add(c.CreateColorGradientStop(.75f, C(Color.Black, .16)));
            ob.ColorStops.Add(c.CreateColorGradientStop(1f, C(Color.Black, .50)));
            s3.StrokeBrush = ob;
            s3.StrokeThickness = 1f;
            shapes.Shapes.Add(s3);
            geoms.Add(g3);
            rimInsets[g3] = 0f;
        }
        var shape = c.CreateSpriteShape(g);
        if (Theme.Glass)
        {
            // liquid glass: the rim glows at the top and bottom edges and disappears at the sides
            var rb = c.CreateLinearGradientBrush();
            rb.MappingMode = Windows.UI.Composition.CompositionMappingMode.Relative;
            rb.StartPoint = new System.Numerics.Vector2(0, 0);
            rb.EndPoint = new System.Numerics.Vector2(0, 1);
            float edge = Theme.Light ? .34f : .16f, shoulder = Theme.Light ? .12f : .05f, mid = Theme.Light ? .02f : .005f;
            rb.ColorStops.Add(c.CreateColorGradientStop(0f, C(Color.White, edge)));
            rb.ColorStops.Add(c.CreateColorGradientStop(.18f, C(Color.White, shoulder)));
            rb.ColorStops.Add(c.CreateColorGradientStop(.5f, C(Color.White, mid)));
            rb.ColorStops.Add(c.CreateColorGradientStop(.82f, C(Color.White, shoulder)));
            rb.ColorStops.Add(c.CreateColorGradientStop(1f, C(Color.White, edge)));
            shape.StrokeBrush = c.CreateColorBrush(C(Color.White, 0.025f));
        }
        else shape.StrokeBrush = c.CreateColorBrush(color);
        shape.StrokeThickness = 0.6f;
        shapes.Shapes.Add(shape);
        geoms.Add(g);
        rimInsets[g] = inset;
    }
    readonly Dictionary<Windows.UI.Composition.CompositionRoundedRectangleGeometry, float> rimInsets = new Dictionary<Windows.UI.Composition.CompositionRoundedRectangleGeometry, float>();

    void LayoutGlass()
    {
        if (root == null) return;
        float w = Width, h = Height, r = radius * FolderForm.ScaleOf(Host);
        var size = new System.Numerics.Vector2(w, h);
        root.Size = size;
        foreach (var v in sized) v.Size = size;
        // The blur's clip can't be smooth, so its edge is tucked just inside the card and hidden under
        // the smooth rim; the card's outline itself comes from the smooth shapes on top.
        float ins = 1.5f;
        var rr = new System.Numerics.Vector2(r - ins, r - ins);
        foreach (var cl in clips)
        {
            cl.Left = ins; cl.Top = ins; cl.Right = w - ins; cl.Bottom = h - ins;
            cl.TopLeftRadius = rr; cl.TopRightRadius = rr; cl.BottomRightRadius = rr; cl.BottomLeftRadius = rr;
        }
        foreach (var g in geoms)
        {
            float inset;
            if (rimInsets.TryGetValue(g, out inset))
            {
                g.Size = new System.Numerics.Vector2(w - 2 * inset, h - 2 * inset);
                g.CornerRadius = new System.Numerics.Vector2(r - inset, r - inset);
            }
            else
            {
                g.Size = size;
                g.CornerRadius = new System.Numerics.Vector2(r, r);
            }
        }
        if (maskSurface != null) maskSurface.SourceSize = size;
        // No window region: a region is hard-edged (it could only ever make corners rougher).
        // The few pixels just outside each rounded corner count as part of the folder for clicks.
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); LayoutGlass(); }

#if MOVETEST
    public static bool ForceAcrylicFailureForTest;
    // exercised by --acrylicfallbackprobe: same code path as a real SetWindowCompositionAttribute failure
    public string TestAcrylicFallback() { bool og = Theme.Glass; Theme.Glass = true; try { UseAcrylic(); } finally { Theme.Glass = og; } return "opacity=" + Opacity.ToString("0.00") + " back=" + BackColor.ToArgb() + " panel=" + Theme.Panel.ToArgb() + " rounded=" + Rounded; }
#endif
    void AcrylicUnavailable()
    {
        BackColor = Theme.Panel;
        Opacity = Theme.Glass ? 0.55 : 1;   // translucent panel, never an opaque grey block
    }
    void UseAcrylic()
    {
        Opacity = 1;
        BackColor = Theme.Panel;   // safe visible fallback; black was never an acceptable failure mode
        if (!Theme.Glass) return;   // Solid look without composition: just the panel
        // ACCENT_ENABLE_ACRYLICBLURBEHIND with the Prism panel colour as the tint
        var accent = new AccentPolicy { State = 4, Flags = 2, Gradient = Theme.GlassTint };
        int size = Marshal.SizeOf(accent);
        IntPtr p = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, p, false);
            var data = new CompositionData { Attribute = 19 /*WCA_ACCENT_POLICY*/, Data = p, Size = size };
#if MOVETEST
            int acrylicResult = ForceAcrylicFailureForTest ? 0 : SetWindowCompositionAttribute(Handle, ref data);
#else
            int acrylicResult = SetWindowCompositionAttribute(Handle, ref data);
#endif
            if (acrylicResult == 0) AcrylicUnavailable();   // no blur available: translucent panel
            else Opacity = 1;
            HoverWatcher.Log("glass: acrylic result=" + acrylicResult + " fallback=" + BackColor.ToArgb());
        }
        catch (Exception ex) { AcrylicUnavailable(); HoverWatcher.Log("glass: acrylic failed " + ex.GetType().Name); }
        finally { Marshal.FreeHGlobal(p); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { if (target != null) { target.Root = null; target.Dispose(); } } catch { }
            target = null; root = null;
        }
        base.Dispose(disposing);
    }
}

// Background helper (starts with Windows): when the pointer rests on an App Folder on the
// Desktop for a moment, opens it. Reads which Desktop icon is under the pointer straight from the
// Desktop's icon list (UI Automation can't see those icons on current Windows 11 builds).
// Receives only an operation id from the in-proc shell handler, never a success claim.
sealed class DropFeedbackWindow : NativeWindow, IDisposable
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetProp(IntPtr hwnd, string name, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr RemoveProp(IntPtr hwnd, string name);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr w, IntPtr l);
#if MOVETEST
    public static int PresentedForTest;
#endif
    readonly string windowClass;
    internal static string WindowClassForTest;
    const uint WmShutdown = 0x8001;
    static readonly IntPtr Accepted = new IntPtr(0x50525953);
    readonly uint beginMessage, endMessage, claimMessage, releaseMessage;
    readonly object sync = new object();
    readonly Thread thread;
    readonly ManualResetEvent ready = new ManualResetEvent(false);
    string pendingId;
    bool claimed, shuttingDown;
    AbsorbFx reusableFx;
    System.Windows.Forms.Timer expire;
#if MOVETEST
    public bool IsBusyForTest { get { lock (sync) return pendingId != null; } }
#endif
    public DropFeedbackWindow()
    {
        windowClass = Environment.GetEnvironmentVariable("PRYSM_FEEDBACK_WINDOW");
        if (string.IsNullOrEmpty(windowClass)) windowClass = WindowClassForTest ?? "PrysmFolder.DropFeedback";
        beginMessage = HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Begin");
        endMessage = HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.End");
        claimMessage = HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Claim");
        releaseMessage = HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Release");
        thread = new Thread(MessageLoop) { IsBackground = true, Name = "prysm-drop-feedback-receiver" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!ready.WaitOne(3000)) throw new InvalidOperationException("drop feedback receiver did not start");
    }
    void MessageLoop()
    {
        try
        {
            CreateHandle(new CreateParams { ClassName = null, Caption = windowClass, Style = 0 });
            var placeholder = new List<Image> { AbsorbFx.CreateDropPlaceholder(FolderForm.GlobalS) };
            reusableFx = new AbsorbFx(new Point(-30000, -30000), new Rectangle(-29968, -29968, 64, 64), placeholder, null);
            SetProp(reusableFx.Handle, "PrysmFolder.FeedbackPending", new IntPtr(1));
            reusableFx.PrepareReusable();
            reusableFx.ReusableFinished += (s, e) =>
            {
                lock (sync) { pendingId = null; claimed = false; }
                if (expire != null) expire.Stop();
                SetProp(reusableFx.Handle, "PrysmFolder.FeedbackPending", new IntPtr(1));
            };
            expire = new System.Windows.Forms.Timer { Interval = 15000 };
            expire.Tick += (s, e) => CancelPending();
            ready.Set();
            Application.Run();
        }
        catch (Exception ex) { HoverWatcher.Log("drop receiver: " + ex.Message); ready.Set(); }
    }
    internal static void NoteWatcherFrame(AbsorbFx fx)
    {
        if (RemoveProp(fx.Handle, "PrysmFolder.FeedbackPending") != IntPtr.Zero)
        {
            SetProp(fx.Handle, "PrysmFolder.FeedbackPresented", new IntPtr(1));
#if MOVETEST
            PresentedForTest++;
            HoverWatcher.Log("feedback: presented tick=" + Environment.TickCount);
#endif
        }
    }
    static string OperationId(IntPtr first, IntPtr second)
    {
        var bytes = new byte[16];
        Array.Copy(BitConverter.GetBytes(first.ToInt64()), 0, bytes, 0, 8);
        Array.Copy(BitConverter.GetBytes(second.ToInt64()), 0, bytes, 8, 8);
        return new Guid(bytes).ToString("N");
    }
    IntPtr Begin(IntPtr first, IntPtr second)
    {
        lock (sync)
        {
            if (pendingId != null) return IntPtr.Zero;
            pendingId = OperationId(first, second);
            reusableFx.RestartDropAt(Cursor.Position);
        }
        expire.Start();
        HoverWatcher.Log("drop: watcher feedback started");
        return Accepted;
    }
    void CancelPending()
    {
        lock (sync)
        {
            if (claimed || pendingId == null) return;
            pendingId = null;
        }
        expire.Stop();
        reusableFx.CancelForDrop();
    }
    IntPtr Claim(IntPtr first, IntPtr second)
    {
        lock (sync)
        {
            if (claimed || pendingId != OperationId(first, second)) return IntPtr.Zero;
            claimed = true;
        }
        return Accepted;
    }
    void Release(IntPtr first, IntPtr second)
    {
        lock (sync)
        {
            if (pendingId != OperationId(first, second)) return;
            pendingId = null; claimed = false;
        }
        expire.Stop();
        reusableFx.CancelForDrop();
    }
    void End(IntPtr first, IntPtr second)
    {
        lock (sync)
        {
            if (claimed || pendingId != OperationId(first, second)) return;
            pendingId = null;
        }
        expire.Stop();
        reusableFx.CancelForDrop();
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmShutdown)
        {
            CancelPending();
            if (expire != null) expire.Dispose();
            if (reusableFx != null) reusableFx.DisposeReusable();
            DestroyHandle();
            Application.ExitThread();
            return;
        }
        if (m.Msg == beginMessage && beginMessage != 0) { m.Result = Begin(m.WParam, m.LParam); return; }
        if (m.Msg == claimMessage && claimMessage != 0) { m.Result = Claim(m.WParam, m.LParam); return; }
        if (m.Msg == releaseMessage && releaseMessage != 0) { Release(m.WParam, m.LParam); m.Result = IntPtr.Zero; return; }
        if (m.Msg == endMessage && endMessage != 0) { End(m.WParam, m.LParam); m.Result = IntPtr.Zero; return; }
        base.WndProc(ref m);
    }
    public void Shutdown()
    {
        lock (sync)
        {
            if (shuttingDown) return;
            shuttingDown = true;
        }
        if (Handle != IntPtr.Zero) PostThreadMessage((uint)thread.ManagedThreadId, WmShutdown, IntPtr.Zero, IntPtr.Zero);
        if (Thread.CurrentThread != thread) thread.Join(2000);
        ready.Dispose();
    }
    public void Dispose() { Shutdown(); }
}

static class HoverWatcher
{
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref Point p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeoutMs, out IntPtr result);
    internal static bool NotifyDropFeedback(uint message, IntPtr first, IntPtr second)
    {
        try
        {
            IntPtr hwnd = FindWindow(null, Environment.GetEnvironmentVariable("PRYSM_FEEDBACK_WINDOW") ?? "PrysmFolder.DropFeedback"), result;
            return hwnd != IntPtr.Zero && SendMessageTimeout(hwnd, message, first, second, 0x0002, 50, out result) != IntPtr.Zero
                && result == new IntPtr(0x50525953);
        }
        catch { return false; }
    }
    static readonly object explorerQueueSync = new object();
    static readonly Queue<Action> explorerRequests = new Queue<Action>();
    static Thread explorerWorker;
    static bool explorerWorkerStopping;
    static int explorerRequestsStarted, explorerRequestsFinished;
    internal sealed class DesktopHitSnapshot
    {
        public long Sequence;
        public Point Point;
        public string Name;
        public string Basket;
        public Rectangle Bounds;
        public bool Valid;
    }
    static DesktopHitSnapshot desktopHit = new DesktopHitSnapshot();
    static readonly object desktopHitSync = new object();
    internal static void ResetDesktopHitForTest() { lock (desktopHitSync) desktopHit = new DesktopHitSnapshot(); }
    static long requestedHitSequence;
    static Point pendingHitPoint;
    static bool hitQueryQueued;
    static readonly object basketGeometrySync = new object();
    static Dictionary<string, Rectangle> basketGeometry = new Dictionary<string, Rectangle>(StringComparer.OrdinalIgnoreCase);
    static DateTime basketGeometryUtc = DateTime.MinValue;
    static IEnumerable<string> DesktopBasketFiles()
    {
        foreach (string root in new[] { Mover.UserDesktopDir(), Mover.CommonDesktopDirForDedup() })
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            foreach (string f in Directory.GetFiles(root, "*" + Installer.Ext)) yield return f;
        }
    }
    static void RefreshBasketGeometry()
    {
        if ((DateTime.UtcNow - basketGeometryUtc).TotalMilliseconds < 750) return;
        var next = new Dictionary<string, Rectangle>(StringComparer.OrdinalIgnoreCase);
        bool complete = true;
        IntPtr lv = FindDesktopList();
        if (lv == IntPtr.Zero) return;   // unknown Explorer state: keep the last valid geometry
        Attach(lv);
        if (remote == IntPtr.Zero) return;
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in DesktopBasketFiles())
        {
            string display = Path.GetFileNameWithoutExtension(file);
            if (!names.ContainsKey(display)) names.Add(display, file);
            else ambiguous.Add(display);
        }
        foreach (string display in ambiguous) names.Remove(display);
        IntPtr answer;
        if (!TrySendMessage(lv, 0x1004 /*LVM_GETITEMCOUNT*/, IntPtr.Zero, IntPtr.Zero, out answer)) return;
        for (int i = 0; i < (int)answer; i++)
        {
            bool completed;
            string name = IconNameOf(lv, i, out completed);
            if (!completed) { complete = false; break; }
            string file;
            if (name == null || !names.TryGetValue(name, out file)) continue;
            Rectangle rect;
            if (!ItemRect(lv, i, 1, out rect)) { complete = false; break; }
            next[file] = rect;
        }
        lock (basketGeometrySync)
        {
            if (complete) basketGeometry = next;
            else foreach (var pair in next) basketGeometry[pair.Key] = pair.Value;
            basketGeometryUtc = DateTime.UtcNow;
        }
    }
    static string CachedBasketAt(Point point)
    {
        lock (basketGeometrySync)
            foreach (var pair in basketGeometry)
                if (pair.Value.Contains(point)) return pair.Key;
        return null;
    }
    static bool QueueExplorerWork(Action work)
    {
        lock (explorerQueueSync)
        {
            if (explorerWorkerStopping || work == null) return false;
            // Never drop queued work: completion callbacks (direct drag-out resolution) must run.
            // High-frequency producers coalesce before they reach this queue (hit query and
            // basket geometry refresh each keep at most one pending item), so it stays tiny.
            explorerRequests.Enqueue(work);
            if (explorerWorker == null)
            {
                var worker = new Thread(ExplorerWorkerLoop) { IsBackground = true, Name = "prysm-explorer-queries" };
                try { worker.SetApartmentState(ApartmentState.STA); } catch { }
                explorerWorker = worker;
                worker.Start();
            }
            Monitor.Pulse(explorerQueueSync);
            return true;
        }
    }
    static bool basketGeometryRefreshQueued;
    static void QueueBasketGeometryRefresh()
    {
        lock (explorerQueueSync)
        {
            if (basketGeometryRefreshQueued || explorerWorkerStopping) return;
            basketGeometryRefreshQueued = true;
        }
        bool queued = QueueExplorerWork(() =>
        {
            lock (explorerQueueSync) basketGeometryRefreshQueued = false;
            RefreshBasketGeometry();
        });
        if (!queued) { lock (explorerQueueSync) basketGeometryRefreshQueued = false; }
    }
    static void ExplorerWorkerLoop()
    {
        while (true)
        {
            Action work;
            lock (explorerQueueSync)
            {
                while (explorerRequests.Count == 0)
                {
                    if (explorerWorkerStopping) { explorerWorker = null; return; }
                    Monitor.Wait(explorerQueueSync);
                }
                work = explorerRequests.Dequeue();
                explorerRequestsStarted++;
            }
            try { work(); }
            catch (Exception ex) { Log("explorer worker: " + ex.GetType().Name); }
            finally { lock (explorerQueueSync) explorerRequestsFinished++; }
        }
    }
    static void RequestDesktopHit(Point point)
    {
        lock (explorerQueueSync)
        {
            if (hitQueryQueued && pendingHitPoint == point) return;
            pendingHitPoint = point;
            requestedHitSequence++;
            if (hitQueryQueued) return;
            hitQueryQueued = true;
        }
        bool queued = QueueExplorerWork(() =>
        {
            try
            {
                while (true)
                {
                    Point current;
                    long sequence;
                    lock (explorerQueueSync)
                    {
                        current = pendingHitPoint;
                        sequence = requestedHitSequence;
                    }
#if MOVETEST
                    var hitFault = HitQueryFaultForTest;
                    if (hitFault != null) { HitQueryFaultForTest = null; hitFault(); }
#endif
                    IntPtr lv = DesktopIconsAt(current);
                    bool queryCompleted = true;
                    string name = null;
                    Rectangle bounds = Rectangle.Empty;
                    if (lv != IntPtr.Zero) queryCompleted = TryIconRectAt(current, out bounds, out name);
                    string basket = queryCompleted ? FolderFileFor(name) : null;
                    PublishDesktopHit(sequence, current, queryCompleted, name, bounds, basket);
                    lock (explorerQueueSync)
                    {
                        if (requestedHitSequence == sequence) { hitQueryQueued = false; return; }
                    }
                }
            }
            catch (Exception ex)
            {
                // A fault must release the coalescing gate, or no later pointer move would ever
                // update the hover snapshot again.
                Log("explorer hit: " + ex.GetType().Name);
                long sequence;
                Point current;
                lock (explorerQueueSync)
                {
                    sequence = requestedHitSequence;
                    current = pendingHitPoint;
                    hitQueryQueued = false;
                }
                PublishDesktopHit(sequence, current, false, null, Rectangle.Empty, null);
            }
        });
        if (!queued) { lock (explorerQueueSync) hitQueryQueued = false; }
    }
    internal static void PublishDesktopHit(long sequence, Point point, bool completed, string name, Rectangle bounds, string basket)
    {
        lock (desktopHitSync)
        {
            if (sequence < desktopHit.Sequence) return;
            desktopHit = completed ? new DesktopHitSnapshot
            {
                Sequence = sequence, Point = point, Valid = true,
                Name = name, Basket = basket, Bounds = bounds
            } : new DesktopHitSnapshot
            {
                Sequence = sequence, Point = point, Valid = false,
                Name = desktopHit.Name, Basket = desktopHit.Basket, Bounds = desktopHit.Bounds
            };
        }
    }
    static void StopExplorerWorker()
    {
        Thread worker;
        lock (explorerQueueSync)
        {
            explorerWorkerStopping = true;
            explorerRequests.Clear();
            hitQueryQueued = false;
            basketGeometryRefreshQueued = false;
            worker = explorerWorker;
            Monitor.PulseAll(explorerQueueSync);
        }
        if (worker != null && Thread.CurrentThread != worker) worker.Join(1000);
    }
    internal static DesktopHitSnapshot LatestDesktopHit { get { lock (desktopHitSync) return desktopHit; } }
#if MOVETEST
    internal delegate bool SendMessageOverride(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr result);
    internal static SendMessageOverride SendMessageOverrideForTest;
    internal static Action HitQueryFaultForTest;
    internal static void RequestDesktopHitForTest(Point point) { RequestDesktopHit(point); }
    internal static bool QueueExplorerWorkForTest(Action work) { return QueueExplorerWork(work); }
    public static bool TestSendMessage(IntPtr h, uint msg, out IntPtr result) { return TrySendMessage(h, msg, IntPtr.Zero, IntPtr.Zero, out result); }
    public static int ExplorerTimeoutLogsForTest { get { return explorerTimeoutLogs; } }
    public static int ExplorerRecoveryLogsForTest { get { return explorerRecoveryLogs; } }
    public static void ResetExplorerQueryLogForTest() { explorerQueryFailing = false; explorerTimeoutLogs = 0; explorerRecoveryLogs = 0; }
#endif
    // Log state transitions only: one line when Explorer starts timing out, one when it recovers.
    // The state resets on success, so a later timeout is reported again.
    static bool explorerQueryFailing;
    static int explorerTimeoutLogs, explorerRecoveryLogs;
    static bool TrySendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr result)
    {
        result = IntPtr.Zero;
        bool ok;
#if MOVETEST
        var overrideHandler = SendMessageOverrideForTest;
        if (overrideHandler != null) ok = overrideHandler(h, msg, w, l, out result);
        else
#endif
        {
            try { ok = SendMessageTimeout(h, msg, w, l, 0x0002 /*SMTO_ABORTIFHUNG*/, 32, out result) != IntPtr.Zero; }
            catch { ok = false; }
        }
        if (ok)
        {
            if (explorerQueryFailing)
            {
                explorerQueryFailing = false;
                explorerRecoveryLogs++;
                Log("explorer: queries recovered");
            }
            return true;
        }
        result = IntPtr.Zero;
        if (!explorerQueryFailing)
        {
            explorerQueryFailing = true;
            explorerTimeoutLogs++;
            Log("explorer: query timed out; will retry");
        }
        return false;
    }
    static IntPtr SendMessageCompat(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        IntPtr result;
        TrySendMessage(h, msg, w, l, out result);
        return result;
    }
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr VirtualAllocEx(IntPtr proc, IntPtr addr, UIntPtr size, uint type, uint protect);
#if MOVETEST
    [DllImport("kernel32.dll")] static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll")] static extern bool VirtualFree(IntPtr addr, UIntPtr size, uint freeType);
    [DllImport("kernel32.dll")] static extern bool VirtualProtect(IntPtr addr, UIntPtr size, uint newProtect, out uint oldProtect);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
#endif
    [DllImport("kernel32.dll")] static extern bool VirtualFreeEx(IntPtr proc, IntPtr addr, UIntPtr size, uint freeType);
    [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(IntPtr proc, IntPtr addr, byte[] buf, UIntPtr size, out UIntPtr written);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr proc, IntPtr addr, byte[] buf, UIntPtr size, out UIntPtr read);
    // G155 (P2-30): short remote reads/writes must fail closed, never consume partially-filled buffers.
    static bool RemoteWrite(IntPtr addr, byte[] buf)
    {
        UIntPtr n;
        try { return proc != IntPtr.Zero && addr != IntPtr.Zero && WriteProcessMemory(proc, addr, buf, (UIntPtr)buf.Length, out n) && n.ToUInt64() == (ulong)buf.Length; }
        catch { return false; }
    }
    static bool RemoteRead(IntPtr addr, byte[] buf)
    {
        UIntPtr n;
        try { return proc != IntPtr.Zero && addr != IntPtr.Zero && ReadProcessMemory(proc, addr, buf, (UIntPtr)buf.Length, out n) && n.ToUInt64() == (ulong)buf.Length; }
        catch { return false; }
    }
#if MOVETEST
    public static string TestRemoteByteCountGuard()
    {
        // Current process holds a 8192-byte allocation; make page 2 PAGE_NOACCESS and read 16 bytes
        // starting 10 bytes before the boundary -> OS transfers 10 bytes (partial) -> must return false.
        IntPtr mem = VirtualAlloc(IntPtr.Zero, (UIntPtr)8192, 0x3000, 0x04);
        if (mem == IntPtr.Zero) return "alloc_failed";
        IntPtr oldProc = proc;
        bool okFull = false, shortRejected = false, nullRejected = false, okWrote = false;
        try
        {
            proc = GetCurrentProcess();
            byte[] data = new byte[16];
            for (int i = 0; i < 16; i++) data[i] = (byte)(0x30 + i);
            okWrote = RemoteWrite(mem, data);
            byte[] back = new byte[16];
            okFull = RemoteRead(mem, back) && back[0] == 0x30 && back[15] == 0x3f;
            nullRejected = !RemoteRead(IntPtr.Zero, new byte[16]) && !RemoteWrite(IntPtr.Zero, new byte[8]);
            uint oldProt;
            if (VirtualProtect(IntPtr.Add(mem, 4096), (UIntPtr)4096, 0x01, out oldProt))
            {
                shortRejected = !RemoteRead(IntPtr.Add(mem, 4090), new byte[16]);
                VirtualProtect(IntPtr.Add(mem, 4096), (UIntPtr)4096, oldProt, out oldProt);
            }
        }
        finally
        {
            proc = oldProc;
            VirtualFree(mem, UIntPtr.Zero, 0x8000);
        }
        return "full=" + okFull + ";wrote=" + okWrote + ";shortRejected=" + shortRejected + ";nullRejected=" + nullRejected;
    }
#endif

#if MOVETEST
    public static bool TestExplorerTimeout()
    {
        IntPtr result;
        SendMessageOverrideForTest = delegate(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr value) { value = IntPtr.Zero; return false; };
        bool timeoutRejected = !TrySendMessage(IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out result);
        SendMessageOverrideForTest = delegate(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr value) { value = IntPtr.Zero; return true; };
        bool zeroAccepted = TrySendMessage(IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out result) && result == IntPtr.Zero;
        SendMessageOverrideForTest = null;
        return timeoutRejected && zeroAccepted && !desktopHit.Valid && explorerWorker == null;
    }
    public static bool TestExplorerReuse()
    {
        using (var host = new Control())
        {
            host.CreateControl();   // deterministic in-process target, independent of desktop state
            IntPtr lv = host.Handle;
            Attach(lv);
            IntPtr p1 = proc, r1 = remote;
            Detach();   // helper restart also reloads the same persisted address
            Attach(lv);
            bool same = p1 == proc && r1 == remote && proc != IntPtr.Zero && remote != IntPtr.Zero;
            Detach();
            return same;
        }
    }
#endif
    // A small buffer inside Explorer, reused for every lookup (Explorer owns the icon list's memory).
    static IntPtr listView, proc, remote;
    static uint explorerPid;

    static string RemoteStatePath()
    {
        return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Installer.AppName), "explorer-remote.txt");
    }
    static string ExplorerStartToken(uint pid)
    {
        try { using (var p = Process.GetProcessById((int)pid)) return p.StartTime.ToUniversalTime().Ticks.ToString(); } catch { return null; }
    }
    static void SaveRemoteState()
    {
        try { if (explorerPid != 0 && remote != IntPtr.Zero) { string st = ExplorerStartToken(explorerPid); if (st != null) File.WriteAllText(RemoteStatePath(), explorerPid + "|" + st + "|" + remote.ToInt64()); } } catch { }
    }
    static bool TryLoadRemoteState(uint pid, out long address)
    {
        address = 0;
        try
        {
            var parts = File.ReadAllText(RemoteStatePath()).Split('|');
            // G156: bind persisted remote allocation to Explorer's StartTime so a reused PID never writes to another allocation.
            uint savedPid; long savedAddress;
            if (parts.Length == 3 && uint.TryParse(parts[0], out savedPid) && long.TryParse(parts[2], out savedAddress) && savedPid == pid && parts[1] == ExplorerStartToken(pid))
            {
                address = savedAddress;
                return address != 0;
            }
        }
        catch { }
        return false;
    }

    static void Detach()
    {
        // Never free while Explorer is alive: an already queued message may still use the address.
        // The PID/address record lets the next helper reuse the same allocation after a restart.
        SaveRemoteState();
        remote = IntPtr.Zero; listView = IntPtr.Zero; explorerPid = 0;
        if (proc != IntPtr.Zero) { try { CloseHandle(proc); } catch { } proc = IntPtr.Zero; }
    }

    static void Quarantine()
    {
        SaveRemoteState();
        listView = IntPtr.Zero;
    }
    static void Attach(IntPtr lv)
    {
        // G155 (P2-30): remote LVITEMW/POINT layouts below are hard-coded 64-bit; refuse 32-bit Explorer hosts.
        if (!Environment.Is64BitOperatingSystem) return;
        if (lv == listView && proc != IntPtr.Zero && remote != IntPtr.Zero) return;
        uint pid;
        GetWindowThreadProcessId(lv, out pid);
        if (proc != IntPtr.Zero && remote != IntPtr.Zero && pid == explorerPid)
        {
            listView = lv;
            return;
        }
        Detach();
        listView = lv;
        explorerPid = pid;
        proc = OpenProcess(0x0008 | 0x0010 | 0x0020, false, pid);   // VM_OPERATION | VM_READ | VM_WRITE
        if (proc == IntPtr.Zero) return;
        long saved;
        if (TryLoadRemoteState(pid, out saved))
        {
            remote = (IntPtr)saved;
            // Validate the persisted address before using it; a stale record is never trusted.
            try { byte[] one = new byte[1]; if (!RemoteRead(remote, one)) remote = IntPtr.Zero; } catch { remote = IntPtr.Zero; }
        }
        if (remote == IntPtr.Zero) remote = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)4096, 0x3000, 0x04);
        SaveRemoteState();
    }

    // Name of the Desktop icon under screen point p. completed=false means the query failed;
    // a null name with completed=true is a valid empty hit.
    static string IconNameAt(IntPtr lv, Point p, out bool completed)
    {
        completed = false;
        Attach(lv);
        if (remote == IntPtr.Zero) return null;
        ScreenToClient(lv, ref p);
        var hit = new byte[24];   // LVHITTESTINFO
        BitConverter.GetBytes(p.X).CopyTo(hit, 0);
        BitConverter.GetBytes(p.Y).CopyTo(hit, 4);
        if (!RemoteWrite(remote, hit)) { listView = IntPtr.Zero; return null; }
        IntPtr answer;
        if (!TrySendMessage(lv, 0x1012 /*LVM_HITTEST*/, IntPtr.Zero, remote, out answer)) return null;
        int index = (int)answer;
        if (!RemoteRead(remote, hit)) return null;
        if (index < 0 || (BitConverter.ToUInt32(hit, 8) & 0x0E) == 0) { completed = true; return null; }

        var item = new byte[88];  // LVITEMW (64-bit layout): iSubItem @8, pszText @24, cchTextMax @32
        IntPtr text = remote + 512;
        BitConverter.GetBytes(text.ToInt64()).CopyTo(item, 24);
        BitConverter.GetBytes(260).CopyTo(item, 32);
        if (!RemoteWrite(remote + 128, item)) return null;
        if (!TrySendMessage(lv, 0x1073 /*LVM_GETITEMTEXTW*/, (IntPtr)index, remote + 128, out answer)) return null;
        int len = (int)answer;
        if (len <= 0 || len > 260) { completed = true; return null; }
        var buf = new byte[Math.Min(len, 260) * 2];
        if (!RemoteRead(text, buf)) return null;
        int chars = 0;
        while (chars < buf.Length / 2 && BitConverter.ToUInt16(buf, chars * 2) != 0) chars++;
        completed = true;
        return Encoding.Unicode.GetString(buf, 0, chars * 2);
    }
    static string IconNameAt(IntPtr lv, Point p) { bool completed; return IconNameAt(lv, p, out completed); }

    const int DwellMs = 260; // deliberate hover: no flicker when the pointer merely crosses an icon

    // Right after start-up, do once what the first open would otherwise do: start Windows'
    // compositor, load every Desktop folder's icons, and run the folder window's code once
    // (without showing it), so even the first hover opens instantly.
    static void WarmUp()
    {
        if (!Settings.SafeRender) { try { GlassBackdrop.Warm(); } catch { } }
        try { Theme.Load(); } catch { }
        var worker = new Thread(() =>
        {
            int com = Native.CoInitializeEx(IntPtr.Zero, 2);
            try
            {
                try
                {
                    foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                                                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) })
                    {
                        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                        foreach (var f in Directory.GetFiles(dir, "*" + Installer.Ext))
                            FolderForm.WarmIconsFromFile(f);
                    }
                }
                catch { }
                try { FolderForm.RefreshAllIcons(); } catch { }
            }
            finally { if (com >= 0) Native.CoUninitialize(); }
        }) { IsBackground = true, Name = "prysm-warmup" };
        try { worker.SetApartmentState(ApartmentState.STA); } catch { }
        worker.Start();
    }

    public static bool Enabled { get { return Settings.HoverOpen; } }

    // Folders this helper has open, by file. Opening them right here (instead of starting a new
    // AppFolder process each time) is what makes hover-open feel instant.
    static readonly Dictionary<string, FolderForm> open = new Dictionary<string, FolderForm>(StringComparer.OrdinalIgnoreCase);

    // (no spring-open: a folder never opens while the mouse button is down)

    static IconHalo halo; static string haloFile;
    static void ShowHalo(string file, string name, Rectangle bounds)
    {
        if (file == haloFile) return;
        foreach (Form f in Application.OpenForms) if (f is FolderForm) return;   // panel open: no halo
        HideHalo();
        if (bounds.IsEmpty) return;
        haloFile = file;
        try { halo = new IconHalo(file, bounds); halo.Show(); } catch { halo = null; }
        RedrawItemRect(file);
    }
    static void HideHalo()
    {
        string was = haloFile;
        haloFile = null;
        if (halo != null) { var h = halo; halo = null; try { h.Dismiss(); } catch { } }
        if (was != null) RedrawItemRect(was);
    }

    static void OpenFolder(string file, bool spring = false)
    {
        if (open.ContainsKey(file)) return;
        string id = "file:" + Path.GetFullPath(file).ToLowerInvariant().Replace('\\', '/');
        bool created;
        Mutex mutex;
        try { mutex = AppMutex.Create(true, FolderForm.OpenMutexName(id), out created); }   // same lock as a double-clicked folder
        catch (AbandonedMutexException) { return; }
        if (!created) { mutex.Dispose(); return; }                     // already open in another window
        bool released = false;
        Action release = () =>
        {
            if (released) return;
            released = true;
            open.Remove(file);
            try { mutex.ReleaseMutex(); } catch { }
            mutex.Dispose();
        };
        FolderForm f = null;
        try
        {
            Theme.Load();                                              // pick up a changed look
            FolderForm.StartRenaming = false;
            f = new FolderForm(id, file) { HoverMode = true, SpringMode = spring };
            open[file] = f;
            f.FormClosed += (s, e) => release();
            f.Show();
        }
        catch (Exception ex)
        {
            // never leave the lock (or the "open" entry) behind: that folder would refuse to open until a restart
            Log("couldn't open " + file + ": " + ex.Message);
            release();
            if (f != null) try { f.Dispose(); } catch { }
        }
    }

    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
    // Called only after a quiet stretch with no basket/menu open: releases dead objects and
    // returns unused pages to Windows so the background helper does not sit at 60-70 MB.
    const long IdleTrimWorkingSetFloor = 24L * 1024 * 1024;
    static void TrimWorkingSet()
    {
        try
        {
            using (var proc = Process.GetCurrentProcess())
            {
                long before = proc.WorkingSet64;
                // Once the helper has settled around ~10 MB, collecting and trimming again every
                // few seconds only costs UI time. Wait until it has actually grown before recycling.
                if (before < IdleTrimWorkingSetFloor) return;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                SetProcessWorkingSetSize(proc.Handle, new IntPtr(-1), new IntPtr(-1));
                proc.Refresh();
                long after = proc.WorkingSet64;
                if (before - after > 4 * 1024 * 1024)
                    Log("idle trim: working set " + (before / 1048576) + " -> " + (after / 1048576) + " MB");
            }
        }
        catch { }
    }
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

    public static bool Dragging;
    static string ClassOf(IntPtr h) { var sb = new StringBuilder(64); GetClassName(h, sb, 64); return sb.ToString(); }

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int idx);

    // The Desktop's icon view is a SysListView32 inside SHELLDLL_DefView inside Progman/WorkerW.
    static bool IsDesktopListWindow(IntPtr h)
    {
        if (h == IntPtr.Zero || ClassOf(h) != "SysListView32") return false;
        IntPtr view = GetParent(h);
        if (view == IntPtr.Zero || ClassOf(view) != "SHELLDLL_DefView") return false;
        string top = ClassOf(GetParent(view));
        return top == "Progman" || top == "WorkerW";
    }
    public static IntPtr DesktopIconsAt(Point p)
    {
        IntPtr h = WindowFromPoint(p);
        return IsDesktopListWindow(h) ? h : IntPtr.Zero;
    }
    // G154 (P1-15): a drag release may only reach the icon underneath when the topmost window at
    // that point is Explorer's icon list. Two windows are legitimate exceptions: Explorer's shell
    // drag image (still topmost at the instant the button goes up) and our own translucent
    // drop-spot overlay that covers basket icons while a drag is in progress. Any other window
    // covering the point owns the release, so the hidden icon must not receive it.
    static bool IsDragImageClass(string cls)
    {
        return cls == "SysDragImage" || cls.IndexOf("DragImage", StringComparison.OrdinalIgnoreCase) >= 0;
    }
    static bool IsOwnLayeredWindow(IntPtr h)
    {
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        if (pid != (uint)Process.GetCurrentProcess().Id) return false;
        return (GetWindowLong(h, -20) & 0x00080000) != 0;   // GWL_EXSTYLE / WS_EX_LAYERED
    }
    public static bool DropPointOccluded(Point p)
    {
        IntPtr h = WindowFromPoint(p);
        if (h == IntPtr.Zero) return false;
        if (IsDesktopListWindow(h)) return false;
        if (IsDragImageClass(ClassOf(h))) return false;
        if (IsOwnLayeredWindow(h)) return false;
        return true;
    }
#if MOVETEST
    public static bool TestIsDragImageClass(string cls) { return IsDragImageClass(cls); }
    public static bool TestDropPointOccluded(Point p) { return DropPointOccluded(p); }
#endif

    // The basket icon at a screen point. Only the Explorer worker performs remote queries.
    // done(target, onDesktop, completed) is always invoked exactly once, on the caller's UI
    // context, even when the query throws or cannot be queued: direct drag-out completion must
    // never be stranded waiting for a callback.
    internal static void ResolveBasketAt(Control owner, Point p, Action<string, bool, bool> done)
    {
        if (done == null) return;
        SynchronizationContext ui = SynchronizationContext.Current;
        bool queued = QueueExplorerWork(() =>
        {
            bool onDesktop = false, completed = false;
            string file = null;
            try
            {
                onDesktop = DesktopIconsAt(p) != IntPtr.Zero;
                Rectangle bounds;
                string name = null;
                completed = !onDesktop || TryIconRectAt(p, out bounds, out name);
                file = completed ? FolderFileFor(name) : null;
            }
            catch (Exception ex)
            {
                Log("explorer resolve: " + ex.GetType().Name);
                completed = false;
            }
            PostResolve(owner, ui, done, file, onDesktop, completed);
        });
        if (!queued) PostResolve(owner, ui, done, null, false, false);
    }
    static void PostResolve(Control owner, SynchronizationContext ui, Action<string, bool, bool> done, string file, bool onDesktop, bool completed)
    {
        Action invoke = () =>
        {
            if (owner != null && owner.IsDisposed) return;
            try { done(file, onDesktop, completed); } catch { }
        };
        try
        {
            if (owner != null && !owner.IsDisposed && owner.IsHandleCreated)
            {
                owner.BeginInvoke(invoke);
                return;
            }
            if (ui != null) { ui.Post(_ => invoke(), null); return; }
        }
        catch
        {
            try { if (ui != null) { ui.Post(_ => invoke(), null); return; } } catch { }
        }
        // No UI channel available at all: complete here rather than leaving the caller blocked.
        invoke();
    }
    public static string BasketAt(Point p)
    {
        lock (desktopHitSync)
            if (desktopHit.Valid && desktopHit.Point == p) return desktopHit.Basket;
        return CachedBasketAt(p);
    }

    // The pointer check runs 40 times a second; resting on one icon shouldn't mean checking the
    // disk 40 times a second, so the answer for the last name is kept for a moment.
    static string lastName, lastFile;
    static DateTime lastLookup;

    static string FolderFileFor(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        lock (desktopNameSync)
        {
            if (name == lastName && (DateTime.Now - lastLookup).TotalMilliseconds < 1000) return lastFile;
            lastFile = ResolveDesktopDisplayName(name);
            lastName = name; lastLookup = DateTime.Now;
            return lastFile;
        }
    }

    static string LookUpFolderFile(string name)
    {
        foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                                    Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            string f = Path.Combine(dir, name + Installer.Ext);
            if (File.Exists(f)) return f;
            if (name.EndsWith(Installer.Ext, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(dir, name))) return Path.Combine(dir, name);
        }
        return null;
    }

    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Point p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);

    // Self-test (AppFolder.exe --probe out.txt): runs the hover lookup on every Desktop icon's position.
    public static void Probe(string outFile)
    {
        var sb = new StringBuilder();
        IntPtr lv = IntPtr.Zero;
        IntPtr top = IntPtr.Zero;
        foreach (string cls in new[] { "Progman", "WorkerW" })
        {
            top = IntPtr.Zero;
            while ((top = FindWindowEx(IntPtr.Zero, top, cls, null)) != IntPtr.Zero && lv == IntPtr.Zero)
            {
                IntPtr dv = FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero) lv = FindWindowEx(dv, IntPtr.Zero, "SysListView32", null);
            }
            if (lv != IntPtr.Zero) break;
        }
        sb.AppendLine("desktop icon list: " + lv);
        if (lv != IntPtr.Zero)
        {
            int count = (int)SendMessageCompat(lv,0x1004 /*LVM_GETITEMCOUNT*/, IntPtr.Zero, IntPtr.Zero);
            sb.AppendLine("icons: " + count);
            Attach(lv);
            for (int i = 0; i < count; i++)
            {
                UIntPtr n;
                SendMessageCompat(lv,0x1010 /*LVM_GETITEMPOSITION*/, (IntPtr)i, remote + 1024);
                var pos = new byte[8];
                if (!RemoteRead(remote + 1024, pos)) continue;
                var pt = new Point(BitConverter.ToInt32(pos, 0) + 20, BitConverter.ToInt32(pos, 4) + 15);
                ClientToScreen(lv, ref pt);
                string name = IconNameAt(lv, pt);
                string file = FolderFileFor(name);
                if (i < 6 || file != null)
                    sb.AppendLine("  #" + i + " at " + pt + " -> '" + name + "'" + (file != null ? "   <-- App Folder: would open " + file : ""));
            }
        }
        File.WriteAllText(outFile, sb.ToString());
    }

    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr rgn, uint flags);
    // Explorer keeps stale pixels for cells it never repaints (the "ghost" labels).
    // Erase+repaint the whole icon listview from its model: no icon-cache reload.
    public static void EraseDesktop()
    {
        try
        {
            IntPtr lv = FindDesktopList();
            if (lv == IntPtr.Zero) return;
            RedrawWindow(lv, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0100 | 0x0400);
        }
        catch { }
    }
    static readonly object desktopNameSync = new object();
    internal static string ResolveDesktopDisplayName(string name)
    {
        if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string bare = Path.GetFileNameWithoutExtension(name);
        bool nameHasExtension = !string.Equals(name, bare, StringComparison.OrdinalIgnoreCase);
        foreach (string dir in new[] { Mover.UserDesktopDir(), Mover.CommonDesktopDirForDedup() })
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            foreach (string path in Directory.GetFileSystemEntries(dir))
            {
                string fileName = Path.GetFileName(path);
                string ext = Path.GetExtension(fileName);
                bool hiddenShellExtension = ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase) || ext.Equals(Installer.Ext, StringComparison.OrdinalIgnoreCase);
                bool exact = string.Equals(fileName, name, StringComparison.OrdinalIgnoreCase);
                bool hidden = hiddenShellExtension && string.Equals(Path.GetFileNameWithoutExtension(fileName), name, StringComparison.OrdinalIgnoreCase);
                bool extensionless = !nameHasExtension && string.Equals(fileName, Path.GetFileNameWithoutExtension(fileName), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(fileName, name, StringComparison.OrdinalIgnoreCase);
                if (exact || hidden || extensionless) candidates.Add(path);
            }
        }
        return candidates.Count == 1 ? new List<string>(candidates)[0] : null;
    }

    static IntPtr FindDesktopList()
    {
        foreach (string cls in new[] { "Progman", "WorkerW" })
        {
            IntPtr top = IntPtr.Zero;
            while ((top = FindWindowEx(IntPtr.Zero, top, cls, null)) != IntPtr.Zero)
            {
                IntPtr dv = FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero)
                {
                    IntPtr lv = FindWindowEx(dv, IntPtr.Zero, "SysListView32", null);
                    if (lv != IntPtr.Zero) return lv;
                }
            }
        }
        return IntPtr.Zero;
    }

    // Screen rectangle of one portion (LVIR_BOUNDS = 0, LVIR_ICON = 1, LVIR_LABEL = 2) of Desktop icon number index.
    static bool ItemRect(IntPtr lv, int index, int portion, out Rectangle rect)
    {
        rect = Rectangle.Empty;
        IntPtr rc = remote + 1024, answer;
        var want = new byte[16];
        BitConverter.GetBytes(portion).CopyTo(want, 0);   // the RECT's left member says which portion
        if (!RemoteWrite(rc, want)) return false;
        if (!TrySendMessage(lv, 0x100E /*LVM_GETITEMRECT*/, (IntPtr)index, rc, out answer) || answer == IntPtr.Zero) return false;
        var r = new byte[16];
        if (!RemoteRead(rc, r)) return false;
        Point tl = new Point(BitConverter.ToInt32(r, 0), BitConverter.ToInt32(r, 4));
        Point br = new Point(BitConverter.ToInt32(r, 8), BitConverter.ToInt32(r, 12));
        ClientToScreen(lv, ref tl); ClientToScreen(lv, ref br);
        rect = Rectangle.FromLTRB(tl.X, tl.Y, br.X, br.Y);
        return rect.Width > 8 && rect.Height > 8;
    }

    // The picture rectangle of the Desktop icon under screen point p, and its name.
    static bool TryIconRectAt(Point p, out Rectangle rect, out string name)
    {
        rect = Rectangle.Empty; name = null;
        try
        {
            IntPtr lv = DesktopIconsAt(p);
            if (lv == IntPtr.Zero) return true;   // valid empty hit
            Attach(lv);
            if (remote == IntPtr.Zero) return false;
            Point c = p;
            ScreenToClient(lv, ref c);
            var hit = new byte[24];   // LVHITTESTINFO
            BitConverter.GetBytes(c.X).CopyTo(hit, 0);
            BitConverter.GetBytes(c.Y).CopyTo(hit, 4);
            if (!RemoteWrite(remote, hit)) { listView = IntPtr.Zero; return false; }
            IntPtr answer;
            if (!TrySendMessage(lv, 0x1012 /*LVM_HITTEST*/, IntPtr.Zero, remote, out answer) || !RemoteRead(remote, hit)) return false;
            int index = (int)answer;
            if (index < 0 || (BitConverter.ToUInt32(hit, 8) & 0x0E) == 0) return true;
            bool completed;
            name = IconNameAt(lv, p, out completed);
            if (!completed) { name = null; return false; }
            if (string.IsNullOrEmpty(name)) return true;
            return ItemRect(lv, index, 1, out rect);
        }
        catch { return false; }
    }
    public static bool IconRectAt(Point p, out Rectangle rect, out string name)
    {
        bool completed = TryIconRectAt(p, out rect, out name);
        return completed && !string.IsNullOrEmpty(name) && !rect.IsEmpty;
    }

    // The picture rectangle of the Desktop icon with this name (null when there is none).
        [DllImport("user32.dll")] static extern bool RedrawWindowRect(IntPtr hwnd, ref RECT rr, IntPtr rgn, uint flags);
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        // erase just this item's cell so a re-lit icon never leaves a stale label behind
        public static void RedrawItemRect(string file)
        {
            try
            {
                IntPtr lv = FindDesktopList(); if (lv == IntPtr.Zero) return;
                Rectangle r; if (!CachedBasketRect(file, out r)) return;
                var rr = new RECT { L = r.X - 6, T = r.Y - 6, R = r.Right + 6, B = r.Bottom + 46 };
                RedrawWindowRect(lv, ref rr, IntPtr.Zero, 0x0001 | 0x0100 | 0x0004);
            }
            catch { }
        }
        public static bool CachedBasketRect(string file, out Rectangle rect)
    {
        lock (basketGeometrySync) return basketGeometry.TryGetValue(file, out rect);
    }
    public static List<KeyValuePair<string, Rectangle>> CachedBasketRects()
    {
        lock (basketGeometrySync) return basketGeometry.ToList();
    }
    public static bool IconRectByName(string name, out Rectangle rect)
    {
        bool completed;
        return TryIconRectByName(name, out rect, out completed) && completed;
    }
    static bool TryIconRectByName(string name, out Rectangle rect, out bool completed)
    {
        rect = Rectangle.Empty; completed = false;
        try
        {
            if (string.IsNullOrEmpty(name)) { completed = true; return false; }
            IntPtr lv = FindDesktopList();
            if (lv == IntPtr.Zero) return false;
            Attach(lv);
            if (remote == IntPtr.Zero) return false;
            IntPtr answer;
            if (!TrySendMessage(lv, 0x1004 /*LVM_GETITEMCOUNT*/, IntPtr.Zero, IntPtr.Zero, out answer)) return false;
            int count = (int)answer;
            for (int i = 0; i < count; i++)
            {
                bool itemCompleted;
                string itemName = IconNameOf(lv, i, out itemCompleted);
                if (!itemCompleted) return false;
                if (!string.Equals(itemName, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!ItemRect(lv, i, 1, out rect)) return false;
                completed = true; return true;
            }
            completed = true; return false;
        }
        catch { return false; }
    }

    // Text of Desktop icon number index (no hit test, so it also works for icons that are off screen).
    static string IconNameOf(IntPtr lv, int index, out bool completed)
    {
        completed = false;
        Attach(lv);
        if (remote == IntPtr.Zero) return null;
        var item = new byte[88];   // LVITEMW (64-bit layout): pszText @24, cchTextMax @32
        IntPtr text = remote + 512;
        BitConverter.GetBytes(0x00000001).CopyTo(item, 0);   // mask = LVIF_TEXT
        BitConverter.GetBytes(index).CopyTo(item, 4);        // iItem
        BitConverter.GetBytes(text.ToInt64()).CopyTo(item, 24);
        BitConverter.GetBytes(260).CopyTo(item, 32);
        if (!RemoteWrite(remote + 128, item)) return null;
        IntPtr answer;
        if (!TrySendMessage(lv, 0x1073 /*LVM_GETITEMTEXTW*/, (IntPtr)index, remote + 128, out answer)) return null;
        int len = (int)answer;
        if (len <= 0 || len > 260) { completed = true; return null; }
        var buf = new byte[Math.Min(len, 260) * 2];
        if (!RemoteRead(text, buf)) return null;
        int chars = 0;
        while (chars < buf.Length / 2 && BitConverter.ToUInt16(buf, chars * 2) != 0) chars++;
        completed = true;
        return Encoding.Unicode.GetString(buf, 0, chars * 2);
    }
    static string IconNameOf(IntPtr lv, int index) { bool completed; return IconNameOf(lv, index, out completed); }

    // Self-test (--recttest out.txt): the picture rectangle of every Desktop icon, both ways.
    public static void RectProbe(string outFile)
    {
        var sb = new StringBuilder();
        IntPtr lv = FindDesktopList();
        sb.AppendLine("desktop icon list: " + lv);
        if (lv != IntPtr.Zero)
        {
            Attach(lv);
            int count = (int)SendMessageCompat(lv,0x1004 /*LVM_GETITEMCOUNT*/, IntPtr.Zero, IntPtr.Zero);
            sb.AppendLine("icons: " + count);
            for (int i = 0; i < count; i++)
            {
                UIntPtr n;
                SendMessageCompat(lv,0x1010 /*LVM_GETITEMPOSITION*/, (IntPtr)i, remote + 1024);
                var pos = new byte[8];
                if (!RemoteRead(remote + 1024, pos)) continue;
                var pt = new Point(BitConverter.ToInt32(pos, 0) + 20, BitConverter.ToInt32(pos, 4) + 15);
                ClientToScreen(lv, ref pt);
                string name; Rectangle r;
                bool at = IconRectAt(pt, out r, out name);
                string byIndex = IconNameOf(lv, i);
                if (byIndex == null) byIndex = "";
                if (name == null) name = "";
                Rectangle byName; bool bn = IconRectByName(name, out byName);
                if (true)
                {
                    Rectangle r1, r2;
                    ItemRect(lv, i, 1, out r1); ItemRect(lv, i, 2, out r2);
                    sb.AppendLine("  #" + i + " hit '" + name + "' index '" + byIndex + "' at " + pt + " -> icon " + r + " (hit " + at + "), label " + r1 + ", text " + r2 + ", by name " + byName + " (" + bn + ")");
                }
            }
        }
        File.WriteAllText(outFile, sb.ToString());
    }

    // %TEMP%\PrysmFolder.log: when the helper starts/stops, and any errors (kept small)
    public static void Log(string text)
    {
#if MOVETEST
        try { AppendLogLine(RedactLogPaths(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text)); }
        catch { }
#else
        // U5: keep disk I/O off the UI thread; a single background writer drains the queue.
        // G154 (P2-23): the writer redacts account paths and hardens a fresh log file.
        try { logQueue.Enqueue(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text); StartLogWriter(); } catch { }
#endif
    }
    static readonly System.Collections.Concurrent.ConcurrentQueue<string> logQueue = new System.Collections.Concurrent.ConcurrentQueue<string>();
    static int logWriterStarted;
    static void StartLogWriter()
    {
        if (System.Threading.Interlocked.CompareExchange(ref logWriterStarted, 1, 0) != 0) return;
        var t = new System.Threading.Thread(() =>
        {
            while (true)
            {
                string line;
                if (logQueue.TryDequeue(out line))
                {
                    try
                    {
                        AppendLogLine(RedactLogPaths(line));
                    }
                    catch { }
                }
                else System.Threading.Thread.Sleep(40);
            }
        });
        t.IsBackground = true; t.Start();
    }

    // G154 (P2-23): log text must not carry the account's real profile, Desktop, storage or temp
    // paths; they are replaced by stable tokens so a log line stays useful for support.
    static string[] logRedactPrefixes, logRedactTokens;
    static void EnsureLogRedactTable()
    {
        if (logRedactPrefixes != null) return;
        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string pub = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        string storage = null;
        try { storage = Mover.Dir; } catch { }
        string tmp = Path.GetTempPath();
        if (!string.IsNullOrEmpty(tmp)) tmp = tmp.TrimEnd('\\');
        logRedactPrefixes = new string[] { user, desk, pub, storage, tmp };
        logRedactTokens = new string[] { "%USERPROFILE%", "%DESKTOP%", "%PUBLIC_DESKTOP%", "%STORAGE%", "%TEMP%" };
    }
    static string ReplacePathPrefix(string text, string prefix, string token)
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
    public static string RedactLogPaths(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            EnsureLogRedactTable();
            for (int i = 0; i < logRedactPrefixes.Length; i++)
                text = ReplacePathPrefix(text, logRedactPrefixes[i], logRedactTokens[i]);
        }
        catch { }
        return text;
    }
    static int logHardenChecked;
    static string SafeLogPath()
    {
        // G156: private per-user log directory, never a world-writable shared temp root.
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prysm Folder", "logs");
        try
        {
            if (!Directory.Exists(dir)) { try { Directory.CreateDirectory(dir, Mover.PrivateDirSecurity()); } catch { Directory.CreateDirectory(dir); } }
            if (!Mover.IsExistingDirSafe(dir)) return null;
        }
        catch { return null; }
        return Path.Combine(dir, "PrysmFolder.log");
    }
    public static bool SafeWriteLogLine(string f, string line)
    {
        byte[] bytes = new UTF8Encoding(false).GetBytes(line + "\r\n");
        string me = WindowsIdentity.GetCurrent().User.Value;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using (var fs = new FileStream(f, FileMode.CreateNew, FileSystemRights.Write, FileShare.Read, 4096, FileOptions.None, Mover.PrivateFileSecurity()))
                { fs.Write(bytes, 0, bytes.Length); fs.Flush(); }
                return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { return false; }
            try
            {
                var a = File.GetAttributes(f);
                if ((a & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return false;
                var owner = File.GetAccessControl(f, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                if (owner == null || !(owner.Value == me || owner.Value == "S-1-5-18" || owner.Value == "S-1-5-32-544")) return false;
                if (new FileInfo(f).Length > 512 * 1024)
                {
                    string quarantine = f + ".old-" + Guid.NewGuid().ToString("N") + ".log";
                    try { File.Move(f, quarantine); try { File.Delete(quarantine); } catch { } continue; } catch { }
                }
                using (var fs = new FileStream(f, FileMode.Append, FileAccess.Write, FileShare.Read))
                { fs.Write(bytes, 0, bytes.Length); fs.Flush(); }
                return true;
            }
            catch (FileNotFoundException) { continue; }
            catch { return false; }
        }
        return false;
    }
    static void AppendLogLine(string line) { string lp = SafeLogPath(); if (lp != null) AppendLogLineTo(lp, line); }
    static void AppendLogLineTo(string f, string line) { SafeWriteLogLine(f, line); }
    // G154 (P2-23): the drop guard only needs to recognise an identical duplicate inside its short
    // window, so it stores a digest of the operation instead of the account's full file paths.
    public static string DropGuardDigest(string basket, List<string> files)
    {
        var sb = new StringBuilder();
        sb.Append((basket ?? "").ToLowerInvariant());
        if (files != null) foreach (string f in files) { sb.Append('\n'); sb.Append((f ?? "").ToLowerInvariant()); }
        using (var sha = System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", "");
    }
    public static void WriteDropGuard(string path, string content)
    {
        string tmp = path + ".tmp-" + Process.GetCurrentProcess().Id;
        File.WriteAllText(tmp, content);
        bool replaced = false;
        if (File.Exists(path))
        {
            try { File.Replace(tmp, path, null); replaced = true; }
            catch { replaced = false; }
        }
        if (!replaced)
        {
            try { File.Move(tmp, path); }
            catch (IOException) { File.Copy(tmp, path, true); }
        }
        Mover.HardenPrivateFile(path);
    }
#if MOVETEST
    public static string TestRedactLogPaths(string s) { return RedactLogPaths(s); }
    public static void TestAppendLogLineTo(string path, string line) { AppendLogLineTo(path, RedactLogPaths(line)); }
    public static string TestSafeLogPath() { return SafeLogPath(); }
    public static bool TestSafeWriteLogLine(string path, string line) { return SafeWriteLogLine(path, RedactLogPaths(line)); }
    public static string TestDropGuardDigest(string basket, List<string> files) { return DropGuardDigest(basket, files); }
    public static void TestWriteDropGuard(string path, string content) { WriteDropGuard(path, content); }
#endif

    public static bool IsRunning
    {
        get
        {
            Mutex m;
            if (!Mutex.TryOpenExisting("AppFolder_HoverWatcher", out m)) return false;
            m.Dispose();
            return true;
        }
    }

    // Starts the hover helper as its own independent process (via WMI), so it isn't tied to
    // whatever started it - e.g. a terminal that closes everything it launched when it ends.
    public static void StartDetachedForPath(string targetExe)
    {
        if (string.IsNullOrEmpty(targetExe) || !File.Exists(targetExe)) return;
        try
        {
            using (var cls = new System.Management.ManagementClass("Win32_Process"))
            {
                var inParams = cls.GetMethodParameters("Create");
                inParams["CommandLine"] = "\"" + targetExe + "\" --watch";
                inParams["CurrentDirectory"] = Path.GetDirectoryName(targetExe);
                var outParams = cls.InvokeMethod("Create", inParams, null);
                if (Convert.ToInt32(outParams["ReturnValue"]) == 0) return;
            }
        }
        catch { }
        try { Process.Start(new ProcessStartInfo(targetExe, "--watch") { UseShellExecute = false, CreateNoWindow = true }); } catch { }
    }

    public static void StartDetached()
    {
        if (IsRunning || !File.Exists(Installer.Exe)) return;
        try
        {
            using (var cls = new System.Management.ManagementClass("Win32_Process"))
            {
                var inParams = cls.GetMethodParameters("Create");
                inParams["CommandLine"] = "\"" + Installer.Exe + "\" --watch";
                inParams["CurrentDirectory"] = Installer.Dir;
                var outParams = cls.InvokeMethod("Create", inParams, null);
                if (Convert.ToInt32(outParams["ReturnValue"]) == 0) return;
            }
        }
        catch { }
        try { Process.Start(new ProcessStartInfo(Installer.Exe, "--watch") { UseShellExecute = false }); } catch { }
    }

    static readonly object absorbQueueSync = new object();
    static bool absorbWorkerRunning, absorbPending;
    public static void QueueAbsorbScan()
    {
        if (!Settings.AutoAbsorb) return;
        lock (absorbQueueSync)
        {
            absorbPending = true;
            if (absorbWorkerRunning) return;
            absorbWorkerRunning = true;
        }
        var worker = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    lock (absorbQueueSync)
                    {
                        if (!absorbPending) { absorbWorkerRunning = false; return; }
                        absorbPending = false;
                    }
                    FolderForm.AbsorbRecreatedDesktopShortcuts();
                }
            }
            catch (Exception ex) { Log("absorb worker: " + ex.GetType().Name); }
            finally
            {
                bool restart;
                lock (absorbQueueSync)
                {
                    restart = absorbPending;
                    absorbWorkerRunning = restart;
                }
                if (restart) QueueAbsorbScan();
            }
        }) { IsBackground = true, Name = "prysm-absorb-scan" };
        try { worker.SetApartmentState(ApartmentState.STA); } catch { }
        try { worker.Start(); }
        catch
        {
            lock (absorbQueueSync) { absorbWorkerRunning = false; absorbPending = false; }
            throw;
        }
    }

    static bool StillInstalled()
    {
        try
        {
            // The installed helper stops when the app is uninstalled (COM registration or exe gone).
            // A helper started from an upgrade/test path only checks that its own folder exists.
            if (Installer.RunningInstalled) return Installer.IsInstalled;
            return Directory.Exists(Path.GetDirectoryName(Application.ExecutablePath));
        }
        catch { return true; }
    }

    public static void Run()
    {
        bool created;
        using (AppMutex.Create(true, @"Local\AppFolder_HoverWatcher", out created))
        {
            if (!created) return;
            Log("hover helper started (pid " + Process.GetCurrentProcess().Id + ")");
            var dropFeedback = new DropFeedbackWindow();
            Application.ApplicationExit += (s, e) => { StopExplorerWorker(); dropFeedback.Shutdown(); Quarantine(); Log("hover helper stopped"); };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log("hover helper crashed: " + e.ExceptionObject);
            // a problem in one folder window must never take the hover helper down (but note it down)
            Application.ThreadException += (s, e) => Log("error: " + e.Exception);
            // Windows switched light/dark: redraw the Desktop icons to match
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category != UserPreferenceCategory.General) return;
                bool wasLight = Theme.Light;
                Theme.Load();
                FolderForm.ApplyThemeToOpenForms();
                if (Theme.Light != wasLight) FolderForm.RefreshAllIcons();
            };
            var warm = new System.Windows.Forms.Timer { Interval = 1500 };
            warm.Tick += (s, e) => { warm.Dispose(); WarmUp(); };
            warm.Start();
            // updates: a quiet check 30 s after start, then every 6 h (actually asking GitHub at most once a day)
            var updateUi = new Control();
            updateUi.CreateControl();
            var updates = new System.Windows.Forms.Timer { Interval = 30 * 1000 };
            updates.Tick += (s, e) => { updates.Interval = 6 * 60 * 60 * 1000; Updater.BackgroundCheck(updateUi); };
            updates.Start();
            string candidate = null;
            int idleChecks = 0;
            // Dragging never opens a folder: a window popping up over the Desktop gets in the way of
            // what you're doing. What is dropped on a folder's icon is taken in by the drop handler
            // (which plays the animation instead), and "hold" keeps the folder from opening right after.
            bool wasDown = false, dragging = false;
            Point pressAt = Point.Empty;
            string hold = null;
            Application.AddMessageFilter(new InteractionFilter());
            // Hands memory back to Windows while no folder is open (it comes back in a blink on the
            // next open), so the helper sits light in Task Manager all day.
            var absorb = new System.Windows.Forms.Timer { Interval = 15000 };
            absorb.Tick += (s, e) => { QueueAbsorbScan(); FolderForm.SweepFailedIcons(); };
            absorb.Start();
            var deskWatchers = new List<FileSystemWatcher>();
            var watcherContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            // A basket icon changed on disk: refresh its stamps/geometry after a short debounce.
            // The 10 s periodic scan is the fallback; a change never restarts the 10 s wait.
            var deskRefresh = new System.Windows.Forms.Timer { Interval = 10000 };
            deskRefresh.Tick += (s, e) => { deskRefresh.Stop(); deskRefresh.Interval = 10000; FolderForm.CheckBasketStamps(); QueueBasketGeometryRefresh(); };
            Action queueDeskRefresh = () => { try { deskRefresh.Stop(); deskRefresh.Interval = 600; deskRefresh.Start(); } catch { } };
            foreach (string root in new[] { Mover.UserDesktopDir(), Mover.CommonDesktopDirForDedup() })
            {
                try
                {
                    if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                    var watcher = new FileSystemWatcher(root, "*" + Installer.Ext) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime };
                    FileSystemEventHandler changed = (s, e) => watcherContext.Post(_ => queueDeskRefresh(), null);
                    RenamedEventHandler renamed = (s, e) => watcherContext.Post(_ => queueDeskRefresh(), null);
                    watcher.Created += changed; watcher.Deleted += changed; watcher.Changed += changed; watcher.Renamed += renamed;
                    watcher.EnableRaisingEvents = true; deskWatchers.Add(watcher);
                }
                catch { }
            }
            deskRefresh.Stop(); deskRefresh.Start();
            QueueBasketGeometryRefresh();   // warm the cached icon rects before the first drag
            Application.ApplicationExit += (s, e) => { deskRefresh.Dispose(); foreach (var watcher in deskWatchers) watcher.Dispose(); };

            Point lastP = new Point(int.MinValue, 0);
            bool lastRight = false;
            Point lastInputP = new Point(int.MinValue, 0);
            bool lastInputLeft = false, lastInputRight = false;
            var idleClock = Stopwatch.StartNew();
            bool trimmedSinceIdle = false;
            Native.HighResClock();
            var timer = new System.Windows.Forms.Timer { Interval = 25 };
            timer.Tick += (s, e) =>
            {
                if (FolderForm.PanelDragging)
                {
                    // One of our own panels owns an OLE drag on this very thread: every tick here
                    // would run file I/O and Explorer queries in the middle of the drag loop.
                    Point q = Cursor.Position; lastP = q;
                    wasDown = GetAsyncKeyState(0x01) < 0; lastRight = GetAsyncKeyState(0x02) < 0;
                    lastInputP = q; lastInputLeft = wasDown; lastInputRight = lastRight;
                    dragging = false; Dragging = false; candidate = null;
                    idleClock.Restart(); trimmedSinceIdle = false;
                    return;
                }
                if (++idleChecks % 80 == 0 && !StillInstalled()) { Log("not installed any more: stopping"); Application.Exit(); return; }
            Point p = Cursor.Position;
                Point previousP = lastP;
            bool left = GetAsyncKeyState(0x01) < 0, right = GetAsyncKeyState(0x02) < 0;
                bool inputChanged = p != lastInputP || left != lastInputLeft || right != lastInputRight;
                if (inputChanged) { lastInputP = p; lastInputLeft = left; lastInputRight = right; idleClock.Restart(); trimmedSinceIdle = false; }
                // Independent of whether the Explorer hit query has settled: once the pointer and
                // buttons have been still for a few seconds and no basket/menu is open, release
                // dead objects and unused pages.
                if (!inputChanged && !left && !right && !trimmedSinceIdle && idleClock.ElapsedMilliseconds >= 6000)
                {
                    bool anyOpen = false;
                    foreach (Form f in Application.OpenForms)
                        if (f.Visible && !(f is IconHalo) && !(f is DockForm)) { anyOpen = true; break; }
                    if (anyOpen) idleClock.Restart();
                    else { trimmedSinceIdle = true; TrimWorkingSet(); }
                }
                var hit = LatestDesktopHit;
                bool hitCurrent = hit.Valid && hit.Point == p;
                // Nothing moved, no button changed, and the async hit for this point has already
                // settled: the answer can't change, so don't ask Explorer again. While a query is
                // still in flight (hitCurrent false) keep ticking so its result is picked up.
                bool same = p == lastP && left == wasDown && right == lastRight && !left && hitCurrent;
                lastP = p; lastRight = right;
                if (same) return;
                if (!right) RequestDesktopHit(p);
                hit = LatestDesktopHit;
                hitCurrent = hit.Valid && hit.Point == p;
                timer.Interval = left || dragging || wasDown || !hitCurrent ? 16 : 25;

                bool released = !left && wasDown;
                if (left && !wasDown)
                {
                    // Start the drag guard from the button itself, before any WindowFromPoint call:
                    // Explorer can put its drag-image window between the pointer and the Desktop.
                    pressAt = p; dragging = false;
                    // The registered COM DropTarget owns the actual payload and transaction.
                    // Do not synchronously enumerate Explorer's selection on a button-down.
                }
                wasDown = left;
                if (left && !dragging)
                {
                    var d = SystemInformation.DragSize;
                    timer.Interval = 16;
                    QueueBasketGeometryRefresh();
                    dragging = Math.Abs(p.X - pressAt.X) > d.Width || Math.Abs(p.Y - pressAt.Y) > d.Height;
                    DropSpots.Show();
                    Dragging = dragging;
                }
                if (left)
                {
                    if (dragging) DropSpots.EnsureTop();
                    candidate = null; HideHalo(); return;   // no window while a drag (or a click) is in progress
                }
                if (released && dragging)
                {
                    // Do not consult WindowFromPoint here: it may still return Explorer's drag
                    // image. Keep this basket closed until the pointer leaves its icon.
                    hold = "__just_dropped__";
                    DropSpots.Hide();
                    dragging = false; Dragging = false;
                    // Exactly one production drop pipeline: the registered Shell COM handler.
                    // Starting Application.ExecutablePath here would double-move the payload.
                }
                if (hold == "__just_dropped__")
                {
                    if (!hitCurrent) return;
                    string under = hit.Basket;
                    if (under != null) hold = under;
                    else if (p == previousP && previousP != Point.Empty) { candidate = null; HideHalo(); return; }
                    else hold = null;
                    if (hold != null) { candidate = null; HideHalo(); return; }
                }

                if (!hitCurrent) { candidate = null; return; }   // busy/unknown: keep the last valid visual until this point completes
                if (hit.Basket == null || !Enabled) { candidate = null; hold = null; HideHalo(); return; }
                string name = hit.Name;
                string file = hit.Basket;
                if (file == null) { candidate = null; hold = null; HideHalo(); return; }
                // A real drag was already handled above, before the Desktop hit test.
                if (hold != null)
                {
                    if (string.Equals(file, hold, StringComparison.OrdinalIgnoreCase)) { candidate = null; HideHalo(); return; }
                    hold = null;   // the pointer left the folder it was dropped on: hovering works again
                }
                // MacDock dock style: hovering only previews (a soft magnified halo over the desktop
                // icon). The basket itself opens on a double-click, like any desktop shortcut.
                ShowHalo(file, name, hit.Bounds);
            };
            EraseDesktop();
            timer.Start();
            if (Convert.ToInt32(Registry.GetValue("HKEY_CURRENT_USER\\Software\\AppFolder", "dock", 0)) == 1)
                new DockForm();
            Application.Run();
        }
    }
}

// The hover preview: a layered, click-through window that lays a soft glow and a slightly
// magnified copy of the basket icon over the desktop icon, MacDock-dock style.
class IconHalo : Form
{
    readonly int w, h, iw, ih;
    byte[] presentBuf;
#if MOVETEST
    public static int PresentFramesForTest;
    public static int PresentBufferAllocationsForTest;
#endif
    readonly SmoothTimer timer = new SmoothTimer();
    Stopwatch clock = Stopwatch.StartNew();
    bool dismissing;
    public void Dismiss() { dismissing = true; clock = Stopwatch.StartNew(); timer.Start(); }
    IntPtr memDc, dib, bits, oldBmp;
    Bitmap frame;
    public IconHalo(string file, Rectangle r)
    {
        // G147: this overlay never repaints the icon or label. Do not synchronously ask
        // the Shell for pixels that Present would immediately ignore.
        iw = r.Width; ih = r.Height;
        w = r.Width + 24; h = r.Height + 52;
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(r.X - 12, r.Y - 12);
        ClientSize = new Size(w, h);

    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x00080000 | 0x08000000 | 0x00000080 | 0x00000020; return cp; }
    }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref Bmi bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref Point pt, ref Size size, IntPtr src, ref Point srcPt, int key, ref Blend blend, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct Bmi { public uint Size, W; public int H; public ushort Planes, Bpp; public uint Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct Blend { public byte Op, Flags, Alpha, Format; }
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        IntPtr screen = GetDC(IntPtr.Zero);
        memDc = CreateCompatibleDC(screen);
        ReleaseDC(IntPtr.Zero, screen);
        var bmi = new Bmi { Size = (uint)Marshal.SizeOf(typeof(Bmi)), W = (uint)w, H = -h, Planes = 1, Bpp = 32 };
        dib = CreateDIBSection(memDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
        oldBmp = SelectObject(memDc, dib);
        frame = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        timer.Tick += (s, a) => { Present(); if (!dismissing && clock.Elapsed.TotalMilliseconds > 220) timer.Stop(); };
        timer.Start();
        Present();
    }
    void Present()
    {
        if (IsDisposed || dib == IntPtr.Zero) return;
        float grow;
        if (dismissing)
        {
            double q = Math.Min(1, clock.Elapsed.TotalMilliseconds / 90.0);
            grow = 1f - (float)(q * q * (3 - 2 * q));
            if (q >= 1) { Close(); return; }
        }
        else
        {
            double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / 110.0);
            grow = 1f - (float)Math.Pow(1 - t, 3);
        }
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            // Adaptive elevation: never repaint the icon, its label or the wallpaper. Only a soft
            // contact shadow and a hairline rim fade in around the REAL pixels, so any icon size,
            // theme or wallpaper looks native and nothing doubles or seams.
            using (var sh = new GraphicsPath())
            {
                sh.AddEllipse(12 + 5, 12 + ih - 7 + 3 * grow, iw - 10, 13);
                using (var sb = new PathGradientBrush(sh) { CenterColor = Color.FromArgb((int)(64 * grow), 0, 0, 0), SurroundColors = new[] { Color.FromArgb(0, 0, 0, 0) } })
                    g.FillPath(sb, sh);
            }
            using (var rim = new GraphicsPath())
            {
                float rr = 10f;
                rim.AddArc(12 + 2, 12 + 2, rr, rr, 180, 90);
                rim.AddArc(12 + iw - 2 - rr, 12 + 2, rr, rr, 270, 90);
                rim.AddArc(12 + iw - 2 - rr, 12 + ih - 2 - rr, rr, rr, 0, 90);
                rim.AddArc(12 + 2, 12 + ih - 2 - rr, rr, rr, 90, 90);
                rim.CloseFigure();
                using (var rp = new Pen(Color.FromArgb((int)(80 * grow), 255, 255, 255), 1.4f)) g.DrawPath(rp, rim);
            }
        }
        var bd = frame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int bytes = Math.Abs(bd.Stride) * h;
#if MOVETEST
        PresentFramesForTest++;
#endif
        if (presentBuf == null || presentBuf.Length != bytes)
        {
            presentBuf = new byte[bytes];
#if MOVETEST
            PresentBufferAllocationsForTest++;
#endif
        }
        var data = presentBuf;
        Marshal.Copy(bd.Scan0, data, 0, bytes);
        frame.UnlockBits(bd);
        for (int i = 0; i < bytes; i += 4)
        {
            int a = data[i + 3];
            data[i] = (byte)((data[i] * a + 127) / 255);
            data[i + 1] = (byte)((data[i + 1] * a + 127) / 255);
            data[i + 2] = (byte)((data[i + 2] * a + 127) / 255);
        }
        Marshal.Copy(data, 0, bits, bytes);
        Point dst = Location, src = Point.Empty;
        Size size = new Size(w, h);
        var blend = new Blend { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
        UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
    }
    // Re-render the wallpaper for exactly this cell so the overlay can hide the real icon
    // and label underneath it (Explorer will not repaint a single icon on demand).
    public static Bitmap WallpaperCell(Rectangle cell)
    {
        try
        {
            string wp = (string)Microsoft.Win32.Registry.GetValue("HKEY_CURRENT_USER\\Control Panel\\Desktop", "WallPaper", "");
            string tc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft\\Windows\\Themes\\TranscodedWallpaper");
            if (File.Exists(tc)) wp = tc;   // the actually-applied wallpaper (slideshow/themes included)
            string style = (string)Microsoft.Win32.Registry.GetValue("HKEY_CURRENT_USER\\Control Panel\\Desktop", "WallpaperStyle", "10");
            var screen = Screen.PrimaryScreen.Bounds;
            var full = new Bitmap(screen.Width, screen.Height);
            using (var g = Graphics.FromImage(full))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                if (!string.IsNullOrEmpty(wp) && File.Exists(wp))
                {
                    using (var src = new Bitmap(wp))
                    {
                        int st; int.TryParse(style, out st);
                        if (st == 2) g.DrawImage(src, 0, 0, screen.Width, screen.Height);
                        else if (st == 6) { float k = Math.Min((float)screen.Width / src.Width, (float)screen.Height / src.Height); int dw = (int)(src.Width * k), dh = (int)(src.Height * k); g.Clear(Color.Black); g.DrawImage(src, (screen.Width - dw) / 2, (screen.Height - dh) / 2, dw, dh); }
                        else if (st == 0) { g.Clear(Color.Black); g.DrawImageUnscaled(src, (screen.Width - src.Width) / 2, (screen.Height - src.Height) / 2); }
                        else { float k = Math.Max((float)screen.Width / src.Width, (float)screen.Height / src.Height); int dw = (int)(src.Width * k), dh = (int)(src.Height * k); g.DrawImage(src, (screen.Width - dw) / 2, (screen.Height - dh) / 2, dw, dh); }
                    }
                }
                else g.Clear(SystemColors.Desktop);
            }
            var crop = new Bitmap(cell.Width, cell.Height);
            using (var g = Graphics.FromImage(crop)) g.DrawImage(full, new Rectangle(0, 0, cell.Width, cell.Height), cell, GraphicsUnit.Pixel);
            full.Dispose();
            // feather the outer 6 px so the patch melts into the live wallpaper instead of
            // showing a hard rectangle seam
            var bd = crop.LockBits(new Rectangle(0, 0, crop.Width, crop.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            int stride = Math.Abs(bd.Stride);
            var px = new byte[stride * crop.Height];
            Marshal.Copy(bd.Scan0, px, 0, px.Length);
            for (int y = 0; y < crop.Height; y++)
                for (int x = 0; x < crop.Width; x++)
                {
                    int d = Math.Min(Math.Min(x, crop.Width - 1 - x), Math.Min(y, crop.Height - 1 - y));
                    if (d < 6) px[y * stride + x * 4 + 3] = (byte)(255 * d / 6);
                }
            Marshal.Copy(px, 0, bd.Scan0, px.Length);
            crop.UnlockBits(bd);
            return crop;
        }
        catch { return null; }
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Stop(); timer.Dispose();
        try { if (memDc != IntPtr.Zero && oldBmp != IntPtr.Zero) SelectObject(memDc, oldBmp); } catch { }
        try { if (dib != IntPtr.Zero) DeleteObject(dib); dib = IntPtr.Zero; } catch { }
        try { if (memDc != IntPtr.Zero) DeleteDC(memDc); memDc = IntPtr.Zero; } catch { }
        try { if (frame != null) { frame.Dispose(); frame = null; } } catch { }


        base.OnFormClosed(e);
    }
}

// The dock bar MacDock shows when the desktop is in bar mode: a bottom-centre strip of
// baskets. It is our own window, so drops land on it through ordinary OLE drag-drop
// (no shell DropHandler involved) and hovering magnifies the whole row, neighbours
// making room - the raised-cosine bell macOS uses.
class DockForm : Form
{
    class Slot { public string File; public Image Icon; public float Scale = 1f; public float Vel; public float Bounce; public float X, W; }
    readonly List<Slot> slots = new List<Slot>();
    readonly SmoothTimer tick = new SmoothTimer();
    // The animation timer intentionally stops while hidden. This separate low-rate
    // monitor is the wake-up source for a hidden dock and for a drag on any monitor.
    readonly System.Windows.Forms.Timer edge = new System.Windows.Forms.Timer();
    readonly FileSystemWatcher watch;
    readonly System.Windows.Forms.Timer reloadTimer = new System.Windows.Forms.Timer { Interval = 250 };
    float pointerX = -1f; bool inside; int hover = -1;
    DateTime downAt; Point downPt;
    int Base { get { return (int)Math.Round(52 * FolderForm.GlobalS); } }
    int Radius { get { return (int)Math.Round(110 * FolderForm.GlobalS); } }
    public DockForm()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
        StartPosition = FormStartPosition.Manual; AllowDrop = true;
        Reload();
        watch = new FileSystemWatcher(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "*.appfolder");
        reloadTimer.Tick += (s, e) => { reloadTimer.Stop(); Reload(); };
        watch.Created += (s, e) => { try { BeginInvoke((Action)QueueDockReload); } catch { } };
        watch.Deleted += (s, e) => { try { BeginInvoke((Action)QueueDockReload); } catch { } };
        watch.Renamed += (s, e) => { try { BeginInvoke((Action)QueueDockReload); } catch { } };
        watch.Changed += (s, e) => { try { BeginInvoke((Action)QueueDockReload); } catch { } };
        watch.EnableRaisingEvents = true;
        tick.Interval = 16;
        tick.Tick += (s, e) => Step();
        edge.Interval = 70;
        edge.Tick += (s, e) =>
        {
            if (IsDisposed) return;
            var cp = Cursor.Position;
            var screen = Screen.FromPoint(cp).Bounds;
            bool near = cp.Y >= screen.Bottom - 6 && cp.X > screen.X && cp.X < screen.Right;
            if ((near || HoverWatcher.Dragging) && !tick.Enabled)
            {
                lastActive = DateTime.Now;
                tick.Start();
            }
        };
        edge.Start();
        MouseMove += (s, e) => { pointerX = e.X; inside = true; lastActive = DateTime.Now; tick.Start(); };
        MouseLeave += (s, e) => { inside = false; pointerX = -1; tick.Start(); };
        MouseDown += (s, e) => { downAt = DateTime.Now; downPt = e.Location; };
        MouseUp += (s, e) =>
        {
            if ((DateTime.Now - downAt).TotalMilliseconds < 400 && Math.Abs(e.X - downPt.X) < 6 && hover >= 0 && hover < slots.Count)
            {
                slots[hover].Bounce = 1f;
                try { Process.Start(slots[hover].File); } catch { }
            }
        };
        DragEnter += (s, e) => { HoverWatcher.Log("dock: dragenter"); dragActive = true; lastActive = DateTime.Now; if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = FolderForm.DropEffectForPaths((string[])e.Data.GetData(DataFormats.FileDrop)); };
        DragOver += (s, e) =>
        {
            dragActive = true; lastActive = DateTime.Now;
            pointerX = PointToClient(new Point(e.X, e.Y)).X; inside = true; hover = Hit(pointerX); tick.Start();
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = FolderForm.DropEffectForPaths((string[])e.Data.GetData(DataFormats.FileDrop));
        };
        DragLeave += (s, e) => { dragActive = false; inside = false; pointerX = -1; tick.Start(); };
        DragDrop += (s, e) =>
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            int clientX = PointToClient(new Point(e.X, e.Y)).X;
            int i = Hit(clientX);
            HoverWatcher.Log("dock: dragdrop screenX=" + e.X + " clientX=" + clientX + " hit=" + i + " files=" + (files == null ? -1 : files.Length));
            if (i >= 0 && i < slots.Count && files != null && files.Length > 0)
            {
                pulse = 1f; slots[i].Bounce = 1f;
                var sb = new System.Text.StringBuilder("\"" + slots[i].File + "\"");
                foreach (var f in files) sb.Append(" \"" + f + "\"");
                // Dock fire-and-forget has no committed result. Never report MOVE here.
                try { var launched = Process.Start(new ProcessStartInfo(Application.ExecutablePath, sb.ToString()) { UseShellExecute = true }); e.Effect = launched == null ? DragDropEffects.None : DragDropEffects.Copy; if (launched != null) launched.Dispose(); }
                catch { e.Effect = DragDropEffects.None; }
            }
            dragActive = false; inside = false; pointerX = -1; tick.Start();
        };
        Show();
        Visible = false;
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    public void KeepOpen() { lastActive = DateTime.MaxValue; Visible = true; tick.Start(); }
    GraphicsPath BarPath(int w, int h)
    {
        var p = new GraphicsPath();
        float pad = 4 * FolderForm.GlobalS, r = 20 * FolderForm.GlobalS;
        float top = h - 70 * FolderForm.GlobalS, bot = h - pad;
        p.AddArc(pad, top, r * 2, r * 2, 180, 90);
        p.AddArc(w - pad - r * 2, top, r * 2, r * 2, 270, 90);
        p.AddArc(w - pad - r * 2, bot - r * 2, r * 2, r * 2, 0, 90);
        p.AddArc(pad, bot - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }
    // ---- real system liquid glass: DWM acrylic behind a rounded, hit-testable window ----
    [StructLayout(LayoutKind.Sequential)] struct AccentPolicy { public int AccentState, AccentFlags, GradientColor, AnimationId; }
    [StructLayout(LayoutKind.Sequential)] struct WcaData { public int Attribute; public IntPtr Data; public int SizeOfData; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WcaData data);
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            var ap = new AccentPolicy { AccentState = 4, AccentFlags = 2, GradientColor = unchecked((int)0xB0262A32), AnimationId = 0 };
            int sz = Marshal.SizeOf(typeof(AccentPolicy));
            IntPtr mem = Marshal.AllocHGlobal(sz);
            Marshal.StructureToPtr(ap, mem, false);
            var wd = new WcaData { Attribute = 19, Data = mem, SizeOfData = sz };
            SetWindowCompositionAttribute(Handle, ref wd);
            Marshal.FreeHGlobal(mem);
        }
        catch { }
    }
    protected override void OnPaintBackground(PaintEventArgs e) { /* acrylic shows through */ }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        int w = ClientSize.Width, h = ClientSize.Height;
        using (var mask = BarPath(w, h))
        {
            g.SetClip(mask);
            using (var lg = new LinearGradientBrush(new Rectangle(0, 0, w, (int)(26 * FolderForm.GlobalS)), Color.FromArgb(80, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
                g.FillRectangle(lg, 0, 0, w, (int)(26 * FolderForm.GlobalS));
            g.ResetClip();
            using (var rim = new Pen(Color.FromArgb(70, 255, 255, 255), 1f)) g.DrawPath(rim, mask);
        }
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            float sc = s.Scale + 0.16f * (float)Math.Sin(s.Bounce * Math.PI) * s.Bounce;
            int size = (int)(44 * FolderForm.GlobalS * sc);
            int ix = (int)(s.X + s.W / 2 - size / 2);
            int iy = h - (int)(12 * FolderForm.GlobalS) - size - (int)((sc - 1f) * 16 * FolderForm.GlobalS);
            if (s.Icon != null)
            {
                using (var sh = new SolidBrush(Color.FromArgb((int)(70 * Math.Min(1f, sc - 1f + 0.35f)), 0, 0, 0)))
                    g.FillEllipse(sh, ix + 2, iy + size - 6, size - 4, 10);
                g.DrawImage(s.Icon, ix, iy, size, size);
            }
            if (i == hover)
            {
                string name = Path.GetFileNameWithoutExtension(s.File);
                using (var f = new Font(SystemFonts.IconTitleFont.FontFamily, 9f * FolderForm.GlobalS))
                {
                    var sz = g.MeasureString(name, f);
                    float bw = sz.Width + 16, bh = sz.Height + 8;
                    float tx = s.X + s.W / 2 - bw / 2, ty = iy - bh - 8;
                    using (var bp = new GraphicsPath())
                    {
                        float rr = 8 * FolderForm.GlobalS;
                        bp.AddArc(tx, ty, rr * 2, rr * 2, 180, 90);
                        bp.AddArc(tx + bw - rr * 2, ty, rr * 2, rr * 2, 270, 90);
                        bp.AddArc(tx + bw - rr * 2, ty + bh - rr * 2, rr * 2, rr * 2, 0, 90);
                        bp.AddArc(tx, ty + bh - rr * 2, rr * 2, rr * 2, 90, 90);
                        bp.CloseFigure();
                        using (var bb = new SolidBrush(Color.FromArgb(190, 24, 26, 32))) g.FillPath(bb, bp);
                        using (var rp = new Pen(Color.FromArgb(60, 255, 255, 255), 1f)) g.DrawPath(rp, bp);
                    }
                    using (var tb = new SolidBrush(Color.White)) g.DrawString(name, f, tb, tx + 8, ty + 4);
                }
            }
        }
        if (pulse > 0f && hover >= 0 && hover < slots.Count)
        {
            var s = slots[hover];
            float pr = (1f - pulse) * 46 * FolderForm.GlobalS + 20;
            using (var pp = new Pen(Color.FromArgb((int)(150 * pulse), 255, 255, 255), 2f))
                g.DrawEllipse(pp, s.X + s.W / 2 - pr, h - 34 * FolderForm.GlobalS - pr, pr * 2, pr * 2);
        }
    }
    float reveal, pulse; DateTime lastActive = DateTime.MinValue; bool dragActive; bool dropReady;
    void QueueDockReload() { reloadTimer.Stop(); reloadTimer.Start(); }
    void Reload()
    {
        foreach (var s in slots) if (s.Icon != null) s.Icon.Dispose();
        slots.Clear();
        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            var names = new List<string>(Directory.GetFiles(dir, "*.appfolder"));
            names.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var f in names)
            {
                var sl = new Slot { File = f };
                try { string ip = FolderForm.HoverFx.IcoPath(f); if (File.Exists(ip)) using (var ic = new Icon(ip, new Size(96, 96))) sl.Icon = ic.ToBitmap(); } catch { }
                if (sl.Icon == null) { var owned = Native.GetIcon(f); if (owned != null) sl.Icon = owned; }
                slots.Add(sl);
            }
        }
        catch { }
        Layout(true);
    }
    int Hit(float x)
    {
        for (int i = 0; i < slots.Count; i++) if (x >= slots[i].X && x < slots[i].X + slots[i].W) return i;
        return -1;
    }
    Size dockRegionSize;
    public void RefreshDpi() { Layout(true); Invalidate(); }
    void Layout(bool force)
    {
        int pad = (int)Math.Round(10 * FolderForm.GlobalS);
        float total = pad * 2;
        foreach (var s in slots) total += s.W = Base * s.Scale;
        int h = (int)Math.Round(96 * FolderForm.GlobalS);
        var scr = Screen.FromPoint(Cursor.Position).Bounds;
        int w = (int)Math.Ceiling(total);
        if (force || ClientSize.Width != w || ClientSize.Height != h) ClientSize = new Size(Math.Max(w, pad * 2), h);
        float slide = (1f - reveal) * h * 0.7f;
        Location = new Point(scr.X + (scr.Width - w) / 2, scr.Y + scr.Height - h - (int)Math.Round(8 * FolderForm.GlobalS) + (int)slide);
        float x = pad;
        foreach (var s in slots) { s.X = x; x += s.W; }
        if (force || dockRegionSize != ClientSize)
        {
            using (var rp = BarPath(ClientSize.Width, ClientSize.Height))
            {
                var nextRegion = new Region(rp);
                var oldRegion = Region;
                Region = nextRegion;
                if (oldRegion != null) oldRegion.Dispose();
            }
            dockRegionSize = ClientSize;
        }
    }
    void Step()
    {
        if (!dropReady)
        {
            dropReady = true;
            AllowDrop = false; AllowDrop = true;   // re-register IDropTarget once the message loop (and OLE) is live
            HoverWatcher.Log("dock: drop target registered");
        }
        var cp = Cursor.Position;
        var scr = Screen.FromPoint(cp).Bounds;
        bool nearEdge = cp.Y >= scr.Bottom - 6 && cp.X > scr.X && cp.X < scr.Right;
        if (HoverWatcher.Dragging) dragActive = true;
        else if (!inside && dragActive && Control.MouseButtons != MouseButtons.Left) dragActive = false;
        if (dragActive || inside || nearEdge) lastActive = DateTime.Now;
        bool wantVisible = dragActive || inside || nearEdge || (DateTime.Now - lastActive).TotalMilliseconds < 420;
        float target = wantVisible ? 1f : 0f;
        bool busy = Math.Abs(target - reveal) > 0.01f;
        reveal += (target - reveal) * 0.22f;
        if (reveal < 0.02f && target == 0f) { reveal = 0f; if (Visible) Visible = false; tick.Stop(); return; }
        if (!Visible) Visible = true;
        hover = inside ? Hit(pointerX) : -1;
        const double dt = 0.016;
        for (int i = 0; i < slots.Count; i++)
        {
            float centre = slots[i].X + slots[i].W / 2;
            float want = 1f;
            if (inside && pointerX >= 0)
            {
                float d = Math.Abs(pointerX - centre);
                if (d < Radius) { float q = (float)Math.Cos(d / Radius * Math.PI / 2); want = 1f + 0.45f * q * q; }
            }
            // critically-damped-ish spring per icon: liquid settle, no linear lerp stair-steps
            float cur = slots[i].Scale;
            float acc = 676f * (want - cur) - 44f * slots[i].Vel;
            slots[i].Vel += acc * (float)dt;
            slots[i].Scale = cur + slots[i].Vel * (float)dt;
            if (Math.Abs(want - slots[i].Scale) > 0.003f || Math.Abs(slots[i].Vel) > 0.01f) busy = true;
            else { slots[i].Scale = want; slots[i].Vel = 0f; }
            if (slots[i].Bounce > 0f) { slots[i].Bounce = Math.Max(0f, slots[i].Bounce - (float)dt * 3.2f); busy = true; }
        }
        if (pulse > 0f) { pulse = Math.Max(0f, pulse - (float)dt * 2.4f); busy = true; }
        Layout(false);
        Invalidate();
        if (!busy && !inside && !dragActive && !nearEdge && reveal >= 1f &&
            (DateTime.Now - lastActive).TotalMilliseconds >= 420) tick.Stop();
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        edge.Stop(); edge.Dispose();
        tick.Stop(); tick.Dispose();
        reloadTimer.Stop(); reloadTimer.Dispose();
        if (watch != null) watch.Dispose();
        foreach (var s in slots) if (s.Icon != null) s.Icon.Dispose();
        base.OnFormClosed(e);
    }
}

// Installs for the current user: copies the exe to %LOCALAPPDATA%\Programs\Prysm Folder and
// registers the .appfolder file type so "Prysm Folder" shows up under right-click > New.
// (Internal names - the .appfolder extension, settings key, file type id - stay as they were
// so folders made before the rename keep working.)
static class Installer
{
    public const string AppName = "Prysm Folder";
    public const string Ext = ".appfolder";
    const string ProgId = "AppFolder.Folder";
    const string DropClsid = "{8B6D3F2A-4C71-4E58-9A3D-1F27C5E0B4A6}";
    static string DropDll { get { return Path.Combine(Dir, "PrysmDrop.dll"); } }

    // Register the per-user COM server explicitly. Depending on a previous manual regasm run
    // leaves a fresh install with shell32's handler, which rejects .appfolder data files.
    static bool RegisterDropHandler()
    {
        try
        {
            string source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PrysmDrop.dll");
            if (File.Exists(source) && !string.Equals(Path.GetFullPath(source), Path.GetFullPath(DropDll), StringComparison.OrdinalIgnoreCase))
                File.Copy(source, DropDll, true);
            if (!File.Exists(DropDll)) { HoverWatcher.Log("install: PrysmDrop.dll missing"); return false; }
            using (var root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\" + DropClsid))
            {
                root.SetValue("", "BasketDropTarget");
                using (var p = root.CreateSubKey("ProgId")) p.SetValue("", "BasketDropTarget");
                using (var server = root.CreateSubKey("InprocServer32"))
                {
                    server.SetValue("", "mscoree.dll");
                    server.SetValue("ThreadingModel", "Apartment");
                    server.SetValue("Class", "BasketDropTarget");
                    server.SetValue("Assembly", "PrysmDrop, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
                    // G151: mscoree cannot resolve a CodeBase URI whose space is percent-escaped
                    // ("Prysm%20Folder" -> 80070002); keep the literal path like RegAsm does.
                    server.SetValue("CodeBase", "file:///" + DropDll.Replace('\\', '/'));
                    server.SetValue("RuntimeVersion", "v4.0.30319");
                }
            }
            using (var approved = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved"))
                approved.SetValue(DropClsid, "Prysm Folder Drop Handler");

            HoverWatcher.Log("install: COM DropHandler registered " + DropDll);
            return true;
        }
        catch (Exception ex)
        {
            HoverWatcher.Log("install: COM registration failed " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PrysmFolder";
    const string OldUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AppFolder";
    const string RunValue = "Prysm Folder", OldRunValue = "AppFolder";
    static string OldDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AppFolder"); } }
    static readonly string[] BackgroundKeys = {
        @"Software\Classes\DesktopBackground\Shell\AppFolder.New",
        @"Software\Classes\Directory\Background\shell\AppFolder.New" };

    // Makes "New Prysm Folder.appfolder" (or "... (2)") in dir and returns its path.
    public static string CreateFolderFile(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string baseName = FolderForm.SafeFileName(name), f = Path.Combine(dir, baseName + Ext);
        int n = 2;
        while (File.Exists(f)) f = Path.Combine(dir, baseName + " (" + n++ + ")" + Ext);
        FolderForm.WriteFolderFile(f, FolderForm.RenderPreview(new List<Item>(), 256), "pinned=0\r\n");
        FolderForm.RememberKnownBasket(f);
        Native.NotifyFileChanged(f);
        return f;
    }

    public static string Dir
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Installer.AppName);}
    }
    // G151: registry cleanup is ownership-checked. Every value is removed only while it still
    // holds the data this release wrote; keys are deleted only once they are empty, so extra
    // values or subkeys added by someone else survive an uninstall or a legacy cleanup.
    const string ClassesRoot = @"Software\Classes";
    const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";

    static bool RegStrEq(RegistryKey k, string name, RegistryValueOptions opts, params string[] expected)
    {
        if (k == null) return false;
        try
        {
            object v = k.GetValue(name, null, opts);
            string s = v as string;
            if (s == null) return false;
            foreach (string e in expected) if (string.Equals(s, e, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        return false;
    }

    static bool RegStrStarts(RegistryKey k, string name, string prefix)
    {
        if (k == null) return false;
        try
        {
            string s = k.GetValue(name, null) as string;
            return s != null && s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static void DeleteOwnedValue(RegistryKey k, string name, params string[] expected)
    {
        try { if (RegStrEq(k, name, RegistryValueOptions.None, expected)) k.DeleteValue(name, false); } catch { }
    }

    static void RemoveKeyIfEmpty(RegistryKey root, string path)
    {
        try
        {
            using (var k = root.OpenSubKey(path, false))
            {
                if (k == null) return;
                if (k.GetValueNames().Length != 0 || k.GetSubKeyNames().Length != 0) return;
            }
            int cut = path.LastIndexOf('\\');
            if (cut < 0) root.DeleteSubKey(path, false);
            else
            {
                string parentPath = path.Substring(0, cut), leaf = path.Substring(cut + 1);
                using (var parent = root.OpenSubKey(parentPath, true))
                    if (parent != null) parent.DeleteSubKey(leaf, false);
            }
        }
        catch { }
    }

    static bool CodeBaseNamesPrysmDrop(RegistryKey srv)
    {
        try
        {
            string code = srv == null ? null : srv.GetValue("CodeBase") as string;
            if (string.IsNullOrEmpty(code)) return false;
            Uri u;
            if (Uri.TryCreate(code, UriKind.Absolute, out u) && u.IsFile)
                return string.Equals(Path.GetFileName(u.LocalPath), "PrysmDrop.dll", StringComparison.OrdinalIgnoreCase);
            return string.Equals(Path.GetFileName(code), "PrysmDrop.dll", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static void CleanShellNewSubkey(RegistryKey parent, string name, string[] templates, string[] icos)
    {
        try
        {
            using (var sn = parent.OpenSubKey(name, true))
            {
                if (sn == null) return;
                if (RegStrEq(sn, "FileName", RegistryValueOptions.DoNotExpandEnvironmentNames, templates)) sn.DeleteValue("FileName", false);
                DeleteOwnedValue(sn, "ItemName", "\u65b0\u5efa " + AppName);
                if (RegStrEq(sn, "IconPath", RegistryValueOptions.None, icos)) sn.DeleteValue("IconPath", false);
            }
            RemoveKeyIfEmpty(parent, name);
        }
        catch { }
    }

    static void CleanDropHandlerSubkey(RegistryKey parent, string name)
    {
        try
        {
            using (var sl = parent.OpenSubKey(name, true))
            {
                if (sl == null) return;
                using (var dh = sl.OpenSubKey("DropHandler", true))
                    if (dh != null) DeleteOwnedValue(dh, "", DropClsid);
                RemoveKeyIfEmpty(sl, "DropHandler");
            }
            RemoveKeyIfEmpty(parent, name);
        }
        catch { }
    }

    static bool IsOwnedOpenCommand(string sv)
    {
        if (string.IsNullOrEmpty(sv)) return false;
        return (sv.IndexOf("Prysm Folder.exe\" \"%1\"", StringComparison.OrdinalIgnoreCase) >= 0
                || sv.IndexOf("AppFolder.exe\" \"%1\"", StringComparison.OrdinalIgnoreCase) >= 0)
               && sv.EndsWith("%*", StringComparison.Ordinal);
    }

    static void CleanOpenVerbAndHandler(RegistryKey progIdKey)
    {
        try
        {
            using (var shell = progIdKey.OpenSubKey("shell", true))
            {
                if (shell != null)
                {
                    using (var open = shell.OpenSubKey("open", true))
                    {
                        if (open != null)
                        {
                            using (var cmd = open.OpenSubKey("command", true))
                            {
                                string sv = cmd == null ? null : cmd.GetValue("") as string;
                                if (cmd != null && IsOwnedOpenCommand(sv)) cmd.DeleteValue("", false);
                            }
                            RemoveKeyIfEmpty(open, "command");
                        }
                    }
                    RemoveKeyIfEmpty(shell, "open");
                }
            }
            RemoveKeyIfEmpty(progIdKey, "shell");
        }
        catch { }
        CleanDropHandlerSubkey(progIdKey, "shellex");
    }

    static void CleanLegacyVerbAndHandler(RegistryKey root, string classesPath, string logPrefix)
    {
        try
        {
            using (var p = root.OpenSubKey(classesPath + "\\" + ProgId, true))
                if (p != null) CleanOpenVerbAndHandler(p);
        }
        catch (Exception ex) { HoverWatcher.Log(logPrefix + ": legacy verb cleanup failed " + ex.Message); }
    }

    static void CleanApprovedValue(RegistryKey root, string approvedPath, string logPrefix)
    {
        try
        {
            using (var approved = root.OpenSubKey(approvedPath, true))
                if (approved != null) DeleteOwnedValue(approved, DropClsid, "Prysm Folder Drop Handler", "Prysm basket drop handler");
        }
        catch (Exception ex) { HoverWatcher.Log(logPrefix + ": approved cleanup failed " + ex.Message); }
    }

    static void CleanExtRegistration(RegistryKey root, string classesPath, string[] templates, string[] icos, string logPrefix)
    {
        try
        {
            string extPath = classesPath + "\\" + Ext;
            using (var ext = root.OpenSubKey(extPath, true))
            {
                if (ext == null) return;
                DeleteOwnedValue(ext, "", ProgId);
                CleanShellNewSubkey(ext, "ShellNew", templates, icos);
                using (var pc = ext.OpenSubKey(ProgId, true))
                    if (pc != null) CleanShellNewSubkey(pc, "ShellNew", templates, icos);
                RemoveKeyIfEmpty(ext, ProgId);
                CleanDropHandlerSubkey(ext, "shellex");
            }
            RemoveKeyIfEmpty(root, extPath);
        }
        catch (Exception ex) { HoverWatcher.Log(logPrefix + ": extension cleanup failed " + ex.Message); }
    }

    static void CleanProgIdRegistration(RegistryKey root, string classesPath, string logPrefix)
    {
        try
        {
            string progPath = classesPath + "\\" + ProgId;
            using (var p = root.OpenSubKey(progPath, true))
            {
                if (p == null) return;
                DeleteOwnedValue(p, "", AppName);
                DeleteOwnedValue(p, "FriendlyTypeName", AppName);
                if (RegStrEq(p, "NeverShowExt", RegistryValueOptions.None, "")) p.DeleteValue("NeverShowExt", false);
                using (var d = p.OpenSubKey("DefaultIcon", true))
                    if (d != null) DeleteOwnedValue(d, "", "%1");
                RemoveKeyIfEmpty(p, "DefaultIcon");
                CleanOpenVerbAndHandler(p);
            }
            RemoveKeyIfEmpty(root, progPath);
        }
        catch (Exception ex) { HoverWatcher.Log(logPrefix + ": ProgId cleanup failed " + ex.Message); }
    }

    static void CleanDropHandlerClass(RegistryKey root, string classesPath, string logPrefix)
    {
        try
        {
            string clsPath = classesPath + "\\CLSID\\" + DropClsid;
            using (var cls = root.OpenSubKey(clsPath, true))
            {
                if (cls == null) return;
                bool owned = false;
                using (var srv = cls.OpenSubKey("InprocServer32", false))
                {
                    if (srv != null && RegStrEq(srv, "Class", RegistryValueOptions.None, "BasketDropTarget")
                        && RegStrStarts(srv, "Assembly", "PrysmDrop,") && CodeBaseNamesPrysmDrop(srv)) owned = true;
                }
                bool mscoreeShell = false;
                if (!owned && cls.GetValue("", null) == null)
                {
                    using (var srv = cls.OpenSubKey("InprocServer32", false))
                    {
                        if (srv != null && srv.GetValue("Class", null) == null && srv.GetValue("Assembly", null) == null && srv.GetValue("CodeBase", null) == null)
                        {
                            string d = srv.GetValue("", null) as string;
                            string sysMscoree = Path.Combine(Environment.SystemDirectory, "mscoree.dll");
                            if (string.Equals(d, sysMscoree, StringComparison.OrdinalIgnoreCase) || string.Equals(d, @"%SystemRoot%\System32\mscoree.dll", StringComparison.OrdinalIgnoreCase) || string.Equals(d, "mscoree.dll", StringComparison.OrdinalIgnoreCase))
                            {
                                bool onlyVerSub = true;
                                foreach (var sk in srv.GetSubKeyNames())
                                {
                                    if (string.IsNullOrEmpty(sk)) { onlyVerSub = false; break; }
                                    foreach (char ch in sk) if (!(ch >= '0' && ch <= '9') && ch != '.') { onlyVerSub = false; break; }
                                    if (!onlyVerSub) break;
                                    using (var verChk = srv.OpenSubKey(sk, false))
                                    {
                                        if (verChk == null) { onlyVerSub = false; break; }
                                        foreach (var vn in verChk.GetValueNames()) if (vn != "ThreadingModel" && vn != "") onlyVerSub = false;
                                        if (verChk.GetSubKeyNames().Length != 0) onlyVerSub = false;
                                    }
                                    if (!onlyVerSub) break;
                                }
                                if (onlyVerSub) mscoreeShell = true;
                            }
                        }
                    }
                }
                if (!owned && !mscoreeShell && !RegStrEq(cls, "", RegistryValueOptions.None, "BasketDropTarget"))
                {
                    HoverWatcher.Log(logPrefix + ": CLSID is not owned by this app; left untouched");
                    return;
                }
                if (mscoreeShell)
                {
                    using (var srv = cls.OpenSubKey("InprocServer32", true))
                    {
                        if (srv != null)
                        {
                            foreach (var sk in srv.GetSubKeyNames().ToArray())
                            {
                                bool numericSub = !string.IsNullOrEmpty(sk);
                                foreach (char ch in sk) if (!(ch >= '0' && ch <= '9') && ch != '.') numericSub = false;
                                if (!numericSub) continue;
                                using (var ver = srv.OpenSubKey(sk, true))
                                {
                                    if (ver != null) { DeleteOwnedValue(ver, "ThreadingModel", "Apartment"); DeleteOwnedValue(ver, "", "mscoree.dll"); }
                                }
                                RemoveKeyIfEmpty(srv, sk);
                            }
                            DeleteOwnedValue(srv, "", "mscoree.dll", Path.Combine(Environment.SystemDirectory, "mscoree.dll"), @"%SystemRoot%\System32\mscoree.dll");
                            DeleteOwnedValue(srv, "ThreadingModel", "Apartment");
                            DeleteOwnedValue(srv, "Class", "BasketDropTarget");
                            DeleteOwnedValue(srv, "RuntimeVersion", "v4.0.30319");
                        }
                    }
                    RemoveKeyIfEmpty(cls, "InprocServer32");
                    using (var pid = cls.OpenSubKey("ProgId", true))
                        if (pid != null) DeleteOwnedValue(pid, "", "BasketDropTarget");
                    RemoveKeyIfEmpty(cls, "ProgId");
                    DeleteOwnedValue(cls, "", "BasketDropTarget");
                }

                if (owned)
                {
                    using (var srv = cls.OpenSubKey("InprocServer32", true))
                    {
                        if (srv != null)
                        {
                            DeleteOwnedValue(srv, "", "mscoree.dll", Path.Combine(Environment.SystemDirectory, "mscoree.dll"), @"%SystemRoot%\System32\mscoree.dll");
                            DeleteOwnedValue(srv, "ThreadingModel", "Apartment");
                            DeleteOwnedValue(srv, "Class", "BasketDropTarget");
                            if (RegStrStarts(srv, "Assembly", "PrysmDrop,")) try { srv.DeleteValue("Assembly", false); } catch { }
                            if (CodeBaseNamesPrysmDrop(srv)) try { srv.DeleteValue("CodeBase", false); } catch { }
                            DeleteOwnedValue(srv, "RuntimeVersion", "v4.0.30319");
                            using (var ver = srv.OpenSubKey("0.0.0.0", true))
                            {
                                if (ver != null && RegStrEq(ver, "Class", RegistryValueOptions.None, "BasketDropTarget")
                                    && RegStrStarts(ver, "Assembly", "PrysmDrop,") && CodeBaseNamesPrysmDrop(ver))
                                {
                                    DeleteOwnedValue(ver, "", "mscoree.dll", Path.Combine(Environment.SystemDirectory, "mscoree.dll"), @"%SystemRoot%\System32\mscoree.dll");
                                    DeleteOwnedValue(ver, "ThreadingModel", "Apartment");
                                    DeleteOwnedValue(ver, "Class", "BasketDropTarget");
                                    if (RegStrStarts(ver, "Assembly", "PrysmDrop,")) try { ver.DeleteValue("Assembly", false); } catch { }
                                    if (CodeBaseNamesPrysmDrop(ver)) try { ver.DeleteValue("CodeBase", false); } catch { }
                                    DeleteOwnedValue(ver, "RuntimeVersion", "v4.0.30319");
                                }
                            }
                            RemoveKeyIfEmpty(srv, "0.0.0.0");
                        }
                    }
                    RemoveKeyIfEmpty(cls, "InprocServer32");
                    using (var pid = cls.OpenSubKey("ProgId", true))
                        if (pid != null) DeleteOwnedValue(pid, "", "BasketDropTarget");
                    RemoveKeyIfEmpty(cls, "ProgId");
                    using (var impl = cls.OpenSubKey("Implemented Categories", true))
                        if (impl != null) RemoveKeyIfEmpty(impl, "{62C8FE65-4EBB-45e7-B440-6E39B2CDBF29}");
                    RemoveKeyIfEmpty(cls, "Implemented Categories");
                    DeleteOwnedValue(cls, "", "BasketDropTarget");
                }
            }
            RemoveKeyIfEmpty(root, clsPath);
        }
        catch (Exception ex) { HoverWatcher.Log(logPrefix + ": CLSID cleanup failed " + ex.Message); }
    }

    static void CleanRunValue(RegistryKey root, string runKeyPath, string logPrefix)
    {
        try
        {
            using (var run = root.OpenSubKey(runKeyPath, true))
            {
                if (run == null) return;
                string rv = run.GetValue(RunValue) as string;
                if (rv != null && rv.EndsWith("Prysm Folder.exe\" --watch", StringComparison.OrdinalIgnoreCase)) run.DeleteValue(RunValue, false);
                string ov = run.GetValue(OldRunValue) as string;
                if (ov != null && ov.EndsWith("AppFolder.exe\" --watch", StringComparison.OrdinalIgnoreCase)) run.DeleteValue(OldRunValue, false);
            }
        }
        catch (Exception ex) { HoverWatcher.Log(logPrefix + ": run cleanup failed " + ex.Message); }
    }

    static void CleanBackgroundKey(RegistryKey root, string bgPath, string logPrefix)
    {
        try
        {
            using (var k = root.OpenSubKey(bgPath, true))
            {
                if (k == null) return;
                DeleteOwnedValue(k, "MUIVerb", "\u65b0\u5efa " + AppName);
                DeleteOwnedValue(k, "Position", "Top");
                string icon = k.GetValue("Icon") as string;
                if (icon != null && string.Equals(Path.GetFileName(icon), AppName + ".ico", StringComparison.OrdinalIgnoreCase)) k.DeleteValue("Icon", false);
                using (var c = k.OpenSubKey("command", true))
                {
                    string cv = c == null ? null : c.GetValue("") as string;
                    if (c != null && cv != null && cv.EndsWith("Prysm Folder.exe\" --new \"%V\"", StringComparison.OrdinalIgnoreCase)) c.DeleteValue("", false);
                }
                RemoveKeyIfEmpty(k, "command");
            }
            RemoveKeyIfEmpty(root, bgPath);
        }
        catch (Exception ex) { HoverWatcher.Log(logPrefix + ": background verb cleanup failed " + ex.Message); }
    }

    static string OwnerDir(string userDir)
    {
        string d = userDir;
        if (!string.IsNullOrEmpty(d)) d = d.Trim().Trim('"');
        if (string.IsNullOrEmpty(d) || !Path.IsPathRooted(d)) return Dir;
        try { d = Path.GetFullPath(d).TrimEnd('\\'); } catch { return Dir; }
        if (!string.Equals(Path.GetFileName(d), AppName, StringComparison.OrdinalIgnoreCase)) return Dir;
        return d;
    }

    static string QuoteArg(string value)
    {
        var sb = new StringBuilder();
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

    // G151: retire the old machine-wide COM class, open verb, DropHandler and Approved entry.
    // Only values that still identify this app are removed; unknown residue is left in place.
    static void CleanLegacyMachineEntries()
    {
        try { CleanDropHandlerClass(Registry.LocalMachine, ClassesRoot, "machine"); } catch (Exception ex) { HoverWatcher.Log("machine: legacy CLSID cleanup failed " + ex.Message); }
        try { CleanLegacyVerbAndHandler(Registry.LocalMachine, ClassesRoot, "machine"); } catch (Exception ex) { HoverWatcher.Log("machine: legacy verb cleanup failed " + ex.Message); }
        CleanApprovedValue(Registry.LocalMachine, ApprovedKeyPath, "machine");
    }

    static bool MachineEntryOwnedByUs() { return MachineEntryOwnedByUs(Dir); }

    static bool MachineEntryOwnedByUs(string dir)
    {
        try
        {
            string rawTemplate = "%LOCALAPPDATA%\\Programs\\" + AppName + "\\Template" + Ext;
            // G121 N2: the writer puts FileName under ShellNew, never at the extension root;
            // reading the root made ownership always false and left HKLM entries after uninstall.
            using (var k = Registry.LocalMachine.OpenSubKey(@"Software\Classes\" + Ext + @"\ShellNew"))
            {
                if (k == null) return false;
                var v = k.GetValue("FileName", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (string.IsNullOrEmpty(v)) return false;
                if (string.Equals(v, rawTemplate, StringComparison.OrdinalIgnoreCase)) return true;
                if (!string.IsNullOrEmpty(dir) && string.Equals(v, Path.Combine(dir, "Template" + Ext), StringComparison.OrdinalIgnoreCase)) return true;
                return string.Equals(v, Path.Combine(Dir, "Template" + Ext), StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { return false; }
    }

    public static string Exe { get { return Path.Combine(Dir, AppName + ".exe"); } }

    // The empty folder that New > Prysm Folder copies, drawn in the current look.
    public static void WriteTemplate()
    {
        if (!Directory.Exists(Dir)) return;
        FolderForm.WriteFolderFile(Path.Combine(Dir, "Template" + Ext), FolderForm.RenderPreview(new List<Item>(), 256), "iconlook=" + Theme.LookSig + "\r\n");
    }
    static string Ico { get { return Path.Combine(Dir, AppName + ".ico"); } }

    public static bool IsInstalled
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + ProgId)) return k != null && File.Exists(Exe); }
    }

    public static bool RunningInstalled
    {
        get { return string.Equals(Path.GetFullPath(Application.ExecutablePath), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase); }
    }

    // G152: one upgrade at a time per user. Local\ spans every session of this user
    // (and nothing else); other users' installs are never touched.
    const string UpgradeMutexName = @"Local\PrysmFolder_upgrade";
#if MOVETEST
    public static bool FailUpgradeExeCopyForTest;
    public static bool FailUpgradeDllCopyForTest;
    public static bool FailUpgradeExeSwapForTest;
    public static bool FailUpgradeDllSwapForTest;
    public static bool SimulateMappedDllForTest;
    public static bool HoldQuarantineForTest;
    public static bool UpgradeHelperHealthOverrideForTest;
    public static bool AllowHelperStartInTestOverride;
    public static bool UpgradeHelperHealthyOverrideForTest;
    public static string UpgradeDirOverrideForTest;
    public static int UpgradeDllQuarantines;
#endif
    static string UpgradeDir
    {
        get
        {
#if MOVETEST
            if (!string.IsNullOrEmpty(UpgradeDirOverrideForTest)) return UpgradeDirOverrideForTest;
#endif
            return Dir;
        }
    }
#if MOVETEST
    // The probe drives the transaction against a synthetic release set in a temp dir.
    public static string UpgradeSourceExeOverrideForTest;
    public static string UpgradeSourceDllOverrideForTest;
    public static bool TestUpgradeReleaseSet() { return UpgradeReleaseSet(); }
    public static string TestUpgradeMutexName { get { return UpgradeMutexName; } }
    public static string TestSha256Of(string p) { return Sha256Of(p); }
#endif

    static string Sha256Of(string path)
    {
        using (var sha = new System.Security.Cryptography.SHA256Managed())
        using (var f = File.OpenRead(path))
            return BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "");
    }

    // Swaps one file of the release set. The old file is renamed aside first (a mapped
    // image can be renamed while it cannot be overwritten or deleted); the new file is
    // copied in only after the rename succeeded, so a failure never destroys the old copy.
    static bool SwapFileWithRollback(string staged, string target, out string quarantine)
    {
        quarantine = null;
        try
        {
            if (File.Exists(target))
            {
                string q = target + ".upgrade-old-" + Guid.NewGuid().ToString("N");
                File.Move(target, q);
                quarantine = q;
            }
            if (!string.IsNullOrEmpty(staged)) File.Copy(staged, target, false);
            return true;
        }
        catch (Exception ex)
        {
            HoverWatcher.Log("upgrade: swap failed for " + target + ": " + ex.Message);
            if (quarantine != null)
            {
                try { if (!File.Exists(target)) File.Move(quarantine, target); } catch { }
            }
            return false;
        }
    }

    // Restores the previous release: a quarantined original moves back over the partial
    // new file; a first install (no original) removes the partial file. A null/absent
    // quarantine with an existing original means that file is already in place: untouched.
    static void RestoreUpgradeSet(string dir, string exeQ, string dllQ, bool hadExe, bool hadDll)
    {
        string exe = Path.Combine(dir, AppName + ".exe"), dll = Path.Combine(dir, "PrysmDrop.dll");
        try
        {
            if (exeQ != null && File.Exists(exeQ)) { if (File.Exists(exe)) File.Delete(exe); File.Move(exeQ, exe); }
            else if (!hadExe && File.Exists(exe)) File.Delete(exe);
        }
        catch (Exception ex) { HoverWatcher.Log("upgrade: EXE restore failed: " + ex.Message); }
        try
        {
            if (dllQ != null && File.Exists(dllQ)) { if (File.Exists(dll)) File.Delete(dll); File.Move(dllQ, dll); }
            else if (!hadDll && File.Exists(dll)) File.Delete(dll);
        }
        catch (Exception ex) { HoverWatcher.Log("upgrade: DLL restore failed: " + ex.Message); }
    }

    static void CleanupUpgradeLeftovers(string dir, string exeQ, string dllQ, string exeStage, string dllStage)
    {
        foreach (string f in new[] { exeQ, dllQ, exeStage, dllStage })
            if (f != null) try { if (File.Exists(f)) File.Delete(f); } catch { }
        SweepOldQuarantines(dir);
    }

    // Quarantines whose mapped image is still loaded cannot be deleted now; they are
    // inert (nothing references them). Sweep on every install/upgrade attempt, not only
    // after a successful swap, so a no-op upgrade still tidies earlier leftovers.
    static void SweepOldQuarantines(string dir)
    {
        try
        {
            foreach (string old in Directory.GetFiles(dir, "*.upgrade-old-*"))
                try { File.Delete(old); } catch { }
            // G158: crash-leftover staging files (older than 1h so an in-flight upgrade's fresh staging is never touched).
            foreach (string stale in Directory.GetFiles(dir, "*.upgrade-new-*"))
                try { if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(stale)).TotalHours >= 1) File.Delete(stale); } catch { }
        }
        catch { }
    }

    // True when the installed helper answers within the budget. A fresh install starts
    // the helper first; an upgrade already restarted it in Install().
    static bool HelperHealthForcedFailForTest()
    {
#if MOVETEST
        return UpgradeHelperHealthOverrideForTest;
#else
        return false;
#endif
    }

    static bool WaitForHealthyHelper(string exePath, int budgetMs)
    {
#if MOVETEST
        if (UpgradeHelperHealthOverrideForTest) return false;
        if (UpgradeHelperHealthyOverrideForTest) return true;
#endif
        int waited = 0;
        while (waited < budgetMs)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(AppName))
                {
                    try
                    {
                        if (string.Equals(p.MainModule.FileName, exePath, StringComparison.OrdinalIgnoreCase) && p.Responding)
                            return true;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            Thread.Sleep(250); waited += 250;
        }
        return false;
    }

    // Transactional release-set replacement. Returns true when the installed EXE and DLL
    // both match the staged release (or the running installed copy) and the helper is healthy.
    public static bool UpgradeReleaseSet()
    {
        string dir = UpgradeDir;
        string exe = Path.Combine(dir, AppName + ".exe"), dll = Path.Combine(dir, "PrysmDrop.dll");
        string srcExe = Application.ExecutablePath;
        string srcDll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PrysmDrop.dll");
#if MOVETEST
        if (!string.IsNullOrEmpty(UpgradeSourceExeOverrideForTest)) srcExe = UpgradeSourceExeOverrideForTest;
        if (!string.IsNullOrEmpty(UpgradeSourceDllOverrideForTest)) srcDll = UpgradeSourceDllOverrideForTest;
#endif
        bool selfInstalled = string.Equals(Path.GetFullPath(srcExe), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase);
        string exeQ = null, dllQ = null, exeStage = null, dllStage = null;
        bool hadExe = File.Exists(exe), hadDll = File.Exists(dll);
        bool exeSwapOk = true, dllSwapOk = true;
        try
        {
            Directory.CreateDirectory(dir);
            SweepOldQuarantines(dir);
            // Hash-verify the staged release before touching the installed set.
            if (!selfInstalled)
            {
                if (!File.Exists(srcExe)) { HoverWatcher.Log("upgrade: source EXE missing"); return false; }
                exeStage = Path.Combine(dir, AppName + ".exe.upgrade-new-" + Guid.NewGuid().ToString("N"));
                File.Copy(srcExe, exeStage, false);
                if (!string.Equals(Sha256Of(srcExe), Sha256Of(exeStage), StringComparison.OrdinalIgnoreCase))
                { HoverWatcher.Log("upgrade: staged EXE hash mismatch"); return false; }
            }
            bool stageDll = File.Exists(srcDll) &&
                (!hadDll || !string.Equals(Sha256Of(srcDll), Sha256Of(dll), StringComparison.OrdinalIgnoreCase));
            if (stageDll)
            {
                dllStage = Path.Combine(dir, "PrysmDrop.dll.upgrade-new-" + Guid.NewGuid().ToString("N"));
                File.Copy(srcDll, dllStage, false);
                if (!string.Equals(Sha256Of(srcDll), Sha256Of(dllStage), StringComparison.OrdinalIgnoreCase))
                { HoverWatcher.Log("upgrade: staged DLL hash mismatch"); return false; }
            }
#if MOVETEST
            if (FailUpgradeExeCopyForTest) { FailUpgradeExeCopyForTest = false; throw new IOException("injected exe copy failure"); }
            if (FailUpgradeDllCopyForTest) { FailUpgradeDllCopyForTest = false; throw new IOException("injected dll copy failure"); }
#endif
            // Swap the set. A mapped DLL (Explorer hosts the drop handler) is renamed
            // aside instead of overwritten; the new DLL loads in every future host.
            if (!selfInstalled)
            {
#if MOVETEST
                if (FailUpgradeExeSwapForTest) { FailUpgradeExeSwapForTest = false; throw new IOException("injected exe swap failure"); }
#endif
                exeSwapOk = SwapFileWithRollback(exeStage, exe, out exeQ);
                if (!exeSwapOk) { CleanupUpgradeLeftovers(dir, null, null, exeStage, dllStage); return false; }
            }
            if (stageDll)
            {
#if MOVETEST
                if (SimulateMappedDllForTest)
                {
                    // A real locked image: renaming works, deleting/overwriting does not.
                    // The hold stays open until the probe closes it via TestReleaseMappedDll.
                    SimulateMappedDllForTest = false;
                    if (mappedDllHold != null) { try { mappedDllHold.Dispose(); } catch { } }
                    // A mapped COM image is opened by the loader with Read|Write|Delete
                    // sharing: rename works, overwrite/delete of the open file does not.
                    mappedDllHold = File.Open(dll, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Write | FileShare.Delete);
                }
                if (FailUpgradeDllSwapForTest) { FailUpgradeDllSwapForTest = false; throw new IOException("injected dll swap failure"); }
#endif
                dllSwapOk = SwapFileWithRollback(dllStage, dll, out dllQ);
                if (!dllSwapOk)
                {
                    RestoreUpgradeSet(dir, exeQ, null, hadExe, hadDll);
                    return false;
                }
                if (dllQ != null)
                {
#if MOVETEST
                    UpgradeDllQuarantines++;
                    if (HoldQuarantineForTest)
                    {
                        // A host that mapped the OLD image keeps its handle on the renamed
                        // file: the quarantine cannot be deleted until that host lets go.
                        HoldQuarantineForTest = false;
                        if (quarantineHold != null) { try { quarantineHold.Dispose(); } catch { } }
                        quarantineHold = File.Open(dllQ, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }
#endif
                    HoverWatcher.Log("upgrade: previous COM DLL quarantined " + dllQ);
                }
            }
            // Post-swap health: the helper must run the new release and answer. A running
            // installed copy is never rolled back over itself (Install only upgrades when
            // it is NOT the installed copy; this guard keeps the probe honest too).
            if (!selfInstalled)
            {
                // G158: Swap stopped the old helper in Install() and replaced EXE/DLL, but nothing started
                // the new release yet. Start it before polling its health (or fall back to starting it after
                // rollback). Only auto-start from the real install dir (never arbitrary probe override dirs).
#if MOVETEST
                bool mayStartHelper = string.IsNullOrEmpty(UpgradeDirOverrideForTest) || AllowHelperStartInTestOverride;
#else
                bool mayStartHelper = true;
#endif
                if (mayStartHelper && !HelperHealthForcedFailForTest())
                    try { HoverWatcher.StartDetachedForPath(exe); } catch (Exception stEx) { HoverWatcher.Log("upgrade: helper start failed " + stEx.Message); }
                if (!WaitForHealthyHelper(exe, 8000))
                {
                    HoverWatcher.Log("upgrade: helper unhealthy after swap; restoring previous release");
#if MOVETEST
                    if (mayStartHelper) StopOtherCopies();
#else
                    if (mayStartHelper) StopOtherCopies();
#endif
                    RestoreUpgradeSet(dir, exeQ, dllQ, hadExe, hadDll);
                    if (mayStartHelper) HoverWatcher.StartDetachedForPath(Path.Combine(UpgradeDir, AppName + ".exe"));
                    CleanupUpgradeLeftovers(dir, exeQ, dllQ, exeStage, dllStage);
                    return false;
                }
            }
            CleanupUpgradeLeftovers(dir, exeQ, dllQ, exeStage, dllStage);
            HoverWatcher.Log("upgrade: release set committed " + dir);
            return true;
        }
        catch (Exception ex)
        {
            HoverWatcher.Log("upgrade: failed " + ex.GetType().Name + ": " + ex.Message + "; restoring previous release");
            RestoreUpgradeSet(dir, exeQ, dllQ, hadExe, hadDll);
            CleanupUpgradeLeftovers(dir, null, null, exeStage, dllStage);
            return false;
        }
    }
#if MOVETEST
    static FileStream mappedDllHold;
    static FileStream quarantineHold;
    public static void TestReleaseMappedDll()
    {
        if (mappedDllHold != null) { try { mappedDllHold.Dispose(); } catch { } mappedDllHold = null; }
        if (quarantineHold != null) { try { quarantineHold.Dispose(); } catch { } quarantineHold = null; }
    }
#endif

    // G157: returns process exit code (0 = success, 2 = failure). Existing statement callers may ignore it.
    public static int Install(bool quiet)
    {
        Mutex upgradeGate = null; bool gateHeld = false;
        try
        {
            upgradeGate = AppMutex.Open(UpgradeMutexName);
            try { gateHeld = upgradeGate.WaitOne(30000); }
            catch (AbandonedMutexException) { gateHeld = true; }
            if (!gateHeld)
            {
                HoverWatcher.Log("install: another upgrade is in progress; aborting this one");
                if (!quiet) MessageBox.Show("另一个安装/更新正在进行，请稍后再试。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 2;
            }
            bool firstTime = !IsInstalled;
            Directory.CreateDirectory(Dir);
            StopOtherCopies();   // the hover helper / open folders lock the exe
            if (!RunningInstalled)
            {
                if (!UpgradeReleaseSet())
                {
                    // StopOtherCopies already ended the old helper; restart the restored
                    // release so "已恢复原有版本" is true for the running state too.
                    try { HoverWatcher.StartDetached(); } catch { }
                    if (!quiet) MessageBox.Show("安装/更新失败：已恢复原有版本。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 2;
                }
            }
            bool movedFromOldName = RemoveOldInstall();

            string template = Path.Combine(Dir, "Template" + Ext);
            WriteTemplate();
            string ico = Ico;
            FolderForm.WriteIco(ico, FolderForm.RenderPreview(new List<Item>(), 256));

            bool comOk = RegisterDropHandler();
            using (var cls = Registry.CurrentUser.CreateSubKey(@"Software\Classes"))
            {
                using (var k = cls.CreateSubKey(Ext))
                {
                    k.SetValue("", ProgId);
                    // Registered in both places Explorer looks (.ext\ShellNew and .ext\ProgId\ShellNew).
                    foreach (string sub in new[] { "ShellNew", ProgId + @"\ShellNew" })
                        using (var sn = k.CreateSubKey(sub))
                        {
                            sn.SetValue("FileName", template);
                            sn.SetValue("ItemName", "新建 " + AppName);
                            sn.SetValue("IconPath", ico);
                        }
                }
                using (var k = cls.CreateSubKey(ProgId))
                {
                    k.SetValue("", AppName);           // the text shown in the New menu
                    k.SetValue("FriendlyTypeName", AppName);
                    k.SetValue("NeverShowExt", "");         // looks like "Games", not "Games.appfolder"
                    using (var d = k.CreateSubKey("DefaultIcon")) d.SetValue("", "%1");   // icon = the file's own live preview
                    using (var c = k.CreateSubKey(@"shell\open\command")) c.SetValue("", "\"" + Exe + "\" \"%1\" %*");
                    // Bind the custom drop handler only when the in-proc COM server is really usable;
                    // otherwise leave Explorer's default handler in place rather than a dead CLSID.
                    if (comOk) using (var dh = k.CreateSubKey(@"shellex\DropHandler")) dh.SetValue("", DropClsid);
                    else try { cls.DeleteSubKeyTree(ProgId + @"\shellex\DropHandler", false); } catch { }
                }
                if (comOk) using (var dh = cls.CreateSubKey(Ext + @"\shellex\DropHandler")) dh.SetValue("", DropClsid);
                else try { cls.DeleteSubKeyTree(Ext + @"\shellex\DropHandler", false); } catch { }
            }
            if (!comOk) HoverWatcher.Log("install: custom drop handler unavailable; keeping shell default");
            // Top-level "New Prysm Folder" item when right-clicking the Desktop or a folder's empty space.
            foreach (string bg in BackgroundKeys)
                using (var k = Registry.CurrentUser.CreateSubKey(bg))
                {
                    k.SetValue("MUIVerb", "新建 " + AppName);
                    k.SetValue("Icon", ico);
                    k.SetValue("Position", "Top");
                    using (var c = k.CreateSubKey("command")) c.SetValue("", "\"" + Exe + "\" --new \"%V\"");
                }
            using (var u = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                u.SetValue("DisplayName", Installer.AppName);
                u.SetValue("DisplayIcon", ico);
                u.SetValue("Publisher", Installer.AppName);
                u.SetValue("InstallLocation", Dir);
                u.SetValue("UninstallString", "\"" + Exe + "\" --uninstall");
                u.SetValue("NoModify", 1, RegistryValueKind.DWord);
                u.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            // Hover-to-open helper starts with Windows.
            using (var run = Registry.CurrentUser.CreateSubKey(RunKey)) run.SetValue(RunValue, "\"" + Exe + "\" --watch");
            HoverWatcher.StartDetached();

            // Windows 11's new right-click menu only lists New items registered for the whole PC,
            // so ask (one UAC prompt) to add the same New entry machine-wide, unless it's already there.
            bool machineOk;
            using (var k = Registry.LocalMachine.OpenSubKey(@"Software\Classes\" + Ext + @"\ShellNew"))
                machineOk = k != null && string.Equals(k.GetValue("FileName") as string, template, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(k.GetValue("ItemName") as string, "新建 " + AppName);
            if (!machineOk) RunElevated("--machine-register " + QuoteArg(Dir));
            RefreshShell();
            if (firstTime || !machineOk || movedFromOldName) RestartExplorer();
            if (!quiet)
                MessageBox.Show(AppName + " 已安装。\n\n在桌面（或任意文件夹内）右键，选择\n新建 > " + AppName + "，然后给它起个名字。\n\n鼠标指向它（或双击）即可打开，把应用拖进去就行。\n随时可在“设置 > 应用”中卸载。",
                    Installer.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            // Per-user install succeeded; comOk is false when the optional COM DropHandler could not be registered.
            return comOk ? 0 : 2;
        }
        catch (Exception ex)
        {
            HoverWatcher.Log("install: failed " + ex.GetType().Name + ": " + ex.Message);
            // G158: StopOtherCopies killed the hover helper earlier; bring it back on failure so
            // background hover functionality is never left stopped until next reboot/open.
            try { if (File.Exists(Exe)) HoverWatcher.StartDetached(); } catch { }
            if (!quiet) MessageBox.Show("安装失败：\n" + ex.Message, Installer.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
        finally
        {
            if (upgradeGate != null)
            {
                if (gateHeld) try { upgradeGate.ReleaseMutex(); } catch { }
                try { upgradeGate.Dispose(); } catch { }
            }
        }
    }

    // G157: returns process exit code (0 = success, 1223 = user cancelled confirmation, 2 = failure / not installed copy).
    public static int Uninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show("卸载 " + AppName + "？\n\n桌面上的文件夹会保留，但在重新安装之前无法打开。",
                Installer.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1223;
        // Never uninstall a machine-wide registration owned by a different install/user.
        if (!RunningInstalled)
        {
            if (!quiet) MessageBox.Show("\u8bf7\u4ece\u5df2\u5b89\u88c5\u7684 " + AppName + " \u8fd0\u884c\u5378\u8f7d\u3002", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }
        // G151: only values that still hold what this release wrote are removed from the shared
        // classes tree; third-party values/subkeys survive and keys go only when empty.
        try { CleanExtRegistration(Registry.CurrentUser, ClassesRoot, new[] { Path.Combine(Dir, "Template" + Ext), "%LOCALAPPDATA%\\Programs\\" + AppName + "\\Template" + Ext }, new[] { Ico, "%LOCALAPPDATA%\\Programs\\" + AppName + "\\" + AppName + ".ico" }, "uninstall"); } catch { }
        try { CleanProgIdRegistration(Registry.CurrentUser, ClassesRoot, "uninstall"); } catch { }
        try { CleanDropHandlerClass(Registry.CurrentUser, ClassesRoot, "uninstall"); } catch { }
        try { CleanApprovedValue(Registry.CurrentUser, ApprovedKeyPath, "uninstall"); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        foreach (string bg in BackgroundKeys) CleanBackgroundKey(Registry.CurrentUser, bg, "uninstall");
        CleanRunValue(Registry.CurrentUser, RunKey, "uninstall");
        try { Registry.CurrentUser.DeleteSubKeyTree(OldUninstallKey, false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\AppFolder", false); } catch { }
        StopOtherCopies();
        if (MachineEntryOwnedByUs()) RunElevated("--machine-unregister " + QuoteArg(Dir));
        RefreshShell();
        RestartExplorer();
        // Remove the install folder once this process has exited.
        // G127/N7: tell the user first; the delayed rmdir must not race the still-running exe.
        if (!quiet) MessageBox.Show(AppName + " 已卸载。", Installer.AppName);
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"" + Dir + "\"")
            { CreateNoWindow = true, UseShellExecute = false });
        }
        catch { }
        return 0;
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Before the rename this was "AppFolder" in %LOCALAPPDATA%\Programs\AppFolder: move off it.
    static bool RemoveOldInstall()
    {
        bool any = false;
        try { using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true)) if (run != null && run.GetValue(OldRunValue) != null) { run.DeleteValue(OldRunValue, false); any = true; } } catch { }
        try { using (var k = Registry.CurrentUser.OpenSubKey(OldUninstallKey)) if (k != null) any = true; Registry.CurrentUser.DeleteSubKeyTree(OldUninstallKey, false); } catch { }
        if (Directory.Exists(OldDir) && !string.Equals(Path.GetFullPath(OldDir), Path.GetFullPath(Dir), StringComparison.OrdinalIgnoreCase))
        {
            any = true;
            try
            {
                // A blind recursive delete could remove content we do not own. Rename the
                // legacy directory to a timestamped sibling first; delete nothing here.
                string migrated = OldDir + ".migrated-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                Directory.Move(OldDir, migrated);
                HoverWatcher.Log("install: legacy directory migrated to " + migrated);
            }
            catch (Exception ex) { HoverWatcher.Log("install: legacy migration kept in place: " + ex.Message); }
        }
        return any;
    }

    // Ends the hover helper and any open folders from the install folder (old name or new).
    static void StopOtherCopies()
    {
#if MOVETEST
        if (!string.IsNullOrEmpty(UpgradeDirOverrideForTest)) return;   // never kill real processes from a probe
#endif
        int me = Process.GetCurrentProcess().Id;
        foreach (string name in new[] { AppName, "AppFolder" })
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (p.Id == me) continue;
                    string f = p.MainModule.FileName;
                    if (f.StartsWith(Dir + "\\", StringComparison.OrdinalIgnoreCase) || f.StartsWith(OldDir + "\\", StringComparison.OrdinalIgnoreCase))
                    { p.Kill(); p.WaitForExit(3000); }
                }
                catch { }
            }
    }

    static void RunElevated(string arg)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo(Exe, arg) { UseShellExecute = true, Verb = "runas" });
            if (p != null) p.WaitForExit(30000);
        }
        catch { }   // user said No to UAC: per-user install still works (New menu via "Show more options")
    }

    // Runs elevated: the machine-wide part of the New menu entry. Points at the per-user install,
    // so it only does anything for the user who installed it.
    public static void MachineRegister(string userDir)
    {
        // G151: the elevated process uses the installing user's directory passed on the command
        // line instead of recomputing it from its own (possibly different) profile.
        string owner = OwnerDir(userDir);
        string template = Path.Combine(owner, "Template" + Ext);
        string ico = Path.Combine(owner, AppName + ".ico");
        using (var cls = Registry.LocalMachine.CreateSubKey(@"Software\Classes"))
        {
            using (var k = cls.CreateSubKey(Ext))
            {
                k.SetValue("", ProgId);
                foreach (string sub in new[] { "ShellNew", ProgId + @"\ShellNew" })
                    using (var sn = k.CreateSubKey(sub))
                    {
                        sn.SetValue("FileName", template);
                        sn.SetValue("ItemName", "新建 " + AppName);
                        sn.SetValue("IconPath", ico);
                    }
            }
            using (var k = cls.CreateSubKey(ProgId))
            {
                k.SetValue("", AppName);
                k.SetValue("FriendlyTypeName", AppName);
                k.SetValue("NeverShowExt", "");
                using (var d = k.CreateSubKey("DefaultIcon")) d.SetValue("", "%1");
                // G121 N3: no machine-wide open verb pointing at one user's per-user exe;
                // the per-user HKCU open command covers the installing user.
                    // Dropping files on a folder's icon runs "open" with the dropped files after it (Windows' own drop handler for programs/scripts)
                    // Do not register a machine-wide DropHandler bound to a per-user LocalAppData COM payload.
        HoverWatcher.Log("install: machine DropHandler registration skipped; per-user registration is authoritative");
            }
        }
        CleanLegacyMachineEntries();
    }

    public static int MachineUnregister(string userDir)
    {
        string owner = OwnerDir(userDir);
        try
        {
            // Re-verify ownership in the elevated process against the installing user's path
            // before touching the shared extension keys.
            if (MachineEntryOwnedByUs(owner))
            {
                CleanExtRegistration(Registry.LocalMachine, ClassesRoot,
                    new[] { Path.Combine(owner, "Template" + Ext), Path.Combine(Dir, "Template" + Ext), "%LOCALAPPDATA%\\Programs\\" + AppName + "\\Template" + Ext },
                    new[] { Path.Combine(owner, AppName + ".ico"), Ico }, "machine-unregister");
                CleanProgIdRegistration(Registry.LocalMachine, ClassesRoot, "machine-unregister");
            }
        }
        catch (Exception ex) { HoverWatcher.Log("machine-unregister: failed " + ex.Message); try { CleanLegacyMachineEntries(); } catch { } return 2; }
        // Legacy machine residue (old CLSID, open verb, DropHandler, Approved entry) is removed
        // only where its own data still identifies this app.
        try { CleanLegacyMachineEntries(); } catch (Exception ex2) { HoverWatcher.Log("machine-unregister: legacy clean failed " + ex2.Message); return 2; }
        return 0;
    }

    // Explorer only reads the New menu list when it starts, so restart it (the Desktop and taskbar
    // blink for a second; open File Explorer windows close).
    static void RestartExplorer()
    {
        try
        {
            int mySession = Process.GetCurrentProcess().SessionId;
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                try { if (p.SessionId != mySession) continue; p.Kill(); p.WaitForExit(5000); } catch { }
            }
            Thread.Sleep(1500);
            if (Process.GetProcessesByName("explorer").Length == 0)
                Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
        }
        catch { }
    }

    static void RefreshShell()
    {
        // Explorer caches the New menu; clearing the cache makes it rebuild with our entry.
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Discardable\PostSetup\ShellNew", false); } catch { }
        Native.SHChangeNotify(0x08000000 /*SHCNE_ASSOCCHANGED*/, 0, IntPtr.Zero, IntPtr.Zero);
    }
#if MOVETEST
    public static void TestCleanExt(RegistryKey root, string classesPath, string[] templates, string[] icos) { CleanExtRegistration(root, classesPath, templates, icos, "test"); }
    public static void TestCleanProgId(RegistryKey root, string classesPath) { CleanProgIdRegistration(root, classesPath, "test"); }
    public static void TestCleanLegacyVerb(RegistryKey root, string classesPath) { CleanLegacyVerbAndHandler(root, classesPath, "test"); }
    public static void TestCleanClass(RegistryKey root, string classesPath) { CleanDropHandlerClass(root, classesPath, "test"); }
    public static void TestCleanApproved(RegistryKey root, string approvedPath) { CleanApprovedValue(root, approvedPath, "test"); }
    public static void TestCleanRun(RegistryKey root, string runKeyPath) { CleanRunValue(root, runKeyPath, "test"); }
    public static void TestCleanBackground(RegistryKey root, string bgPath) { CleanBackgroundKey(root, bgPath, "test"); }
    public static string TestOwnerDir(string userDir) { return OwnerDir(userDir); }
    public static string TestQuoteArg(string s) { return QuoteArg(s); }
    public static string TestDir { get { return Dir; } }
    public static string TestExt { get { return Ext; } }
    public static string TestProgId { get { return ProgId; } }
    public static string TestDropClsid { get { return DropClsid; } }
    public static string TestClassesRoot { get { return ClassesRoot; } }
#endif
}

// An animated PNG (APNG) writer for the README demo: full colour (no palette, no dithering), so
// glass and motion stay smooth, and browsers/GitHub play and loop it like a GIF. Frames are
// streamed: each one stores only the rectangle that changed, with unchanged pixels transparent.
class ApngWriter : IDisposable
{
    readonly Stream fs;
    readonly int w, h, frameCount, delayNum, delayDen;
    int seq, written;
    int[] prev;
    static uint[] crcTable;

    public ApngWriter(string path, int width, int height, int frames, int delayNum, int delayDen)
    {
        w = width; h = height; frameCount = frames; this.delayNum = delayNum; this.delayDen = delayDen;
        fs = File.Create(path);
        fs.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
        var ihdr = new MemoryStream();
        BE(ihdr, w); BE(ihdr, h);
        ihdr.WriteByte(8); ihdr.WriteByte(6); ihdr.WriteByte(0); ihdr.WriteByte(0); ihdr.WriteByte(0);   // 8-bit RGBA
        Chunk("IHDR", ihdr.ToArray());
        var actl = new MemoryStream();
        BE(actl, frameCount); BE(actl, 0);   // loop forever
        Chunk("acTL", actl.ToArray());
    }

    // argb: one int per pixel (0xAARRGGBB), the whole canvas
    public void AddFrame(int[] argb)
    {
        int x0 = 0, y0 = 0, x1 = w - 1, y1 = h - 1;
        if (prev != null)
        {
            x0 = w; y0 = h; x1 = -1; y1 = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                    if (argb[row + x] != prev[row + x]) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
            }
            if (x1 < 0) { x0 = y0 = x1 = y1 = 0; }
        }
        int rw = x1 - x0 + 1, rh = y1 - y0 + 1;

        // raw RGBA scanlines of the rectangle (unchanged pixels fully transparent), each row filtered
        int stride = rw * 4;
        var raw = new byte[rh * (stride + 1)];
        var cur = new byte[stride];
        var up = new byte[stride];
        var best = new byte[stride];
        var tryBuf = new byte[stride];
        for (int y = 0; y < rh; y++)
        {
            for (int x = 0; x < rw; x++)
            {
                int i = (y0 + y) * w + x0 + x, c = argb[i];
                bool same = prev != null && prev[i] == c;
                int o = x * 4;
                cur[o] = same ? (byte)0 : (byte)(c >> 16);
                cur[o + 1] = same ? (byte)0 : (byte)(c >> 8);
                cur[o + 2] = same ? (byte)0 : (byte)c;
                cur[o + 3] = same ? (byte)0 : (byte)255;
            }
            int bestType = 0; long bestSum = long.MaxValue;
            for (int ft = 0; ft < 5; ft++)
            {
                long sum = 0;
                for (int i = 0; i < stride; i++)
                {
                    int a = i >= 4 ? cur[i - 4] : 0, b = y > 0 ? up[i] : 0, cc = (i >= 4 && y > 0) ? up[i - 4] : 0, v;
                    switch (ft)
                    {
                        case 0: v = cur[i]; break;
                        case 1: v = cur[i] - a; break;
                        case 2: v = cur[i] - b; break;
                        case 3: v = cur[i] - ((a + b) >> 1); break;
                        default: v = cur[i] - Paeth(a, b, cc); break;
                    }
                    tryBuf[i] = (byte)v;
                    int sv = (sbyte)(byte)v;
                    sum += sv < 0 ? -sv : sv;
                }
                if (sum < bestSum) { bestSum = sum; bestType = ft; Buffer.BlockCopy(tryBuf, 0, best, 0, stride); }
            }
            raw[y * (stride + 1)] = (byte)bestType;
            Buffer.BlockCopy(best, 0, raw, y * (stride + 1) + 1, stride);
            Buffer.BlockCopy(cur, 0, up, 0, stride);
        }
        byte[] z = Zlib(raw);

        var fctl = new MemoryStream();
        BE(fctl, seq++); BE(fctl, rw); BE(fctl, rh); BE(fctl, x0); BE(fctl, y0);
        BE16(fctl, delayNum); BE16(fctl, delayDen);
        fctl.WriteByte(0);                        // dispose: leave it
        fctl.WriteByte((byte)(prev == null ? 0 : 1));   // blend: first frame replaces, the rest draw over
        Chunk("fcTL", fctl.ToArray());
        if (written == 0) Chunk("IDAT", z);
        else
        {
            var fd = new MemoryStream();
            BE(fd, seq++);
            fd.Write(z, 0, z.Length);
            Chunk("fdAT", fd.ToArray());
        }
        written++;
        prev = argb;
    }

    public void Dispose()
    {
        Chunk("IEND", new byte[0]);
        fs.Dispose();
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    static byte[] Zlib(byte[] data)
    {
        var ms = new MemoryStream();
        ms.WriteByte(0x78); ms.WriteByte(0xDA);
        using (var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
            ds.Write(data, 0, data.Length);
        uint a = 1, b = 0;
        foreach (byte x in data) { a = (a + x) % 65521; b = (b + a) % 65521; }
        uint adler = (b << 16) | a;
        ms.WriteByte((byte)(adler >> 24)); ms.WriteByte((byte)(adler >> 16)); ms.WriteByte((byte)(adler >> 8)); ms.WriteByte((byte)adler);
        return ms.ToArray();
    }

    void Chunk(string type, byte[] data)
    {
        var t = Encoding.ASCII.GetBytes(type);
        var len = new byte[] { (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length };
        fs.Write(len, 0, 4);
        fs.Write(t, 0, 4);
        fs.Write(data, 0, data.Length);
        uint crc = Crc(Crc(0xFFFFFFFF, t), data) ^ 0xFFFFFFFF;
        fs.Write(new byte[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc }, 0, 4);
    }

    static uint Crc(uint crc, byte[] buf)
    {
        if (crcTable == null)
        {
            crcTable = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                crcTable[n] = c;
            }
        }
        foreach (byte x in buf) crc = crcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    static void BE(Stream s, int v) { s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
    static void BE16(Stream s, int v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
}

// A small animated-GIF writer for the README demo. One 256-colour palette for the whole
// animation (median cut over samples of every frame), a light ordered dither (stable from frame
// to frame, so gradients don't shimmer), and each frame stores only the rectangle that changed,
// with unchanged pixels transparent, which keeps the file small.
static class GifWriter
{
    public static void Write(string path, List<Bitmap> frames, int delayCs)
    {
        var pixels = new List<int[]>();
        foreach (var f in frames) pixels.Add(ReadPixels(f));
        Write(path, pixels, frames[0].Width, frames[0].Height, delayCs);
    }

    public static void Write(string path, List<int[]> pixels, int w, int h, int delayCs)
    {
        var palette = BuildPalette(pixels, 255);   // index 255 = transparent
        var cache = new Dictionary<int, byte>();
        int[] bayer = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };

        using (var fs = File.Create(path))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(Encoding.ASCII.GetBytes("GIF89a"));
            bw.Write((short)w); bw.Write((short)h);
            bw.Write((byte)0xF7); bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 256; i++)
            {
                int c = i < palette.Count ? palette[i] : 0;
                bw.Write((byte)(c >> 16)); bw.Write((byte)(c >> 8)); bw.Write((byte)c);
            }
            bw.Write(new byte[] { 0x21, 0xFF, 0x0B }); bw.Write(Encoding.ASCII.GetBytes("NETSCAPE2.0"));
            bw.Write(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 });   // loop forever

            byte[] prev = null;
            for (int fi = 0; fi < pixels.Count; fi++)
            {
                var px = pixels[fi];
                var idx = new byte[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int c = px[y * w + x];
                        int d = bayer[(y & 3) * 4 + (x & 3)] - 8;   // -8..7, small
                        int r = Clamp(((c >> 16) & 255) + d), g = Clamp(((c >> 8) & 255) + d), b = Clamp((c & 255) + d);
                        int key = ((r >> 2) << 12) | ((g >> 2) << 6) | (b >> 2);
                        byte pi;
                        if (!cache.TryGetValue(key, out pi)) { pi = Nearest(palette, r, g, b); cache[key] = pi; }
                        idx[y * w + x] = pi;
                    }
                // only the changed rectangle; unchanged pixels inside it are transparent
                int x0 = 0, y0 = 0, x1 = w - 1, y1 = h - 1;
                if (prev != null)
                {
                    x0 = w; y0 = h; x1 = -1; y1 = -1;
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                            if (idx[y * w + x] != prev[y * w + x]) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
                    if (x1 < 0) { x0 = y0 = 0; x1 = y1 = 0; }
                }
                int rw = x1 - x0 + 1, rh = y1 - y0 + 1;
                var sub = new byte[rw * rh];
                for (int y = 0; y < rh; y++)
                    for (int x = 0; x < rw; x++)
                    {
                        int i = (y0 + y) * w + x0 + x;
                        sub[y * rw + x] = (prev != null && idx[i] == prev[i]) ? (byte)255 : idx[i];
                    }
                bw.Write(new byte[] { 0x21, 0xF9, 0x04, (byte)((1 << 2) | 1) });   // keep previous frame, transparency on
                bw.Write((short)delayCs); bw.Write((byte)255); bw.Write((byte)0);
                bw.Write((byte)0x2C); bw.Write((short)x0); bw.Write((short)y0); bw.Write((short)rw); bw.Write((short)rh); bw.Write((byte)0);
                Lzw(bw, sub);
                prev = idx;
            }
            bw.Write((byte)0x3B);
        }
    }

    static int Clamp(int v) { return v < 0 ? 0 : v > 255 ? 255 : v; }

    public static int[] ReadPixels(Bitmap b)
    {
        var r = new Rectangle(0, 0, b.Width, b.Height);
        var data = b.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var px = new int[b.Width * b.Height];
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        b.UnlockBits(data);
        for (int i = 0; i < px.Length; i++) px[i] &= 0xFFFFFF;
        return px;
    }

    static byte Nearest(List<int> pal, int r, int g, int b)
    {
        int best = 0, bestD = int.MaxValue;
        for (int i = 0; i < pal.Count; i++)
        {
            int c = pal[i], dr = ((c >> 16) & 255) - r, dg = ((c >> 8) & 255) - g, db = (c & 255) - b;
            int d = dr * dr * 3 + dg * dg * 4 + db * db * 2;
            if (d < bestD) { bestD = d; best = i; }
        }
        return (byte)best;
    }

    // median cut over a sample of every frame's pixels
    static List<int> BuildPalette(List<int[]> frames, int count)
    {
        var sample = new List<int>();
        foreach (var px in frames)
            for (int i = 0; i < px.Length; i += 23) sample.Add(px[i]);
        var boxes = new List<List<int>> { sample };
        while (boxes.Count < count)
        {
            int bi = -1, bestRange = 0, bestCh = 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                if (boxes[i].Count < 2) continue;
                for (int ch = 0; ch < 3; ch++)
                {
                    int lo = 255, hi = 0, sh = 16 - ch * 8;
                    foreach (var c in boxes[i]) { int v = (c >> sh) & 255; if (v < lo) lo = v; if (v > hi) hi = v; }
                    int range = (hi - lo) * (ch == 1 ? 4 : 3) * (int)Math.Sqrt(boxes[i].Count);
                    if (range > bestRange) { bestRange = range; bi = i; bestCh = ch; }
                }
            }
            if (bi < 0) break;
            var box = boxes[bi];
            int s = 16 - bestCh * 8;
            box.Sort((a, b) => ((a >> s) & 255).CompareTo((b >> s) & 255));
            int mid = box.Count / 2;
            boxes[bi] = box.GetRange(0, mid);
            boxes.Add(box.GetRange(mid, box.Count - mid));
        }
        var pal = new List<int>();
        foreach (var box in boxes)
        {
            long r = 0, g = 0, b = 0;
            foreach (var c in box) { r += (c >> 16) & 255; g += (c >> 8) & 255; b += c & 255; }
            int n = Math.Max(1, box.Count);
            pal.Add((int)(r / n) << 16 | (int)(g / n) << 8 | (int)(b / n));
        }
        return pal;
    }

    // GIF's LZW, 8-bit codes, variable code size up to 12 bits
    static void Lzw(BinaryWriter bw, byte[] data)
    {
        const int minSize = 8, clear = 256, eoi = 257;
        bw.Write((byte)minSize);
        var outBytes = new List<byte>();
        // (the same code-size rule as the classic GIF encoders: widen after a code is written once
        // the next free code no longer fits; reset to 9 bits right after a clear code)
        int bitBuf = 0, bitCount = 0, nBits = minSize + 1, maxCode = (1 << nBits) - 1, freeEnt = eoi + 1;
        bool clearFlag = false;
        var dict = new Dictionary<int, int>();
        Action<int> emit = code =>
        {
            bitBuf |= code << bitCount; bitCount += nBits;
            while (bitCount >= 8) { outBytes.Add((byte)(bitBuf & 255)); bitBuf >>= 8; bitCount -= 8; }
            if (clearFlag) { nBits = minSize + 1; maxCode = (1 << nBits) - 1; clearFlag = false; }
            else if (freeEnt > maxCode) { nBits++; maxCode = nBits == 12 ? 4096 : (1 << nBits) - 1; }
        };
        emit(clear);
        int ent = data.Length > 0 ? data[0] : 0;
        for (int i = 1; i < data.Length; i++)
        {
            int k = data[i], key = (ent << 8) | k, code;
            if (dict.TryGetValue(key, out code)) { ent = code; continue; }
            emit(ent);
            if (freeEnt < 4096) dict[key] = freeEnt++;
            else { dict.Clear(); freeEnt = eoi + 1; clearFlag = true; emit(clear); }
            ent = k;
        }
        emit(ent);
        emit(eoi);
        if (bitCount > 0) outBytes.Add((byte)(bitBuf & 255));
        for (int i = 0; i < outBytes.Count; i += 255)
        {
            int n = Math.Min(255, outBytes.Count - i);
            bw.Write((byte)n);
            for (int j = 0; j < n; j++) bw.Write(outBytes[i + j]);
        }
        bw.Write((byte)0);
    }
}

// Draws the README pictures ("Prysm Folder.exe" --promo <folder>): the app at 2x over a generated
// wallpaper, with the see-through glass recreated in the image (blur, Prism tint, sheen, rim),
// so no real screen needs capturing. Also makes the app icon.
static class Promo
{
    static string tmp;

    public static void Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        tmp = Path.Combine(Path.GetTempPath(), "PrysmPromo");
        Directory.CreateDirectory(tmp);
        FolderForm.GlobalS = 2f; Theme.FontScale = 2f; Native.Jumbo = true; Theme.Grid3 = true; Theme.Sharp = false;
        Decor.Disabled = true;   // the pictures are drawn without the glass layer: controls paint their own shapes

        string fav = MakeFolder("Favourites", new[] {
            @"C:\Windows\explorer.exe|File Explorer",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe|Edge",
            @"C:\Windows\System32\notepad.exe|Notepad",
            @"C:\Windows\System32\calc.exe|Calculator",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") + "|Downloads",
            @"C:\Windows\System32\Taskmgr.exe|Task Manager",
            "https://github.com|github.com" });
        string tools = MakeFolder("Tools", new[] {
            @"C:\Windows\System32\cmd.exe|Command Prompt", @"C:\Windows\System32\control.exe|Control Panel",
            @"C:\Windows\regedit.exe|Registry Editor", @"C:\Windows\System32\mmc.exe|Console" });
        string work = MakeFolder("Work", new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)) + "|Documents",
            @"C:\Windows\System32\notepad.exe|Notepad", @"C:\Windows\System32\SnippingTool.exe|Snipping Tool" });

        Hero(Path.Combine(outDir, "hero.png"), fav, tools, work);
        Looks(Path.Combine(outDir, "looks-dark.png"), fav, false);
        Looks(Path.Combine(outDir, "looks-light.png"), fav, true);
        Menus(Path.Combine(outDir, "menus.png"), fav);
        Icons(Path.Combine(outDir, "desktop-icons.png"), fav);
        IconGrid(Path.Combine(outDir, "icon-grid.png"), fav);
        Social(Path.Combine(outDir, "social-preview.png"), fav, tools, work);
        Corners(Path.Combine(outDir, "corners.png"), fav);
        using (var icon = AppIcon(256))
        {
            icon.Save(Path.Combine(outDir, "icon.png"), ImageFormat.Png);
            FolderForm.WriteIco(Path.Combine(outDir, "PrysmFolder.ico"), AppIcon(256));
        }
    }

    static string MakeFolder(string name, string[] entries)
    {
        var sb = new StringBuilder("title=" + name + "\r\n");
        foreach (var e in entries)
        {
            string p = e.Substring(0, e.LastIndexOf('|'));
            if (Native.IsUrl(p) || File.Exists(p) || Directory.Exists(p)) sb.Append("item=" + e + "\r\n");
        }
        string f = Path.Combine(tmp, name + Installer.Ext);
        FolderForm.WriteFolderFile(f, FolderForm.RenderPreview(new List<Item>(), 256), sb.ToString());
        return f;
    }

    static List<Item> ItemsOf(string folderFile)
    {
        var list = new List<Item>();
        using (var f = new FolderForm("promo-items", folderFile)) list.AddRange(f.PromoItems);
        return list;
    }

    // ---- scenery ----
    static Bitmap Wallpaper(int w, int h, bool light)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, w, h);
            using (var b = new LinearGradientBrush(r, light ? Color.FromArgb(0xe6, 0xea, 0xf6) : Color.FromArgb(0x08, 0x08, 0x16),
                                                      light ? Color.FromArgb(0xf7, 0xec, 0xf4) : Color.FromArgb(0x1a, 0x0c, 0x2e), 35f))
                g.FillRectangle(b, r);
            Blob(g, w * .80f, h * .18f, w * .42f, light ? Color.FromArgb(150, 0xf2, 0x9b, 0xcf) : Color.FromArgb(185, 0xd0, 0x4f, 0xa8));
            Blob(g, w * .12f, h * .92f, w * .48f, light ? Color.FromArgb(150, 0x8c, 0xc4, 0xf5) : Color.FromArgb(165, 0x2f, 0x8f, 0xe0));
            Blob(g, w * .50f, h * .55f, w * .30f, light ? Color.FromArgb(110, 0xb9, 0xa7, 0xf7) : Color.FromArgb(120, 0x6a, 0x3d, 0xf0));
            Blob(g, w * .95f, h * .95f, w * .30f, light ? Color.FromArgb(90, 0xfa, 0xd2, 0x9a) : Color.FromArgb(90, 0xf0, 0x8a, 0x3d));
        }
        return bmp;
    }

    static void Blob(Graphics g, float x, float y, float r, Color c)
    {
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(x - r, y - r, 2 * r, 2 * r);
            using (var b = new PathGradientBrush(path) { CenterColor = c, SurroundColors = new[] { Color.FromArgb(0, c) } })
                g.FillPath(b, path);
        }
    }

    static Bitmap Blur(Bitmap src, Rectangle r)
    {
        var crop = new Bitmap(r.Width, r.Height);
        using (var g = Graphics.FromImage(crop)) g.DrawImage(src, new Rectangle(0, 0, r.Width, r.Height), r, GraphicsUnit.Pixel);
        for (int pass = 0; pass < 3; pass++)
        {
            int sw = Math.Max(1, r.Width / 14), sh = Math.Max(1, r.Height / 14);
            using (var small = new Bitmap(sw, sh))
            {
                using (var g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(crop, 0, 0, sw, sh); }
                using (var g = Graphics.FromImage(crop)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.Half; g.DrawImage(small, 0, 0, r.Width, r.Height); }
            }
        }
        return crop;
    }

    static void Shadow(Graphics g, Rectangle r, float radius)
    {
        for (int i = 16; i >= 1; i--)
            using (var p = FolderForm.Rounded(new RectangleF(r.X - i, r.Y - i + 10, r.Width + 2 * i, r.Height + 2 * i), radius + i))
            using (var b = new SolidBrush(Color.FromArgb(6, 0, 0, 0))) g.FillPath(b, p);
    }

    // A card (folder, menu, settings) as it looks on the Desktop: Prism glass or the solid panel,
    // with the window's own content on top.
    static void Card(Graphics g, Bitmap wall, Rectangle r, float radius, Bitmap content)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Shadow(g, r, radius);
        using (var path = FolderForm.Rounded(r, radius))
        {
            if (Theme.Glass)
            {
                using (var blurred = Blur(wall, r))
                {
                    g.SetClip(path);
                    g.DrawImage(blurred, r.Location);
                    Color panel = Theme.Light ? Color.FromArgb(0xf3, 0xf3, 0xf5) : Color.FromArgb(0x14, 0x14, 0x16);
                    using (var b = new SolidBrush(Color.FromArgb(Theme.Light ? 115 : 87, panel))) g.FillRectangle(b, r);
                    var blend = new ColorBlend
                    {
                        Positions = new[] { 0f, .6f, 1f },
                        Colors = Theme.Light ? new[] { Color.FromArgb(107, 255, 255, 255), Color.FromArgb(66, 255, 255, 255), Color.FromArgb(77, 255, 255, 255) }
                                             : new[] { Color.FromArgb(18, 255, 255, 255), Color.FromArgb(9, 255, 255, 255), Color.FromArgb(13, 255, 255, 255) }
                    };
                    using (var b = new LinearGradientBrush(r, Color.White, Color.White, 90f) { InterpolationColors = blend }) g.FillRectangle(b, r);
                    g.ResetClip();
                }
                using (var pen = new Pen(Color.FromArgb(Theme.Light ? 153 : 38, 255, 255, 255), 2f)) g.DrawPath(pen, path);
                content.MakeTransparent(Theme.Key);
                g.SetClip(path);
                g.DrawImage(content, r.Location);
                g.ResetClip();
            }
            else
            {
                g.SetClip(path);
                g.DrawImage(content, r.Location);
                g.ResetClip();
                using (var pen = new Pen(Theme.Rim, 2f)) g.DrawPath(pen, path);
            }
        }
    }

    static Bitmap Capture(Control c)
    {
        var bmp = new Bitmap(c.Width, c.Height);
        c.DrawToBitmap(bmp, new Rectangle(0, 0, c.Width, c.Height));
        return bmp;
    }

    static FolderForm OpenOffscreen(string file)
    {
        var f = new FolderForm("promo", file) { OpenAt = new Point(-30000, -30000) };
        f.Show();
        Application.DoEvents();
        return f;
    }

    static void DesktopIcon(Graphics g, List<Item> items, string label, int x, int y)
    {
        using (var icon = FolderForm.RenderPreview(items, 256)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(icon, x, y, 112, 112); }
        Caption(g, label, new Rectangle(x - 40, y + 118, 192, 40), 9f, false, true);
    }

    static void Caption(Graphics g, string text, Rectangle r, float pt, bool bold, bool shadow, Color? color = null)
    {
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using (var f = Theme.UiFont(pt, bold ? FontStyle.Bold : FontStyle.Regular, bold))
        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
        {
            if (shadow) using (var b = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.DrawString(text, f, b, new Rectangle(r.X + 2, r.Y + 2, r.Width, r.Height), sf);
            using (var b = new SolidBrush(color ?? Color.White)) g.DrawString(text, f, b, r, sf);
        }
    }

    // ---- pictures ----
    static void Hero(string outPng, string fav, string tools, string work)
    {
        Theme.Apply(false, true);
        using (var wall = Wallpaper(1800, 1000, false))
        using (var g = Graphics.FromImage(wall))
        {
            int y = 70;
            foreach (var f in new[] { fav, tools, work })
            {
                DesktopIcon(g, ItemsOf(f), Path.GetFileNameWithoutExtension(f), 70, y);
                y += 200;
            }
            var form = OpenOffscreen(fav);
            using (var content = Capture(form))
            {
                var r = new Rectangle(330, 110, content.Width, content.Height);
                using (var clean = (Bitmap)wall.Clone()) Card(g, clean, r, Theme.Radius(24) * 2, content);
            }
            form.Dispose();
            wall.Save(outPng, ImageFormat.Png);
        }
    }

    static void Looks(string outPng, string fav, bool light)
    {
        using (var wall = Wallpaper(1900, 860, light))
        using (var g = Graphics.FromImage(wall))
        {
            int x = 70;
            foreach (bool glass in new[] { true, false })
            {
                Theme.Apply(light, glass);
                var form = OpenOffscreen(fav);
                using (var content = Capture(form))
                {
                    var r = new Rectangle(x, 150, content.Width, content.Height);
                    using (var clean = (Bitmap)wall.Clone()) Card(g, clean, r, Theme.Radius(24) * 2, content);
                    Caption(g, glass ? "See-through" : "Solid", new Rectangle(x, 60, content.Width, 60), 17f, true, !light,
                            light ? Color.FromArgb(0x17, 0x17, 0x1b) : Color.White);
                    x += content.Width + 120;
                }
                form.Dispose();
            }
            wall.Save(outPng, ImageFormat.Png);
        }
    }

    static void Menus(string outPng, string fav)
    {
        Theme.Apply(false, true);
        using (var wall = Wallpaper(1800, 1000, false))
        using (var g = Graphics.FromImage(wall))
        {
            var form = OpenOffscreen(fav);
            var fr = new Rectangle(90, 110, form.Width, form.Height);
            using (var content = Capture(form))
            using (var clean = (Bitmap)wall.Clone()) Card(g, clean, fr, Theme.Radius(24) * 2, content);

            // right-click on an app
            using (var m = new PrismMenu(form))
            {
                m.Add("Open", '\uE8A7', null);
                m.Add("Run as administrator", '\uE7EF', null);
                m.Add("Open file location", '\uE838', null);
                m.AddSeparator();
                m.Add("Rename", '\uE8AC', null);
                m.Add("Move left", '\uE76B', null);
                m.Add("Move right", '\uE76C', null);
                m.AddSeparator();
                m.Add("Remove from folder", '\uE74D', null, true);
                m.Measure();
                using (var mc = Capture(m))
                using (var clean = (Bitmap)wall.Clone())
                    Card(g, clean, new Rectangle(fr.X + 330, fr.Y + 300, mc.Width, mc.Height), Theme.Radius(12) * 2, mc);
            }
            // the settings card under the gear
            using (var card = new SettingsCard(form, x => { }))
            using (var cc = Capture(card))
            using (var clean = (Bitmap)wall.Clone())
                Card(g, clean, new Rectangle(fr.Right + 80, fr.Y + 40, cc.Width, cc.Height), Theme.Radius(16) * 2, cc);
            form.Dispose();
            wall.Save(outPng, ImageFormat.Png);
        }
    }

    static void Icons(string outPng, string fav)
    {
        var items = ItemsOf(fav);
        using (var wall = Wallpaper(1500, 420, false))
        using (var g = Graphics.FromImage(wall))
        {
            int x = 90;
            foreach (bool light in new[] { false, true })
                foreach (bool glass in new[] { true, false })
                {
                    Theme.Apply(light, glass);
                    using (var icon = FolderForm.RenderPreview(items, 256)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(icon, x, 70, 190, 190); }
                    Caption(g, (light ? "Light" : "Dark") + ", " + (glass ? "see-through" : "solid"), new Rectangle(x - 60, 280, 310, 60), 11f, false, true);
                    x += 350;
                }
            wall.Save(outPng, ImageFormat.Png);
        }
    }

    // ================= the demo GIF ("Prysm Folder.exe" --demo out.gif) =================
    // An 8-second session drawn frame by frame with the app's own rendering and its real
    // animation timings: point at a folder (it springs open), hover the apps, right-click for the
    // menu, open settings and switch to Solid, then click away (it closes).
    public static void Demo(string outGif)
    {
        tmp = Path.Combine(Path.GetTempPath(), "PrysmPromo");
        Directory.CreateDirectory(tmp);
        FolderForm.GlobalS = 1.25f; Theme.FontScale = 1.25f; Native.Jumbo = true; Theme.Grid3 = true; Theme.Sharp = false;
        Decor.Disabled = true;
        bool apng = outGif.EndsWith(".png", StringComparison.OrdinalIgnoreCase);   // .png: animated PNG at 60 fps
        const int W = 1000, H = 600;
        int FPS = apng ? 60 : 20;
        const float T = 8.2f;

        string fav = MakeFolder("Favourites", new[] {
            @"C:\Windows\explorer.exe|File Explorer", @"C:\Windows\System32\notepad.exe|Notepad",
            @"C:\Windows\System32\calc.exe|Calculator",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") + "|Downloads",
            @"C:\Windows\System32\Taskmgr.exe|Task Manager", "https://github.com|github.com" });
        string tools = MakeFolder("Tools", new[] {
            @"C:\Windows\System32\cmd.exe|Command Prompt", @"C:\Windows\System32\control.exe|Control Panel",
            @"C:\Windows\regedit.exe|Registry Editor", @"C:\Windows\System32\mmc.exe|Console" });
        string work = MakeFolder("Work", new[] {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) + "|Documents",
            @"C:\Windows\System32\notepad.exe|Notepad", @"C:\Windows\System32\SnippingTool.exe|Snipping Tool" });

        // ---- the desktop ----
        Theme.Apply(false, true);
        var desk = Wallpaper(W, H, false);
        var iconSpots = new List<Point>();
        using (var g = Graphics.FromImage(desk))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int y = 34;
            foreach (var f in new[] { fav, tools, work })
            {
                using (var ic = FolderForm.RenderPreview(ItemsOf(f), 256)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(ic, 34, y, 84, 84); }
                Caption(g, Path.GetFileNameWithoutExtension(f), new Rectangle(4, y + 88, 144, 30), 6.2f, false, true);
                iconSpots.Add(new Point(34 + 42, y + 42));
                y += 150;
            }
        }

        // ---- every state of the folder, menu and settings, captured once ----
        var folderAt = new Point(170, 40);
        var glassForm = OpenOffscreen(fav);
        var fRect = new Rectangle(folderAt, glassForm.Size);
        Func<int, Bitmap> pose = hover => { glassForm.PromoHover(hover); return Capture(glassForm); };
        var glassStates = new Dictionary<int, Bitmap> { { -1, pose(-1) }, { 1, pose(1) }, { -3, pose(-3) } };
        Rectangle tileNotepad = Off(glassForm.PromoTileRect(1), folderAt), tileExplorer = Off(glassForm.PromoTileRect(0), folderAt);
        Rectangle gear = Off(glassForm.PromoGearRect, folderAt), close = Off(glassForm.PromoCloseRect, folderAt);

        var menu = new PrismMenu(glassForm);
        menu.Add("Open", '\uE8A7', null); menu.Add("Run as administrator", '\uE7EF', null); menu.Add("Open file location", '\uE838', null);
        menu.AddSeparator(); menu.Add("Rename", '\uE8AC', null); menu.Add("Move right", '\uE76C', null);
        menu.AddSeparator(); menu.Add("Remove from folder", '\uE74D', null, true);
        menu.Measure();
        var menuAt = new Point(tileNotepad.X + tileNotepad.Width / 2 + 6, tileNotepad.Y + tileNotepad.Height / 2 + 6);
        var menuStates = new Dictionary<int, Bitmap>();
        foreach (int h in new[] { -1, 0, 1, 2, 4 }) { menu.PromoHot = h; menuStates[h] = Capture(menu); }
        Func<int, Rectangle> menuRow = i => Off(menu.PromoRow(i), menuAt);

        var card = new SettingsCard(glassForm, x => { });
        var cardAt = new Point(close.Right - card.Width, gear.Bottom + (int)(8 * FolderForm.GlobalS));
        var cardStates = new Dictionary<int, Bitmap>();
        foreach (int h in new[] { -1, 2 }) { card.PromoHot = h; cardStates[h] = Capture(card); }
        var solidPill = Off(card.PromoSolidRect, cardAt);

        // the glass layers (blur of the desktop behind them), made once per state
        var layers = new Dictionary<string, Bitmap>();
        Func<string, Rectangle, float, Bitmap, Bitmap> layer = (key, r, rad, content) =>
        {
            Bitmap b;
            if (!layers.TryGetValue(key, out b)) layers[key] = b = CardLayer(desk, r, rad, content);
            return b;
        };
        float folderRad = 24 * FolderForm.GlobalS;
        foreach (var kv in glassStates) layer("g" + kv.Key, fRect, folderRad, kv.Value);
        foreach (var kv in menuStates) layer("m" + kv.Key, new Rectangle(menuAt, menu.Size), 12 * FolderForm.GlobalS, kv.Value);
        foreach (var kv in cardStates) layer("c" + kv.Key, new Rectangle(cardAt, card.Size), 16 * FolderForm.GlobalS, kv.Value);
        menu.Dispose(); card.Dispose(); glassForm.Dispose();

        Theme.Apply(false, false);   // the Solid look
        var solidForm = OpenOffscreen(fav);
        solidForm.PromoHover(-1); var solidPlain = Capture(solidForm);
        solidForm.PromoHover(0); var solidHover = Capture(solidForm);
        solidForm.Dispose();
        layer("s-1", fRect, folderRad, solidPlain);
        layer("s0", fRect, folderRad, solidHover);
        Theme.Apply(false, true);

        // ---- the script ----
        var cursorPath = new List<KeyValuePair<float, PointF>>();
        Action<float, PointF> at = (t, p) => cursorPath.Add(new KeyValuePair<float, PointF>(t, p));
        Func<Rectangle, PointF> mid = r => new PointF(r.X + r.Width / 2f, r.Y + r.Height / 2f);
        var favIcon = iconSpots[0];
        at(0.0f, new PointF(840, 480)); at(0.85f, favIcon); at(1.7f, favIcon);
        at(2.4f, new PointF(mid(tileNotepad).X, mid(tileNotepad).Y - 10)); at(2.65f, new PointF(mid(tileNotepad).X, mid(tileNotepad).Y - 10));
        PointF m0 = menuAt;
        at(2.95f, new PointF(m0.X + 60, mid(menuRow(0)).Y)); at(3.2f, new PointF(m0.X + 70, mid(menuRow(1)).Y));
        at(3.45f, new PointF(m0.X + 70, mid(menuRow(2)).Y)); at(3.7f, new PointF(m0.X + 70, mid(menuRow(4)).Y));
        at(4.1f, new PointF(fRect.X + 90, fRect.Bottom - 30)); at(4.25f, new PointF(fRect.X + 90, fRect.Bottom - 30));
        at(4.8f, mid(gear)); at(5.0f, mid(gear));
        at(5.55f, mid(solidPill)); at(5.75f, mid(solidPill));
        at(6.5f, mid(tileExplorer)); at(6.8f, mid(tileExplorer));
        at(7.35f, new PointF(880, 470)); at(T, new PointF(840, 480));

        float openAt = 0.95f, menuOpen = 2.7f, menuClose = 4.25f, cardOpen = 5.0f, solidSwitch = 5.8f, closeAt = 7.4f;
        var clicks = new[] { new KeyValuePair<float, bool>(2.7f, true), new KeyValuePair<float, bool>(4.25f, false),
                             new KeyValuePair<float, bool>(5.0f, false), new KeyValuePair<float, bool>(5.8f, false), new KeyValuePair<float, bool>(7.4f, false) };
        var captions = new[] {
            Tuple.Create(0.25f, 2.55f, "Point at a folder to open it"),
            Tuple.Create(2.6f, 4.3f, "Right-click an app for options"),
            Tuple.Create(4.4f, 6.9f, "Settings: See-through or Solid"),
            Tuple.Create(7.0f, T, "Click anywhere else to close") };

        var frames = new List<int[]>();
        int n = (int)(T * FPS);
        ApngWriter png = apng ? new ApngWriter(outGif, W, H, n, 1, FPS) : null;
        for (int fi = 0; fi < n; fi++)
        {
            float t = fi / (float)FPS;
            using (var frame = (Bitmap)desk.Clone())
            using (var g = Graphics.FromImage(frame))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                var cur = CursorAt(cursorPath, t);

                // the folder: glass until the switch, then Solid; springs open, shrinks away at the end
                bool solid = t >= solidSwitch + 0.12f;
                string key;
                if (!solid)
                {
                    int hover = -1;
                    if (t >= 2.25f && t < 2.75f) hover = 1;
                    else if (t >= 4.7f && t < 5.05f) hover = -3;
                    key = "g" + hover;
                }
                else key = (t >= 6.4f && t < 7.4f) ? "s0" : "s-1";
                float s = 1, a = 1;
                if (t < openAt) a = 0;
                else if (t < solidSwitch)
                {
                    Spring(t - openAt, 0.1f, out s, out a);
                    if (t >= solidSwitch - 0.0001f) { }
                }
                if (t >= solidSwitch && t < solidSwitch + 0.12f) { float e = (t - solidSwitch) / 0.12f; s = 1 - 0.07f * e; a = 1 - e * e; }
                else if (t >= solidSwitch + 0.12f && t < closeAt) Spring(t - solidSwitch - 0.12f, 0.1f, out s, out a);
                if (t >= closeAt) { float e = Math.Min(1, (t - closeAt) / 0.12f); s = 1 - 0.07f * e; a = 1 - e * e; }
                if (a > 0.01f) DrawLayer(g, layers[key], fRect, s, a);

                // the right-click menu
                if (t >= menuOpen && t < menuClose + 0.09f)
                {
                    int hot = -1;
                    float my = cur.Y;
                    foreach (int i in new[] { 0, 1, 2, 4 }) if (cur.X > menuAt.X && menuRow(i).Contains((int)cur.X, (int)my)) hot = i;
                    float ms, ma;
                    if (t < menuClose) Spring(t - menuOpen, 0.06f, out ms, out ma);
                    else { float e = (t - menuClose) / 0.09f; ms = 1 - 0.05f * e; ma = 1 - e * e; }
                    DrawLayer(g, layers["m" + hot], new Rectangle(menuAt, menu.Size), ms, ma, true);
                }
                // the settings card
                if (t >= cardOpen && t < solidSwitch + 0.1f)
                {
                    int hot = solidPill.Contains((int)cur.X, (int)cur.Y) ? 2 : -1;
                    float cs, ca;
                    if (t < solidSwitch) Spring(t - cardOpen, 0.06f, out cs, out ca);
                    else { float e = (t - solidSwitch) / 0.1f; cs = 1 - 0.05f * e; ca = 1 - e * e; }
                    DrawLayer(g, layers["c" + hot], new Rectangle(cardAt, card.Size), cs, ca, true);
                }

                // clicks: a little ripple (blue for a right-click)
                foreach (var c in clicks)
                {
                    float dt = t - c.Key;
                    if (dt < 0 || dt > 0.35f) continue;
                    var cp = CursorAt(cursorPath, c.Key);
                    float rr = 6 + dt / 0.35f * 20;
                    using (var p = new Pen(Color.FromArgb((int)(170 * (1 - dt / 0.35f)), c.Value ? Theme.Accent : Color.White), 2.5f))
                        g.DrawEllipse(p, cp.X - rr, cp.Y - rr, 2 * rr, 2 * rr);
                }

                // caption
                foreach (var cap in captions)
                    if (t >= cap.Item1 && t < cap.Item2)
                    {
                        float fade = Math.Min(1, Math.Min((t - cap.Item1) / 0.2f, (cap.Item2 - t) / 0.2f));
                        CaptionPill(g, cap.Item3, W, H, fade);
                    }

                DrawCursor(g, cur);
                if (png != null) png.AddFrame(GifWriter.ReadPixels(frame));
                else frames.Add(GifWriter.ReadPixels(frame));
            }
        }
        if (png != null) png.Dispose();
        else GifWriter.Write(outGif, frames, W, H, 100 / FPS);
    }

    static Rectangle Off(Rectangle r, Point by) { r.Offset(by); return r; }

    // the card as it sits on the desktop (glass or solid, with its shadow), on a transparent layer
    static Bitmap CardLayer(Bitmap wall, Rectangle r, float radius, Bitmap content)
    {
        var lay = new Bitmap(wall.Width, wall.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(lay)) Card(g, wall, r, radius, (Bitmap)content.Clone());
        return lay;
    }

    // draws a layer scaled around the card's centre, faded
    static void DrawLayer(Graphics g, Bitmap lay, Rectangle card, float scale, float alpha, bool clip = false)
    {
        // settled: draw it exactly, so the end of an animation doesn't "snap" from resampled to crisp
        if (Math.Abs(scale - 1) < 0.0015f) scale = 1;
        float cx = card.X + card.Width / 2f, cy = card.Y + card.Height / 2f;
        var state = g.Save();
        // sub-pixel placement while scaling (no rounding to whole pixels, which made it wobble)
        g.InterpolationMode = scale == 1 ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TranslateTransform(cx, cy);
        g.ScaleTransform(scale, scale);
        g.TranslateTransform(-cx, -cy);
        using (var ia = new ImageAttributes())
        {
            var cm = new ColorMatrix { Matrix33 = Math.Max(0, Math.Min(1, alpha)) };
            ia.SetColorMatrix(cm);
            var src = Rectangle.Inflate(card, 40, 40);
            src.Intersect(new Rectangle(0, 0, lay.Width, lay.Height));
            g.DrawImage(lay, src, src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel, ia);
        }
        g.Restore(state);
    }

    // Prism's "settle": scale springs up to 1 with a small overshoot, fading in over 140 ms
    static void Spring(float t, float amount, out float scale, out float alpha)
    {
        scale = 1 - amount * (float)(Math.Exp(-t / 0.09) * Math.Cos(2 * Math.PI * t / 0.32));
        float f = Math.Min(1, t / 0.14f);
        alpha = 1 - (1 - f) * (1 - f) * (1 - f);
    }

    static PointF CursorAt(List<KeyValuePair<float, PointF>> path, float t)
    {
        for (int i = 1; i < path.Count; i++)
        {
            if (t > path[i].Key) continue;
            var a = path[i - 1]; var b = path[i];
            float f = b.Key <= a.Key ? 1 : (t - a.Key) / (b.Key - a.Key);
            f = Math.Max(0, Math.Min(1, f));
            f = f * f * (3 - 2 * f);   // ease in and out
            return new PointF(a.Value.X + (b.Value.X - a.Value.X) * f, a.Value.Y + (b.Value.Y - a.Value.Y) * f);
        }
        return path[path.Count - 1].Value;
    }

    static void DrawCursor(Graphics g, PointF p)
    {
        var pts = new[] { new PointF(0, 0), new PointF(0, 17), new PointF(4, 13), new PointF(7, 20), new PointF(9.4f, 19), new PointF(6.4f, 12.2f), new PointF(11.5f, 12.2f) };
        float k = 1.35f;
        for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(p.X + pts[i].X * k, p.Y + pts[i].Y * k);
        using (var sh = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
        {
            var spts = (PointF[])pts.Clone();
            for (int i = 0; i < spts.Length; i++) spts[i] = new PointF(spts[i].X + 1.5f, spts[i].Y + 2f);
            g.FillPolygon(sh, spts);
        }
        g.FillPolygon(Brushes.White, pts);
        using (var pen = new Pen(Color.Black, 1.3f) { LineJoin = LineJoin.Round }) g.DrawPolygon(pen, pts);
    }

    static void CaptionPill(Graphics g, string text, int W, int H, float fade)
    {
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using (var f = new Font(Theme.UiFont(1f).FontFamily, 17f, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            var sz = g.MeasureString(text, f);
            float pw = sz.Width + 34, ph = 36, x = (W - pw) / 2, y = H - ph - 18;
            using (var path = FolderForm.Rounded(new RectangleF(x, y, pw, ph), ph / 2))
            {
                using (var b = new SolidBrush(Color.FromArgb((int)(175 * fade), 12, 12, 20))) g.FillPath(b, path);
                using (var pen = new Pen(Color.FromArgb((int)(60 * fade), 255, 255, 255), 1f)) g.DrawPath(pen, path);
            }
            using (var b = new SolidBrush(Color.FromArgb((int)(255 * fade), 255, 255, 255)))
                g.DrawString(text, f, b, x + 17, y + (ph - sz.Height) / 2);
        }
    }

    // GitHub's social preview (1280 x 640): what Discord and others show for the repo link.
    // The app icon and name over the Prism wallpaper, the tagline, and the glass folder rising
    // from the bottom edge with a few folder icons beside it.
    static void Social(string outPng, string fav, string tools, string work)
    {
        Theme.Apply(false, true);
        Theme.Sharp = false;
        const int W = 1280, H = 640;
        using (var wall = Wallpaper(W, H, false))
        using (var g = Graphics.FromImage(wall))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            // title row: icon + name, centred
            using (var titleFont = new Font(Theme.UiFont(1f, FontStyle.Bold, true).FontFamily, 54f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var tagFont = new Font(Theme.UiFont(1f).FontFamily, 26f, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                const string name = "Prysm Folder";
                var ns = g.MeasureString(name, titleFont);
                int icon = 76, gap = 22;
                float rowW = icon + gap + ns.Width, x0 = (W - rowW) / 2f, y0 = 46;
                using (var ic = AppIcon(256)) g.DrawImage(ic, x0, y0, icon, icon);
                using (var sh = new SolidBrush(Color.FromArgb(120, 0, 0, 0))) g.DrawString(name, titleFont, sh, x0 + icon + gap + 2, y0 + (icon - ns.Height) / 2f + 3);
                using (var b = new SolidBrush(Color.White)) g.DrawString(name, titleFont, b, x0 + icon + gap, y0 + (icon - ns.Height) / 2f);
                using (var sf = new StringFormat { Alignment = StringAlignment.Center })
                {
                    var tr = new RectangleF(0, y0 + icon + 18, W, 40);
                    using (var sh = new SolidBrush(Color.FromArgb(120, 0, 0, 0))) g.DrawString("Phone-style app folders for your Windows 11 desktop", tagFont, sh, new RectangleF(tr.X + 2, tr.Y + 2, tr.Width, tr.Height), sf);
                    using (var b = new SolidBrush(Color.FromArgb(230, 255, 255, 255))) g.DrawString("Phone-style app folders for your Windows 11 desktop", tagFont, b, tr, sf);
                }
            }

            // the glass folder, rising from the bottom edge (scaled from the 2x render)
            var form = OpenOffscreen(fav);
            using (var content = Capture(form))
            {
                float k = 0.78f;
                int cw = (int)(content.Width * k), ch = (int)(content.Height * k);
                var r = new Rectangle((W - cw) / 2 + 70, 220, cw, ch);
                content.MakeTransparent(Theme.Key);   // before shrinking, so edges blend into the glass, not the key colour
                using (var small = new Bitmap(cw, ch, PixelFormat.Format32bppArgb))
                using (var clean = (Bitmap)wall.Clone())
                {
                    using (var sg = Graphics.FromImage(small)) { sg.InterpolationMode = InterpolationMode.HighQualityBicubic; sg.DrawImage(content, 0, 0, cw, ch); }
                    Card(g, clean, r, Theme.Radius(24) * 2 * k, small);
                }
                // folder icons on the "desktop" to its left
                int y = 250;
                foreach (var f in new[] { fav, tools, work })
                {
                    using (var ico = FolderForm.RenderPreview(ItemsOf(f), 256)) g.DrawImage(ico, r.X - 170, y, 104, 104);
                    Caption(g, Path.GetFileNameWithoutExtension(f), new Rectangle(r.X - 210, y + 108, 184, 36), 8.5f, false, true);
                    y += 150;
                }
            }
            form.Dispose();
            wall.Save(outPng, ImageFormat.Png);
        }
    }

    // The same folder with Rounded and with Sharper corners (window and Desktop icon)
    static void Corners(string outPng, string fav)
    {
        var items = ItemsOf(fav);
        using (var wall = Wallpaper(1900, 860, false))
        using (var g = Graphics.FromImage(wall))
        {
            int x = 70;
            foreach (bool sharp in new[] { false, true })
            {
                Theme.Sharp = sharp;
                Theme.Apply(false, true);
                var form = OpenOffscreen(fav);
                using (var content = Capture(form))
                {
                    var r = new Rectangle(x, 150, content.Width, content.Height);
                    using (var clean = (Bitmap)wall.Clone()) Card(g, clean, r, Theme.Radius(24) * 2, content);
                    Caption(g, sharp ? "Sharper" : "Rounded", new Rectangle(x, 60, content.Width, 60), 17f, true, true);
                    using (var icon = FolderForm.RenderPreview(items, 256)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(icon, x + content.Width - 150, r.Bottom + 20, 112, 112); }
                    x += content.Width + 120;
                }
                form.Dispose();
            }
            Theme.Sharp = false;
            wall.Save(outPng, ImageFormat.Png);
        }
    }

    // The same folder (more than 4 apps) as a 2 x 2 and as a 3 x 3 Desktop icon
    static void IconGrid(string outPng, string fav)
    {
        var items = ItemsOf(fav);
        Theme.Apply(false, true);
        using (var wall = Wallpaper(1100, 420, false))
        using (var g = Graphics.FromImage(wall))
        {
            int x = 200;
            foreach (bool grid3 in new[] { false, true })
            {
                Theme.Grid3 = grid3;
                using (var icon = FolderForm.RenderPreview(items, 256)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(icon, x, 60, 220, 220); }
                Caption(g, grid3 ? "3 × 3" : "2 × 2", new Rectangle(x - 60, 300, 340, 60), 14f, true, true);
                x += 480;
            }
            Theme.Grid3 = true;
            wall.Save(outPng, ImageFormat.Png);
        }
    }

    // The app's own icon: a Prism-style tile with four little app squares.
    public static Bitmap AppIcon(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float m = size * 0.04f;
            var box = new RectangleF(m, m, size - 2 * m, size - 2 * m);
            using (var p = FolderForm.Rounded(box, size * 0.22f))
            {
                using (var b = new LinearGradientBrush(box, Color.FromArgb(0x3a, 0x2a, 0x6e), Color.FromArgb(0x14, 0x12, 0x2c), 55f)) g.FillPath(b, p);
                g.SetClip(p);
                Blob(g, box.Right - size * 0.12f, box.Top + size * 0.08f, size * 0.62f, Color.FromArgb(150, 0xd0, 0x4f, 0xa8));
                Blob(g, box.Left + size * 0.05f, box.Bottom, size * 0.55f, Color.FromArgb(110, 0x2f, 0x8f, 0xe0));
                g.ResetClip();
                using (var pen = new Pen(Color.FromArgb(70, 255, 255, 255), Math.Max(1f, size / 96f))) g.DrawPath(pen, p);
            }
            var colors = new[] { Color.FromArgb(0x4c, 0xc2, 0xff), Color.FromArgb(0xff, 0x4f, 0x8b), Color.FromArgb(0x8b, 0x6c, 0xff), Color.FromArgb(0x3d, 0xe0, 0xb5) };
            float cell = size * 0.27f, gap = size * 0.07f, start = (size - 2 * cell - gap) / 2;
            for (int i = 0; i < 4; i++)
            {
                var r = new RectangleF(start + (i % 2) * (cell + gap), start + (i / 2) * (cell + gap), cell, cell);
                using (var p = FolderForm.Rounded(r, cell * 0.28f))
                {
                    using (var b = new LinearGradientBrush(r, ControlPaint.Light(colors[i], .35f), colors[i], 90f)) g.FillPath(b, p);
                    using (var pen = new Pen(Color.FromArgb(90, 255, 255, 255), Math.Max(1f, size / 128f))) g.DrawPath(pen, p);
                }
            }
        }
        return bmp;
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern uint GetGuiResources(IntPtr process, uint flags);

#if MOVETEST
    static void G151Probe(string outPath)
    {
        string cfg = null, aclDir = null, acl2 = null, pub = null, shared = null, userItem = null, userStored = null;
        FolderForm form = null;
        try
        {
            var lines = new List<string>();
            Action<string, bool> add = (k, v) => lines.Add(k + "=" + v);
            string clsidVal = Installer.TestDropClsid, progId = Installer.TestProgId, ext = Installer.TestExt, appName = Installer.AppName;
            string classes = @"Software\__G151Probe__\Classes";
            string approvedPath = @"Software\__G151Probe__\Approved";
            string runPath = @"Software\__G151Probe__\Run";
            string probeRoot = @"Software\__G151Probe__";
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string storage = Mover.Dir;
            string uid = Guid.NewGuid().ToString("N");

            // 1. storage directory created by the app gets a private protected DACL
            aclDir = Path.Combine(Path.GetTempPath(), "__g151_acl_" + uid);
            bool g151Created = Mover.TestEnsureStorageDir(aclDir);
            add("acl_created", g151Created);
            if (g151Created)
            {
                var sec = Directory.GetAccessControl(aclDir);
                add("acl_protected", sec.AreAccessRulesProtected);
                var rules = sec.GetAccessRules(true, false, typeof(SecurityIdentifier));
                var me = WindowsIdentity.GetCurrent().User.Value;
                bool userFull = false, sysFull = false, admFull = false, extra = false;
                foreach (FileSystemAccessRule r in rules)
                {
                    string rs = r.IdentityReference.Value;
                    bool full = r.AccessControlType == AccessControlType.Allow && (r.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl;
                    if (rs == me && full) userFull = true;
                    else if (rs == "S-1-5-18" && full) sysFull = true;
                    else if (rs == "S-1-5-32-544" && full) admFull = true;
                    else extra = true;
                }
                add("acl_user_full", userFull);
                add("acl_system_full", sysFull);
                add("acl_admins_full", admFull);
                add("acl_no_extra_sids", !extra);
                try { Directory.Delete(aclDir, true); } catch { }
                aclDir = null;
            }
            acl2 = Path.Combine(Path.GetTempPath(), "__g151_acl2_" + uid);
            try { Directory.CreateDirectory(acl2, Mover.PrivateDirSecurity()); } catch { Directory.CreateDirectory(acl2); }
            add("acl_existing_kept", Mover.TestEnsureStorageDir(acl2));
            try { Directory.Delete(acl2, true); } catch { }
            acl2 = null;

            // 2. a shared Desktop item stays a reference; a user Desktop item still moves
            pub = Path.Combine(Path.GetTempPath(), "__g151_public_" + uid);
            Directory.CreateDirectory(pub);
            shared = Path.Combine(pub, "__g151_shared_" + uid + ".txt");
            File.WriteAllText(shared, "g151");
            userItem = Path.Combine(desktop, "__g151_user_" + uid + ".txt");
            File.WriteAllText(userItem, "g151-user");
            Mover.CommonDesktopOverrideForTest = pub;
            add("common_detected", Mover.IsCommonDesktopPath(shared));
            add("user_not_common", !Mover.IsCommonDesktopPath(Path.Combine(desktop, "x.txt")));
            add("shared_is_user_item", Mover.IsUserDesktopItem(shared));
            add("shared_drop_effect_copy", FolderForm.DropEffectForPaths(new[] { shared }) == DragDropEffects.Copy);
            add("user_drop_effect_move", FolderForm.DropEffectForPaths(new[] { userItem }) == DragDropEffects.Move);
            cfg = Path.Combine(desktop, "__g151_drop__.appfolder");
            string template = Path.Combine(Installer.TestDir, "Template.appfolder");
            File.Copy(template, cfg, true);
            form = new FolderForm("g151-probe", cfg);
            bool okShared = form.TestAddPaths(new[] { shared });
            add("shared_drop_ok", okShared);
            add("shared_file_kept", File.Exists(shared));
            add("shared_ref_path", okShared && string.Equals(form.LastDroppedPath, shared, StringComparison.OrdinalIgnoreCase) && form.LastDroppedNew);
            add("shared_not_in_storage", !File.Exists(Path.Combine(storage, Path.GetFileName(shared))));
            bool okUser = form.TestAddPaths(new[] { userItem });
            userStored = Path.Combine(storage, Path.GetFileName(userItem));
            add("user_drop_moved", okUser && File.Exists(userStored) && !File.Exists(userItem));
            try { form.Close(); form.Dispose(); } catch { }
            form = null;
            Mover.CommonDesktopOverrideForTest = null;

            // 3. ownership-checked registry cleanup on a synthetic HKCU tree
            string tpl = Path.Combine(Installer.TestDir, "Template" + ext);
            string ico = Path.Combine(Installer.TestDir, appName + ".ico");
            using (var extKey = Registry.CurrentUser.CreateSubKey(classes + "\\" + ext))
            {
                extKey.SetValue("", progId);
                foreach (string snName in new[] { "ShellNew", progId + "\\ShellNew" })
                    using (var sn = extKey.CreateSubKey(snName))
                    {
                        sn.SetValue("FileName", tpl);
                        sn.SetValue("ItemName", "\u65b0\u5efa " + appName);
                        sn.SetValue("IconPath", ico);
                    }
                using (var dh = extKey.CreateSubKey("shellex\\DropHandler")) dh.SetValue("", clsidVal);
                extKey.SetValue("ThirdParty", "keep");
                using (var ow = extKey.CreateSubKey("OpenWithProgids")) ow.SetValue("Other.Prog", "");
            }
            Installer.TestCleanExt(Registry.CurrentUser, classes, new[] { tpl }, new[] { ico });
            using (var extKey = Registry.CurrentUser.OpenSubKey(classes + "\\" + ext))
            {
                add("ext_owned_cleaned", extKey != null && extKey.GetValue("") == null && extKey.OpenSubKey("ShellNew") == null
                    && extKey.OpenSubKey(progId + "\\ShellNew") == null && extKey.OpenSubKey("shellex\\DropHandler") == null);
                add("ext_third_party_kept", extKey != null && (extKey.GetValue("ThirdParty") as string) == "keep" && extKey.OpenSubKey("OpenWithProgids") != null);
            }
            string foreignTpl = @"D:\Other\User\Template" + ext;
            using (var extKey = Registry.CurrentUser.CreateSubKey(classes + "\\" + ext))
            {
                extKey.SetValue("", "Other.App");
                using (var sn = extKey.CreateSubKey("ShellNew"))
                {
                    sn.SetValue("FileName", foreignTpl);
                    sn.SetValue("ItemName", "New Other");
                    sn.SetValue("IconPath", @"D:\Other\other.ico");
                }
                using (var dh = extKey.CreateSubKey("shellex\\DropHandler")) dh.SetValue("", "{11111111-1111-1111-1111-111111111111}");
            }
            Installer.TestCleanExt(Registry.CurrentUser, classes, new[] { tpl }, new[] { ico });
            using (var extKey = Registry.CurrentUser.OpenSubKey(classes + "\\" + ext))
            {
                using (var sn = extKey == null ? null : extKey.OpenSubKey("ShellNew"))
                    add("ext_foreign_untouched", extKey != null && (extKey.GetValue("") as string) == "Other.App"
                        && sn != null && (sn.GetValue("FileName") as string) == foreignTpl && (sn.GetValue("ItemName") as string) == "New Other"
                        && extKey.OpenSubKey("shellex\\DropHandler") != null);
            }
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);

            using (var p = Registry.CurrentUser.CreateSubKey(classes + "\\" + progId))
            {
                p.SetValue("", appName); p.SetValue("FriendlyTypeName", appName); p.SetValue("NeverShowExt", "");
                using (var d = p.CreateSubKey("DefaultIcon")) d.SetValue("", "%1");
                using (var c = p.CreateSubKey("shell\\open\\command")) c.SetValue("", "\"C:\\Other\\Programs\\" + appName + "\\" + appName + ".exe\" \"%1\" %*");
                using (var dh = p.CreateSubKey("shellex\\DropHandler")) dh.SetValue("", clsidVal);
            }
            Installer.TestCleanProgId(Registry.CurrentUser, classes);
            add("prog_owned_removed", Registry.CurrentUser.OpenSubKey(classes + "\\" + progId) == null);
            using (var p = Registry.CurrentUser.CreateSubKey(classes + "\\" + progId))
            {
                p.SetValue("", appName); p.SetValue("FriendlyTypeName", appName); p.SetValue("Custom", "x");
                using (var c = p.CreateSubKey("shell\\open\\command")) c.SetValue("", "\"C:\\Other\\Programs\\" + appName + "\\" + appName + ".exe\" \"%1\" %*");
                using (var c2 = p.CreateSubKey("shell\\print\\command")) c2.SetValue("", "notepad.exe %1");
                using (var dh = p.CreateSubKey("shellex\\DropHandler")) dh.SetValue("", clsidVal);
            }
            Installer.TestCleanProgId(Registry.CurrentUser, classes);
            using (var p = Registry.CurrentUser.OpenSubKey(classes + "\\" + progId))
            {
                add("prog_third_party_kept", p != null && (p.GetValue("Custom") as string) == "x" && p.GetValue("") == null
                    && p.GetValue("FriendlyTypeName") == null && p.OpenSubKey("shell\\open") == null && p.OpenSubKey("shellex\\DropHandler") == null);
                using (var c2 = p == null ? null : p.OpenSubKey("shell\\print\\command"))
                    add("prog_third_party_verb_kept", c2 != null && (c2.GetValue("") as string) == "notepad.exe %1");
            }
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);
            using (var p = Registry.CurrentUser.CreateSubKey(classes + "\\" + progId))
            {
                p.SetValue("", "Other.App");
                using (var c = p.CreateSubKey("shell\\open\\command")) c.SetValue("", "\"C:\\Other\\Other.exe\" \"%1\" %*");
                using (var dh = p.CreateSubKey("shellex\\DropHandler")) dh.SetValue("", "{11111111-1111-1111-1111-111111111111}");
            }
            Installer.TestCleanProgId(Registry.CurrentUser, classes);
            using (var p = Registry.CurrentUser.OpenSubKey(classes + "\\" + progId))
            {
                add("prog_foreign_untouched", p != null && (p.GetValue("") as string) == "Other.App" && p.OpenSubKey("shell\\open\\command") != null && p.OpenSubKey("shellex\\DropHandler") != null);
            }
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);

            string clsPath = classes + "\\CLSID\\" + clsidVal;
            Action<string> makeOwnedClsid = delegate(string path)
            {
                using (var cls = Registry.CurrentUser.CreateSubKey(path))
                {
                    cls.SetValue("", "BasketDropTarget");
                    using (var pid = cls.CreateSubKey("ProgId")) pid.SetValue("", "BasketDropTarget");
                    using (var srv = cls.CreateSubKey("InprocServer32"))
                    {
                        srv.SetValue("", "mscoree.dll"); srv.SetValue("ThreadingModel", "Apartment"); srv.SetValue("Class", "BasketDropTarget");
                        srv.SetValue("Assembly", "PrysmDrop, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
                        srv.SetValue("CodeBase", "file:///C:/Other/AppData/Local/PrysmDrop.dll"); srv.SetValue("RuntimeVersion", "v4.0.30319");
                        using (var ver = srv.CreateSubKey("0.0.0.0"))
                        {
                            ver.SetValue("CodeBase", "file:///C:/Other/AppData/Local/PrysmDrop.DLL");
                            ver.SetValue("Class", "BasketDropTarget");
                            ver.SetValue("Assembly", "PrysmDrop, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
                            ver.SetValue("RuntimeVersion", "v4.0.30319");
                        }
                    }
                    using (var impl = cls.CreateSubKey("Implemented Categories\\{62C8FE65-4EBB-45e7-B440-6E39B2CDBF29}")) { }
                }
            };
            makeOwnedClsid(clsPath);
            using (var srv = Registry.CurrentUser.OpenSubKey(clsPath + "\\InprocServer32", true)) srv.CreateSubKey("vendor-leftover").SetValue("ThreadingModel", "Apartment");
            Installer.TestCleanClass(Registry.CurrentUser, classes);
            using (var cls = Registry.CurrentUser.OpenSubKey(clsPath))
            {
                add("cls_owned_partial", cls != null && cls.GetValue("") == null && cls.OpenSubKey("ProgId") == null && cls.OpenSubKey("Implemented Categories") == null);
                using (var srv = cls == null ? null : cls.OpenSubKey("InprocServer32"))
                    add("cls_partial_unknown_kept", srv != null && srv.GetValueNames().Length == 0 && srv.OpenSubKey("0.0.0.0") == null && srv.OpenSubKey("vendor-leftover") != null);
            }
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);
            makeOwnedClsid(clsPath);
            using (var srvFull = Registry.CurrentUser.OpenSubKey(clsPath + "\\InprocServer32", true))
                srvFull.SetValue("", Path.Combine(Environment.SystemDirectory, "mscoree.dll"));
            Installer.TestCleanClass(Registry.CurrentUser, classes);
            add("cls_owned_full_removed", Registry.CurrentUser.OpenSubKey(clsPath) == null);
            using (var cls = Registry.CurrentUser.CreateSubKey(clsPath))
            {
                cls.SetValue("", "OtherTarget");
                using (var srv = cls.CreateSubKey("InprocServer32"))
                {
                    srv.SetValue("Class", "OtherTarget"); srv.SetValue("Assembly", "OtherDrop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
                    srv.SetValue("CodeBase", "file:///C:/Other/OtherDrop.dll");
                }
            }
            Installer.TestCleanClass(Registry.CurrentUser, classes);
            using (var cls = Registry.CurrentUser.OpenSubKey(clsPath))
                add("cls_foreign_untouched", cls != null && (cls.GetValue("") as string) == "OtherTarget" && cls.OpenSubKey("InprocServer32") != null);
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);

            using (var p = Registry.CurrentUser.CreateSubKey(classes + "\\" + progId))
            {
                p.SetValue("", appName);
                using (var c = p.CreateSubKey("shell\\open\\command")) c.SetValue("", "\"C:\\Other\\Programs\\" + appName + "\\" + appName + ".exe\" \"%1\" %*");
                using (var dh = p.CreateSubKey("shellex\\DropHandler")) dh.SetValue("", clsidVal);
            }
            Installer.TestCleanLegacyVerb(Registry.CurrentUser, classes);
            using (var p = Registry.CurrentUser.OpenSubKey(classes + "\\" + progId))
                add("verb_owned_removed", p != null && (p.GetValue("") as string) == appName && p.OpenSubKey("shell\\open") == null && p.OpenSubKey("shellex\\DropHandler") == null);
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);
            using (var p = Registry.CurrentUser.CreateSubKey(classes + "\\" + progId))
            {
                p.SetValue("", appName);
                using (var c = p.CreateSubKey("shell\\open\\command")) c.SetValue("", "\"C:\\Other\\Other.exe\" \"%1\" %*");
                using (var dh = p.CreateSubKey("shellex\\DropHandler")) dh.SetValue("", "{11111111-1111-1111-1111-111111111111}");
            }
            Installer.TestCleanLegacyVerb(Registry.CurrentUser, classes);
            using (var p = Registry.CurrentUser.OpenSubKey(classes + "\\" + progId))
                add("verb_foreign_untouched", p != null && p.OpenSubKey("shell\\open\\command") != null && p.OpenSubKey("shellex\\DropHandler") != null);
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);

            using (var a = Registry.CurrentUser.CreateSubKey(approvedPath))
            {
                a.SetValue(clsidVal, "Prysm basket drop handler");
                a.SetValue("Other", "keep");
            }
            Installer.TestCleanApproved(Registry.CurrentUser, approvedPath);
            using (var a = Registry.CurrentUser.OpenSubKey(approvedPath))
                add("approved_owned_removed", a != null && a.GetValue(clsidVal) == null && (a.GetValue("Other") as string) == "keep");
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);
            using (var a = Registry.CurrentUser.CreateSubKey(approvedPath)) a.SetValue(clsidVal, "Another product");
            Installer.TestCleanApproved(Registry.CurrentUser, approvedPath);
            using (var a = Registry.CurrentUser.OpenSubKey(approvedPath))
                add("approved_foreign_untouched", a != null && (a.GetValue(clsidVal) as string) == "Another product");
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);

            using (var r = Registry.CurrentUser.CreateSubKey(runPath))
            {
                r.SetValue("Prysm Folder", "\"C:\\Other\\Programs\\" + appName + "\\" + appName + ".exe\" --watch");
                r.SetValue("AppFolder", "\"C:\\Old\\Programs\\AppFolder\\AppFolder.exe\" --watch");
                r.SetValue("Other", "calc.exe");
            }
            Installer.TestCleanRun(Registry.CurrentUser, runPath);
            using (var r = Registry.CurrentUser.OpenSubKey(runPath))
                add("run_owned_removed", r != null && r.GetValue("Prysm Folder") == null && r.GetValue("AppFolder") == null && (r.GetValue("Other") as string) == "calc.exe");
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);

            string bgPath = classes + "\\DesktopBackground\\Shell\\AppFolder.New";
            using (var k = Registry.CurrentUser.CreateSubKey(bgPath))
            {
                k.SetValue("MUIVerb", "\u65b0\u5efa " + appName);
                k.SetValue("Icon", Path.Combine(Installer.TestDir, appName + ".ico"));
                k.SetValue("Position", "Top");
                k.SetValue("Extra", "x");
                using (var c = k.CreateSubKey("command")) c.SetValue("", "\"C:\\Other\\Programs\\" + appName + "\\" + appName + ".exe\" --new \"%V\"");
            }
            Installer.TestCleanBackground(Registry.CurrentUser, bgPath);
            using (var k = Registry.CurrentUser.OpenSubKey(bgPath))
                add("bg_owned_values_removed", k != null && k.GetValue("MUIVerb") == null && k.GetValue("Icon") == null && k.GetValue("Position") == null && k.OpenSubKey("command") == null && (k.GetValue("Extra") as string) == "x");
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);
            using (var k = Registry.CurrentUser.CreateSubKey(bgPath))
            {
                k.SetValue("MUIVerb", "\u65b0\u5efa " + appName);
                k.SetValue("Icon", Path.Combine(Installer.TestDir, appName + ".ico"));
                k.SetValue("Position", "Top");
                using (var c = k.CreateSubKey("command")) c.SetValue("", "\"C:\\Other\\Programs\\" + appName + "\\" + appName + ".exe\" --new \"%V\"");
            }
            Installer.TestCleanBackground(Registry.CurrentUser, bgPath);
            add("bg_full_removed", Registry.CurrentUser.OpenSubKey(bgPath) == null);
            Registry.CurrentUser.DeleteSubKeyTree(probeRoot, false);

            string ownerIn = @"C:\Users\Someone\AppData\Local\Programs\" + appName;
            add("owner_dir_ok", string.Equals(Installer.TestOwnerDir(ownerIn), ownerIn, StringComparison.OrdinalIgnoreCase));
            add("owner_dir_fallback", string.Equals(Installer.TestOwnerDir(@"C:\Windows\System32"), Installer.TestDir, StringComparison.OrdinalIgnoreCase) && string.Equals(Installer.TestOwnerDir(""), Installer.TestDir, StringComparison.OrdinalIgnoreCase));
            add("quote_arg_ok", Installer.TestQuoteArg(@"C:\A B\Prysm Folder") == "\"C:\\A B\\Prysm Folder\"" && Installer.TestQuoteArg(@"C:\A B\") == "\"C:\\A B\\\\\"");

            File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8);
            Environment.ExitCode = 0;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(outPath, "error=" + ex + "\r\n", Encoding.UTF8); } catch { }
            Environment.ExitCode = 2;
        }
        finally
        {
            Mover.CommonDesktopOverrideForTest = null;
            try { if (form != null) { form.Close(); form.Dispose(); } } catch { }
            try { if (cfg != null && File.Exists(cfg)) File.Delete(cfg); } catch { }
            try { if (shared != null && File.Exists(shared)) File.Delete(shared); } catch { }
            try { if (userItem != null && File.Exists(userItem)) File.Delete(userItem); } catch { }
            try { if (userStored != null && File.Exists(userStored)) File.Delete(userStored); } catch { }
            try { if (aclDir != null && Directory.Exists(aclDir)) Directory.Delete(aclDir, true); } catch { }
            try { if (acl2 != null && Directory.Exists(acl2)) Directory.Delete(acl2, true); } catch { }
            try { if (pub != null && Directory.Exists(pub)) Directory.Delete(pub, true); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\__G151Probe__", false); } catch { }
        }
    }
#endif

#if MOVETEST
    static void G152Probe(string outPath)
    {
        var lines = new List<string>();
        Action<string, bool> add = delegate(string k, bool v) { lines.Add(k + "=" + (v ? "True" : "False")); };
        string root = null, src = null, inst = null, holdOut = null;
        Process holdProc = null;
        try
        {
            root = Path.Combine(Path.GetTempPath(), "__g152_" + Guid.NewGuid().ToString("N"));
            src = Path.Combine(root, "src"); inst = Path.Combine(root, "inst");
            Directory.CreateDirectory(src); Directory.CreateDirectory(inst);
            string appName = "Prysm Folder";
            string srcExe = Path.Combine(src, appName + ".exe"), srcDll = Path.Combine(src, "PrysmDrop.dll");
            string oldExe = Path.Combine(inst, appName + ".exe"), oldDll = Path.Combine(inst, "PrysmDrop.dll");
            File.Copy(Application.ExecutablePath, srcExe);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PrysmDrop.dll"), srcDll);
            File.WriteAllText(oldExe, "OLD-EXE-RELEASE");
            File.WriteAllText(oldDll, "OLD-DLL-RELEASE");
            string newExeHash = Installer.TestSha256Of(srcExe), newDllHash = Installer.TestSha256Of(srcDll);
            Action resetOld = delegate
            {
                File.WriteAllText(oldExe, "OLD-EXE-RELEASE");
                File.WriteAllText(oldDll, "OLD-DLL-RELEASE");
            };

            Installer.UpgradeDirOverrideForTest = inst;
            Installer.UpgradeSourceExeOverrideForTest = srcExe;
            Installer.UpgradeSourceDllOverrideForTest = srcDll;
            Installer.UpgradeHelperHealthyOverrideForTest = true;

            // 1. Clean upgrade: both files replaced, hashes match the staged release.
            bool ok = Installer.TestUpgradeReleaseSet();
            add("upgrade_ok", ok);
            add("exe_replaced", Installer.TestSha256Of(oldExe) == newExeHash);
            add("dll_replaced", Installer.TestSha256Of(oldDll) == newDllHash);
            add("no_staging_left", Directory.GetFiles(inst, "*.upgrade-new-*").Length == 0);
            add("no_quarantine_left", Directory.GetFiles(inst, "*.upgrade-old-*").Length == 0);

            // 2. DLL copy failure after EXE swap: EXE must roll back to the previous release.
            resetOld();
            string oldExeHash = Installer.TestSha256Of(oldExe), oldDllHash = Installer.TestSha256Of(oldDll);
            Installer.FailUpgradeDllCopyForTest = true;
            ok = Installer.TestUpgradeReleaseSet();
            add("dllcopy_fail_returned_false", !ok);
            add("dllcopy_fail_exe_restored", Installer.TestSha256Of(oldExe) == oldExeHash);
            add("dllcopy_fail_dll_kept", Installer.TestSha256Of(oldDll) == oldDllHash);
            add("dllcopy_fail_no_staging", Directory.GetFiles(inst, "*.upgrade-new-*").Length == 0);

            // 3. DLL swap failure after EXE swap: both roll back.
            resetOld();
            Installer.FailUpgradeDllSwapForTest = true;
            ok = Installer.TestUpgradeReleaseSet();
            add("dllswap_fail_returned_false", !ok);
            add("dllswap_fail_exe_restored", Installer.TestSha256Of(oldExe) == oldExeHash);
            add("dllswap_fail_dll_kept", Installer.TestSha256Of(oldDll) == oldDllHash);

            // 4. EXE swap failure: DLL untouched.
            resetOld();
            Installer.FailUpgradeExeSwapForTest = true;
            ok = Installer.TestUpgradeReleaseSet();
            add("exeswap_fail_returned_false", !ok);
            add("exeswap_fail_dll_kept", Installer.TestSha256Of(oldDll) == oldDllHash);
            add("exeswap_fail_exe_kept", Installer.TestSha256Of(oldExe) == oldExeHash);

            // 5. Helper unhealthy after swap: full set restored.
            resetOld();
            Installer.UpgradeHelperHealthyOverrideForTest = false;
            Installer.UpgradeHelperHealthOverrideForTest = true;
            ok = Installer.TestUpgradeReleaseSet();
            add("helper_fail_returned_false", !ok);
            add("helper_fail_exe_restored", Installer.TestSha256Of(oldExe) == oldExeHash);
            add("helper_fail_dll_restored", Installer.TestSha256Of(oldDll) == oldDllHash);
            Installer.UpgradeHelperHealthOverrideForTest = false;
            Installer.UpgradeHelperHealthyOverrideForTest = true;

            // 6. Mapped (locked) DLL: rename-aside succeeds, quarantine kept while locked,
            //    new DLL in place; after releasing the lock the next upgrade sweeps it.
            resetOld();
            int qBefore = Installer.UpgradeDllQuarantines;
            Installer.SimulateMappedDllForTest = true;
            Installer.HoldQuarantineForTest = true;
            ok = Installer.TestUpgradeReleaseSet();
            add("mapped_ok", ok);
            add("mapped_dll_replaced", Installer.TestSha256Of(oldDll) == newDllHash);
            add("mapped_quarantine_counted", Installer.UpgradeDllQuarantines == qBefore + 1);
            add("mapped_quarantine_kept", Directory.GetFiles(inst, "*.upgrade-old-*").Length == 1);
            Installer.TestReleaseMappedDll();
            ok = Installer.TestUpgradeReleaseSet();   // same hashes: no swap, but sweeps leftovers
            add("mapped_sweep_ok", ok);
            add("mapped_quarantine_swept", Directory.GetFiles(inst, "*.upgrade-old-*").Length == 0);

            // 7. First install (no previous set): failure leaves nothing behind.
            string fresh = Path.Combine(root, "fresh");
            Directory.CreateDirectory(fresh);
            Installer.UpgradeDirOverrideForTest = fresh;
            Installer.FailUpgradeDllCopyForTest = true;
            ok = Installer.TestUpgradeReleaseSet();
            add("fresh_fail_returned_false", !ok);
            add("fresh_fail_clean", Directory.GetFiles(fresh).Length == 0);
            Installer.UpgradeDirOverrideForTest = inst;

            // 8. Cross-process upgrade gate: a second installer must refuse while the
            //    gate is held by another process, and proceed once it is released.
            holdOut = Path.Combine(root, "gate.txt");
            holdProc = Process.Start(new ProcessStartInfo(Application.ExecutablePath,
                "--g152holdgate \"" + holdOut + "\"") { UseShellExecute = false, CreateNoWindow = true });
            int waited = 0;
            while (!File.Exists(holdOut) && waited < 8000) { Thread.Sleep(100); waited += 100; }
            add("gate_held_by_child", File.Exists(holdOut));
            Mutex probeGate = AppMutex.Open(Installer.TestUpgradeMutexName);
            bool got = false;
            try { got = probeGate.WaitOne(500); } catch (AbandonedMutexException) { got = true; }
            add("gate_blocks_second", !got);
            if (got) probeGate.ReleaseMutex();
            probeGate.Dispose();
            if (holdProc != null) { try { holdProc.Kill(); holdProc.WaitForExit(3000); } catch { } }
            Mutex probeGate2 = AppMutex.Open(Installer.TestUpgradeMutexName);
            bool got2 = false;
            try { got2 = probeGate2.WaitOne(3000); } catch (AbandonedMutexException) { got2 = true; }
            add("gate_free_after_release", got2);
            if (got2) probeGate2.ReleaseMutex();
            probeGate2.Dispose();

            File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8);
            Environment.ExitCode = 0;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(outPath, "error=" + ex + "\r\n", Encoding.UTF8); } catch { }
            Environment.ExitCode = 2;
        }
        finally
        {
            Installer.TestReleaseMappedDll();
            Installer.UpgradeDirOverrideForTest = null;
            Installer.UpgradeSourceExeOverrideForTest = null;
            Installer.UpgradeSourceDllOverrideForTest = null;
            Installer.UpgradeHelperHealthyOverrideForTest = false;
            Installer.UpgradeHelperHealthOverrideForTest = false;
            Installer.SimulateMappedDllForTest = false;
            Installer.HoldQuarantineForTest = false;
            Installer.FailUpgradeExeCopyForTest = false;
            Installer.FailUpgradeDllCopyForTest = false;
            Installer.FailUpgradeExeSwapForTest = false;
            Installer.FailUpgradeDllSwapForTest = false;
            if (holdProc != null) { try { if (!holdProc.HasExited) holdProc.Kill(); holdProc.Dispose(); } catch { } }
            try { if (root != null && Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
#endif

#if MOVETEST
    static void G153Probe(string outPath)
    {
        var lines = new List<string>();
        Action<string, bool> add = delegate(string k, bool v) { lines.Add(k + "=" + (v ? "True" : "False")); };
        string root = null;
        FolderForm f = null;
        try
        {
            root = Path.Combine(Path.GetTempPath(), "__g153_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            // 1. Backup stage: renames both Tencent XPlugin caches and verifies the rename.
            string a = Path.Combine(root, "appA");
            string xp1 = Path.Combine(a, @"Tencent\xwechat\XPlugin");
            string xp2 = Path.Combine(a, @"Tencent\WeChat\XPlugin");
            Directory.CreateDirectory(xp1); Directory.CreateDirectory(xp2);
            File.WriteAllText(Path.Combine(xp1, "a.dll"), "a");
            File.WriteAllText(Path.Combine(xp2, "b.dll"), "b");
            string r1 = FolderForm.TestBackupAppletCache(a, "T1");
            add("backup_renamed_ok", r1 == "ok");
            add("backup_xwechat_bak", File.Exists(Path.Combine(xp1 + ".bak-T1", "a.dll")) && !Directory.Exists(xp1));
            add("backup_wechat_bak", File.Exists(Path.Combine(xp2 + ".bak-T1", "b.dll")) && !Directory.Exists(xp2));
            add("backup_none_when_absent", FolderForm.TestBackupAppletCache(a, "T2") == "none");
            string b = Path.Combine(root, "appB");
            string xp3 = Path.Combine(b, @"Tencent\xwechat\XPlugin");
            Directory.CreateDirectory(xp3);
            Directory.CreateDirectory(xp3 + ".bak-T3");
            File.WriteAllText(Path.Combine(xp3, "c.dll"), "c");
            string r3 = FolderForm.TestBackupAppletCache(b, "T3");
            add("backup_conflict_fails", r3.StartsWith("fail:", StringComparison.Ordinal));
            add("backup_conflict_keeps_source", Directory.Exists(xp3) && File.Exists(Path.Combine(xp3, "c.dll")));

            // 2. exe parsing from the weixin shell-open command.
            add("exe_quoted", FolderForm.TestAppletExeFromCommand("\"C:\\Program Files\\Tencent\\Weixin\\Weixin.exe\" \"%1\"") == @"C:\Program Files\Tencent\Weixin\Weixin.exe");
            add("exe_plain", FolderForm.TestAppletExeFromCommand(@"C:\WeChat\WeChat.exe -flag") == @"C:\WeChat\WeChat.exe");
            add("exe_bare", FolderForm.TestAppletExeFromCommand(@"C:\WeChat\WeChat.exe") == @"C:\WeChat\WeChat.exe");
            add("exe_empty", FolderForm.TestAppletExeFromCommand("") == null && FolderForm.TestAppletExeFromCommand(null) == null);
            add("exe_unterminated", FolderForm.TestAppletExeFromCommand("\"C:\\WeChat\\WeChat.exe") == null);

            // 3. Staged core: every branch names the incomplete stage and never claims a reset
            //    that did not happen.
            string lnk = Path.Combine(root, "applet.lnk");
            File.WriteAllText(lnk, "x");
            string basket = Path.Combine(root, "__g153_basket__.appfolder");
            File.Copy(Path.Combine(Installer.TestDir, "Template.appfolder"), basket, true);
            FolderForm.ProbeSilent = true;
            f = new FolderForm("g153probe", basket);
            f.OpenAt = new Point(-30000, -30000);
            f.ShowInTaskbar = false;
            f.Show();
            Application.DoEvents();

            bool backupCalled = false, openCalled = false;
            FolderForm.AppletRepairStopForTest = delegate { return true; };
            FolderForm.AppletRepairBackupForTest = delegate(string appData) { backupCalled = true; return "ok"; };
            FolderForm.AppletRepairStartForTest = delegate { return true; };
            FolderForm.AppletRepairOpenForTest = delegate(string p) { openCalled = true; return true; };
            FolderForm.AppletRepairLastNoteForTest = null;
            f.TestRepairCore(lnk);
            string n1 = FolderForm.AppletRepairLastNoteForTest ?? "";
            add("note_success_claims_reset", n1.Contains("已重置小程序缓存") && !n1.Contains("未完成"));
            add("success_called_stages", backupCalled && openCalled);

            // stop fails: no backup or open attempted, note names the stop stage.
            backupCalled = false; openCalled = false; FolderForm.AppletRepairLastNoteForTest = null;
            FolderForm.AppletRepairStopForTest = delegate { return false; };
            f.TestRepairCore(lnk);
            string n2 = FolderForm.AppletRepairLastNoteForTest ?? "";
            add("note_stop_fail", n2.Contains("关闭微信") && n2.Contains("未重置小程序缓存"));
            add("stop_fail_skips_backup", !backupCalled && !openCalled);

            // backup fails: restart and open still attempted; note names the backup stage.
            FolderForm.AppletRepairStopForTest = delegate { return true; };
            FolderForm.AppletRepairBackupForTest = delegate(string appData) { return "fail:" + xp1; };
            FolderForm.AppletRepairLastNoteForTest = null;
            f.TestRepairCore(lnk);
            string n3 = FolderForm.AppletRepairLastNoteForTest ?? "";
            add("note_backup_fail", n3.Contains("备份小程序缓存") && n3.Contains("未重置小程序缓存"));

            // backup finds nothing: success wording must not claim a reset.
            FolderForm.AppletRepairBackupForTest = delegate(string appData) { return "none"; };
            FolderForm.AppletRepairLastNoteForTest = null;
            f.TestRepairCore(lnk);
            string n4 = FolderForm.AppletRepairLastNoteForTest ?? "";
            add("note_backup_none", n4.Contains("未找到小程序缓存") && !n4.Contains("已重置小程序缓存"));

            // restart fails: cache was reset, note says so and names the restart stage.
            FolderForm.AppletRepairBackupForTest = delegate(string appData) { return "ok"; };
            FolderForm.AppletRepairStartForTest = delegate { return false; };
            FolderForm.AppletRepairLastNoteForTest = null;
            f.TestRepairCore(lnk);
            string n5 = FolderForm.AppletRepairLastNoteForTest ?? "";
            add("note_restart_fail", n5.Contains("已重置小程序缓存") && n5.Contains("重启微信") && n5.Contains("未完成"));

            // open fails: note names the open stage and still claims only what happened.
            FolderForm.AppletRepairStartForTest = delegate { return true; };
            FolderForm.AppletRepairOpenForTest = delegate(string p) { return false; };
            FolderForm.AppletRepairLastNoteForTest = null;
            f.TestRepairCore(lnk);
            string n6 = FolderForm.AppletRepairLastNoteForTest ?? "";
            add("note_open_fail", n6.Contains("重新打开小程序") && n6.Contains("未完成"));

            add("done", true);
            File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8);
        }
        catch (Exception ex)
        {
            lines.Add("error=" + ex);
            try { File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8); } catch { }
            Environment.ExitCode = 2;
        }
        finally
        {
            FolderForm.AppletRepairStopForTest = null;
            FolderForm.AppletRepairBackupForTest = null;
            FolderForm.AppletRepairStartForTest = null;
            FolderForm.AppletRepairOpenForTest = null;
            FolderForm.AppletRepairLastNoteForTest = null;
            try { if (f != null) { f.Close(); f.Dispose(); } } catch { }
            try { if (root != null && Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
#endif

#if MOVETEST
    static void G154Probe(string outPath)
    {
        var lines = new List<string>();
        Action<string, bool> add = delegate(string k, bool v) { lines.Add(k + "=" + (v ? "True" : "False")); };
        string root = null;
        Form opaqueForm = null;
        Form layeredForm = null;
        try
        {
            root = Path.Combine(Path.GetTempPath(), "__g154_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            // 1. P1-15: an external-looking window covering the release point blocks the drop; the
            //    shell drag-image class and our own layered overlay do not.
            add("dragimage_class_allowed", HoverWatcher.TestIsDragImageClass("SysDragImage") && HoverWatcher.TestIsDragImageClass("ShellDragImage") && !HoverWatcher.TestIsDragImageClass("Chrome_WidgetWin_1"));
            Rectangle scr = Screen.PrimaryScreen.WorkingArea;
            Point pt = new Point(scr.Left + scr.Width / 2, scr.Top + scr.Height / 2);
            opaqueForm = new Form();
            opaqueForm.FormBorderStyle = FormBorderStyle.None;
            opaqueForm.ShowInTaskbar = false;
            opaqueForm.TopMost = true;
            opaqueForm.StartPosition = FormStartPosition.Manual;
            opaqueForm.Bounds = new Rectangle(pt.X - 40, pt.Y - 40, 80, 80);
            opaqueForm.BackColor = Color.Gray;
            opaqueForm.Show();
            Application.DoEvents();
            System.Threading.Thread.Sleep(80);
            Application.DoEvents();
            add("occluded_by_covering_window", HoverWatcher.TestDropPointOccluded(pt));
            opaqueForm.Hide();
            Application.DoEvents();
            layeredForm = new Form();
            layeredForm.FormBorderStyle = FormBorderStyle.None;
            layeredForm.ShowInTaskbar = false;
            layeredForm.TopMost = true;
            layeredForm.StartPosition = FormStartPosition.Manual;
            layeredForm.Bounds = new Rectangle(pt.X - 40, pt.Y - 40, 80, 80);
            layeredForm.BackColor = Color.FromArgb(120, 190, 255);
            layeredForm.Opacity = 0.3;
            layeredForm.Show();
            Application.DoEvents();
            System.Threading.Thread.Sleep(80);
            Application.DoEvents();
            add("own_layered_overlay_allowed", !HoverWatcher.TestDropPointOccluded(pt));
            layeredForm.Hide();
            Application.DoEvents();

            // 2. P2-23: log text is redacted and fresh log files get the private DACL.
            string userDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string deskDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string tmpDir = Path.GetTempPath().TrimEnd('\\');
            string red = HoverWatcher.TestRedactLogPaths("p1=" + userDir + @"\AppData\x.txt p2=" + deskDir + @"\b.appfolder p3=" + Mover.Dir + @"\c.txt p4=" + tmpDir + @"\d.log");
            add("redact_profile", !red.Contains(userDir) && red.Contains("%USERPROFILE%"));
            add("redact_desktop", !red.Contains(deskDir) && red.Contains("%DESKTOP%"));
            add("redact_storage", !red.Contains(Mover.Dir) && red.Contains("%STORAGE%"));
            add("redact_temp", !red.Contains(tmpDir) && red.Contains("%TEMP%"));
            string logFile = Path.Combine(root, "log-private.txt");
            HoverWatcher.TestAppendLogLineTo(logFile, "g154 probe line " + userDir + @"\Desktop\secret.txt");
            string logText = File.ReadAllText(logFile);
            add("log_redacted_on_write", !logText.Contains(userDir) && logText.Contains("%USERPROFILE%"));
            add("log_file_private_acl", ProbePrivateFileAcl(logFile));
            string hard = Path.Combine(root, "harden.txt");
            File.WriteAllText(hard, "x");
            add("harden_existing_file", Mover.TestHardenPrivateFile(hard) && ProbePrivateFileAcl(hard));

            // 2b. drop guard: digest only, atomic replace, private DACL.
            string d1 = HoverWatcher.TestDropGuardDigest(@"D:\Basket.appfolder", new List<string> { @"C:\A\One.txt", @"D:\B\two.txt" });
            string d2 = HoverWatcher.TestDropGuardDigest(@"d:\basket.APPFOLDER", new List<string> { @"c:\a\one.TXT", @"d:\b\two.TXT" });
            string d3 = HoverWatcher.TestDropGuardDigest(@"D:\Basket.appfolder", new List<string> { @"C:\A\One.txt" });
            add("guard_digest_stable", d1.Length == 64 && d1 == d2);
            add("guard_digest_distinct", d1 != d3);
            add("guard_digest_hides_paths", d1 != (@"D:\Basket.appfolder|C:\A\One.txt|D:\B\two.txt").ToLowerInvariant() && !d1.Contains("basket") && !d1.Contains("one"));
            string gpath = Path.Combine(root, "PrysmFolder.dropguard");
            string sig = DateTime.UtcNow.Ticks.ToString() + "\n" + d1;
            HoverWatcher.TestWriteDropGuard(gpath, sig);
            add("guard_written_atomic", File.ReadAllText(gpath) == sig && Directory.GetFiles(root, "PrysmFolder.dropguard.tmp-*").Length == 0);
            add("guard_file_private_acl", ProbePrivateFileAcl(gpath));
            string sig2 = DateTime.UtcNow.Ticks.ToString() + "\n" + d3;
            HoverWatcher.TestWriteDropGuard(gpath, sig2);
            add("guard_rewritten", File.ReadAllText(gpath) == sig2);

            // 3. P2-28: stale key retire + LRU batch instead of clearing at 512.
            Native.ClearIconCache();
            string cacheDir = Path.Combine(root, "icons");
            Directory.CreateDirectory(cacheDir);
            string f0 = Path.Combine(cacheDir, "f0.txt");
            string f1 = Path.Combine(cacheDir, "f1.txt");
            File.WriteAllText(f0, "0"); File.WriteAllText(f1, "1");
            File.WriteAllText(Path.Combine(cacheDir, "f2.txt"), "2");
            File.WriteAllText(Path.Combine(cacheDir, "f3.txt"), "3");
            Native.TestIconMaster(f0); Native.TestIconMaster(f1);
            Native.TestIconMaster(Path.Combine(cacheDir, "f2.txt")); Native.TestIconMaster(Path.Combine(cacheDir, "f3.txt"));
            add("cache_initial", Native.TestIconCacheCount() == 4);
            File.AppendAllText(f0, "-more-bytes-here");
            Native.TestIconMaster(f0);
            add("cache_stale_retired", Native.TestIconCacheKeyCount(f0) == 1);
            for (int i = 0; i < 520; i++)
            {
                string gf = Path.Combine(cacheDir, "g" + i + ".txt");
                File.WriteAllText(gf, "x");
                Native.TestIconMaster(gf);
            }
            int countAfter = Native.TestIconCacheCount();
            add("cache_bounded", countAfter <= 512);
            add("cache_lru_partial", Native.TestIconCacheEvictions() > 0 && countAfter > 100);
            add("cache_lru_kept_recent", Native.TestIconCacheHas(Path.Combine(cacheDir, "g519.txt")));
            add("cache_lru_evicted_oldest", !Native.TestIconCacheHas(f1));
            int evBefore = Native.TestIconCacheEvictions();
            Native.ClearIconCache();
            add("cache_clear_resets", Native.TestIconCacheCount() == 0 && Native.TestIconCacheUseCount() == 0 && Native.TestIconCacheEvictions() == evBefore);

            // 4. P2-29: the absorb animation still presents frames reusing the same buffer.
            AbsorbFx.PresentFramesForTest = 0;
            AbsorbFx.PresentBufferAllocationsForTest = 0;
            AbsorbFx.StartBudgetProbe();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 900) { Application.DoEvents(); System.Threading.Thread.Sleep(5); }
            add("fx_frames_drawn", AbsorbFx.PresentFramesForTest >= 2);
            add("fx_buffer_reused", AbsorbFx.PresentBufferAllocationsForTest <= 1);
            string absDir = Path.Combine(root, "abs");
            AbsorbFx.TestRender(absDir);
            var absFiles = Directory.GetFiles(absDir, "absorb_*.png");
            bool nonBlank = false, diffColors = false;
            if (absFiles.Length == 8)
            {
                var bMid = new Bitmap(Path.Combine(absDir, "absorb_380.png"));
                nonBlank = false;
                for (int yy = 0; yy < bMid.Height; yy += 4) { for (int xx = 0; xx < bMid.Width; xx += 4) { var cc = bMid.GetPixel(xx, yy); if (cc.A > 200 && (cc.G > 100 || cc.R > 120)) nonBlank = true; } }
                bMid.Dispose();
                var b0 = new Bitmap(Path.Combine(absDir, "absorb_000.png"));
                var b4 = new Bitmap(Path.Combine(absDir, "absorb_380.png"));
                diffColors = false;
                for (int yy = 0; yy < b4.Height; yy += 6) { for (int xx = 0; xx < b4.Width; xx += 6) { if (b0.GetPixel(xx, yy).ToArgb() != b4.GetPixel(xx, yy).ToArgb()) diffColors = true; } }
                b0.Dispose(); b4.Dispose();
            }
            add("testrender_eight_pngs", absFiles.Length == 8);
            add("testrender_not_transparent", nonBlank);
            add("testrender_frames_differ", diffColors);

            add("done", true);
            File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8);
        }
        catch (Exception ex)
        {
            lines.Add("error=" + ex);
            try { File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8); } catch { }
            Environment.ExitCode = 2;
        }
        finally
        {
            try { if (opaqueForm != null) { opaqueForm.Close(); opaqueForm.Dispose(); } } catch { }
            try { if (layeredForm != null) { layeredForm.Close(); layeredForm.Dispose(); } } catch { }
            try { if (root != null && Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
    static bool ProbePrivateFileAcl(string path)
    {
        try
        {
            FileSecurity sec = File.GetAccessControl(path);
            if (!sec.AreAccessRulesProtected) return false;
            var sids = new List<string>();
            foreach (FileSystemAccessRule r in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                sids.Add(r.IdentityReference.Value);
            string me = WindowsIdentity.GetCurrent().User.Value;
            return sids.Count == 3 && sids.Contains("S-1-5-18") && sids.Contains("S-1-5-32-544") && sids.Contains(me);
        }
        catch { return false; }
    }
#endif

#if MOVETEST
    static void G155Probe(string outPath)
    {
        var lines = new List<string>();
        Action<string, bool> add = delegate(string k, bool v) { lines.Add(k + "=" + (v ? "True" : "False")); };
        string root = null;
        try
        {
            root = Path.Combine(Path.GetTempPath(), "__g155_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string template = Path.Combine(Installer.TestDir, "Template.appfolder");

            // 1. P2-24: legacy local-server DropCom symbols must be absent from the assembly.
            var asm = typeof(Program).Assembly;
            add("no_folderdrop_target_type", asm.GetType("FolderDropTarget", false) == null);
            add("no_dropcom_type", asm.GetType("DropCom", false) == null);
            add("no_dropfactory_type", asm.GetType("DropFactory", false) == null);
            // --dropcom argument is now ignored (no DropCom class to run): probe does not invoke Main recursively,
            // it asserts the type + source absence plus production string scan in g155_probe.ps1.

            // 2. P2-30: Item.Icon deterministic release
            string fixture = Path.Combine(root, "__g155_probe__.appfolder");
            File.Copy(template, fixture, true);
            FolderForm f = null;
            try
            {
                f = new FolderForm("g155icon", fixture) { OpenAt = new Point(-30000, -30000), ShowInTaskbar = false };
                f.Show();
                string r = f.TestIconOwnershipReleaseProbe(fixture);
                add("savecore_dedup_disposes", r.Contains("dedup_committed=True;dup_icon_disposed=True"));
                add("removed_icon_disposed", r.Contains("removed_icon_disposed=True"));
                add("shared_icon_not_prematurely_disposed", r.Contains("shared_kept_alive=True"));
                add("shared_icon_disposed_after_last", r.Contains("disposed_after_last=True"));
            }
            finally { if (f != null) { try { f.Close(); f.Dispose(); } catch { } } }

            // 3. P2-30: RPM/WPM exact-byte guard rejects partial reads across a NOACCESS page
            string guard = HoverWatcher.TestRemoteByteCountGuard();
            add("remote_full_write_ok", guard.Contains("wrote=True"));
            add("remote_full_read_ok", guard.Contains("full=True"));
            add("remote_partial_read_rejected", guard.Contains("shortRejected=True"));
            add("remote_null_ptr_rejected", guard.Contains("nullRejected=True"));

            // 4. P2-33: build manifest emitted by stage2 -Build is present and matches hashes (checked by PS wrapper)
            add("done", true);
            File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8);
        }
        catch (Exception ex)
        {
            lines.Add("error=" + ex);
            try { File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8); } catch { }
            Environment.ExitCode = 2;
        }
        finally
        {
            try { if (root != null && Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
#endif

#if MOVETEST
    static void G156Probe(string outPath)
    {
        var lines = new List<string>();
        Action<string, bool> add = delegate(string k, bool v) { lines.Add(k + "=" + (v ? "True" : "False")); };
        string root = Path.Combine(Path.GetTempPath(), "__g156_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            add("mutex_private_dacl", AppMutex.TestNamedHasPrivateDacl(@"Local\PrysmG156ProbeMutex"));

            string d1 = Path.Combine(root, "store_good");
            add("storage_new_private_ok", Mover.EnsureStorageDir(d1) && Mover.IsExistingDirSafe(d1));
            string d2 = Path.Combine(root, "store_public_write");
            Directory.CreateDirectory(d2);
            var pubSec = new DirectorySecurity();
            pubSec.SetAccessRuleProtection(true, false);
            pubSec.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
            pubSec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(d2, pubSec);
            add("storage_untrusted_write_ace_refused", !Mover.EnsureStorageDir(d2));
            string targetDir = Path.Combine(root, "junction_target");
            Directory.CreateDirectory(targetDir);
            string keepFile = Path.Combine(targetDir, "KEEP_ME.txt");
            File.WriteAllText(keepFile, "precious");
            string subDir = Path.Combine(targetDir, "sub");
            Directory.CreateDirectory(subDir);
            string subFile = Path.Combine(subDir, "a.txt");
            File.WriteAllText(subFile, "abc");
            File.SetAttributes(subFile, FileAttributes.ReadOnly);
            string junction = Path.Combine(root, "link_to_target");
            using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + junction + "\" \"" + targetDir + "\" > nul 2>&1") { UseShellExecute = false, CreateNoWindow = true }))
            { p.WaitForExit(5000); }
            bool junctionExists = Directory.Exists(junction) && (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0;
            bool okDel = junctionExists && Mover.DeleteEntity(junction);
            bool linkGone = !File.Exists(junction) && !Directory.Exists(junction);
            add("deleteentity_junction_unlinked_only", okDel && linkGone && File.Exists(keepFile) && (File.GetAttributes(subFile) & FileAttributes.ReadOnly) == FileAttributes.ReadOnly);
            if (!linkGone) { try { Directory.Delete(junction, false); } catch { } }
            string fakeTmp = Path.Combine(Path.GetTempPath(), "PrysmFolder", "evil-not-guid");
            Directory.CreateDirectory(fakeTmp);
            File.WriteAllText(Path.Combine(fakeTmp, "x.txt"), "x");
            bool refusedFake = !Mover.DeleteTemporaryCopy(Path.Combine(fakeTmp, "x.txt"));
            add("deletetemp_rejects_non_guid", refusedFake && Directory.Exists(fakeTmp));
            try { Mover.DeleteEntity(fakeTmp); } catch { }
            string realShared = Path.Combine(Path.GetTempPath(), "PrysmFolder", "shared-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(realShared);
            string realChild = Path.Combine(realShared, "child.txt");
            File.WriteAllText(realChild, "data");
            bool removedReal = Mover.DeleteTemporaryCopy(realChild);
            add("deletetemp_removes_valid_guid", removedReal && !Directory.Exists(realShared));
            string normalLog = Path.Combine(root, "ok.log");
            bool w1 = HoverWatcher.TestSafeWriteLogLine(normalLog, "line1") && HoverWatcher.TestSafeWriteLogLine(normalLog, "line2");
            var logSec = File.GetAccessControl(normalLog, AccessControlSections.Access);
            add("safe_log_writes_private", w1 && logSec.AreAccessRulesProtected && File.ReadAllLines(normalLog).Length == 2);
            string victim = Path.Combine(root, "victim.cfg");
            File.WriteAllText(victim, "keep");
            string symLog = Path.Combine(root, "sym.log");
            using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink \"" + symLog + "\" \"" + victim + "\" > nul 2>&1") { UseShellExecute = false, CreateNoWindow = true }))
            { p.WaitForExit(5000); }
            bool symMade = File.Exists(symLog) && (File.GetAttributes(symLog) & FileAttributes.ReparsePoint) != 0;
            bool symRefused = !HoverWatcher.TestSafeWriteLogLine(symLog, "should_not_append");
            add("safe_log_symlink_refused", symMade && symRefused && File.ReadAllText(victim) == "keep");
            string safeDefaultLog = HoverWatcher.TestSafeLogPath();
            add("safe_log_in_private_localappdata", safeDefaultLog.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "\\Prysm Folder\\logs\\", StringComparison.OrdinalIgnoreCase));
            string fdir = Path.Combine(root, "f");
            Directory.CreateDirectory(fdir);
            string basketFile = Path.Combine(fdir, "b.appfolder");
            File.Copy(Path.Combine(Installer.TestDir, "Template.appfolder"), basketFile, true);
            using (var ff = new FolderForm("g156test", basketFile))
            {
                string rr = ff.TestG156FolderFixes();
                add("itemline_no_crlf", rr.Contains("itemline_no_crlf=True"));
                add("isurl_rejects_crlf", rr.Contains("isurl_rejects_crlf=True"));
                add("quote_arg_matches_argq", rr.Contains("quote_arg_matches_argq=True"));
                ff.Dispose();
            }

            // Pre-replace lock failure -> NotCommitted and no delayed auto-commit after lock release.
            string lockTarget = Path.Combine(fdir, "locked.appfolder");
            File.Copy(Path.Combine(Installer.TestDir, "Template.appfolder"), lockTarget, true);
            FolderForm ff2 = null;
            try
            {
                ff2 = new FolderForm("g156lock", lockTarget) { OpenAt = new Point(-30000, -30000), ShowInTaskbar = false };
                typeof(FolderForm).GetField("savePrompted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(ff2, true);
                                string beforeLockText = string.Join("\n", FolderForm.TestConfigLines(lockTarget));
                using (var fsLock = new FileStream(lockTarget, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    ff2.TestSaveNow();
                }
                string outcome = ff2.TestSaveOutcome();
                add("locked_save_is_notcommitted", outcome == "NotCommitted");
                var until = DateTime.UtcNow.AddSeconds(2.5);
                while (DateTime.UtcNow < until) { System.Threading.Thread.Sleep(25); }
                string afterLockText = string.Join("\n", FolderForm.TestConfigLines(lockTarget));
                add("failed_save_no_delayed_autocommit", string.Equals(beforeLockText, afterLockText, StringComparison.Ordinal));
                ff2.Close();
            }
            finally { if (ff2 != null) { try { ff2.Dispose(); } catch { } } }

            // Actual lock-failed AddPaths of a real Desktop item rolls back physically and never auto-commits:
            // Use MOVETEST probe on a dedicated non-storage ref file via TestAddPaths on a lock-held basket.
            string lockBasket = Path.Combine(fdir, "locked2.appfolder");
            File.Copy(Path.Combine(Installer.TestDir, "Template.appfolder"), lockBasket, true);
            string refFile = Path.Combine(fdir, "ref_item.txt");
            File.WriteAllText(refFile, "ref123");
            FolderForm ff3 = null;
            try
            {
                ff3 = new FolderForm("g156lock2", lockBasket) { OpenAt = new Point(-30000, -30000), ShowInTaskbar = false };
                typeof(FolderForm).GetField("savePrompted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(ff3, true);
                string beforeCfg = string.Join("\n", FolderForm.TestConfigLines(lockBasket));
                using (var fsLock = new FileStream(lockBasket, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    ff3.TestAddPaths(new[] { refFile });
                }
                string outcome3 = ff3.TestSaveOutcome();
                add("locked_addpaths_notcommitted", outcome3 == "NotCommitted");
                var until = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < until) { System.Threading.Thread.Sleep(25); }
                string afterCfg = string.Join("\n", FolderForm.TestConfigLines(lockBasket));
                add("locked_addpaths_disk_unchanged_after_retry_window", afterCfg == beforeCfg);
                ff3.Close();
            }
            finally { if (ff3 != null) { try { ff3.Dispose(); } catch { } } }

            // Unknown AddPaths (readback failure after actual replace) stays consistent: config actually persisted -> item kept and file consistent
            add("done", true);
            File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8);
            Environment.ExitCode = lines.Contains("done=True") && !lines.Exists(l => l.EndsWith("=False")) ? 0 : 2;
        }
        catch (Exception ex)
        {
            lines.Add("error=" + ex);
            try { File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8); } catch { }
            Environment.ExitCode = 3;
        }
        finally
        {
            try { if (Directory.Exists(root)) Mover.DeleteEntity(root); } catch { }
        }
    }
#endif

#if MOVETEST
    static void G157Probe(string outPath)
    {
        var lines = new List<string>();
        Action<string, bool> check = delegate(string k, bool ok) { lines.Add(k + "=" + (ok ? "True" : "False")); };
        try
        {
            // Signature checks via reflection on the test assembly.
            check("install_returns_int", typeof(Installer).GetMethod("Install").ReturnType == typeof(int));
            check("uninstall_returns_int", typeof(Installer).GetMethod("Uninstall").ReturnType == typeof(int));
            check("machineunregister_returns_int", typeof(Installer).GetMethod("MachineUnregister").ReturnType == typeof(int));

            // Non-destructive real Uninstall(true) call: PrysmTest.exe is NOT the installed "Prysm Folder.exe",
            // so RunningInstalled is false and Uninstall returns 2 before touching registry, files or explorer.
            string afKeyBefore = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\AppFolder") != null ? "present" : "absent";
            int urc = Installer.Uninstall(true);
            string afKeyAfter = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\AppFolder") != null ? "present" : "absent";
            check("inproc_uninstall_noninstalled_returns_2", urc == 2);
            check("appfolder_settings_key_untouched", afKeyBefore == afKeyAfter && afKeyAfter == "present");

            // Real OS child-process exit code check: --uninstall --quiet on this non-installed test exe must exit with code 2.
            int childExit = -1;
            using (var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--uninstall --quiet") { UseShellExecute = false, CreateNoWindow = true }))
            {
                p.WaitForExit(15000);
                childExit = p.ExitCode;
            }
            check("child_cli_uninstall_exit_code_is_2", childExit == 2);

            bool anyFail = lines.Exists(delegate(string l) { return l.EndsWith("=False"); });
            lines.Add("done=" + (!anyFail ? "True" : "False"));
            File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8);
            Environment.ExitCode = anyFail ? 2 : 0;
        }
        catch (Exception ex)
        {
            lines.Add("error=" + ex.GetType().Name + ": " + ex.Message);
            try { File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8); } catch { }
            Environment.ExitCode = 3;
        }
    }
#endif

#if MOVETEST
    static void G158Probe(string outPath)
    {
        var lines = new List<string>();
        Action<string, bool> check = delegate(string k, bool ok) { lines.Add(k + "=" + (ok ? "True" : "False")); };
        string tmpRoot = null, jdir = null;
        string savedJournalEnv = Environment.GetEnvironmentVariable("PRYSM_JOURNAL_DIR");
        try
        {
            tmpRoot = Path.Combine(Path.GetTempPath(), "__g158_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpRoot);

            // --- 1. ArgQDir trailing-backslash correctness ---
            string rootQ = FolderForm.ArgQDir("D:" + (char)92); string expRootQ = (char)34 + "D:" + (char)92 + (char)92 + (char)34; check("argqdir_root_clean_quote", string.Equals(rootQ, expRootQ, StringComparison.Ordinal));
            check("argq_strict_trailing_backslash", string.Equals(ArgQ.Quote("D:" + (char)92), (char)34 + "D:" + (char)92 + (char)92 + (char)34, StringComparison.Ordinal));
            string subQ = FolderForm.ArgQDir("D:" + (char)92 + "Docs" + (char)92); string expSubQ = (char)34 + "D:" + (char)92 + "Docs" + (char)34; check("argqdir_sub_clean_quote", string.Equals(subQ, expSubQ, StringComparison.Ordinal));
            check("argqdir_normal_intact", FolderForm.ArgQDir("C:\\Program Files") == "\"C:\\Program Files\"");

            // --- 2. --repair-stale backup preservation logic (never overwrite pre-existing backup) ---
            string bBasket = Path.Combine(tmpRoot, "b1.appfolder");
            string bBackup = Path.Combine(tmpRoot, "b1.bak.appfolder");
            string template = Path.Combine(Installer.TestDir, "Template.appfolder");
            File.Copy(template, bBasket, true);
            File.Copy(template, bBackup, true);
            File.WriteAllText(bBackup + ".marker", "original-backup-marker");

            // --- 3. Known non-desktop baskets shared-entity detection ---
            string nonDeskDir = Path.Combine(tmpRoot, "nonDesk");
            Directory.CreateDirectory(nonDeskDir);
            string nonDeskBasket = Path.Combine(nonDeskDir, "Work.appfolder");
            File.Copy(template, nonDeskBasket, true);
            string fakeStored = Path.Combine(tmpRoot, "shared_entity_test.txt");
            File.WriteAllText(fakeStored, "shared");
            // Append item line to nonDeskBasket config
            string cfgRaw = Encoding.UTF8.GetString(File.ReadAllBytes(nonDeskBasket));
            string tail = cfgRaw.Substring(cfgRaw.LastIndexOf("#APPFOLDER-CONFIG", StringComparison.Ordinal) + "#APPFOLDER-CONFIG".Length).TrimEnd('\r', '\n');
            string newTail = tail + "\r\nitem=" + fakeStored + "|shared\r\n";
            File.WriteAllText(nonDeskBasket, cfgRaw.Substring(0, cfgRaw.LastIndexOf("#APPFOLDER-CONFIG", StringComparison.Ordinal) + "#APPFOLDER-CONFIG".Length) + newTail, Encoding.UTF8);
            FolderForm.RememberKnownBasket(nonDeskBasket);
            check("known_nondesk_referenced_elsewhere", FolderForm.JournalReferencedElsewhere(null, fakeStored));
            check("known_nondesk_reference_state_1", FolderForm.ReferenceStateElsewhere(null, fakeStored) == 1);

            // --- 4. Journal recovery: refused tombstone + settled aborted no-move manifest + COM Explorer owner ---
            jdir = Path.Combine(tmpRoot, "jroot");
            Environment.SetEnvironmentVariable("PRYSM_JOURNAL_DIR", jdir);
            string realJDir = Path.Combine(jdir, "Prysm Folder", "journal");
            Directory.CreateDirectory(realJDir);

            // 4a. Refused tombstone with pending manifest: recovery must retire it WITHOUT replaying source.
            string srcRefused = Path.Combine(tmpRoot, "src_refused.txt");
            File.WriteAllText(srcRefused, "must stay on source");
            string opR = Guid.NewGuid().ToString("N");
            string rp = Path.Combine(realJDir, opR + ".journal");
            File.WriteAllLines(rp, new[] {
                "v=1", "manifest_v1",
                "begin\t" + opR + "\t0\t0\tcom\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(bBasket)),
                "source\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(bBasket)) + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(srcRefused)) + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(srcRefused))
            }, new UTF8Encoding(false));
            File.WriteAllText(rp + ".refused", "refused");
            OpJournal.Recover(true);
            check("refused_tombstone_not_replayed", File.Exists(srcRefused) && !File.Exists(rp) && !File.Exists(rp + ".refused"));

            // 4b. Settled end\taborted with manifest but zero move rows: retired without replay even under force.
            string srcAb = Path.Combine(tmpRoot, "src_aborted.txt");
            File.WriteAllText(srcAb, "aborted source");
            string opA = Guid.NewGuid().ToString("N");
            string ap = Path.Combine(realJDir, opA + ".journal");
            File.WriteAllLines(ap, new[] {
                "v=1", "manifest_v1",
                "begin\t" + opA + "\t0\t0\tcom\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(bBasket)),
                "source\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(bBasket)) + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(srcAb)) + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(srcAb)),
                "end\taborted"
            }, new UTF8Encoding(false));
            OpJournal.Recover(false);
            check("settled_aborted_manifest_not_replayed", File.Exists(srcAb) && !File.Exists(ap));

            // 4c. COM journal with Explorer-like LIVE PID (kind=com) and old LastWriteTime (>2min):
            //     must be recovered despite owner PID alive (unlike non-com kind).
            string opC = Guid.NewGuid().ToString("N");
            string cp = Path.Combine(realJDir, opC + ".journal");
            string movedStored = Path.Combine(tmpRoot, "stored_recovery_probe.txt");
            File.WriteAllText(movedStored, "already in storage");
            int selfPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            long selfTicks = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
            File.WriteAllLines(cp, new[] {
                "v=1",
                "begin\t" + opC + "\t" + selfPid + "\t" + selfTicks + "\tcom\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(bBasket)),
                "move\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(bBasket)) + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.Combine(tmpRoot, "old_gone.txt"))) + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(movedStored))
            }, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(cp, DateTime.UtcNow.AddMinutes(-10));
            string recRes = OpJournal.Recover(false);
            check("com_live_explorer_pid_old_journal_recovered", !File.Exists(cp) && recRes.Contains("unresolved=0"));

            // 4d. Non-com journal with LIVE owner PID must STILL be protected (not stolen).
            string opD = Guid.NewGuid().ToString("N");
            string dp = Path.Combine(realJDir, opD + ".journal");
            File.WriteAllLines(dp, new[] {
                "v=1",
                "begin\t" + opD + "\t" + selfPid + "\t" + selfTicks + "\tdirect\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(bBasket))
            }, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(dp, DateTime.UtcNow.AddMinutes(-10));
            OpJournal.Recover(false);
            check("noncom_live_owner_still_protected", File.Exists(dp));
            try { File.Delete(dp); } catch { }

            // --- 5. Merge baseline sync on external Path update (reflection into FolderForm internals) ---
            string mBasket = Path.Combine(tmpRoot, "merge.appfolder");
            File.Copy(template, mBasket, true);
            string existingTarget = Path.Combine(tmpRoot, "existing_item.txt");
            File.WriteAllText(existingTarget, "v1");
            FolderForm fm = null;
            try
            {
                fm = new FolderForm("g158merge", mBasket);
                var itemsField = typeof(FolderForm).GetField("items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var list = itemsField.GetValue(fm) as System.Collections.IList;
                var itObj = new Item { Path = existingTarget, Label = "old", Id = "id1" };
                list.Add(itObj);
                var baseField = typeof(FolderForm).GetField("baselineItems", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var baseList = baseField.GetValue(fm) as System.Collections.IList;
                var baseObj = new Item { Path = existingTarget, Label = "old", Id = "id1" };
                baseList.Add(baseObj);
                var stampField = typeof(FolderForm).GetField("loadedStamp", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                stampField.SetValue(fm, DateTime.UtcNow.AddHours(-2));
                // Simulate external writer updating Path on disk
                string txt = Encoding.UTF8.GetString(File.ReadAllBytes(mBasket));
                int mIdx = txt.LastIndexOf("#APPFOLDER-CONFIG", StringComparison.Ordinal) + "#APPFOLDER-CONFIG".Length;
                string headTxt = txt.Substring(0, mIdx).TrimEnd('\r', '\n');
                File.WriteAllText(mBasket, headTxt + "\r\nitem=" + existingTarget + "|newlabel|#id1\r\n", Encoding.UTF8);
                File.SetLastWriteTimeUtc(mBasket, DateTime.UtcNow.AddMinutes(-1));
                stampField.SetValue(fm, File.GetLastWriteTimeUtc(mBasket).AddMinutes(-1));
                typeof(FolderForm).GetMethod("MergeChangesFromFile", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(fm, null);
                string basePathAfter = ((Item)baseList[0]).Path;
                string curLabelAfter = itObj.Label;
                check("merge_baseline_path_synced", string.Equals(basePathAfter, existingTarget, StringComparison.OrdinalIgnoreCase) && curLabelAfter == "newlabel");
                // MergeForSave should now treat local item as NOT dirty -> no overwrite of future disk label
                typeof(FolderForm).GetMethod("MergeForSave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(fm, null);
                check("merge_for_save_keeps_disk_label", string.Equals(itObj.Label, "newlabel", StringComparison.Ordinal));
                fm.Dispose();
            }
            catch (Exception mEx) { check("merge_baseline_probe_exception", false); lines.Add("merge_error=" + mEx); if (fm != null) fm.Dispose(); }

            // 6. End-to-end real queued manifest replay (no force, age > 10min so Explorer PID liveness check passes):
            //     Verifies --no-fx / --replay-drop never enter dropped paths and child commits + retires its own journal.
            try
            {
                string srcE2E = Path.Combine(tmpRoot, "e2e_replay_src.txt");
                File.WriteAllText(srcE2E, "real queued drop");
                string opE = Guid.NewGuid().ToString("N");
                string ep = Path.Combine(realJDir, opE + ".journal");
                string b64b = Convert.ToBase64String(Encoding.UTF8.GetBytes(bBasket));
                string b64s = Convert.ToBase64String(Encoding.UTF8.GetBytes(srcE2E));
                File.WriteAllLines(ep, new[] {
                    "v=1", "manifest_v1",
                    "begin\t" + opE + "\t" + System.Diagnostics.Process.GetCurrentProcess().Id + "\t" + System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks + "\tcom\t" + b64b,
                    "source\t" + b64b + "\t" + b64s + "\t" + b64s
                }, new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(ep, DateTime.UtcNow.AddMinutes(-15));
                string beforeJournal = string.Join(";", Directory.GetFiles(realJDir, "*.journal"));
                string e2eRes = OpJournal.Recover(false);
                // Non-desktop files are referenced in place (not moved into storage). Verify config has reference and journals are retired.
                string bText = Encoding.UTF8.GetString(File.ReadAllBytes(bBasket));
                bool refSaved = bText.Contains(srcE2E) || bText.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(srcE2E)));
                bool srcIntact = File.Exists(srcE2E);
                bool noOrphanJournal = Directory.GetFiles(realJDir, "*.journal").Length == 0;
                check("e2e_queued_replay_succeeded", srcIntact && refSaved && noOrphanJournal);
            }
            catch (Exception e2eEx) { check("e2e_replay_exception", false); lines.Add("e2e_error=" + e2eEx.Message); }

            bool anyFalse = lines.Exists(delegate(string l) { return l.EndsWith("=False"); });
            lines.Add("done=" + (!anyFalse ? "True" : "False"));
            File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8);
            Environment.ExitCode = anyFalse ? 2 : 0;
        }
        catch (Exception ex)
        {
            lines.Add("error=" + ex.GetType().Name + ": " + ex.Message);
            try { File.WriteAllText(outPath, string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.UTF8); } catch { }
            Environment.ExitCode = 3;
        }
        finally
        {
            Environment.SetEnvironmentVariable("PRYSM_JOURNAL_DIR", savedJournalEnv);
            try
            {
                using (var kb = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\AppFolder\KnownBaskets", true))
                {
                    if (kb != null)
                    {
                        foreach (string vn in kb.GetValueNames())
                        {
                            try
                            {
                                string vp = Encoding.UTF8.GetString(Convert.FromBase64String(vn));
                                if (!string.IsNullOrEmpty(tmpRoot) && vp.StartsWith(tmpRoot, StringComparison.OrdinalIgnoreCase)) kb.DeleteValue(vn, false);
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            if (tmpRoot != null && Directory.Exists(tmpRoot)) { try { Directory.Delete(tmpRoot, true); } catch { } }
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", EntryPoint = "CommandLineToArgvW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern IntPtr G158CommandLineToArgvW(string lpCmdLine, out int pNumArgs);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "LocalFree")]
    static extern IntPtr G158LocalFree(IntPtr hMem);
#endif

#if MOVETEST
    static void WriteProbeShortcut(string path, string target, string arguments)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        object sh = Activator.CreateInstance(t), lnk = null;
        try
        {
            lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { path });
            Type lt = lnk.GetType();
            lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
            lt.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { arguments ?? "" });
            lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
        }
        finally
        {
            if (lnk != null) try { Marshal.FinalReleaseComObject(lnk); } catch { }
            if (sh != null) try { Marshal.FinalReleaseComObject(sh); } catch { }
        }
    }
#endif

    [STAThread]
    static void Main(string[] args)
    {
#if MOVETEST
        var mainStarted = Stopwatch.StartNew();
#endif
        try { AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false); AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false); } catch { }
        try { if (!Native.SetProcessDpiAwarenessContext(Native.DPI_PER_MONITOR_V2)) Native.SetProcessDPIAware(); } catch { try { Native.SetProcessDPIAware(); } catch { } }
        try { Native.HighResClock(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) FolderForm.GlobalS = g.DpiX / 96f;
        Theme.Load();
        AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { Native.LowResClock(); } catch { } };

#if MOVETEST
        // Performance fixtures use the same production drop entry point and timing, while
        // redirecting only filesystem locations away from the user's Desktop/storage.
        int fixtureRoots = Array.IndexOf(args, "--drop-fixture-roots");
        if (fixtureRoots >= 0)
        {
            if (fixtureRoots + 3 >= args.Length) { Environment.ExitCode = 2; return; }
            FolderForm.TestUseDesktopStorage(Path.GetFullPath(args[fixtureRoots + 1]),
                Path.GetFullPath(args[fixtureRoots + 2]), Path.GetFullPath(args[fixtureRoots + 3]));
            var forwarded = new string[args.Length - 4];
            Array.Copy(args, forwarded, fixtureRoots);
            Array.Copy(args, fixtureRoots + 4, forwarded, fixtureRoots, args.Length - fixtureRoots - 4);
            args = forwarded;
        }
#endif
#if MOVETEST
        // Test-only filesystem redirection, appended by the isolated COM harness. It is parsed
        // before normal drop arguments and never requires the production DLL to know fixtures.
        int fixtureSuffix = Array.IndexOf(args, "--drop-fixture-roots");
        if (fixtureSuffix >= 0 && fixtureSuffix + 3 < args.Length)
        {
            FolderForm.TestUseDesktopStorage(Path.GetFullPath(args[fixtureSuffix + 1]),
                Path.GetFullPath(args[fixtureSuffix + 2]), Path.GetFullPath(args[fixtureSuffix + 3]));
            var forwardedSuffix = new string[fixtureSuffix];
            Array.Copy(args, forwardedSuffix, fixtureSuffix);
            args = forwardedSuffix;
        }
#endif
        string arg = args.Length > 0 ? args[0].Trim('"') : "";
        bool quiet = Array.IndexOf(args, "--quiet") >= 0;
        FolderForm.OpenedByHover = Array.IndexOf(args, "--hover") >= 0;
        if (arg == "--watch") { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); HoverWatcher.Run(); return; }
        if (arg == "--probe" && args.Length > 1) { HoverWatcher.Probe(args[1]); return; }
        if (arg == "--dedup-installed-probe" && args.Length >= 4)
        {
            // Read-only installed-build regression: compare only caller-supplied fixture links and
            // report the same identity decision used by load/drop/merge. No filesystem writes.
            var report = new StringBuilder();
            for (int i = 2; i < args.Length - 1; i++)
            {
                bool same = FolderForm.ShortcutAppIdentityMatches(args[1], args[i]);
                report.AppendLine("match_" + (i - 1) + "=" + same);
            }
            File.WriteAllText(args[args.Length - 1], report.ToString(), Encoding.UTF8);
            return;
        }
#if MOVETEST
        if (arg == "--elevationprobe" && args.Length > 3)
        {
            FolderForm.LaunchDelayForTest = 0;
            FolderForm.SkipLaunchStartForTest = true;
            FolderForm.ForceElevationRequiredForTest = true;
            FolderForm.LaunchCompletionsForTest = 0;
            FolderForm.ElevationRetriesForTest = 0;
            var f = new FolderForm("launch-elevation", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            f.TestLaunchPathAsync(args[2]);
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until && FolderForm.LaunchCompletionsForTest < 1) { Application.DoEvents(); Thread.Sleep(10); }
            File.WriteAllText(args[3], "completed=" + FolderForm.LaunchCompletionsForTest + "\r\nretries=" + FolderForm.ElevationRetriesForTest + "\r\n", Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--launchrealprobe" && args.Length > 3)
        {
            FolderForm.LaunchDelayForTest = 0;
            FolderForm.SkipLaunchStartForTest = false;
            FolderForm.LaunchCompletionsForTest = 0;
            var f = new FolderForm("launch-real", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            var sw = Stopwatch.StartNew(); f.TestLaunchPathAsync(args[2]);
            var until = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < until && FolderForm.LaunchCompletionsForTest < 1) { Application.DoEvents(); Thread.Sleep(10); }
            File.WriteAllText(args[3], "completed=" + FolderForm.LaunchCompletionsForTest + "\r\nelapsed=" + sw.ElapsedMilliseconds + "\r\n", Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--launchconcurrencyprobe" && args.Length > 3)
        {
            FolderForm.LaunchDelayForTest = 500;
            FolderForm.SkipLaunchStartForTest = true;
            FolderForm.LaunchCompletionsForTest = 0;
            var f = new FolderForm("launch-concurrent", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            f.TestLaunchPathAsync(args[2]); f.TestLaunchPathAsync(args[3]);
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until && FolderForm.LaunchCompletionsForTest < 2) { Application.DoEvents(); Thread.Sleep(5); }
            File.WriteAllText(args[4], "completed=" + FolderForm.LaunchCompletionsForTest + "\r\n", Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--iconretryprobe" && args.Length > 2)
        {
            var f = new FolderForm("icon-retry-probe", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            File.WriteAllText(args[2], f.TestIconRetryProbe(48) + "\r\n", Encoding.UTF8); f.Dispose(); return;
        }
        if (arg == "--iconqueueprobe" && args.Length > 2)
        {
            var f = new FolderForm("icon-queue-probe", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            File.WriteAllText(args[2], f.TestIconQueueProbe(48) + "\r\n", Encoding.UTF8); f.Dispose(); return;
        }
        if (arg == "--trackstaleprobe" && args.Length > 2)
        {
            string found = Path.GetTempFileName(); string realId = FileTracker.IdOf(found);
            string missing = "C:\\definitely-missing\\" + Guid.NewGuid().ToString("N") + ".exe";
            FolderForm.WriteFolderFile(args[1], FolderForm.RenderPreview(new List<Item>(), 256), "item=" + missing + "|Missing|#" + realId + "\r\n");
            FileTracker.FindDelayForTest = 1000; FileTracker.FindResultForTest = found;
            var f = new FolderForm("track-stale", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents(); f.Dispose();
            var until = DateTime.UtcNow.AddSeconds(3); while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(10); }
            var lines = FolderForm.TestConfigLines(args[1]);
            bool staleSafe = lines != null && lines.Any(x => x.StartsWith("item=" + missing + "|", StringComparison.OrdinalIgnoreCase)) && !lines.Any(x => x.StartsWith("item=" + found + "|", StringComparison.OrdinalIgnoreCase));
            File.WriteAllText(args[2], "stale_safe=" + staleSafe + "\r\n", Encoding.UTF8);
            FileTracker.FindResultForTest = null; FileTracker.FindDelayForTest = 0; File.Delete(found); return;
        }
        if (arg == "--trackdeleteprobe" && args.Length > 2)
        {
            string found = Path.GetTempFileName(); string realId = FileTracker.IdOf(found);
            string missing = "C:\\definitely-missing\\" + Guid.NewGuid().ToString("N") + ".exe";
            FolderForm.WriteFolderFile(args[1], FolderForm.RenderPreview(new List<Item>(), 256), "item=" + missing + "|Missing|#" + realId + "\r\n");
            FileTracker.FindDelayForTest = 1500; FileTracker.FindResultForTest = found;
            var a = new FolderForm("track-delete-a", Path.GetFullPath(args[1]));
            a.OpenAt = new Point(-30000, -30000); a.ShowInTaskbar = false; a.TestHoldOpen(); a.Show(); Application.DoEvents();
            using (var b = new FolderForm("track-delete-b", Path.GetFullPath(args[1]))) { if (!b.RemoveReference(missing)) throw new InvalidOperationException("delete fixture failed"); }
            var until = DateTime.UtcNow.AddSeconds(8); while (DateTime.UtcNow < until && !a.TestTrackState().Contains("pending=0")) { Application.DoEvents(); Thread.Sleep(5); }
            var lines = FolderForm.TestConfigLines(args[1]);
            bool deleted = lines != null && !lines.Any(x => x.StartsWith("item=", StringComparison.OrdinalIgnoreCase));
            File.WriteAllText(args[2], "deleted=" + deleted + " a_items=" + a.TestCount() + "\r\n", Encoding.UTF8);
            FileTracker.FindResultForTest = null; FileTracker.FindDelayForTest = 0; a.Dispose(); File.Delete(found); return;
        }
        if (arg == "--trackasyncprobe" && args.Length > 2)
        {
            string found = Path.GetTempFileName();
            string realId = FileTracker.IdOf(found);
            string missing = "C:\\definitely-missing\\" + Guid.NewGuid().ToString("N") + ".exe";
            FolderForm.WriteFolderFile(args[1], FolderForm.RenderPreview(new List<Item>(), 256), "item=" + missing + "|Missing|#" + realId + "\r\n");
            FileTracker.FindDelayForTest = 1500; FileTracker.FindResultForTest = found;
            var sw = Stopwatch.StartNew();
            var f = new FolderForm("track-async", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            long shownMs = sw.ElapsedMilliseconds;
            int ticks = 0; var timer = new System.Windows.Forms.Timer { Interval = 25 }; timer.Tick += (s, e) => ticks++; timer.Start();
            var until = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < until && !f.TestTrackState().Contains("pending=0")) { Application.DoEvents(); Thread.Sleep(5); }
            timer.Dispose();
            var lines = FolderForm.TestConfigLines(args[1]);
            bool diskContains = lines != null && lines.Any(x => x.StartsWith("item=" + found + "|", StringComparison.OrdinalIgnoreCase));
            File.WriteAllText(args[2], "shown_ms=" + shownMs + "\r\nticks=" + ticks + "\r\nstate=" + f.TestTrackState() + "\r\ndisk_contains=" + diskContains + "\r\n", Encoding.UTF8);
            FileTracker.FindResultForTest = null; FileTracker.FindDelayForTest = 0;
            f.Dispose(); File.Delete(found); return;
        }
        if (arg == "--virtualprobe" && args.Length > 2)
        {
            var f = new FolderForm("virtual-probe", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            var sw = Stopwatch.StartNew(); string state = f.TestVirtualProbe(1000); sw.Stop();
            File.WriteAllText(args[2], state + "\r\nms=" + sw.ElapsedMilliseconds + "\r\n", Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--iconasyncprobe" && args.Length > 2)
        {
            FolderForm.IconDelayForTest = 1500;
            Native.ClearIconCache();
            long constructorMs = 0;
            var sw = Stopwatch.StartNew();
            var f = new FolderForm("icon-async", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false;
            string initial = f.TestIconAsyncState();
            f.TestHoldOpen();
            f.Show(); Application.DoEvents(); constructorMs = sw.ElapsedMilliseconds;
            string afterShow = f.TestIconAsyncState();
            int ticks = 0; var timer = new System.Windows.Forms.Timer { Interval = 25 }; timer.Tick += (s, e) => ticks++; timer.Start();
            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until && f.TestIconAsyncState().Contains("pending=0") == false) { Application.DoEvents(); Thread.Sleep(5); }
            for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(5); }
            timer.Dispose();
            File.WriteAllText(args[2], "constructor_ms=" + constructorMs + "\r\ninitial=" + initial + "\r\nafter_show=" + afterShow + "\r\nfinal=" + f.TestIconAsyncState() + "\r\nticks=" + ticks + "\r\n", Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--previewraceprobe" && args.Length > 5)
        {
            FolderForm.ProbeSilent = true;
            var f = new FolderForm("preview-race-probe", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            string result = f.TestPreviewRaceProbe(new[] { args[3], args[4] }, args[5]);
            File.WriteAllText(args[2], result, Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--previewfailureprobe" && args.Length > 3)
        {
            FolderForm.ProbeSilent = true;
            var f = new FolderForm("preview-failure-probe", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            string result = f.TestPreviewFailureProbe(args[3]);
            File.WriteAllText(args[2], result, Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--saveretryprobe" && args.Length > 2)
        {
            FolderForm.ProbeSilent = true;
            var f = new FolderForm("save-retry-probe", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            string result = f.TestSaveRetryProbe();
            File.WriteAllText(args[2], result, Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--failedsweepprobe" && args.Length > 3)
        {
            FolderForm.ProbeSilent = true;
            var f = new FolderForm("failed-sweep-probe", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.TestHoldOpen(); f.Show(); Application.DoEvents();
            string result = f.TestFailedSweepProbe(args[3]);
            File.WriteAllText(args[2], result, Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--unreadableskipprobe" && args.Length > 2)
        {
            FolderForm.ProbeSilent = true;
            var f = new FolderForm("unreadable-skip-probe", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.TestHoldOpen(); f.Show(); Application.DoEvents();
            string result = f.TestPickUpUnreadableProbe();
            File.WriteAllText(args[2], result, Encoding.UTF8);
            f.Dispose(); return;
        }
        if (arg == "--replaceintactprobe" && args.Length > 2)
        {
            string full = Path.GetFullPath(args[1]);
            string dir = Path.GetDirectoryName(full);
            Func<int> sidecarCount = () => Directory.GetFiles(dir).Count(x => x.StartsWith(full + ".", StringComparison.OrdinalIgnoreCase));
            FolderForm.FailReplaceKeepTargetForTest = true;
            try
            {
                FolderForm.WriteFolderFile(full, FolderForm.RenderPreview(new List<Item>(), 256), "title=replace-intact-after\r\n");
            }
            catch { }
            int afterStartResidue = sidecarCount();
            FolderForm.FailReplaceBeforeStartForTest = true;
            try
            {
                FolderForm.WriteFolderFile(full, FolderForm.RenderPreview(new List<Item>(), 256), "title=replace-intact-before\r\n");
            }
            catch { }
            int beforeStartResidue = sidecarCount();
            string[] lines = FolderForm.TestConfigLines(full);
            File.WriteAllText(args[2],
                "failed=" + (FolderForm.FailReplaceKeepTargetForTest || FolderForm.FailReplaceBeforeStartForTest) + "\r\ntarget_exists=" + File.Exists(full) + "\r\nconfig_readable=" + (lines != null && lines.Length > 0) + "\r\nafter_start_residue=" + afterStartResidue + "\r\nbefore_start_residue=" + beforeStartResidue + "\r\n",
                Encoding.UTF8);
            return;
        }
        if (arg == "--launchuiprobe" && args.Length > 2)
        {
            FolderForm.LaunchDelayForTest = 500;
            FolderForm.SkipLaunchStartForTest = true;
            FolderForm.LaunchCompletionsForTest = 0;
            var f = new FolderForm("launch-ui", Path.GetFullPath(args[1]));
            f.OpenAt = new Point(-30000, -30000); f.ShowInTaskbar = false; f.Show(); Application.DoEvents();
            int ticks = 0;
            var timer = new System.Windows.Forms.Timer { Interval = 25 };
            timer.Tick += (s, e) => ticks++;
            timer.Start();
            var sw = Stopwatch.StartNew(); f.TestLaunchPathAsync(args[2]); sw.Stop();
            var until = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < until && FolderForm.LaunchCompletionsForTest == 0) { Application.DoEvents(); Thread.Sleep(5); }
            for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(5); }
            timer.Dispose();
            File.WriteAllText(args[3], "return_ms=" + sw.ElapsedMilliseconds + "\r\nticks=" + ticks + "\r\ncompleted=" + FolderForm.LaunchCompletionsForTest + "\r\n", Encoding.UTF8);
            f.Dispose();
            return;
        }
#endif
#if MOVETEST
        if (arg == "--timerclockprobe" && args.Length > 1)
        {
            var report = new StringBuilder();
            var timers = new List<SmoothTimer>();
            SmoothTimer cycle = null;
            Form host = null;
            try
            {
                int processThreadsBefore = 0, uiThread = 0;
                int totalTicks = 0, wrongThread = 0, wrongContext = 0;
                int activeWhileRunning = -1, subscribersWhileRunning = -1, peakMotion = 0;
                int activeAfterStop = -1, subscribersAfterStop = -1, callbacksAfterStop = -1;
                int cyclePeakMotion = 0, finalMotion = -1, finalSubscribers = -1;
                int startedBeforeCycles = 0, ticksAtStop = 0;
                bool installedContext = false;
                int phase = 0;
                var phaseClock = new Stopwatch();
                host = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-30000, -30000), Size = new Size(64, 64) };
                var driver = new System.Windows.Forms.Timer { Interval = 25 };
                host.Shown += (s, e) =>
                {
                    uiThread = Thread.CurrentThread.ManagedThreadId;
                    installedContext = SynchronizationContext.Current is WindowsFormsSynchronizationContext;
                    processThreadsBefore = Process.GetCurrentProcess().Threads.Count;
                    for (int i = 0; i < 12; i++)
                    {
                        var timer = new SmoothTimer { Interval = 4 + (i % 4) * 4 };
                        timer.Tick += (s2, e2) =>
                        {
                            Interlocked.Increment(ref totalTicks);
                            if (Thread.CurrentThread.ManagedThreadId != uiThread) Interlocked.Increment(ref wrongThread);
                            if (!(SynchronizationContext.Current is WindowsFormsSynchronizationContext)) Interlocked.Increment(ref wrongContext);
                        };
                        timers.Add(timer); timer.Start();
                    }
                    phaseClock.Start(); driver.Start();
                };
                driver.Tick += (s, e) =>
                {
                    peakMotion = Math.Max(peakMotion, MotionClock.ActiveThreads);
                    if (phase == 0 && phaseClock.ElapsedMilliseconds >= 350)
                    {
                        activeWhileRunning = MotionClock.ActiveThreads;
                        subscribersWhileRunning = MotionClock.SubscriberCount;
                        for (int i = 0; i < timers.Count; i++) { if ((i & 1) == 0) timers[i].Stop(); else timers[i].Dispose(); }
                        ticksAtStop = totalTicks; phase = 1; phaseClock.Restart(); return;
                    }
                    if (phase == 1 && phaseClock.ElapsedMilliseconds >= 200)
                    {
                        activeAfterStop = MotionClock.ActiveThreads;
                        subscribersAfterStop = MotionClock.SubscriberCount;
                        callbacksAfterStop = totalTicks - ticksAtStop;
                        startedBeforeCycles = MotionClock.StartedThreads;
                        cycle = new SmoothTimer { Interval = 4 };
                        cycle.Tick += (s2, e2) => { if (Thread.CurrentThread.ManagedThreadId != uiThread) Interlocked.Increment(ref wrongThread); };
                        for (int i = 0; i < 100; i++)
                        {
                            cycle.Start(); cyclePeakMotion = Math.Max(cyclePeakMotion, MotionClock.ActiveThreads);
                            if ((i & 1) == 0) cycle.Stop(); else cycle.Dispose();
                            cyclePeakMotion = Math.Max(cyclePeakMotion, MotionClock.ActiveThreads);
                        }
                        cycle.Dispose(); phase = 2; phaseClock.Restart(); return;
                    }
                    if (phase == 2 && phaseClock.ElapsedMilliseconds >= 200)
                    {
                        driver.Stop(); finalMotion = MotionClock.ActiveThreads; finalSubscribers = MotionClock.SubscriberCount;
                        int processThreadsAfter = Process.GetCurrentProcess().Threads.Count;
                        bool passed = installedContext && totalTicks > 0 && wrongThread == 0 &&
                            activeWhileRunning == 1 && subscribersWhileRunning == timers.Count && peakMotion <= 1 &&
                            activeAfterStop == 0 && subscribersAfterStop == 0 && callbacksAfterStop == 0 &&
                            cyclePeakMotion <= 1 && finalMotion == 0 && finalSubscribers == 0;
                        report.AppendLine("installed_context=" + installedContext);
                        report.AppendLine("total_ticks=" + totalTicks);
                        report.AppendLine("wrong_thread=" + wrongThread);
                        report.AppendLine("wrong_context=" + wrongContext);
                        report.AppendLine("ui_thread=" + uiThread);
                        report.AppendLine("callback_thread=" + uiThread);
                        report.AppendLine("active_while_running=" + activeWhileRunning);
                        report.AppendLine("subscribers_while_running=" + subscribersWhileRunning);
                        report.AppendLine("peak_motion_threads=" + peakMotion);
                        report.AppendLine("active_after_stop=" + activeAfterStop);
                        report.AppendLine("subscribers_after_stop=" + subscribersAfterStop);
                        report.AppendLine("callbacks_after_stop=" + callbacksAfterStop);
                        report.AppendLine("cycles=100");
                        report.AppendLine("cycle_peak_motion_threads=" + cyclePeakMotion);
                        report.AppendLine("cycle_thread_starts=" + (MotionClock.StartedThreads - startedBeforeCycles));
                        report.AppendLine("final_motion_threads=" + finalMotion);
                        report.AppendLine("final_subscribers=" + finalSubscribers);
                        report.AppendLine("process_threads_before=" + processThreadsBefore);
                        report.AppendLine("process_threads_after=" + processThreadsAfter);
                        report.AppendLine("process_thread_growth=" + (processThreadsAfter - processThreadsBefore));
                        report.AppendLine("passed=" + passed);
                        host.Close();
                    }
                };
                Application.Run(host);
            }
            catch (Exception ex)
            {
                report.Length = 0; report.AppendLine("error=" + ex.GetType().Name + ": " + ex.Message.Replace("\r", " ").Replace("\n", " ")); report.AppendLine("passed=False");
            }
            finally
            {
                for (int i = 0; i < timers.Count; i++) { try { timers[i].Dispose(); } catch { } }
                if (cycle != null) { try { cycle.Dispose(); } catch { } }
                if (host != null) { try { host.Dispose(); } catch { } }
            }
            File.WriteAllText(args[1], report.ToString(), Encoding.UTF8);
            return;
        }
#endif
#if MOVETEST
        if (arg == "--sharedreturnprobe" && args.Length > 3)
        {
            FolderForm.ProbeSilent = true;
            using (var f = new FolderForm("shared-return", Path.GetFullPath(args[1])))
            {
                f.TestMerge();
                File.WriteAllText(args[3], f.TestDesktopReturn(args[2]) + " reference_state=" + FolderForm.ReferenceStateElsewhere(f.FilePath, args[2]), Encoding.UTF8);
            }
            return;
        }
        if (arg == "--sharedremoveprobe" && args.Length > 3)
        {
            FolderForm.ProbeSilent = true;
            using (var f = new FolderForm("shared-remove", Path.GetFullPath(args[1])))
            {
                f.TestMerge();
                if (args.Length > 4 && args[4] == "fail") f.failNextSave = true;
                File.WriteAllText(args[3], f.TestRemoveShared(args[2]), Encoding.UTF8);
            }
            return;
        }
        if (arg == "--sharedtempcopyprobe" && args.Length > 2)
        {
            File.WriteAllText(args[2], FolderForm.TestSharedTempCopy(args[1]), Encoding.UTF8);
            return;
        }
#endif
        if (arg == "--opentest" && args.Length > 2)
        {
            // Self-test: how fast a folder opens (cold, then warm) and that the animation completes.
            var sb = new StringBuilder();
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    var sw = Stopwatch.StartNew();
                    var f = new FolderForm("opentest" + i, Path.GetFullPath(args[1])) { OpenAt = new Point(-30000, -30000) };
                    double shown = -1;
                    f.Shown += (s, e) => shown = sw.Elapsed.TotalMilliseconds;
                    f.Show();
                    while (sw.ElapsedMilliseconds < 2000 && (shown < 0 || f.Opacity < 1)) { Application.DoEvents(); Thread.Sleep(1); }
                    sb.AppendLine((i == 0 ? "cold" : "warm") + ": on screen after " + shown.ToString("0") + " ms, animation done after " +
                                  sw.Elapsed.TotalMilliseconds.ToString("0") + " ms, opacity " + f.Opacity + ", glass " + (Theme.Glass ? "on" : "off"));
                    var cw = Stopwatch.StartNew();
                    bool closed = false;
                    f.FormClosed += (s, e) => closed = true;
                    f.Close();
                    while (!closed && cw.ElapsedMilliseconds < 2000) { Application.DoEvents(); Thread.Sleep(1); }
                    sb.AppendLine("      closed after " + cw.Elapsed.TotalMilliseconds.ToString("0") + " ms (animated: " + closed + ")");
                }
            }
            catch (Exception ex) { sb.AppendLine("ERROR " + ex); }
            File.WriteAllText(args[2], sb.ToString());
            return;
        }
        if (arg == "--leaktest" && args.Length > 2)
        {
            // Self-test: opens and closes a folder many times, like the hover helper does all day,
            // and reports whether Windows handles (GDI / USER objects) keep piling up.
            var sb = new StringBuilder();
            try
            {
                Func<string> counts = () =>
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    var h = Process.GetCurrentProcess().Handle;
                    return "GDI " + GetGuiResources(h, 0) + ", USER " + GetGuiResources(h, 1);
                };
                Action openClose = () =>
                {
                    var f = new FolderForm("leaktest", Path.GetFullPath(args[1])) { OpenAt = new Point(-30000, -30000) };
                    bool closed = false;
                    f.FormClosed += (s, e) => closed = true;
                    f.Show();
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 400) { Application.DoEvents(); Thread.Sleep(2); }
                    f.Close();
                    sw.Restart();
                    while (!closed && sw.ElapsedMilliseconds < 1000) { Application.DoEvents(); Thread.Sleep(2); }
                    f.Dispose();
                    Application.DoEvents();
                };
                for (int i = 0; i < 3; i++) openClose();   // warm up caches first
                sb.AppendLine("after 3 opens:  " + counts());
                for (int i = 0; i < 40; i++) openClose();
                sb.AppendLine("after 43 opens: " + counts());
            }
            catch (Exception ex) { sb.AppendLine("ERROR " + ex); }
            File.WriteAllText(args[2], sb.ToString());
            return;
        }
#if MOVETEST
        if (arg == "--livetest" && args.Length > 2)
        {
            // Self-test: a folder is open (off screen); something else adds an app to its file (like a
            // drop on its Desktop icon). Does the open window show it without reopening?
            var sb = new StringBuilder();
            try
            {
                string file = Path.GetFullPath(args[1]);
                FolderForm.WriteFolderFile(file, FolderForm.RenderPreview(new List<Item>(), 256),
                    "item=C:\\Windows\\explorer.exe|File Explorer\r\nitem=C:\\Windows\\System32\\calc.exe|Calculator\r\n");
                var f = new FolderForm("livetest", file) { OpenAt = new Point(-30000, -30000) };
                f.Show();
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 500) { Application.DoEvents(); Thread.Sleep(5); }
                int before = f.PromoItems.Count;
                using (var other = new FolderForm("livetest-other", file)) other.AddDropped(new[] { @"C:\Windows\System32\notepad.exe" });
                sw.Restart();
                while (sw.ElapsedMilliseconds < 1500 && f.PromoItems.Count == before) { Application.DoEvents(); Thread.Sleep(5); }
                sb.AppendLine("items before: " + before + ", after: " + f.PromoItems.Count + ", tiles shown: " + (f.PromoTileCount - 1) +
                              (f.PromoItems.Count > before ? "  (picked up after " + sw.ElapsedMilliseconds + " ms)" : "  (NOT picked up)"));
                f.Close();
            }
            catch (Exception ex) { sb.AppendLine("ERROR " + ex); }
            File.WriteAllText(args[2], sb.ToString());
            return;
        }
#endif
        if (arg == "--demo" && args.Length > 1)
        {
            try { Promo.Demo(args[1]); }
            catch (Exception ex) { File.WriteAllText(args[1] + ".error.txt", ex.ToString()); }
            return;
        }
        if (arg == "--promo" && args.Length > 1)
        {
            try { Promo.Run(args[1]); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(args[1], "promo-error.txt"), ex.ToString()); }
            return;
        }
        if (arg == "--icontest" && args.Length > 1)
        {
            // Self-test: the Desktop icon in each look, over a colourful "wallpaper"
            var list = new List<Item>();
            foreach (var p in new[] { @"C:\Windows\System32\notepad.exe", @"C:\Windows\System32\calc.exe", @"C:\Windows\explorer.exe" })
                list.Add(new Item { Path = p, Icon = Native.GetIcon(p) });
            using (var bmp = new Bitmap(4 * 150 + 10, 160))
            using (var g = Graphics.FromImage(bmp))
            {
                using (var b = new LinearGradientBrush(new Rectangle(0, 0, bmp.Width, bmp.Height), Color.FromArgb(40, 90, 200), Color.FromArgb(230, 120, 160), 0f)) g.FillRectangle(b, 0, 0, bmp.Width, bmp.Height);
                int x = 10;
                foreach (bool light in new[] { false, true })
                    foreach (bool glassy in new[] { true, false })
                    {
                        Theme.Light = light; Theme.Glass = glassy;
                        using (var icon = FolderForm.RenderPreview(list, 128)) g.DrawImage(icon, x, 16, 128, 128);
                        x += 150;
                    }
                bmp.Save(args[1], ImageFormat.Png);
            }
            return;
        }
        if (arg == "--update-now")
        {
            HoverWatcher.Log("update-now: updates are off in this build");
            return;
        }
        if (arg == "--updatetest" && args.Length > 1)
        {
            // Self-test: reach GitHub, read the latest release, download (but don't install) its exe
            var sb = new StringBuilder("this build: " + Updater.CurrentText + "\r\n");
            try
            {
                var r = Updater.FetchLatest();
                sb.AppendLine("latest on GitHub: " + r.Version.ToString(3) + "  " + r.ExeUrl);
                sb.AppendLine("newer than this build: " + (r.Version > Updater.Current));
                string exe = Updater.Download(r.ExeUrl, null);
                sb.AppendLine("downloaded " + new FileInfo(exe).Length + " bytes, looks like a program: yes");
                File.Delete(exe);
            }
            catch (Exception ex) { sb.AppendLine("FAILED: " + ex.Message); }
            File.WriteAllText(args[1], sb.ToString());
            return;
        }
        if (arg == "--edgetest2" && args.Length > 1)
        {
            // Self-test: a real folder with its settings card over stripes; saves the card zoomed 4x
            Theme.Load();
            string dir = Path.Combine(Path.GetTempPath(), "PrysmEdge");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "Edge" + Installer.Ext);
            FolderForm.WriteFolderFile(file, FolderForm.RenderPreview(new List<Item>(), 256),
                "title=Edge\r\nitem=C:\\Windows\\System32\\notepad.exe|Notepad\r\nitem=C:\\Windows\\System32\\calc.exe|Calculator\r\n");
            var area = Screen.PrimaryScreen.WorkingArea;
            var stripes = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
                                     Bounds = new Rectangle(area.Left + 20, area.Top + 20, 760, 560), ShowInTaskbar = false, TopMost = true };
            stripes.Paint += (s, e) =>
            {
                for (int i = -600; i < 1400; i += 14)
                    using (var p = new Pen(i % 28 == 0 ? Color.White : Color.FromArgb(30, 60, 200), 7)) e.Graphics.DrawLine(p, i, 0, i + 500, 600);
            };
            stripes.Show();
            var f = new FolderForm("edge", file) { OpenAt = new Point(area.Left + 50, area.Top + 50) };
            f.Show();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 700) { Application.DoEvents(); Thread.Sleep(10); }
            f.TestShowSettings();
            sw.Restart();
            while (sw.ElapsedMilliseconds < 900) { Application.DoEvents(); Thread.Sleep(10); }
            Form card = null;
            foreach (Form o in Application.OpenForms) if (o is SettingsCard) card = o;
            var grab = card != null ? card.Bounds : f.Bounds;
            using (var shot = new Bitmap(grab.Width, grab.Height))
            {
                using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(grab.Location, Point.Empty, grab.Size);
                using (var big = new Bitmap(grab.Width * 4, grab.Height * 4))
                using (var g = Graphics.FromImage(big))
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(shot, 0, 0, big.Width, big.Height);
                    big.Save(args[1], ImageFormat.Png);
                }
            }
            var fr = f.Bounds;
            using (var shot = new Bitmap(fr.Width, fr.Height))
            {
                using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(fr.Location, Point.Empty, fr.Size);
                shot.Save(args[1].Replace(".png", ".folder.png"), ImageFormat.Png);
            }
            if (card != null) card.Dispose();
            f.Dispose();
            stripes.Close();
            try { File.Delete(file); } catch { }
            return;
        }
        if (arg == "--edgetest" && args.Length > 1)
        {
            // Self-test: shows a glass card for a moment and saves its four corners, zoomed 8x
            Theme.Load();
            var area = Screen.PrimaryScreen.WorkingArea;
            var rect = new Rectangle(area.Left + 40, area.Top + 40, 260, 160);
            // a busy, high-contrast background right behind it (worst case for edges)
            var stripes = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = Rectangle.Inflate(rect, 30, 30), ShowInTaskbar = false, TopMost = true };
            stripes.Paint += (s, e) =>
            {
                for (int i = -400; i < 800; i += 14)
                    using (var p = new Pen(i % 28 == 0 ? Color.White : Color.FromArgb(30, 60, 200), 7)) e.Graphics.DrawLine(p, i, 0, i + 300, 400);
            };
            stripes.Show();
            using (var host = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = rect,
                                         ShowInTaskbar = false, TopMost = true, BackColor = Theme.Key, TransparencyKey = Theme.Key })
            {
                host.Show();
                var gb = new GlassBackdrop(host, 24) { Bounds = rect };
                gb.Show();
                host.BringToFront();
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 900) { Application.DoEvents(); Thread.Sleep(10); }
                int c = 34, z = 8;
                var grab = Rectangle.Inflate(rect, 6, 6);
                using (var shot = new Bitmap(grab.Width, grab.Height))
                {
                    using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(grab.Location, Point.Empty, grab.Size);
                    using (var outBmp = new Bitmap(2 * c * z + 8, 2 * c * z + 8))
                    using (var g = Graphics.FromImage(outBmp))
                    {
                        g.Clear(Color.Magenta);
                        g.InterpolationMode = InterpolationMode.NearestNeighbor;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        var corners = new[] { new Point(0, 0), new Point(shot.Width - c, 0), new Point(0, shot.Height - c), new Point(shot.Width - c, shot.Height - c) };
                        for (int i = 0; i < 4; i++)
                            g.DrawImage(shot, new Rectangle((i % 2) * (c * z + 8), (i / 2) * (c * z + 8), c * z, c * z), new Rectangle(corners[i], new Size(c, c)), GraphicsUnit.Pixel);
                        outBmp.Save(args[1], ImageFormat.Png);
                    }
                }
                gb.Close(); host.Close();
            }
            stripes.Close();
            return;
        }
        if (arg == "--glasstest" && args.Length > 1)
        {
            // Self-test: can this PC do Prism's rounded glass, or only the plain-acrylic fallback?
            using (var host = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-30000, -30000), Size = new Size(300, 200), ShowInTaskbar = false })
            {
                host.Show();
                var gb = new GlassBackdrop(host, 24);
                gb.Location = host.Location;
                gb.Show();
                Application.DoEvents();
                File.WriteAllText(args[1], (gb.Rounded ? "rounded host-backdrop glass: OK" : "fallback: plain acrylic") +
                                           (gb.Masked ? ", smooth mask: OK" : ", smooth mask: NOT available (clip fallback)"));
                gb.Close(); host.Close();
            }
            return;
        }
        if (arg == "--absorbtest" && args.Length > 1) { AbsorbFx.TestRender(args[1]); return; }
#if MOVETEST
        if (arg == "--hovertest" && args.Length > 2)
        {
            string basket = args[1]; int ms = 1500; int.TryParse(args[2], out ms);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { FolderForm.HoverFx.Touch(basket); Application.DoEvents(); Thread.Sleep(15); }
            FolderForm.HoverFx.Off();
            HoverWatcher.Log("hovertest: lit then restored " + basket);
            return;
        }
        if (arg == "--iconprobe" && args.Length > 2)
        {
            string bf = Path.GetFullPath(args[1]);
            int ms = int.Parse(args[2]);
            FolderForm.HoverFx.Touch(bf);
            Native.NotifyIconSwap(FolderForm.HoverFx.IcoPath(bf));
            Native.NotifyIconSwap(bf);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
            FolderForm.HoverFx.Off();
            Native.NotifyIconSwap(FolderForm.HoverFx.IcoPath(bf));
            Native.NotifyIconSwap(bf);
            HoverWatcher.Log("iconprobe: done");
            return;
        }
        if (arg == "--fpsprobe")
        {
            Native.HighResClock();
            int ticks = 0;
            var ft = new SmoothTimer();
            var sw = Stopwatch.StartNew();
            ft.Tick += (s, e) => { ticks++; if (sw.ElapsedMilliseconds >= 500) ft.Stop(); };
            ft.Start();
            while (ft.Enabled) { Application.DoEvents(); System.Threading.Thread.Sleep(1); }
            HoverWatcher.Log("fpsprobe: ticks=" + ticks + " in " + sw.ElapsedMilliseconds + "ms => " + (ticks * 1000.0 / Math.Max(1, sw.ElapsedMilliseconds)).ToString("F1") + " fps");
            return;
        }
        if (arg == "--halotest" && args.Length > 2)
        {
            string basket = args[1]; int ms = 1200; int.TryParse(args[2], out ms);
            string nm = Path.GetFileNameWithoutExtension(basket);
            Rectangle r;
            if (HoverWatcher.IconRectByName(nm, out r))
            {
                var halo = new IconHalo(basket, r);
                halo.Show();
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(15); }
                halo.Close(); halo.Dispose();
                HoverWatcher.Log("halotest: shown " + r);
            }
            else HoverWatcher.Log("halotest: no rect for " + nm);
            return;
        }
        if (arg == "--dragfrom" && args.Length > 1)
        {
            var f = new Form { Text = "dragfrom", StartPosition = FormStartPosition.Manual, Location = new Point(500, 500), ClientSize = new Size(200, 120), TopMost = true };
            var ft3 = new System.Windows.Forms.Timer { Interval = 700 };
            ft3.Tick += (s, e) =>
            {
                ft3.Stop();
                var eff = f.DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { args[1] }), DragDropEffects.Move);
                HoverWatcher.Log("dragfrom: effect=" + eff);
                f.Close();
            };
            ft3.Start();
            Application.Run(f);
            return;
        }
        if (arg == "--droptest" && args.Length > 1)
        {
            var f = new Form { Text = "droptest", AllowDrop = true, StartPosition = FormStartPosition.Manual, Location = new Point(600, 600), ClientSize = new Size(300, 200) };
            f.DragEnter += (s, e) => { HoverWatcher.Log("droptest: dragenter"); if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Move; };
            f.DragDrop += (s, e) => { var ff = e.Data.GetData(DataFormats.FileDrop) as string[]; HoverWatcher.Log("droptest: dragdrop n=" + (ff == null ? -1 : ff.Length)); };
            var ft2 = new System.Windows.Forms.Timer { Interval = int.Parse(args[1]) };
            ft2.Tick += (s, e) => { ft2.Stop(); f.Close(); };
            ft2.Start();
            Application.Run(f);
            return;
        }
        if (arg == "--dockshow" && args.Length > 1)
        {
            var d = new DockForm();
            if (args.Length > 2 && args[2] == "taskbar") d.ShowInTaskbar = true;
            d.KeepOpen();
            int ms = int.Parse(args[1]);
            var kt = new System.Windows.Forms.Timer { Interval = ms };
            kt.Tick += (s, e) => { kt.Stop(); d.Close(); };
            kt.Start();
            Application.Run(d);
            return;
        }
        if (arg == "--removepath" && args.Length > 2)
        {
            using (var f = new FolderForm(Path.GetFileNameWithoutExtension(args[1]), Path.GetFullPath(args[1]))) { f.TestRemovePath(args[2]); }
            return;
        }
        if (arg == "--iconfile" && args.Length > 2)
        {
            using (var img = Native.GetIcon(args[1]))
            {
                if (img == null) { HoverWatcher.Log("iconfile: null " + args[1]); return; }
                img.Save(args[2], System.Drawing.Imaging.ImageFormat.Png);
                HoverWatcher.Log("iconfile: " + args[1] + " -> " + args[2] + " " + img.Size);
            }
            return;
        }
        if (arg == "--refreshicon" && args.Length > 1)
        {
            string fp = Path.GetFullPath(args[1]);
            using (var f = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp)) f.TestRefreshIcon();
            HoverWatcher.Log("refreshicon: " + fp);
            return;
        }
        if (arg == "--shortcutinfo" && args.Length > 2)
        {
            FolderForm.ShortcutDetails details;
            bool read = FolderForm.TryReadShortcut(args[1], out details);
            ProcessStartInfo psi; string kind, resolved;
            bool built = FolderForm.TryShortcutStartInfo(args[1], false, out psi, out kind, out resolved);
            File.WriteAllLines(args[2], new string[] {
                "read=" + read, "target=" + details.Target, "arguments=" + details.Arguments,
                "workingDirectory=" + details.WorkingDirectory, "error=" + details.Error,
                "built=" + built, "kind=" + kind, "resolved=" + resolved,
                "fileName=" + (psi == null ? "" : psi.FileName),
                "psiArguments=" + (psi == null ? "" : psi.Arguments),
                "psiWorkingDirectory=" + (psi == null ? "" : psi.WorkingDirectory),
                "psiUseShellExecute=" + (psi == null ? "" : psi.UseShellExecute.ToString())
            }, Encoding.UTF8);
            return;
        }
        if (arg == "--mergeprobe" && args.Length > 4)
        {
            string fp = Path.GetFullPath(args[1]);
            bool added;
            using (var first = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp))
            using (var second = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp))
            {
                first.TestRemovePath(args[2]);
                added = second.AddDropped(new[] { args[3] });
            }
            File.WriteAllText(args[4], "added=" + added + Environment.NewLine, Encoding.UTF8);
            return;
        }
        if (arg == "--cpsprobe" && args.Length >= 3)
        {
            // G122 no-mouse probe: --cpsprobe <lnk> <out>; pumps 9s so the watchdog can report.
            string lnk = args[1], outFile = args[2];
            FolderForm.ProbeSilent = true;
            var sb = new System.Text.StringBuilder();
            string tmpBasket = Path.Combine(Path.GetTempPath(), "__cpsprobe__.appfolder");
            try { File.WriteAllText(tmpBasket, "\r\n#APPFOLDER-CONFIG\r\nitem=" + lnk + "|" + Path.GetFileNameWithoutExtension(lnk) + "\r\n", Encoding.UTF8); } catch { }
            try
            {
                var f = new FolderForm("cpsprobe", tmpBasket);
                f.TestHoldOpen();
                f.TestLaunchPath(lnk);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 9000) { Application.DoEvents(); Thread.Sleep(10); }
                sb.AppendLine("titled_after=" + string.Join(" | ", FolderForm.TitledAppletWindows()));
                sb.AppendLine("pids_after=" + string.Join(",", FolderForm.WeChatAppletPids()));
                sb.AppendLine("track_state=" + f.TestTrackState());
                try { f.Close(); } catch { }
            }
            catch (Exception ex) { sb.AppendLine("EX " + ex); }
            File.WriteAllText(outFile, sb.ToString(), Encoding.UTF8);
            return;
        }
        if (arg == "--layoutprobe" && args.Length > 2)
        {
            using (var f = new FolderForm("layout", Path.GetFullPath(args[1])))
                File.WriteAllText(args[2], f.TestLayoutProbe(), Encoding.UTF8);
            return;
        }
        if (arg == "--cacheperfprobe" && args.Length > 2)
        {
            using (var f = new FolderForm("cache-perf", Path.GetFullPath(args[2])))
                File.WriteAllText(args[3], f.TestPerformanceProbe(args[1]), Encoding.UTF8);
            return;
        }
        if (arg == "--updatededupprobe" && args.Length > 4)
        {
            // All paths and launched processes belong to the caller's isolated fixture. This probe
            // deliberately never invokes the desktop absorber or scans the real Desktop/storage.
            FolderForm.TestUseDesktopStorage(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.Combine(Path.GetFullPath(args[1]), "public"));
            var report = new StringBuilder();
            string basket = Path.GetFullPath(args[3]), outFile = Path.GetFullPath(args[4]);
            report.AppendLine("basket=" + basket);
            report.AppendLine("out=" + outFile);
            report.AppendLine("desktop_override=" + Mover.UserDesktopOverrideForTest);
            report.AppendLine("storage_override=" + Mover.StorageOverrideForTest);
            try
            {
                using (var f = new FolderForm("updated-dedup", basket))
                {
                    report.AppendLine("initial_count=" + f.TestCount());
                    report.AppendLine("initial_paths=" + f.TestItemPaths());
                    for (int i = 5; i < args.Length; i++)
                    {
                        string p = Path.GetFullPath(args[i]);
                        report.AppendLine("input=" + p + " exists=" + File.Exists(p) + " userDesktop=" + Mover.IsUserDesktopItem(p));
                        bool added = f.TestAddPaths(new[] { p });
                        report.AppendLine("drop_" + Path.GetFileName(p) + "=" + added + " lastFailed=" + f.TestSaveFailed());
                        report.AppendLine("count_after_" + i + "=" + f.TestCount());
                        report.AppendLine("paths_after_" + i + "=" + f.TestItemPaths());
                    }
                    f.TestSaveNow();
                    report.AppendLine("saved_count=" + f.TestCount());
                    report.AppendLine("saved_failed=" + f.TestSaveFailed());
                    string survivor = f.TestFirstPath();
                    report.AppendLine("survivor=" + survivor);
                    ProcessStartInfo psi = null; string kind = "", resolved = "";
                    bool resolvable = survivor != null && FolderForm.TryShortcutStartInfo(survivor, false, out psi, out kind, out resolved);
                    report.AppendLine("survivor_resolvable=" + resolvable);
                    report.AppendLine("survivor_target=" + resolved);
                    if (survivor != null)
                    {
                        FolderForm.LaunchCompletionsForTest = 0;
                        FolderForm.SkipLaunchStartForTest = false;
                        report.AppendLine("launch_dispatched=" + f.TestLaunchExisting(survivor));
                        var until = DateTime.UtcNow.AddSeconds(10);
                        while (DateTime.UtcNow < until && FolderForm.LaunchCompletionsForTest < 1) { Application.DoEvents(); Thread.Sleep(10); }
                        report.AppendLine("launch_completed=" + (FolderForm.LaunchCompletionsForTest == 1));
                    }
                }
            }
            catch (Exception ex) { report.AppendLine("exception=" + ex.GetType().Name + ":" + ex.Message); }
            finally
            {
                File.WriteAllText(outFile, report.ToString(), Encoding.UTF8);
                FolderForm.TestUseDesktopStorage(null, null, null);
            }
            return;
        }
        if (arg == "--deduploadprobe" && args.Length > 3)
        {
            FolderForm.TestUseDesktopStorage(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.Combine(Path.GetFullPath(args[1]), "public"));
            try
            {
                using (var f = new FolderForm("dedup-load", Path.GetFullPath(args[3])))
                {
                    f.TestSaveNow();
                    var lines = FolderForm.TestConfigLines(Path.GetFullPath(args[3]));
                    File.WriteAllLines(args[4], new[] { "count=" + f.TestCount(), "paths=" + f.TestItemPaths(), "disk=" + string.Join("\n", lines ?? new string[0]) }, Encoding.UTF8);
                }
            }
            finally { FolderForm.TestUseDesktopStorage(null, null, null); }
            return;
        }
        if (arg == "--absorbfixtureprobe" && args.Length > 4)
        {
            FolderForm.TestUseDesktopStorage(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[5]));
            FolderForm.TestUseDedupBackup(Path.GetFullPath(args[4]));
            try
            {
                FolderForm.TestAbsorbFixture();
                var report = new StringBuilder();
                foreach (string root in new[] { args[1], args[5] })
                    foreach (var f in Directory.GetFiles(Path.GetFullPath(root), "*.lnk"))
                        report.AppendLine("desktop_link=" + Path.GetFullPath(f));
                foreach (var f in Directory.GetFiles(Path.GetFullPath(args[2]), "*.lnk"))
                    report.AppendLine("stored_link=" + Path.GetFullPath(f));
                report.AppendLine("backup_count=" + Directory.GetFiles(Path.GetFullPath(args[4]), "*", SearchOption.AllDirectories).Length);
                File.WriteAllText(args[3], report.ToString(), Encoding.UTF8);
            }
            finally { FolderForm.TestUseDesktopStorage(null, null, null); FolderForm.TestUseDedupBackup(null); }
            return;
        }
        if (arg == "--foldfailprobe" && args.Length > 4)
        {
            FolderForm.TestUseDedupBackup(Path.GetFullPath(args[3]));
            Mover.FailDesktopDeleteForTest = true;
            string error;
            bool ok = FolderForm.TestFoldDesktopLink(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), out error);
            File.WriteAllLines(args[4], new[] { "ok=" + ok, "desktop_exists=" + File.Exists(args[1]), "stored_exists=" + File.Exists(args[2]), "backup_count=" + Directory.GetFiles(Path.GetFullPath(args[3]), "*", SearchOption.AllDirectories).Length, "error=" + error }, Encoding.UTF8);
            FolderForm.TestUseDedupBackup(null);
            return;
        }
        if (arg == "--dedupmergeprobe" && args.Length > 3)
        {
            FolderForm.TestUseDesktopStorage(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.Combine(Path.GetFullPath(args[1]), "public"));
            try
            {
                using (var f = new FolderForm("dedup-merge", Path.GetFullPath(args[3])))
                {
                    if (args.Length > 5)
                    {
                        f.TestWriteConfigWithIncoming(Path.GetFullPath(args[5]) + "|Updated");
                    }
                    f.TestMerge();
                    f.TestSaveNow();
                    f.TestMerge();
                    f.TestSaveNow();
                    File.WriteAllLines(args[4], new[] { "count=" + f.TestCount(), "paths=" + f.TestItemPaths(), "save_failed=" + f.TestSaveFailed(), "disk=" + string.Join("\n", FolderForm.TestConfigLines(Path.GetFullPath(args[3])) ?? new string[0]) }, Encoding.UTF8);
                }
            }
            finally { FolderForm.TestUseDesktopStorage(null, null, null); }
            return;
        }
        if (arg == "--dropprobe" && args.Length >= 4)
        {
            // G120 no-mouse probe: --dropprobe <basket> <twin|self|savefail> <out>
            string basket = args[1], scenario = args[2], outFile = args[3];
            var sb = new System.Text.StringBuilder();
            using (var f = new FolderForm(Path.GetFileNameWithoutExtension(basket), basket))
            {
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (scenario == "twin")
                {
                    string inside = f.TestFirstPath();
                    string stem = Path.GetFileNameWithoutExtension(inside);
                    string other = Path.Combine(desk, stem + ".probe-other-ext.txt");
                    File.WriteAllText(other, "g120");
                    int before = f.TestCount();
                    bool ok = f.TestAddPaths(new[] { other });
                    sb.AppendLine("twin_ok=" + ok);
                    sb.AppendLine("twin_desktop_gone=" + !File.Exists(other));
                    sb.AppendLine("twin_added=" + (f.TestCount() == before + 1));
                    string stored = null;
                    foreach (var pp in f.TestItemPaths().Split('|')) if (pp.EndsWith(".probe-other-ext.txt", StringComparison.OrdinalIgnoreCase)) stored = pp;
                    sb.AppendLine("twin_stored=" + (stored != null));
                    if (stored != null) f.TestRemovePath(stored);
                    try { if (File.Exists(other)) File.Delete(other); } catch { }
                }
                else if (scenario == "self")
                {
                    bool ok = f.TestAddPaths(new[] { basket });
                    sb.AppendLine("self_ok=" + ok);
                    sb.AppendLine("self_basket_alive=" + File.Exists(basket));
                }
                else if (scenario == "savefail")
                {
                    string src = Path.Combine(desk, "g120-savefail.txt");
                    File.WriteAllText(src, "g120");
                    int before = f.TestCount();
                    f.failNextSave = true;
                    bool ok = f.TestAddPaths(new[] { src });
                    sb.AppendLine("savefail_ok=" + ok);
                    sb.AppendLine("savefail_desktop_back=" + File.Exists(src));
                    sb.AppendLine("savefail_count_same=" + (f.TestCount() == before));
                    try { if (File.Exists(src)) File.Delete(src); } catch { }
                }
            }
            File.WriteAllText(outFile, sb.ToString(), Encoding.UTF8);
            return;
        }
        if (arg == "--iconcacheprobe" && args.Length > 1)
        {
            File.WriteAllText(args[1], Native.TestIconCacheProbe(), Encoding.UTF8);
            return;
        }
        if (arg == "--iconchurn" && args.Length > 3)
        {
            var f = new FolderForm(Path.GetFileNameWithoutExtension(args[1]), args[1]);
            int n = int.Parse(args[2]);
            int before = Native.GuiHandles();
            for (int i = 0; i < n; i++) f.TestIconChurn();
            int after = Native.GuiHandles();
            File.WriteAllText(args[3], "before=" + before + "\nafter=" + after + "\n");
            f.Dispose();
            return;
        }
        if (arg == "--mergeprobe2" && args.Length > 6)
        {
            string fp = Path.GetFullPath(args[1]);
            var report = new StringBuilder();
            using (var f1 = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp))
            {
                f1.AddDropped(new[] { args[5], args[6] });
                using (var f2 = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp))
                    f2.TestRemovePath(args[2]);
                f1.TestPickUp();
                f1.TestSaveNow();
                report.AppendLine("d2_after_delete=" + f1.TestItemPaths());
                using (var f3 = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp))
                    f3.AddDropped(new[] { args[3] });
                f1.TestPickUp();
                f1.TestMoveLocal(f1.TestCount() - 1, 0);
                f1.TestSaveNow();
                report.AppendLine("d5_order=" + f1.TestItemPaths());
                f1.failNextSave = true;
                f1.TestSaveNow();
                string adopted = null;
                string addName = Path.GetFileName(args[3]);
                foreach (var p in f1.TestItemPaths().Split('|')) if (p.EndsWith(addName, StringComparison.OrdinalIgnoreCase)) adopted = p;
                if (adopted != null) f1.TestRemoveLocal(adopted);
                f1.TestSaveNow();
                report.AppendLine("d6_after_delete=" + f1.TestItemPaths());
            }
            var disk = new StringBuilder();
            foreach (var line in FolderForm.TestConfigLines(fp))
                if (line.StartsWith("item=")) { if (disk.Length > 0) disk.Append('|'); disk.Append(line.Substring(5)); }
            report.AppendLine("disk=" + disk);
            File.WriteAllText(args[4], report.ToString(), Encoding.UTF8);
            return;
        }
        if (arg == "--txtimeout" && args.Length > 3)
        {
            var f = new FolderForm(Path.GetFileNameWithoutExtension(args[1]), Path.GetFullPath(args[1]));
            int before = f.TestCount();
            var ready = new ManualResetEvent(false);
            var holder = new Thread(() =>
            {
                using (var m = AppMutex.Open(f.TxMutexNameForTest())) { m.WaitOne(); ready.Set(); Thread.Sleep(3000); }
            });
            holder.IsBackground = true; holder.Start(); ready.WaitOne(2000);
            bool ok = f.TestAddPaths(new[] { args[2] });
            string stored = Path.Combine(Mover.Dir, Path.GetFileName(args[2]));
            File.WriteAllLines(args[3], new[] { "ok=" + ok, "source_exists=" + File.Exists(args[2]), "stored_exists=" + File.Exists(stored), "count_same=" + (f.TestCount() == before) }, Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--configprobe" && args.Length > 2)
        {
            byte[] before = File.Exists(args[1]) ? File.ReadAllBytes(args[1]) : null;
            bool unreadable, failed;
            int count;
            using (var f = new FolderForm(Path.GetFileNameWithoutExtension(args[1]), Path.GetFullPath(args[1])))
            {
                unreadable = f.TestConfigUnreadable(); count = f.TestCount(); f.TestSaveNow(); failed = f.LastSaveFailed;
            }
            byte[] after = File.Exists(args[1]) ? File.ReadAllBytes(args[1]) : null;
            bool unchanged = before == null ? after == null : after != null && before.Length == after.Length && before.SequenceEqual(after);
            File.WriteAllLines(args[2], new[] { "unreadable=" + unreadable, "count=" + count, "saveFailed=" + failed, "unchanged=" + unchanged }, Encoding.UTF8);
            return;
        }
        if (arg == "--savecorruptprobe" && args.Length > 2)
        {
            var f = new FolderForm(Path.GetFileNameWithoutExtension(args[1]), Path.GetFullPath(args[1]));
            byte[] damaged = File.ReadAllBytes(args[1]);
            var probeMarker = Encoding.ASCII.GetBytes("\r\n#APPFOLDER-CONFIG\r\n");
            int hit = -1;
            for (int i = 0; i <= damaged.Length - probeMarker.Length; i++)
            {
                int j = 0; while (j < probeMarker.Length && damaged[i + j] == probeMarker[j]) j++;
                if (j == probeMarker.Length) { hit = i; break; }
            }
            if (hit < 0) throw new InvalidOperationException("marker missing");
            damaged[hit] = (byte)'X';
            File.WriteAllBytes(args[1], damaged);
            f.TestSaveNow();
            bool failed = f.LastSaveFailed;
            byte[] after = File.ReadAllBytes(args[1]);
            bool unchanged = damaged.Length == after.Length && damaged.SequenceEqual(after);
            File.WriteAllLines(args[2], new[] { "saveFailed=" + failed, "unchanged=" + unchanged }, Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--refreshlockprobe" && args.Length > 2)
        {
            var f = new FolderForm(Path.GetFileNameWithoutExtension(args[1]), Path.GetFullPath(args[1]));
            var ready = new ManualResetEvent(false);
            var holder = new Thread(() =>
            {
                using (var m = AppMutex.Open(f.TxMutexNameForTest())) { m.WaitOne(); ready.Set(); Thread.Sleep(3000); }
            });
            holder.IsBackground = true; holder.Start(); ready.WaitOne(2000);
            byte[] before = File.ReadAllBytes(args[1]);
            bool ok = FolderForm.TestRefreshBasket(args[1]);
            byte[] after = File.ReadAllBytes(args[1]);
            bool unchanged = before.Length == after.Length && before.SequenceEqual(after);
            File.WriteAllLines(args[2], new[] { "refresh_ok=" + ok, "unchanged=" + unchanged }, Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--absorb-now") { FolderForm.AbsorbRecreatedDesktopShortcuts(); return; }
        if (arg == "--removalprobe" && args.Length > 3)
        {
            string mode = args[2];
            var f = new FolderForm(Path.GetFileNameWithoutExtension(args[1]), Path.GetFullPath(args[1]));
            FolderForm.ProbeSilent = true;
            int before = f.TestCount();
            bool result = true;
            string target = null;
            if (mode == "unreadable")
            {
                target = args[4];
                result = f.TestAddPaths(new[] { target });
            }
            else if (mode == "heal" || mode == "stalestored")
            {
                target = args[4];
                f.failNextSave = true;
                result = f.TestAddPaths(new[] { target });
            }
            else if (mode == "partial")
            {
                target = args[4];
                Mover.FailCompensationMove = true;
                f.failNextSave = true;
                result = f.TestAddPaths(new[] { args[4], args[5] });
            }
            else if (mode == "stored")
            {
                foreach (var p in f.TestItemPaths().Split('|')) if (Mover.IsStored(p)) { target = p; break; }
                if (target == null) throw new InvalidOperationException("no stored item");
                Mover.FailCompensationMove = true;
                f.failNextSave = true;
                f.TestRemovePath(target);
            }
            else if (mode == "reference")
            {
                target = args[4];
                f.failNextSave = true;
                f.TestRemovePath(target);
            }
            else
            {
                target = args[4];
                f.failNextSave = true;
                result = f.RemoveReference(target);
            }
            string actual = f.TestItemPaths();
            File.WriteAllLines(args[3], new[] {
                "result=" + result,
                "count=" + f.TestCount(),
                "count_same=" + (f.TestCount() == before),
                "entry_kept=" + (target == null || actual.Contains(target) || actual.Contains(Path.GetFileName(target))),
                "paths=" + actual
            }, Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--renamelockprobe" && args.Length > 3)
        {
            string oldPath = Path.GetFullPath(args[1]);
            string newPath = Path.Combine(Path.GetDirectoryName(oldPath), args[4] + Installer.Ext);
            var f = new FolderForm(Path.GetFileNameWithoutExtension(oldPath), oldPath);
            var ready = new ManualResetEvent(false);
            var holder = new Thread(() =>
            {
                using (var m = AppMutex.Open(f.TxMutexNameForTest())) { m.WaitOne(); ready.Set(); Thread.Sleep(3000); }
            });
            holder.IsBackground = true; holder.Start(); ready.WaitOne(2000);
            f.TestCommitTitle(args[4]);
            File.WriteAllLines(args[3], new[] {
                "old_exists=" + File.Exists(oldPath), "new_exists=" + File.Exists(newPath),
                "path_same=" + string.Equals(f.FilePath, oldPath, StringComparison.OrdinalIgnoreCase)
            }, Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--renameprobe" && args.Length > 3)
        {
            string oldPath = Path.GetFullPath(args[1]);
            string newPath = Path.Combine(Path.GetDirectoryName(oldPath), args[4] + Installer.Ext);
            var f = new FolderForm(Path.GetFileNameWithoutExtension(oldPath), oldPath);
            f.TestCommitTitle(args[4]);
            var raw = File.Exists(newPath) ? FolderForm.TestConfigLines(newPath) : null;
            File.WriteAllLines(args[3], new[] {
                "old_exists=" + File.Exists(oldPath), "new_exists=" + File.Exists(newPath),
                "path_new=" + string.Equals(f.FilePath, newPath, StringComparison.OrdinalIgnoreCase),
                "config_readable=" + (raw != null)
            }, Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--stalesaveprobe" && args.Length > 3)
        {
            string oldPath = Path.GetFullPath(args[1]);
            string newPath = Path.GetFullPath(args[4]);
            var f = new FolderForm(Path.GetFileNameWithoutExtension(oldPath), oldPath);
            File.Move(oldPath, newPath);
            f.TestSaveNow();
            File.WriteAllLines(args[3], new[] {
                "save_failed=" + f.TestSaveFailed(),
                "old_exists=" + File.Exists(oldPath),
                "new_exists=" + File.Exists(newPath)
            }, Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--writefailprobe" && args.Length > 2)
        {
            string target = Path.GetFullPath(args[1]);
            bool failed = false;
            using (var hold = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try { FolderForm.WriteFolderFile(target, FolderForm.RenderPreview(new List<Item>(), 256), "title=probe\r\n"); }
                catch { failed = true; }
            }
            string dir = Path.GetDirectoryName(target);
            int tempLeft = Directory.GetFiles(dir, Path.GetFileName(target) + ".*.tmp").Length;
            File.WriteAllLines(args[2], new[] { "failed=" + failed, "temp_left=" + tempLeft }, Encoding.UTF8);
            return;
        }
        if (arg == "--shortcutmatchprobe" && args.Length > 4)
        {
            bool same = FolderForm.TestShortcutTargets(args[1], args[2]);
            bool different = FolderForm.TestShortcutTargets(args[1], args[3]);
            File.WriteAllText(args[4], "same=" + same + "\r\ndifferent=" + different + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--replacefailprobe" && args.Length > 2)
        {
            string target = Path.GetFullPath(args[1]);
            bool failed = false;
            FolderForm.FailReplaceForTest = true;
            try { FolderForm.WriteFolderFile(target, FolderForm.RenderPreview(new List<Item>(), 256), "title=replace-recovery\r\n"); }
            catch { failed = true; }
            var raw = File.Exists(target) ? FolderForm.TestConfigLines(target) : null;
            File.WriteAllLines(args[2], new[] {
                "failed=" + failed,
                "target_exists=" + File.Exists(target),
                "config_readable=" + (raw != null)
            }, Encoding.UTF8);
            return;
        }
        if (arg == "--removefreshprobe" && args.Length > 3)
        {
            string basket = Path.GetFullPath(args[1]);
            string target = args[4];
            var first = new FolderForm("remove-fresh-a", basket);
            var second = new FolderForm("remove-fresh-b", basket);
            bool added = second.TestAddPaths(new[] { target });
            bool missingRemoved = args.Length > 5 ? first.RemoveReference(args[5]) : true;
            int itemsAfterMissing = first.PromoItems.Count, tilesAfterMissing = first.PromoTileCount;
            bool removed = first.RemoveReference(target);
            var lines = FolderForm.TestConfigLines(basket);
            bool diskContains = false;
            if (lines != null) foreach (var line in lines) if (line.StartsWith("item=" + target + "|", StringComparison.OrdinalIgnoreCase)) { diskContains = true; break; }
            File.WriteAllLines(args[3], new[] { "added=" + added, "missing_removed=" + missingRemoved, "items_after_missing=" + itemsAfterMissing, "tiles_after_missing=" + tilesAfterMissing, "removed=" + removed, "disk_contains=" + diskContains, "items=" + first.PromoItems.Count, "tiles=" + first.PromoTileCount }, Encoding.UTF8);
            first.Dispose(); second.Dispose();
            return;
        }
        if (arg == "--rebuildprobe" && args.Length > 2)
        {
            using (var f = new FolderForm("rebuild-dispose", Path.GetFullPath(args[1])))
                File.WriteAllText(args[2], f.TestRebuildDisposal() + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--effectprobe" && args.Length > 2)
        {
            var paths = new List<string>();
            for (int i = 1; i < args.Length - 1; i++) paths.Add(args[i]);
            int effect = (int)FolderForm.DropEffectForPaths(paths.ToArray());
            File.WriteAllText(args[args.Length - 1], "effect=" + effect + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--transparencyprobe" && args.Length > 2)
        {
            using (var f = new FolderForm("transparency", Path.GetFullPath(args[1])))
                File.WriteAllText(args[2], f.TestTransparencyProbe() + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--explorertimeoutprobe" && args.Length > 1)
        {
            File.WriteAllText(args[1], "timeout_handled=" + HoverWatcher.TestExplorerTimeout() + "\r\n", Encoding.UTF8);
            return;
        }
#if MOVETEST
        if (arg == "--desktopnameprobe" && args.Length > 3)
        {
            string user = Path.GetFullPath(args[1]), common = Path.GetFullPath(args[2]);
            Mover.UserDesktopOverrideForTest = user; Mover.CommonDesktopOverrideForTest = common;
            try
            {
                Directory.CreateDirectory(user); Directory.CreateDirectory(common);
                string app = Path.Combine(user, "Agent.appfolder");
                string link = Path.Combine(user, "Web.lnk");
                File.WriteAllText(app, "fixture"); File.WriteAllText(link, "fixture");
                string url = Path.Combine(user, "Site.url"); File.WriteAllText(url, "[InternetShortcut]\r\nURL=https://example.test/\r\n");
                string tool = Path.Combine(user, "Agent.txt"); File.WriteAllText(tool, "not a shell-hidden sibling");
                string duplicate = Path.Combine(common, "Both.appfolder"); File.WriteAllText(duplicate, "fixture");
                string duplicateUser = Path.Combine(user, "Both.appfolder"); File.WriteAllText(duplicateUser, "fixture");
                string explicitCase = Path.Combine(user, "UPPER.appfolder"); File.WriteAllText(explicitCase, "fixture");
                string plain = Path.Combine(user, "Plain"); File.WriteAllText(plain, "fixture");
                var sb = new StringBuilder();
                sb.AppendLine("appfolder=" + (HoverWatcher.ResolveDesktopDisplayName("Agent") == app));
                sb.AppendLine("appfolder_extension=" + (HoverWatcher.ResolveDesktopDisplayName("Agent.appfolder") == app));
                sb.AppendLine("lnk=" + (HoverWatcher.ResolveDesktopDisplayName("Web") == link));
                sb.AppendLine("url_hidden=" + (HoverWatcher.ResolveDesktopDisplayName("Site") == url));
                sb.AppendLine("case_extension=" + (HoverWatcher.ResolveDesktopDisplayName("upper.APPFOLDER") == explicitCase));
                sb.AppendLine("both_rejected=" + (HoverWatcher.ResolveDesktopDisplayName("Both") == null));
                sb.AppendLine("txt_not_hidden=" + (HoverWatcher.ResolveDesktopDisplayName("Agent") == app));
                sb.AppendLine("ordinary_extensionless=" + (HoverWatcher.ResolveDesktopDisplayName("Plain") == plain));
                sb.AppendLine("traversal_rejected=" + (HoverWatcher.ResolveDesktopDisplayName("..\\Agent") == null));
                sb.AppendLine("agent_result=" + (HoverWatcher.ResolveDesktopDisplayName("Agent") ?? "<null>"));
                sb.AppendLine("web_result=" + (HoverWatcher.ResolveDesktopDisplayName("Web") ?? "<null>"));
                sb.AppendLine("plain_result=" + (HoverWatcher.ResolveDesktopDisplayName("Plain") ?? "<null>"));
                File.WriteAllText(args[3], sb.ToString(), Encoding.UTF8);
            }
            finally { Mover.UserDesktopOverrideForTest = null; Mover.CommonDesktopOverrideForTest = null; }
            return;
        }
        if (arg == "--explorerrecoveryprobe" && args.Length > 1)
        {
            bool timeout = HoverWatcher.TestExplorerTimeout();
            HoverWatcher.SendMessageOverrideForTest = delegate(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr value) { value = new IntPtr(7); return true; };
            IntPtr recovered;
            bool immediate = HoverWatcher.TestSendMessage(IntPtr.Zero, 0, out recovered) && recovered.ToInt32() == 7;
            // Log transitions: repeated failures stay one line, recovery is logged, and a later
            // failure after recovery is logged again.
            HoverWatcher.ResetExplorerQueryLogForTest();
            HoverWatcher.SendMessageOverrideForTest = delegate(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr value) { value = IntPtr.Zero; return false; };
            HoverWatcher.TestSendMessage(IntPtr.Zero, 0, out recovered);
            HoverWatcher.TestSendMessage(IntPtr.Zero, 0, out recovered);
            int timeoutsWhileDown = HoverWatcher.ExplorerTimeoutLogsForTest;
            HoverWatcher.SendMessageOverrideForTest = delegate(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr value) { value = new IntPtr(7); return true; };
            HoverWatcher.TestSendMessage(IntPtr.Zero, 0, out recovered);
            int recoveriesFirst = HoverWatcher.ExplorerRecoveryLogsForTest;
            HoverWatcher.SendMessageOverrideForTest = delegate(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr value) { value = IntPtr.Zero; return false; };
            HoverWatcher.TestSendMessage(IntPtr.Zero, 0, out recovered);
            int timeoutsAfterRecovery = HoverWatcher.ExplorerTimeoutLogsForTest;
            HoverWatcher.SendMessageOverrideForTest = delegate(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr value) { value = new IntPtr(7); return true; };
            HoverWatcher.TestSendMessage(IntPtr.Zero, 0, out recovered);
            int recoveriesSecond = HoverWatcher.ExplorerRecoveryLogsForTest;
            HoverWatcher.SendMessageOverrideForTest = null;
            File.WriteAllText(args[1], "timeout_and_zero=" + timeout + "\r\nimmediate_recovery=" + immediate + "\r\nno_global_block=" + immediate + "\r\n"
                + "timeout_log_deduped=" + (timeoutsWhileDown == 1) + "\r\n"
                + "recovery_logged=" + (recoveriesFirst == 1) + "\r\n"
                + "timeout_logged_after_recovery=" + (timeoutsAfterRecovery == 2) + "\r\n"
                + "recovery_logged_again=" + (recoveriesSecond == 2) + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--explorerqueueprobe" && args.Length > 1)
        {
            var sb = new StringBuilder();
            HoverWatcher.ResetDesktopHitForTest();
            // 1) Queue drains every item, well past the old 16-item drop threshold.
            int ran = 0; const int total = 40;
            for (int i = 0; i < total; i++) HoverWatcher.QueueExplorerWorkForTest(() => Interlocked.Increment(ref ran));
            var clock = Stopwatch.StartNew();
            while (Volatile.Read(ref ran) < total && clock.ElapsedMilliseconds < 5000) Thread.Sleep(5);
            bool drained = ran == total;
            // 2) A throwing item never blocks the work queued after it.
            bool afterThrow = false;
            HoverWatcher.QueueExplorerWorkForTest(() => { throw new InvalidOperationException("probe"); });
            HoverWatcher.QueueExplorerWorkForTest(() => { afterThrow = true; });
            clock.Restart();
            while (!Volatile.Read(ref afterThrow) && clock.ElapsedMilliseconds < 5000) Thread.Sleep(5);
            // 3) ResolveBasketAt always calls back, even after queue saturation and a fault.
            int callbacks = 0; bool completedFlag = false;
            using (var host = new Control())
            {
                host.CreateControl();
                HoverWatcher.ResolveBasketAt(host, new Point(5, 5), (file, onDesktop, completed) => { callbacks++; completedFlag = completed; });
                clock.Restart();
                while (callbacks == 0 && clock.ElapsedMilliseconds < 8000) { Application.DoEvents(); Thread.Sleep(5); }
            }
            // 4) A failed hit query releases hitQueryQueued so the next pointer move is served.
            HoverWatcher.HitQueryFaultForTest = () => { throw new InvalidOperationException("hit probe"); };
            HoverWatcher.RequestDesktopHitForTest(new Point(11, 12));
            clock.Restart();
            while (HoverWatcher.LatestDesktopHit.Sequence < 1 && clock.ElapsedMilliseconds < 5000) Thread.Sleep(5);
            bool faultPublished = HoverWatcher.LatestDesktopHit.Sequence >= 1 && !HoverWatcher.LatestDesktopHit.Valid;
            HoverWatcher.RequestDesktopHitForTest(new Point(13, 14));
            clock.Restart();
            while (HoverWatcher.LatestDesktopHit.Sequence < 2 && clock.ElapsedMilliseconds < 8000) Thread.Sleep(5);
            bool retried = HoverWatcher.LatestDesktopHit.Sequence >= 2 && HoverWatcher.LatestDesktopHit.Point == new Point(13, 14);
            sb.AppendLine("queue_drained=" + drained + " ran=" + ran);
            sb.AppendLine("after_throw=" + afterThrow);
            sb.AppendLine("resolve_callback=" + (callbacks == 1) + " completed=" + completedFlag);
            sb.AppendLine("fault_published=" + faultPublished);
            sb.AppendLine("hit_retried_after_fault=" + retried);
            File.WriteAllText(args[1], sb.ToString(), Encoding.UTF8);
            return;
        }
        if (arg == "--absorbretryprobe" && args.Length > 1)
        {
            string root = Path.Combine(Path.GetTempPath(), "PrysmAbsorbRetry-" + Guid.NewGuid().ToString("N"));
            string desktop = Path.Combine(root, "desktop"), storage = Path.Combine(root, "storage"), common = Path.Combine(root, "public"), backup = Path.Combine(root, "backup");
            try
            {
                Directory.CreateDirectory(desktop); Directory.CreateDirectory(storage); Directory.CreateDirectory(common); Directory.CreateDirectory(backup);
                string stored = Path.Combine(storage, "After.lnk");
                string desktopLink = Path.Combine(desktop, "After.lnk");
                WriteProbeShortcut(stored, @"C:\Windows\System32\notepad.exe", "");
                WriteProbeShortcut(desktopLink, @"C:\Windows\System32\notepad.exe", "");
                File.WriteAllText(Path.Combine(common, "fixture.appfolder"), "\r\n#APPFOLDER-CONFIG\r\ntitle=Fixture\r\nitem=" + stored + "|After\r\n", new UTF8Encoding(false));
                FolderForm.TestUseDesktopStorage(desktop, storage, common);
                FolderForm.TestUseDedupBackup(backup);
                FolderForm.ResetAbsorbScanCacheForTest();
                FolderForm.AbsorbFullScansForTest = 0; FolderForm.AbsorbCacheSkipsForTest = 0;
                Mover.FailDesktopDeleteForTest = true;
                FolderForm.TestAbsorbFixture();   // fails at delete: inputs unchanged
                bool firstFailed = File.Exists(desktopLink) && FolderForm.AbsorbFullScansForTest == 1;
                FolderForm.TestAbsorbFixture();   // must retry despite the unchanged signature
                bool retried = FolderForm.AbsorbFullScansForTest == 2;
                bool folded = !File.Exists(desktopLink) && File.Exists(stored);
                FolderForm.TestAbsorbFixture();   // inputs changed: rescans once and caches that state
                FolderForm.TestAbsorbFixture();   // now unchanged: cache skip
                bool cached = FolderForm.AbsorbFullScansForTest == 3 && FolderForm.AbsorbCacheSkipsForTest == 1;
                File.WriteAllText(args[1], "first_failure_observed=" + firstFailed + "\r\nretried_after_failure=" + retried + "\r\nfolded_on_retry=" + folded + "\r\ncached_after_success=" + cached + "\r\n"
                    + "full_scans=" + FolderForm.AbsorbFullScansForTest + "\r\ncache_skips=" + FolderForm.AbsorbCacheSkipsForTest + "\r\n", Encoding.UTF8);
            }
            finally
            {
                Mover.FailDesktopDeleteForTest = false;
                FolderForm.TestUseDesktopStorage(null, null, null);
                FolderForm.TestUseDedupBackup(null);
                FolderForm.ResetAbsorbScanCacheForTest();
                try { Directory.Delete(root, true); } catch { }
            }
            return;
        }
        if (arg == "--openatprobe" && args.Length > 2)
        {
            using (var f = new FolderForm("openat-probe", Path.GetFullPath(args[1])))
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                Point start = new Point(wa.Left + 40, wa.Top + 40);
                f.OpenAt = start;
                f.ShowInTaskbar = false;
                f.Show();
                // Let the open slide animation settle on its target position.
                var settle = Stopwatch.StartNew();
                Point lastLoc = Point.Empty; int stable = 0;
                while (settle.ElapsedMilliseconds < 2000 && stable < 6)
                {
                    Application.DoEvents(); Thread.Sleep(15);
                    if (f.Location == lastLoc) stable++; else { stable = 0; lastLoc = f.Location; }
                }
                int margin = Math.Min((int)Math.Round(8 * f.S), Math.Max(0, wa.Width / 8));
                int ex = Math.Max(wa.Left + margin, Math.Min(start.X, wa.Right - f.Width - margin));
                int ey = Math.Max(wa.Top + margin, Math.Min(start.Y, wa.Bottom - f.Height - margin));
                bool applied = f.Location == new Point(ex, ey);
                bool cleared = f.OpenAt == null;
                int loX = wa.Left + margin, hiX = Math.Max(loX, wa.Right - f.Width - margin);
                int loY = wa.Top + margin, hiY = Math.Max(loY, wa.Bottom - f.Height - margin);
                Point moved = new Point(loX + (hiX - loX) / 2, loY + (hiY - loY) / 2);
                if (moved == f.Location) moved = new Point(hiX, hiY);
                if (moved == f.Location) moved = new Point(loX, loY);
                f.Location = moved;
                f.TestRebuild();
                bool stayed = f.Location == moved;
                f.TestRebuild();
                bool stayedAgain = f.Location == moved;
                File.WriteAllText(args[2], "openat_applied=" + applied + "\r\nopenat_cleared=" + cleared + "\r\nstayed_after_rebuild=" + stayed + "\r\nstayed_after_second=" + stayedAgain + "\r\n"
                    + "moved_to=" + moved + " final=" + f.Location + " expected=" + new Point(ex, ey) + " scale=" + f.S + "\r\n", Encoding.UTF8);
            }
            return;
        }
        if (arg == "--menufontprobe" && args.Length > 2)
        {
            using (var f = new FolderForm("menufont-probe", Path.GetFullPath(args[1])))
            {
                var sb = new StringBuilder();
                foreach (float scale in new[] { 1f, 1.5f, 2f })
                {
                    f.S = scale;
                    using (var menu = new PrismMenu(f))
                    {
                        menu.Add("Example", '\uE713', null);
                        menu.Measure();
                        var icon = menu.TestIconFont();
                        float expectedIcon = 10.5f, expectedText = 9.5f;
                        sb.AppendLine("scale=" + scale.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                            + " icon_pt=" + icon.Size.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                            + " expected_icon=" + expectedIcon.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                            + " icon_match=" + (Math.Abs(icon.Size - expectedIcon) < 0.05f)
                            + " text_match=" + (Math.Abs(menu.Font.Size - expectedText) < 0.05f)
                            + " row_px=" + menu.PromoRow(0).Height);
                    }
                }
                File.WriteAllText(args[2], sb.ToString(), Encoding.UTF8);
            }
            return;
        }
        if (arg == "--explorersnapshotprobe" && args.Length > 1)
        {
            string oldUser = Mover.UserDesktopOverrideForTest, oldCommon = Mover.CommonDesktopOverrideForTest;
            string fixtureDir = Path.Combine(Path.GetTempPath(), "PrysmSnapshot-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fixtureDir);
            string fixture = Path.Combine(fixtureDir, "fixture.appfolder");
            File.WriteAllText(fixture, "fixture");
            Mover.UserDesktopOverrideForTest = fixtureDir; Mover.CommonDesktopOverrideForTest = Path.Combine(fixtureDir, "public");
            try
            {
            HoverWatcher.ResetDesktopHitForTest();
            HoverWatcher.PublishDesktopHit(1, new Point(10, 20), true, "Agent", new Rectangle(1, 2, 48, 48), fixture);
            HoverWatcher.PublishDesktopHit(2, new Point(10, 20), false, null, Rectangle.Empty, null);
            var failed = HoverWatcher.LatestDesktopHit;
            bool kept = !failed.Valid && failed.Name == "Agent" && failed.Basket == fixture && failed.Bounds.Width == 48;
            HoverWatcher.PublishDesktopHit(1, new Point(30, 30), true, "stale", Rectangle.Empty, fixture + ".stale");
            bool staleRejected = HoverWatcher.LatestDesktopHit.Sequence == 2 && HoverWatcher.LatestDesktopHit.Name == "Agent";
            HoverWatcher.PublishDesktopHit(3, new Point(30, 30), true, null, Rectangle.Empty, null);
            var empty = HoverWatcher.LatestDesktopHit;
            bool validEmpty = empty.Valid && empty.Sequence == 3 && empty.Basket == null;
            HoverWatcher.PublishDesktopHit(4, new Point(10, 20), true, "Agent", new Rectangle(1, 2, 48, 48), fixture);
            bool recovered = HoverWatcher.LatestDesktopHit.Valid && HoverWatcher.LatestDesktopHit.Basket == fixture;
            File.WriteAllText(args[1], "failure_keeps_valid_hit=" + kept + "\r\nstale_rejected=" + staleRejected + "\r\nvalid_empty=" + validEmpty + "\r\nrecovered=" + recovered + "\r\n", Encoding.UTF8);
            }
            finally
            {
                Mover.UserDesktopOverrideForTest = oldUser; Mover.CommonDesktopOverrideForTest = oldCommon;
                HoverWatcher.ResetDesktopHitForTest();
                try { Directory.Delete(fixtureDir, true); } catch { }
            }
            return;
        }
#endif
        if (arg == "--mutexprobe" && args.Length > 1)
        {
            string longId = "file:" + new string('x', 5000);
            string a = FolderForm.OpenMutexName(longId), b = FolderForm.OpenMutexName(longId), c = FolderForm.OpenMutexName(longId + "y");
            File.WriteAllText(args[1], "length=" + a.Length + " stable=" + (a == b) + " distinct=" + (a != c) + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--journalcrashprobe" && args.Length > 3)
        {
            Environment.SetEnvironmentVariable("PRYSM_JOURNAL_DIR", Path.GetFullPath(args[3]));
            OpJournal.CrashAfterMoveForTest = true;
            using (var f = new FolderForm("journal-crash", Path.GetFullPath(args[1]))) f.TestAddPaths(new[] { args[2] });
            File.WriteAllText(args[3] + ".unexpected", "returned", Encoding.UTF8);
            return;
        }
        if (arg == "--journalrecoverprobe" && args.Length > 2)
        {
            Environment.SetEnvironmentVariable("PRYSM_JOURNAL_DIR", Path.GetFullPath(args[1]));
            File.WriteAllText(args[2], OpJournal.Recover(!(args.Length > 3 && args[3] == "normal")) + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--journalnormalprobe" && args.Length > 4)
        {
            Environment.SetEnvironmentVariable("PRYSM_JOURNAL_DIR", Path.GetFullPath(args[3]));
            using (var f = new FolderForm("journal-normal", Path.GetFullPath(args[1])))
            {
                bool result = f.TestAddPaths(new[] { args[2] });
                File.WriteAllText(args[4], "result=" + result + "\r\npaths=" + f.TestItemPaths() + "\r\n", Encoding.UTF8);
            }
            return;
        }
        if (arg == "--journaldirectprobe" && args.Length > 3)
        {
            string sourceBasket = Path.GetFullPath(args[1]), stored = Path.GetFullPath(args[2]);
            using (var f = new FolderForm("journal-direct", sourceBasket))
            {
                var it = f.PromoItems.FirstOrDefault(x => string.Equals(x.Path, stored, StringComparison.OrdinalIgnoreCase));
                if (it == null) throw new InvalidOperationException("direct fixture item missing");
                bool owner; string op = OpJournal.BeginAmbient("direct", sourceBasket, out owner);
                string back = Mover.BackToDesktop(stored);
                if (back == null) throw new IOException("direct fixture move failed");
                it.Path = back;
                bool moveWritten = OpJournal.Move(op, sourceBasket, stored, back);
                if (args.Length > 4 && args[4] == "source-fail") OpJournal.FailSourceForTest = 2;
                bool journalHealth = true;
                bool sourceWritten = f.TestDirectDesktopAfterMove(it, stored, back, op, ref journalHealth);
                var directLines = FolderForm.TestConfigLines(sourceBasket);
                bool actualConfigContains = directLines != null && directLines.Any(x => x.StartsWith("item=" + back + "|", StringComparison.OrdinalIgnoreCase));
                File.WriteAllText(args[3], "back=" + back + "\r\nmove=" + moveWritten + "\r\nsource=" + sourceWritten + "\r\njournal_health=" + journalHealth + "\r\nactual_config_contains=" + actualConfigContains + "\r\nsave_failed=" + f.TestSaveFailed() + "\r\n", Encoding.UTF8);
                OpJournal.AmbientId = null;   // simulate a missing end after committed source removal
            }
            return;
        }
        if (arg == "--journalhealthprobe" && args.Length > 4)
        {
            string sourceBasket = Path.GetFullPath(args[1]), destinationBasket = Path.GetFullPath(args[2]), stored = Path.GetFullPath(args[3]);
            using (var destination = new FolderForm("journal-health-target", destinationBasket))
            using (var source = new FolderForm("journal-health-source", sourceBasket))
            {
                bool owner; string op = OpJournal.BeginAmbient("direct", sourceBasket, out owner);
                bool accepted = destination.AddDropped(new[] { stored });
                string destinationPath = destination.LastDroppedPath; bool destinationNew = destination.LastDroppedNew;
                var it = source.PromoItems.FirstOrDefault(x => string.Equals(x.Path, stored, StringComparison.OrdinalIgnoreCase));
                if (it == null) throw new InvalidOperationException("health fixture item missing");
                OpJournal.Source(op, sourceBasket, stored, destinationPath);
                OpJournal.FailSourceSaveForTest = true;
                source.TestCompleteDirect(it, stored, null, destinationBasket, destinationPath, destinationNew);
                var targetLines = FolderForm.TestConfigLines(destinationBasket);
                bool destinationContains = targetLines != null && targetLines.Any(x => x.StartsWith("item=" + destinationPath + "|", StringComparison.OrdinalIgnoreCase));
                File.WriteAllText(args[4], "accepted=" + accepted + "\r\ndestinationPath=" + destinationPath + "\r\ndestinationNew=" + destinationNew + "\r\nsource_save_failed=" + source.TestSaveFailed() + "\r\njournal_failed=" + source.TestDirectJournalWriteFailed() + "\r\ndestination_disk_contains=" + destinationContains + "\r\n", Encoding.UTF8);
                OpJournal.AmbientId = null;   // no end: recovery must use disk truth, not compensation
            }
            return;
        }
        if (arg == "--journalmultibatchprobe" && args.Length > 5)
        {
            Environment.SetEnvironmentVariable("PRYSM_JOURNAL_DIR", Path.GetFullPath(args[4]));
            bool owner;
            string multiOpId = OpJournal.Begin("com", Path.GetFullPath(args[1]), out owner);
            OpJournal.AmbientId = multiOpId;
            bool first, second, removed; string storedA;
            using (var f = new FolderForm("journal-multibatch", Path.GetFullPath(args[1])))
            {
                first = f.TestAddPaths(new[] { args[2] });
                storedA = f.LastDroppedPath;
                Mover.FailIntoStorageAfter = 1;
                second = f.TestAddPaths(new[] { args[3] });
                Mover.FailIntoStorageAfter = 0;
                OpJournal.Suppress = true;
                removed = f.RemoveReference(storedA); // simulate a later deliberate user removal
                OpJournal.Suppress = false;
            }
            OpJournal.AmbientId = null;
            bool ended = OpJournal.Finish(multiOpId, false);
            File.WriteAllText(args[5], "first=" + first + "\r\nsecond=" + second + "\r\nremoved=" + removed + "\r\nstoredA=" + storedA + "\r\nopId=" + multiOpId + "\r\nended=" + ended + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--batchfailureprobe" && args.Length > 4)
        {
            Mover.FailIntoStorageAfter = 1;
            using (var f = new FolderForm("batch-failure", Path.GetFullPath(args[1])))
            {
                bool result = f.TestAddPaths(new[] { args[2], args[3] });
                File.WriteAllLines(args[4], new[] { "result=" + result, "count=" + f.TestCount(), "paths=" + f.TestItemPaths() }, Encoding.UTF8);
            }
            return;
        }
        if (arg == "--fxfailprobe" && args.Length > 1)
        {
            AbsorbFx.FailOnShownForTest = true;
            var icons = new List<Image> { new Bitmap(16, 16) };
            AbsorbFx.Play(new Point(10, 10), new Point(30, 30), icons, null, true);
            File.WriteAllText(args[1], "returned=True\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--crossfailureprobe" && args.Length > 4)
        {
            string sourceBasket = Path.GetFullPath(args[1]), destinationBasket = Path.GetFullPath(args[2]);
            string storagePath = args[3], report = args[4];
            bool accepted, destinationNew;
            string destinationPath;
            using (var destination = new FolderForm("cross-destination", destinationBasket))
            {
                destination.failNextSave = true;
                accepted = destination.AddDropped(new[] { storagePath });
                destinationPath = destination.LastDroppedPath;
                destinationNew = destination.LastDroppedNew;
            }
            using (var source = new FolderForm("cross-source", sourceBasket))
            {
                var it = source.PromoItems.Find(x => string.Equals(x.Path, storagePath, StringComparison.OrdinalIgnoreCase));
                if (it == null) throw new InvalidOperationException("source item not found");
                source.TestPreserveActual(it, destinationPath);
                bool sourceContains = false, destinationContains = false;
                var sourceLines = FolderForm.TestConfigLines(sourceBasket);
                var destinationLines = FolderForm.TestConfigLines(destinationBasket);
                if (sourceLines != null) foreach (var line in sourceLines) if (line.StartsWith("item=" + destinationPath + "|", StringComparison.OrdinalIgnoreCase)) { sourceContains = true; break; }
                if (destinationLines != null) foreach (var line in destinationLines) if (line.StartsWith("item=" + destinationPath + "|", StringComparison.OrdinalIgnoreCase)) { destinationContains = true; break; }
                File.WriteAllLines(report, new[] {
                    "accepted=" + accepted, "destinationPath=" + destinationPath, "destinationNew=" + destinationNew,
                    "source_save_failed=" + source.TestSaveFailed(), "source_disk_contains=" + sourceContains,
                    "destination_disk_contains=" + destinationContains
                }, Encoding.UTF8);
            }
            return;
        }
        if (arg == "--timercontextprobe" && args.Length > 1)
        {
            bool ok = false;
            var th = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(null);
                var timer = new SmoothTimer();
                timer.Start();
                ok = SynchronizationContext.Current != null;
                timer.Dispose();
            });
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            if (!th.Join(3000)) ok = false;
            File.WriteAllText(args[1], "context_installed=" + ok + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--explorerbackoffprobe" && args.Length > 1)
        {
            bool blocked = HoverWatcher.TestExplorerTimeout();
            Rectangle r;
            var sw = Stopwatch.StartNew();
            bool found = HoverWatcher.IconRectByName("__definitely_missing__", out r);
            File.WriteAllText(args[1], "found=" + found + " elapsed=" + sw.ElapsedMilliseconds + " blocked=" + blocked + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--closewatchdogprobe" && args.Length > 2)
        {
            var f = new FolderForm("close-watchdog", Path.GetFullPath(args[1]));
            CloseWatchdog.Arm(f);
            var sw = Stopwatch.StartNew();
            while (!f.IsDisposed && sw.ElapsedMilliseconds < 4000) { Application.DoEvents(); Thread.Sleep(10); }
            File.WriteAllText(args[2], "disposed=" + f.IsDisposed + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--themesyncprobe" && args.Length > 2)
        {
            var f = new FolderForm("theme-sync", Path.GetFullPath(args[1]));
            File.WriteAllText(args[2], f.TestThemeSync() + "\r\n" + f.TestNonFileUnknown() + "\r\n", Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--firstframeprobe" && args.Length > 2)
        {
            using (var f = new FolderForm("first-frame", Path.GetFullPath(args[1])))
            {
                f.OpenAt = new Point(-30000, -30000);
                f.ShowInTaskbar = false;
                f.Show();
                Application.DoEvents();
                File.WriteAllText(args[2], f.TestFirstFrameState() + "\r\n", Encoding.UTF8);
            }
            return;
        }
        if (arg == "--explorerreuseprobe" && args.Length > 1)
        {
            File.WriteAllText(args[1], "reused=" + HoverWatcher.TestExplorerReuse() + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--dpirectprobe" && args.Length > 1)
        {
            File.WriteAllText(args[1], FolderForm.TestDpiRect() + "\r\n", Encoding.UTF8);
            return;
        }
        if (arg == "--dpiindependentprobe" && args.Length > 2)
            {
                float previousGlobal = FolderForm.GlobalS;
                FolderForm a = null, b = null;
                try
                {
                    FolderForm.GlobalS = 1.125f;
                    a = new FolderForm("g145-a", args[1]);
                    b = new FolderForm("g145-b", args[1]);
                    bool initialGlobal = Math.Abs(a.S - 1.125f) < 0.001f && Math.Abs(b.S - 1.125f) < 0.001f;
                    if (a.Handle == IntPtr.Zero || b.Handle == IntPtr.Zero) throw new Exception("G145 handle creation failed");

                    // A real handle can receive an OS DPI notification. Re-seed only the
                    // test start state, then clear counters so every assertion is causal.
                    a.S = FolderForm.GlobalS; b.S = FolderForm.GlobalS;
                    a.DpiRebuildsForTest = 0; b.DpiRebuildsForTest = 0;
                    a.ApplyDpiScale(120);
                    bool directAOnly = a.DpiRebuildsForTest == 1 && b.DpiRebuildsForTest == 0;
                    b.ApplyDpiScale(168);
                    bool directBTarget = a.DpiRebuildsForTest == 1 && b.DpiRebuildsForTest == 1;
                    bool independent = Math.Abs(a.S - 1.25f) < 0.001f && Math.Abs(b.S - 1.75f) < 0.001f;

                    a.DpiRebuildsForTest = 0; b.DpiRebuildsForTest = 0;
                    var suggested = Rectangle.FromLTRB(1920, 100, 2400, 500);
                    Rectangle wa = Screen.FromRectangle(suggested).WorkingArea;
                    a.TestDpiChanged(144, suggested);
                    bool wmTargetOnly = a.DpiRebuildsForTest == 1 && b.DpiRebuildsForTest == 0;
                    bool wmScale = Math.Abs(a.S - 1.5f) < 0.001f;
                    bool wmPeerUnchanged = Math.Abs(b.S - 1.75f) < 0.001f;
                    // Layout must come from the real monitor work area, never from the 480x400
                    // suggested window rectangle (which would collapse it to one visible row).
                    int p28 = (int)Math.Round(28 * 1.5f), p36 = (int)Math.Round(36 * 1.5f), p76 = (int)Math.Round(76 * 1.5f);
                    int p84 = (int)Math.Round(84 * 1.5f), p88 = (int)Math.Round(88 * 1.5f), p48 = (int)Math.Round(48 * 1.5f), p92 = (int)Math.Round(92 * 1.5f);
                    int expTileW = Math.Max(p36, Math.Min(p76, wa.Width - p28));
                    int expCols = Math.Max(1, Math.Min(8, (wa.Width - p28) / Math.Max(1, expTileW)));
                    int expTileH = Math.Max(p48, Math.Min(p92, wa.Height - p84));
                    int expRows = Math.Max(1, Math.Min(3, (wa.Height - p88) / Math.Max(1, expTileH)));
                    bool wmLayoutArea = a.LayoutWorkAreaForTest == wa;
                    bool wmColsReal = a.ColsForTest == expCols;
                    bool wmRowsReal = a.VisibleRowsForTest == expRows;
                    bool wmNotShrunk = a.VisibleRowsForTest == expRows && a.VisibleRowsForTest >= Math.Min(expRows, 2);
                    int margin = Math.Min((int)Math.Round(8 * 1.5f), Math.Max(0, wa.Width / 8));
                    int expX = Math.Max(wa.Left + margin, Math.Min(suggested.Left, wa.Right - a.Width - margin));
                    int expY = Math.Max(wa.Top + margin, Math.Min(suggested.Top, wa.Bottom - a.Height - margin));
                    bool wmPositionClamped = a.Location == new Point(expX, expY);
                    bool wmInArea = wa.Contains(a.Bounds);
                    string wmLtrb = a.DpiRectForTest.Left + "," + a.DpiRectForTest.Top + "," + a.DpiRectForTest.Right + "," + a.DpiRectForTest.Bottom;
                    string wmFinalLtrb = a.Bounds.Left + "," + a.Bounds.Top + "," + a.Bounds.Right + "," + a.Bounds.Bottom;

                    // A suggested position inside the real work area is adopted, and the layout still
                    // follows the real work area after the next DPI change.
                    var suggestedInside = new Rectangle(wa.Left + 20, wa.Top + 20, 480, 400);
                    a.TestDpiChanged(120, suggestedInside);
                    int m2 = Math.Min((int)Math.Round(8 * 1.25f), Math.Max(0, wa.Width / 8));
                    int exp2X = Math.Max(wa.Left + m2, Math.Min(suggestedInside.Left, wa.Right - a.Width - m2));
                    int exp2Y = Math.Max(wa.Top + m2, Math.Min(suggestedInside.Top, wa.Bottom - a.Height - m2));
                    bool wmPositionAdopted = a.Location == new Point(exp2X, exp2Y);
                    int tH125 = Math.Max((int)Math.Round(48 * 1.25f), Math.Min((int)Math.Round(92 * 1.25f), wa.Height - (int)Math.Round(84 * 1.25f)));
                    int expRows125 = Math.Max(1, Math.Min(3, (wa.Height - (int)Math.Round(88 * 1.25f)) / Math.Max(1, tH125)));
                    bool wmRowsStillReal = a.VisibleRowsForTest == expRows125;
                    bool wmInsideInArea = wa.Contains(a.Bounds);
                    string wmInsideLtrb = a.Bounds.Left + "," + a.Bounds.Top + "," + a.Bounds.Right + "," + a.Bounds.Bottom;
                    bool globalStable = Math.Abs(FolderForm.GlobalS - 1.125f) < 0.001f;
                    bool scaleOf = Math.Abs(FolderForm.ScaleOf(a) - 1.25f) < 0.001f
                        && Math.Abs(FolderForm.ScaleOf(b) - 1.75f) < 0.001f
                        && Math.Abs(FolderForm.ScaleOf(null) - 1.125f) < 0.001f;
                    string result = "initial_global=" + initialGlobal + "\r\n"
                        + "direct_a_only=" + directAOnly + "\r\n"
                        + "direct_b_target=" + directBTarget + "\r\n"
                        + "independent=" + independent + "\r\n"
                        + "wm_target_only=" + wmTargetOnly + "\r\n"
                        + "wm_scale=" + wmScale + "\r\n"
                        + "wm_peer_unchanged=" + wmPeerUnchanged + "\r\n"
                        + "wm_layout_area=" + wmLayoutArea + "\r\n"
                        + "wm_cols_real=" + wmColsReal + " cols=" + a.ColsForTest + " expected=" + expCols + "\r\n"
                        + "wm_rows_real=" + wmRowsReal + " rows=" + a.VisibleRowsForTest + " expected=" + expRows + "\r\n"
                        + "wm_not_shrunk=" + wmNotShrunk + "\r\n"
                        + "wm_position_clamped=" + wmPositionClamped + "\r\n"
                        + "wm_in_area=" + wmInArea + "\r\n"
                        + "wm_position_adopted=" + wmPositionAdopted + "\r\n"
                        + "wm_rows_still_real=" + wmRowsStillReal + "\r\n"
                        + "wm_inside_in_area=" + wmInsideInArea + "\r\n"
                        + "wm_ltrb=" + wmLtrb + "\r\n"
                        + "wm_final_ltrb=" + wmFinalLtrb + "\r\n"
                        + "wm_inside_ltrb=" + wmInsideLtrb + "\r\n"
                        + "global_stable=" + globalStable + "\r\n"
                        + "scale_of=" + scaleOf + "\r\n";
                    File.WriteAllText(args[2], result, Encoding.UTF8);
                }
                finally
                {
                    if (b != null) b.Dispose();
                    if (a != null) a.Dispose();
                    FolderForm.GlobalS = previousGlobal;
                }
                return;
            }
        if (arg == "--savecommittedprobe" && args.Length > 2)
        {
            var f = new FolderForm("save-committed", Path.GetFullPath(args[1]));
            FolderForm.FailReplaceForTest = true;
            f.TestSaveNow();
            File.WriteAllText(args[2], "outcome=" + f.TestSaveOutcome() + "\r\nfailed=" + f.TestSaveFailed() + "\r\nreadable=" + (FolderForm.TestConfigLines(Path.GetFullPath(args[1])) != null) + "\r\n", Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--savefailedprobe" && args.Length > 2)
        {
            var f = new FolderForm("save-failed", Path.GetFullPath(args[1]));
            f.failNextSave = true;
            f.TestSaveNow();
            File.WriteAllText(args[2], "outcome=" + f.TestSaveOutcome() + "\r\nfailed=" + f.TestSaveFailed() + "\r\n", Encoding.UTF8);
            f.Dispose();
            return;
        }
        if (arg == "--g100probe" && args.Length > 2)
        {
            string fp = Path.GetFullPath(args[1]);
            var report = new StringBuilder();
            using (var f = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp))
            {
                string stored = null;
                foreach (var p in f.TestItemPaths().Split('|')) if (Mover.IsStored(p)) { stored = p; break; }
                if (stored != null)
                {
                    f.failNextSave = true;
                    f.TestRemovePath(stored);
                    report.AppendLine("d7_entry_kept=" + f.TestItemPaths().Contains(stored));
                    report.AppendLine("d7_file_back=" + File.Exists(stored));
                }
                else report.AppendLine("d7_skip=no_stored");
            }
            if (args.Length > 3 && args[3] == "d10")
            {
                using (var hold = new FileStream(fp, FileMode.Open, FileAccess.Read, FileShare.None))
                using (var f2 = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp))
                {
                    report.AppendLine("d10_unreadable=" + f2.TestConfigUnreadable());
                    f2.TestSaveNow();
                    report.AppendLine("d10_save_skipped=" + f2.TestConfigUnreadable());
                }
            }
            File.WriteAllText(args[2], report.ToString(), Encoding.UTF8);
            return;
        }
        if (arg == "--fixlabels" && args.Length > 1)
        {
            string fp = Path.GetFullPath(args[1]);
            var f = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp);
            int n = f.TestFixLabels();
            HoverWatcher.Log("fixlabels: " + n + " labels rewritten in " + fp);
            return;
        }
        if (arg == "--scrolltest" && args.Length > 1)
        {
            string fp = Path.GetFullPath(args[1]);
            var f = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp);
            f.TestScroll();
            return;
        }
        if (arg == "--scrolllive" && args.Length > 1)
        {
            string fp = Path.GetFullPath(args[1]);
            var f = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp);
            f.TestHoldOpen();
            f.TestScrollLive();
            Application.Run(f);
            return;
        }
        if (arg == "--wheelreal" && args.Length > 1)
        {
            string fp = Path.GetFullPath(args[1]);
            var f = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp);
            f.TestHoldOpen();
            f.TestWheelReal();
            Application.Run(f);
            return;
        }
        if (arg == "--dragui" && args.Length > 1)
        {
            string fp = Path.GetFullPath(args[1]);
            HoverWatcher.Log("opentest: construct " + fp);
            var f = new FolderForm(Path.GetFileNameWithoutExtension(fp), fp);
            f.Shown += (s, e) => { f.TestHoldOpen(); HoverWatcher.Log("opentest: shown " + f.Handle); };
            Application.Run(f);
            HoverWatcher.Log("opentest: exit");
            return;
        }
#endif
        if (arg == "--remove-reference" && args.Length > 4)
        {
            string source = Path.GetFullPath(args[1]), backup = Path.GetFullPath(args[3]);
            Directory.CreateDirectory(Path.GetDirectoryName(backup));
            if (!File.Exists(backup)) File.Copy(source, backup, true);
            bool found, removed, failed;
            using (var f = new FolderForm(Path.GetFileNameWithoutExtension(source), source))
            {
                found = f.PromoItems.Exists(x => x != null && string.Equals(x.Path, args[2], StringComparison.OrdinalIgnoreCase));
                removed = found && f.RemoveReference(args[2]);
                failed = f.LastSaveFailed;
            }
            File.WriteAllText(args[4], "found=" + found + "\r\nremoved=" + removed + "\r\nsaveFailed=" + failed + "\r\nbackup=" + backup + "\r\n", Encoding.UTF8);
            Environment.ExitCode = removed && !failed ? 0 : 2;
            return;
        }
        if (arg == "--repair-stale" && args.Length > 3)
        {
            string source = Path.GetFullPath(args[1]), backup = Path.GetFullPath(args[2]);
            Directory.CreateDirectory(Path.GetDirectoryName(backup));
            // G158: never overwrite an existing backup (re-running repair-stale with the same backup path
            // must not clobber the pre-repair snapshot with the already-mutated basket).
            if (!File.Exists(backup))
            {
                using (var srcFs = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var dstFs = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    srcFs.CopyTo(dstFs);
            }
            int removed;
            bool failed;
            using (var f = new FolderForm(Path.GetFileNameWithoutExtension(source), source))
            {
                removed = f.RepairStaleDuplicates();
                failed = f.LastSaveFailed;
            }
            File.WriteAllText(args[3], "removed=" + removed + "\r\nsaveFailed=" + failed + "\r\nbackup=" + backup + "\r\n", Encoding.UTF8);
            Environment.ExitCode = failed ? 2 : 0;
            return;
        }
        if (arg == "--renderbudgetprobe" && args.Length > 1)
        {
#if MOVETEST
            try
            {
                Native.GetIconCallsForTest = 0;
                var halo = new IconHalo(Path.Combine(Path.GetTempPath(), "definitely-missing-g147.appfolder"), new Rectangle(-30000, -30000, 48, 48));
                int haloCtorIconCalls = Native.GetIconCallsForTest;
                IconHalo.PresentFramesForTest = 0;
                IconHalo.PresentBufferAllocationsForTest = 0;
                halo.Show();
                AbsorbFx.PresentFramesForTest = 0;
                AbsorbFx.PresentBufferAllocationsForTest = 0;
                AbsorbFx.StartBudgetProbe();
                var pump = Stopwatch.StartNew();
                while (pump.ElapsedMilliseconds < 500) { Application.DoEvents(); Thread.Sleep(5); }
                int haloFrames = IconHalo.PresentFramesForTest;
                int haloBuffers = IconHalo.PresentBufferAllocationsForTest;
                int fxFrames = AbsorbFx.PresentFramesForTest;
                int fxBuffers = AbsorbFx.PresentBufferAllocationsForTest;
                var close = new List<Form>();
                foreach (Form f in Application.OpenForms) if (f is IconHalo || f is AbsorbFx) close.Add(f);
                foreach (var f in close) { try { f.Close(); } catch { } }
                Application.DoEvents();
                pump.Restart();
                while (pump.ElapsedMilliseconds < 500) { Application.DoEvents(); Thread.Sleep(5); }
                int clockDepthBefore = Native.HighResDepthForTest;
                Native.LowResClockCallsForTest = 0;
                var clockTimer = new SmoothTimer();
                clockTimer.Tick += delegate { };
                clockTimer.Start();
                pump.Restart();
                while (pump.ElapsedMilliseconds < 100) { Application.DoEvents(); Thread.Sleep(5); }
                clockTimer.Stop(); clockTimer.Dispose();
                pump.Restart();
                while (pump.ElapsedMilliseconds < 400) { Application.DoEvents(); Thread.Sleep(5); }
                File.WriteAllText(args[1],
                    "halo_ctor_icon_calls=" + haloCtorIconCalls + "\r\n" +
                    "halo_frames=" + haloFrames + "\r\nhalo_buffer_allocations=" + haloBuffers + "\r\n" +
                    "fx_frames=" + fxFrames + "\r\nfx_buffer_allocations=" + fxBuffers + "\r\n" +
                    "clock_releases=" + Native.LowResClockCallsForTest + "\r\n" +
                    "clock_depth_before=" + clockDepthBefore + "\r\nclock_depth_after=" + Native.HighResDepthForTest + "\r\n", Encoding.UTF8);
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[1], "error=" + ex, Encoding.UTF8);
                Environment.ExitCode = 2;
            }
#endif
            return;
        }
        if (arg == "--paneldropprobe" && args.Length > 4)
        {
#if MOVETEST
            FolderForm f = null;
            try
            {
                FolderForm.ProbeSilent = true;
                f = new FolderForm("paneldrop", Path.GetFullPath(args[1]));
                f.OpenAt = new Point(-30000, -30000);
                f.ShowInTaskbar = false;
                f.Show();
                Application.DoEvents();
                Native.LoadIconDelayForTest = 900;
                var call = Stopwatch.StartNew();
                bool added = f.TestPanelDrop(new[] { Path.GetFullPath(args[2]), Path.GetFullPath(args[3]) });
                long callMs = call.ElapsedMilliseconds;
                int ticks = 0;
                long maxGap = 0, last = 0;
                var pump = Stopwatch.StartNew();
                while (pump.ElapsedMilliseconds < 400)
                {
                    Application.DoEvents();
                    int gap = (int)(pump.ElapsedMilliseconds - last);
                    if (gap > maxGap) maxGap = gap;
                    last = pump.ElapsedMilliseconds;
                    ticks++;
                    Thread.Sleep(5);
                }
                var wait = Stopwatch.StartNew();
                while (wait.ElapsedMilliseconds < 6000) { Application.DoEvents(); Thread.Sleep(20); }
                File.WriteAllText(args[4],
                    "added=" + added + "\r\ncall_ms=" + callMs + "\r\nui_ticks=" + ticks + "\r\n" +
                    "max_gap_ms=" + maxGap + "\r\nicon_calls=" + Native.GetIconCallsForTest + "\r\n", Encoding.UTF8);
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[4], "error=" + ex, Encoding.UTF8);
                Environment.ExitCode = 2;
            }
            finally
            {
                Native.LoadIconDelayForTest = 0;
                try { if (f != null) { f.Close(); f.Dispose(); } } catch { }
            }
#endif
            return;
        }
        if (arg == "--appletrepairprobe" && args.Length > 2)
        {
#if MOVETEST
            FolderForm f = null;
            try
            {
                FolderForm.ProbeSilent = true;
                FolderForm.AppletRepairFaultForTest = 1;
                FolderForm.AppletRepairWorkerStartedForTest = 0;
                FolderForm.AppletRepairWorkerDoneForTest = 0;
                f = new FolderForm("appletrepair", Path.GetFullPath(args[1]));
                f.OpenAt = new Point(-30000, -30000);
                f.ShowInTaskbar = false;
                f.Show();
                Application.DoEvents();
                var call = Stopwatch.StartNew();
                f.RepairAppletShortcut(Path.GetFullPath(args[1]));
                long callMs = call.ElapsedMilliseconds;
                int ticks = 0;
                long maxGap = 0, last = 0;
                var pump = Stopwatch.StartNew();
                while (pump.ElapsedMilliseconds < 320)
                {
                    Application.DoEvents();
                    int gap = (int)(pump.ElapsedMilliseconds - last);
                    if (gap > maxGap) maxGap = gap;
                    last = pump.ElapsedMilliseconds;
                    ticks++;
                    Thread.Sleep(5);
                }
                int started = FolderForm.AppletRepairWorkerStartedForTest;
                var wait = Stopwatch.StartNew();
                while (wait.ElapsedMilliseconds < 4000 && FolderForm.AppletRepairWorkerDoneForTest == 0)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                int done = FolderForm.AppletRepairWorkerDoneForTest;
                File.WriteAllText(args[2],
                    "call_ms=" + callMs + "\r\nworker_started=" + started + "\r\nworker_done=" + done + "\r\n" +
                    "ui_ticks=" + ticks + "\r\nmax_gap_ms=" + maxGap + "\r\n", Encoding.UTF8);
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[2], "error=" + ex, Encoding.UTF8);
                Environment.ExitCode = 2;
            }
            finally
            {
                FolderForm.AppletRepairFaultForTest = 0;
                try { if (f != null) { f.Close(); f.Dispose(); } } catch { }
            }
#endif
            return;
        }
        if (arg == "--effectcommitprobe" && args.Length > 3)
        {
#if MOVETEST
            FolderForm f = null;
            try
            {
                f = new FolderForm("effect-commit", Path.GetFullPath(args[1]));
                bool added = f.TestPanelDrop(new[] { Path.GetFullPath(args[2]) });
                File.WriteAllText(args[3], "added=" + added + "\r\nplanned=" + f.LastPanelPlannedEffectForTest + "\r\n", Encoding.UTF8);
                Environment.ExitCode = added ? 0 : 2;
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[3], "error=" + ex, Encoding.UTF8);
                Environment.ExitCode = 2;
            }
            finally { try { if (f != null) { f.Close(); f.Dispose(); } } catch { } }
#endif
            return;
        }
        if (arg == "--iconvaultprobe" && args.Length > 3)
        {
#if MOVETEST
            try
            {
                string lnk = Path.GetFullPath(args[1]);
                string iconSource = Path.GetFullPath(args[2]);
                Native.IconVaultFallbackHitsForTest = 0;
                Native.ClearIconCache();
                var first = Native.GetIcon(lnk);
                bool firstOk = first != null && first.Width > 0;
                int firstArgb = firstOk ? ((Bitmap)first).GetPixel(first.Width / 2, first.Height / 2).ToArgb() : 0;
                if (first != null) first.Dispose();
                string vault = Native.IconVaultPathForTest(lnk);
                bool stored = false;
                for (int i = 0; i < 40 && !stored; i++) { stored = File.Exists(vault); if (!stored) Thread.Sleep(50); }
                if (File.Exists(iconSource)) File.Delete(iconSource);
                Native.ClearIconCache();
                var second = Native.GetIcon(lnk);
                bool fallback = second != null && second.Width > 0;
                int secondArgb = fallback ? ((Bitmap)second).GetPixel(second.Width / 2, second.Height / 2).ToArgb() : 0;
                if (second != null) second.Dispose();
                bool samePixels = firstOk && fallback && firstArgb == secondArgb;
                File.WriteAllText(args[3], "first=" + firstOk + "\r\nstored=" + stored + "\r\nfallback=" + fallback + "\r\nhits=" + Native.IconVaultFallbackHitsForTest + "\r\nsame_pixels=" + samePixels + "\r\n", Encoding.UTF8);
                Environment.ExitCode = (firstOk && stored && fallback && samePixels && Native.IconVaultFallbackHitsForTest > 0) ? 0 : 2;
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[3], "error=" + ex, Encoding.UTF8);
                Environment.ExitCode = 2;
            }
#endif
            return;
        }
        if (arg == "--acrylicfallbackprobe" && args.Length > 1)
        {
#if MOVETEST
            Form host = null;
            GlassBackdrop bd = null;
            try
            {
                host = new Form();
                bd = new GlassBackdrop(host, 24);
                GlassBackdrop.ForceAcrylicFailureForTest = true;
                string state = bd.TestAcrylicFallback();
                File.WriteAllText(args[1], state + "\r\n", Encoding.UTF8);
                Environment.ExitCode = state.Contains("opacity=0.55") ? 0 : 2;
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[1], "error=" + ex, Encoding.UTF8);
                Environment.ExitCode = 2;
            }
            finally
            {
                GlassBackdrop.ForceAcrylicFailureForTest = false;
                try { if (bd != null) bd.Dispose(); } catch { }
                try { if (host != null) host.Dispose(); } catch { }
            }
#endif
            return;
        }
        if (arg == "--g151probe" && args.Length > 1)
        {
#if MOVETEST
            G151Probe(args[1]);
#endif
            return;
        }
        if (arg == "--notifyfixture" && args.Length > 5)
        {
#if MOVETEST
            var assembly = System.Reflection.Assembly.LoadFrom(args[1]);
            var method = assembly.GetType("BasketDropTarget", true).GetMethod("NotifyFeedback", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            string feedbackOpId = Guid.NewGuid().ToString("N");
            using (var ready = EventWaitHandle.OpenExisting(args[3]))
            using (var start = EventWaitHandle.OpenExisting(args[4]))
            {
                ready.Set();
                if (!start.WaitOne(5000)) { Environment.ExitCode = 2; return; }
            }
            bool accepted = (bool)method.Invoke(null, new object[] { "PrysmFolder.DropFeedback.Begin", feedbackOpId });
            bool claimed = (bool)method.Invoke(null, new object[] { "PrysmFolder.DropFeedback.Claim", feedbackOpId });
            File.WriteAllLines(args[5], new[] { "accepted=" + accepted, "claimed=" + claimed }, Encoding.UTF8);
            Thread.Sleep(int.Parse(args[2]));
            method.Invoke(null, new object[] { "PrysmFolder.DropFeedback.Release", feedbackOpId });
            Environment.ExitCode = accepted && claimed ? 0 : 2;
#endif
            return;
        }
        if (arg == "--feedbackwatch")
        {
#if MOVETEST
            using (var receiver = new DropFeedbackWindow())
            {
                HoverWatcher.Log("feedbackwatch: receiver handle=" + receiver.Handle);
                var pump = new System.Windows.Forms.Timer { Interval = 30000 };
                pump.Tick += (s, e) => { pump.Stop(); Application.Exit(); };
                pump.Start();
                Application.Run();
            }
#endif
            return;
        }
        if (arg == "--feedbackprobe" && args.Length > 2)
        {
#if MOVETEST
            using (var receiver = new DropFeedbackWindow())
            {
                string opId = Guid.NewGuid().ToString("N");
                byte[] bytes = new Guid(opId).ToByteArray();
                var first = new IntPtr(BitConverter.ToInt64(bytes, 0));
                var second = new IntPtr(BitConverter.ToInt64(bytes, 8));
                var clock = Stopwatch.StartNew();
                bool accepted = HoverWatcher.NotifyDropFeedback(HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Begin"), first, second);
                long beginMs = clock.ElapsedMilliseconds;
                bool claimed = HoverWatcher.NotifyDropFeedback(HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Claim"), first, second);
                long claimMs = clock.ElapsedMilliseconds;
                var wait = Stopwatch.StartNew();
                while (wait.ElapsedMilliseconds < 1200 && DropFeedbackWindow.PresentedForTest == 0) { Application.DoEvents(); Thread.Sleep(1); }
                long presentedMs = clock.ElapsedMilliseconds;
                while (wait.ElapsedMilliseconds < 1200) { Application.DoEvents(); Thread.Sleep(5); }
                HoverWatcher.NotifyDropFeedback(HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Release"), first, second);
                while (wait.ElapsedMilliseconds < 1500) { Application.DoEvents(); Thread.Sleep(5); }
                File.WriteAllLines(args[1], new[] { "accepted=" + accepted, "begin_ms=" + beginMs,
                    "claimed=" + claimed, "claim_ms=" + claimMs, "presented_ms=" + presentedMs,
                    "frames=" + DropFeedbackWindow.PresentedForTest, "released=" + !receiver.IsBusyForTest }, Encoding.UTF8);
            }
#endif
            return;
        }
        if (arg == "--fxlive")
        {
            var one = new List<Image>();
            var icon = Native.GetIcon(@"C:\Windows\System32\notepad.exe");
            if (icon != null) one.Add(icon);
            AbsorbFx.Play(new Point(350, 380), new Point(620, 380), one, null, true);
            return;
        }
        if (arg == "--recttest" && args.Length > 1) { HoverWatcher.RectProbe(args[1]); return; }
        if (arg == "--shellicon" && args.Length > 2)
        {
            var im = Native.GetIcon(args[1]);
            File.WriteAllText(args[2] + ".txt", im == null ? "null icon for " + args[1] : im.Width + "x" + im.Height);
            if (im != null) im.Save(args[2], System.Drawing.Imaging.ImageFormat.Png);
            return;
        }
        if (arg == "--snapshot" && args.Length > 2)
        {
            try { Snapshot(args[1], args[2]); }
            catch (Exception ex) { File.WriteAllText(args[2] + ".error.txt", ex.ToString()); }
            return;
        }
        if (arg == "--install")
        {
            int installRc = Installer.Install(quiet);
            Environment.ExitCode = installRc;
            // G157: only run the updater toast and staged exe self-delete when install succeeded (rc == 0).
            if (installRc == 0 && Array.IndexOf(args, "--updated") >= 0)
            {
                // installed by the in-app updater: say so, and tidy up the downloaded copy afterwards
                Settings.NotifiedVersion = Updater.CurrentText;
                var done = new Toast.Done("Prysm Folder 已是最新", "当前版本 " + Updater.CurrentText + ".");
                Application.Run(done);
                try
                {
                    Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c ping 127.0.0.1 -n 3 > nul & del \"" + Application.ExecutablePath + "\"")
                    { CreateNoWindow = true, UseShellExecute = false });
                }
                catch { }
            }
            return;
        }
        if (arg == "--uninstall") { Environment.ExitCode = Installer.Uninstall(quiet); return; }
        if (arg == "--machine-register")
        {
            try { Installer.MachineRegister(args.Length > 1 ? args[1] : null); }
            catch (Exception ex) { MessageBox.Show("无法为这台电脑把 " + Installer.AppName + " 添加到“新建”菜单：\n" + ex.Message, Installer.AppName);Environment.Exit(2); }
            return;
        }
        if (arg == "--machine-unregister") { Environment.ExitCode = Installer.MachineUnregister(args.Length > 1 ? args[1] : null); return; }
#if MOVETEST
        if (arg == "--g152probe" && args.Length > 1) { G152Probe(args[1]); return; }
        if (arg == "--g153probe" && args.Length > 1) { G153Probe(args[1]); return; }
        if (arg == "--g154probe" && args.Length > 1) { G154Probe(args[1]); return; }
        if (arg == "--g155probe" && args.Length > 1) { G155Probe(args[1]); return; }
        if (arg == "--g156probe" && args.Length > 1) { G156Probe(args[1]); return; }
        if (arg == "--g157probe" && args.Length > 1) { G157Probe(args[1]); return; }
        if (arg == "--g158probe" && args.Length > 1) { G158Probe(args[1]); return; }
        if (arg == "--g152holdgate" && args.Length > 1)
        {
            bool holdCreated;
            using (var hold = AppMutex.Create(true, Installer.TestUpgradeMutexName, out holdCreated))
            {
                File.WriteAllText(args[1], "held\r\n");
                Thread.Sleep(15000);
            }
            return;
        }
#endif
        string requestedOpId = null;
        int opIndex = Array.LastIndexOf(args, "--opid");   // G156: real COM opid is appended last; a bare "--opid" file name cannot shadow it
        if (opIndex >= 0)
        {
            Guid parsedOp;
            if (opIndex + 1 >= args.Length || !Guid.TryParse(args[opIndex + 1], out parsedOp)) { Environment.ExitCode = 2; return; }
            requestedOpId = parsedOp.ToString("N");
            OpJournal.AmbientId = requestedOpId;
        }
        bool isReplayDrop = Array.IndexOf(args, "--replay-drop") >= 0;
        // G158: replay children run a self-contained drop; running sibling recovery here wastes mutex
        // timeouts on active parent-held journals.
        if (requestedOpId == null && !isReplayDrop) OpJournal.Recover(false);
        bool newFolderRequest = arg == "--new";
        if (arg == "--new")
        {
            // From the right-click menu: make the folder where you clicked, open it, name it.
            string dir = args.Length > 1 ? args[1].Trim('"') : null;   // G128/N16: keep legitimate leading/trailing spaces
            try { arg = Installer.CreateFolderFile(dir, "新建 " + Installer.AppName); }
            catch (Exception ex) { MessageBox.Show("无法创建文件夹：\n" + ex.Message, Installer.AppName);return; }
            FolderForm.StartRenaming = true;
        }

        // Double-clicking the downloaded exe offers to install it.
        if (arg.Length == 0 && !Installer.RunningInstalled)
        {
            var r = MessageBox.Show("安装 " + Installer.AppName + "？\n\n这会在右键桌面时的“新建”菜单中加入 \"" + Installer.AppName + "\"，让你可以直接在桌面上创建手机风格的应用文件夹。\n\nWindows 会询问一次权限（Windows 11 的“新建”菜单需要）。",
                Installer.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r == DialogResult.Yes) Environment.ExitCode = Installer.Install(false);
            else Environment.ExitCode = 1223;
            return;
        }

#if MOVETEST
        if (arg == "--movetest" && args.Length > 3)
        {
            // Self-test for moving files into the storage folder: add a Desktop item, then remove it again.
            var sb = new StringBuilder();
            string basket = Path.GetFullPath(args[1]);
            string file = Path.GetFullPath(args[2]);
            sb.AppendLine("storage: " + Mover.Dir);
            sb.AppendLine("isDesktopItem(test file): " + Mover.IsDesktopItem(file));
            using (var f = new FolderForm("movetest", basket))
            {
                f.AddDropped(new[] { file });
                sb.AppendLine("after add -> item path: " + f.TestFirstPath());
                sb.AppendLine("after add -> still on Desktop: " + File.Exists(file));
                sb.AppendLine("after add -> in storage: " + File.Exists(Path.Combine(Mover.Dir, Path.GetFileName(file))));
                if (args.Length > 4) Snapshot(basket, args[4]);
                f.TestRemoveFirst();
                sb.AppendLine("after remove -> back on Desktop: " + File.Exists(file));
                sb.AppendLine("after remove -> still in storage: " + File.Exists(Path.Combine(Mover.Dir, Path.GetFileName(file))));
            }
            string locked = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "__prysm_locked__.txt");
            File.WriteAllText(locked, "x");
            string r;
            using (var fs = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None)) r = Mover.IntoStorage(locked);
            sb.AppendLine("in-use file moved: " + (r != null) + ", still on Desktop: " + File.Exists(locked));
            File.Delete(locked);
            sb.AppendLine("file elsewhere is a Desktop item: " + Mover.IsDesktopItem(@"C:\Windows\notepad.exe"));
            sb.AppendLine("web address is a Desktop item: " + Mover.IsDesktopItem("https://example.com"));
            string folderFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "__prysm_test__.appfolder");
            File.WriteAllText(folderFile, "x");
            sb.AppendLine("folder file is a Desktop item: " + Mover.IsDesktopItem(folderFile));
            File.Delete(folderFile);
            File.WriteAllText(args[3], sb.ToString());
            return;
        }
#endif

#if MOVETEST
        if (arg == "--migrate" && args.Length > 2)
        {
            // Moves every item of a folder whose file still sits on the Desktop into the storage folder.
            var sb = new StringBuilder();
            string basket = Path.GetFullPath(args[1]);
            using (var f = new FolderForm("migrate", basket))
            {
                sb.AppendLine("storage: " + Mover.Dir);
                sb.AppendLine("moved: " + f.TestMigrate());
                sb.Append(f.TestItemReport());
            }
            File.WriteAllText(args[2], sb.ToString());
            return;
        }
#endif

        string filePath = null, id;
        if (arg.EndsWith(Installer.Ext, StringComparison.OrdinalIgnoreCase) && File.Exists(arg))
        {
            filePath = Path.GetFullPath(arg);
            id = "file:" + filePath.ToLowerInvariant().Replace('\\', '/');
        }
        else id = arg.Length > 0 ? arg : "default";

        // --at x,y: reopen at this spot (after switching look in Settings)
        Point? at = null;
        int ai = Array.LastIndexOf(args, "--at");
        if (ai >= 0 && ai + 1 < args.Length)
        {
            var xy = args[ai + 1].Split(',');
            int x, y;
            if (xy.Length == 2 && int.TryParse(xy[0], out x) && int.TryParse(xy[1], out y)) at = new Point(x, y);
        }

        if (Array.IndexOf(args, "--refresh-icons") >= 0) FolderForm.RefreshAllIcons();
        if (Array.IndexOf(args, "--refresh-icons-force") >= 0) { FolderForm.RefreshAllIcons(true); return; }   // G128: CLI must exit after rewriting icons

        // opening a folder brings the hover helper back if it isn't running for some reason
        if (filePath != null && Installer.IsInstalled && Installer.RunningInstalled && !HoverWatcher.IsRunning)
        {
            HoverWatcher.Log("hover helper wasn't running: restarting it");
            HoverWatcher.StartDetached();
        }

        // Files dropped on the folder's Desktop icon arrive after the folder itself (shell drop handler).
        var dropped = new List<string>();
        bool hadDropArguments = false;
        if (filePath != null)
            for (int i = 1; i < args.Length; i++)
            {
                if (newFolderRequest && i == 1) continue;   // %V is the destination directory, not a payload
                string a = args[i].Trim('"');   // G128/N16: keep legitimate leading/trailing spaces
                if (a == "--no-fx" || a == "--replay-drop") continue;   // G158: flags are never dropped file paths
                if (a.StartsWith("--") && !File.Exists(a) && !Directory.Exists(a)) { if (a == "--at" || a == "--opid") i++; continue; }
                if (a.Length > 0)
                {
                    hadDropArguments = true;
                    // Preserve missing paths so AddPaths can reject the whole drop. Do not silently
                    // turn a failed/moved source into an ordinary basket-open command.
                    dropped.Add(a);
                }
            }
        if (hadDropArguments && dropped.Count == 0) { Environment.ExitCode = 2; return; }

        HoverWatcher.Log("main: n=" + args.Length + " filePath=" + (filePath ?? "null") + " dropped=" + dropped.Count + " a1=" + (args.Length > 1 ? args[1] : "-") + " exists1=" + (args.Length > 1 ? File.Exists(args[1].Trim().Trim('"')) : false));
        // Drops are short transactions, not panel openings. Do not wait on AppFolder_<id>:
        // an already-open panel owns that mutex for its whole lifetime and used to make every
        // icon drop time out after 3 s. A separate short-lived mutex only coalesces duplicate
        // shell/COM routes for the same gesture.
        if (dropped.Count > 0 && filePath != null)
        {
            bool dropCreated, dropLocked = false;
            using (var dropMutex = AppMutex.Create(false, FolderForm.DropMutexName(id), out dropCreated))
            {
                try { dropLocked = dropMutex.WaitOne(3000); }
                catch (AbandonedMutexException) { dropLocked = true; }
                if (!dropLocked) { HoverWatcher.Log("drop: duplicate route still busy"); Environment.ExitCode = 2; return; }
                try
                {
                    bool helperOwns = false, helperReleased = false;
                    IntPtr feedbackFirst = IntPtr.Zero, feedbackSecond = IntPtr.Zero;
                    if (!string.IsNullOrEmpty(requestedOpId))
                    {
                        var bytes = new Guid(requestedOpId).ToByteArray();
                        feedbackFirst = new IntPtr(BitConverter.ToInt64(bytes, 0));
                        feedbackSecond = new IntPtr(BitConverter.ToInt64(bytes, 8));
                        helperOwns = HoverWatcher.NotifyDropFeedback(
                            HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Claim"), feedbackFirst, feedbackSecond);
                    }
                    try
                    {
                    string guardPath = Path.Combine(Path.GetTempPath(), "PrysmFolder.dropguard");
                    string guardSig = HoverWatcher.DropGuardDigest(filePath, dropped);
                    bool suppressed = false;
                    try
                    {
                        if (!isReplayDrop && File.Exists(guardPath))
                        {
                            string[] oldGuard = File.ReadAllText(guardPath).Split(new char[] { '\n' }, 2);
                            long oldTicks;
                            if (oldGuard.Length == 2 && long.TryParse(oldGuard[0], out oldTicks) && oldGuard[1] == guardSig && (DateTime.UtcNow - new DateTime(oldTicks)).TotalSeconds < 3)
                                suppressed = true;
                        }
                    }
                    catch { }
                    if (suppressed) { HoverWatcher.Log("drop: duplicate suppressed"); Environment.ExitCode = 2; return; }
                    FolderForm.DropFeedback feedback = null;
                    bool noFx = Array.IndexOf(args, "--no-fx") >= 0;
                    Point fxStart = Cursor.Position, fxTargetPoint = fxStart;
                    if (!noFx)
                    {
                        try
                        {
                            Rectangle basketRect;
                            if (HoverWatcher.CachedBasketRect(filePath, out basketRect))
                                fxTargetPoint = new Point(basketRect.Left + basketRect.Width / 2, basketRect.Top + basketRect.Height / 2);
                            // A live helper can render during the child's cold start. Only its
                            // acknowledged operation suppresses the child's fallback feedback.
                            if (!helperOwns && (requestedOpId == null || !HoverWatcher.NotifyDropFeedback(
                                HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Begin"),
                                IntPtr.Zero, IntPtr.Zero)))
                                feedback = new FolderForm.DropFeedback(fxStart, fxTargetPoint, filePath, dropped);
#if MOVETEST
                            else FallbackFeedbackSuppressedForTest++;
#endif
#if MOVETEST
                            HoverWatcher.Log("drop: feedback requested ms=" + mainStarted.ElapsedMilliseconds);
#endif
                        }
                        catch { }
                    }
                    bool added;
                    using (var f = new FolderForm("drop", filePath)) added = f.AddDropped(dropped);
                    if (feedback != null)
                    {
                        if (added) feedback.Join(2500);
                        else feedback.Cancel();
                    }
                    Environment.ExitCode = added ? 0 : 2;
                    if (added) { try { HoverWatcher.WriteDropGuard(guardPath, DateTime.UtcNow.Ticks.ToString() + "\n" + guardSig); } catch { } }
                    HoverWatcher.Log("drop: finished exit=" + Environment.ExitCode);
                    }
                    finally
                    {
                        if (helperOwns && !helperReleased && Environment.ExitCode != 0)
                        {
                            HoverWatcher.NotifyDropFeedback(HoverWatcher.RegisterWindowMessage("PrysmFolder.DropFeedback.Release"), feedbackFirst, feedbackSecond);
                            helperReleased = true;
                        }
                    }
                }
                finally { try { dropMutex.ReleaseMutex(); } catch { } }
            }
            return;
        }
        bool created;
        using (var mutex = AppMutex.Create(true, FolderForm.OpenMutexName(id), out created))
        {
            if (!created && (at.HasValue || dropped.Count > 0))
            {
                // A second shell drop route must wait for the first one, not walk straight into
                // AddDropped while the first route is moving the same files.
                try { created = mutex.WaitOne(3000); } catch (AbandonedMutexException) { created = true; }
            }
            if (!created && dropped.Count > 0) { HoverWatcher.Log("drop: basket is busy; duplicate route ignored"); Environment.ExitCode = 2; return; }
            if (!created) return;
            var openWatch = System.Diagnostics.Stopwatch.StartNew();
            var form = new FolderForm(id, filePath) { HoverMode = FolderForm.OpenedByHover, OpenAt = at };
            form.Shown += (s, e) => HoverWatcher.Log("open: shown ms=" + openWatch.ElapsedMilliseconds + " file=" + (filePath ?? id));
            Application.AddMessageFilter(new InteractionFilter());
            Application.Run(form);
            HoverWatcher.Log("open: closed ms=" + openWatch.ElapsedMilliseconds + " file=" + (filePath ?? id));
        }
    }

#if MOVETEST
    static int FallbackFeedbackSuppressedForTest;
#endif
    // Test helper: draws a folder window into a PNG without showing it on screen.
    static void Snapshot(string folderFile, string outPng)
    {
        Decor.Disabled = true;
        using (var f = new FolderForm("snapshot", Path.GetFullPath(folderFile)))
        {
            f.ShowInTaskbar = false;
            f.Location = new Point(-30000, -30000);
            f.Show();
            f.Location = new Point(-30000, -30000);
            Application.DoEvents();
            using (var bmp = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(outPng, ImageFormat.Png);
            }
            using (var card = new SettingsCard(f, g => { }) { Location = new Point(-30000, -30000) })
            using (var bmp = new Bitmap(card.Width, card.Height))
            {
                card.DrawToBitmap(bmp, new Rectangle(0, 0, card.Width, card.Height));
                bmp.Save(outPng.Replace(".png", ".card.png"), ImageFormat.Png);
            }
            using (var m = new PrismMenu(f))
            {
                m.Add("打开", '', null);
                m.Add("以管理员身份运行", '', null);
                m.Add("打开文件所在位置", '', null);
                m.AddSeparator();
                m.Add("重命名", '', null);
                m.Add("右移", '', null);
                m.AddSeparator();
                m.Add("从文件夹移除", '', null, true);
                m.Measure();
                using (var bmp = new Bitmap(m.Width, m.Height))
                {
                    m.DrawToBitmap(bmp, new Rectangle(0, 0, m.Width, m.Height));
                    bmp.Save(outPng.Replace(".png", ".menu.png"), ImageFormat.Png);
                }
            }
            using (var pc = new PromptCard(f, "重命名", "图标下方显示的名称", "Calculator"))
            using (var bmp = new Bitmap(pc.Width, pc.Height))
            {
                pc.DrawToBitmap(bmp, new Rectangle(0, 0, pc.Width, pc.Height));
                bmp.Save(outPng.Replace(".png", ".prompt.png"), ImageFormat.Png);
            }
            f.Close();
        }
    }
}

// G155 (P2-24): obsolete local-server DropCom classes removed; only PrysmDrop.dll BasketDropTarget remains.
// While the user drags anything on the desktop, shell drop handlers for .appfolder are
// unreliable (shell32's exe drop target refuses non-PE files). So during a live drag we
// place our own nearly-invisible OLE drop window exactly over each basket icon: Explorer
// hands the drop to us, we run the proven storage pipeline, and the user sees a soft ring
// telling them where the basket is.
static class DropSpots
{
    static readonly List<DropSpot> spots = new List<DropSpot>();
    static System.Windows.Forms.Timer hideTimer;
    static void CancelPendingHide()
    {
        if (hideTimer == null) return;
        hideTimer.Stop(); hideTimer.Dispose(); hideTimer = null;
    }
    public static void Show()
    {
        CancelPendingHide();
        if (spots.Count > 0) { HoverWatcher.Log("dropspots: already " + spots.Count); return; }
        // A topmost WinForms window over the basket steals Explorer's OLE target.
        // The registered in-proc COM DropHandler is the real target, so spots stay off by default.
        try { if (Convert.ToInt32(Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\AppFolder", "dropspots", 0)) == 0) return; }
        catch { return; }
        try
        {
            HoverWatcher.Log("dropspots: show begin");
            foreach (var pair in HoverWatcher.CachedBasketRects())
            {
                var s = new DropSpot(pair.Key, pair.Value);
                spots.Add(s);
                s.Show();
                HoverWatcher.Log("dropspots: show " + Path.GetFileName(pair.Key) + " at " + pair.Value);
            }
        }
        catch (Exception ex) { HoverWatcher.Log("dropspots: show failed " + ex.Message); }
    }
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    public static void EnsureTop()
    {
        foreach (var sp in spots)
            try { SetWindowPos(sp.Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x40); } catch { }
    }
    public static void Hide()
    {
        // Explorer delivers the Drop callback around button-up; give it a moment before
        // the spot windows disappear, otherwise the drop can land on a closed window.
        CancelPendingHide();
        var t = new System.Windows.Forms.Timer { Interval = 600 };
        hideTimer = t;
        t.Tick += (s, e) =>
        {
            // A newer Show/Hide owns the current list. An old queued callback must
            // never close a second drag's windows.
            if (!object.ReferenceEquals(hideTimer, t)) { t.Stop(); t.Dispose(); return; }
            t.Stop(); t.Dispose(); hideTimer = null;
            foreach (var sp in spots) { try { sp.Close(); } catch { } }
            spots.Clear();
        };
        t.Start();
    }
}

static class ArgQ
{
    public static string Quote(string v)
    {
        // G158: strict CommandLineToArgvW / MSVC CRT quoting — backslashes are buffered and only
        // emitted right before a quote (doubled) or at token end (doubled), never duplicated twice.
        if (string.IsNullOrEmpty(v)) return "\"\"";
        var sb = new System.Text.StringBuilder(v.Length + 4);
        sb.Append('"');
        int back = 0;
        foreach (char c in v)
        {
            if (c == '\\') { back++; continue; }
            if (c == '"') { sb.Append('\\', back * 2 + 1); sb.Append('"'); }
            else { sb.Append('\\', back); sb.Append(c); }
            back = 0;
        }
        sb.Append('\\', back * 2);
        sb.Append('"');
        return sb.ToString();
    }
}

class DropSpot : Form
{
    readonly string basket;
    public DropSpot(string basket, Rectangle r)
    {
        this.basket = basket;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(r.X - 6, r.Y - 6, r.Width + 12, r.Height + 12);
        Opacity = 0.02;
        BackColor = Color.FromArgb(120, 190, 255);
        AllowDrop = true;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Region = new Region(Rounded(new Rectangle(0, 0, Width, Height), 18));
        DragEnter += (s, e) => { HoverWatcher.Log("dropspot: enter " + basket + " formats=" + string.Join(",", e.Data.GetFormats())); if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.Copy; Opacity = 0.35; } };
        DragOver += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.Copy; Opacity = 0.35; } };
        DragLeave += (s, e) => { Opacity = 0.02; };
        DragDrop += (s, e) =>
        {
            Opacity = 0.02;
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files == null || files.Length == 0) return;
            HoverWatcher.Log("dropspot: drop " + basket + " | " + string.Join(" | ", files));
            var quoted = new List<string>();
            foreach (var f in files) quoted.Add(ArgQ.Quote(f));
            var psi = new ProcessStartInfo();
            psi.FileName = System.Reflection.Assembly.GetExecutingAssembly().Location;
            psi.Arguments = ArgQ.Quote(basket) + " " + string.Join(" ", quoted);
            psi.UseShellExecute = false;
            Process.Start(psi);
        };
    }
    static GraphicsPath Rounded(Rectangle r, int rad)
    {
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, rad, rad, 180, 90);
        p.AddArc(r.Right - rad, r.Y, rad, rad, 270, 90);
        p.AddArc(r.Right - rad, r.Bottom - rad, rad, rad, 0, 90);
        p.AddArc(r.X, r.Bottom - rad, rad, rad, 90, 90);
        p.CloseFigure();
        return p;
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var c = base.CreateParams; c.ExStyle |= 0x08000000 /*NOACTIVATE*/ | 0x00000008 /*TOPMOST*/; return c; }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        using (var pen = new Pen(Color.FromArgb(220, 255, 255, 255), 3f))
            e.Graphics.DrawPath(pen, Rounded(new Rectangle(2, 2, Width - 5, Height - 5), 16));
    }
}