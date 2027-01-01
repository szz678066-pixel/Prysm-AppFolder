using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using STG = System.Runtime.InteropServices.ComTypes;

internal static class Native
{
    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern void CoUninitialize();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern bool GlobalUnlock(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential)]
    internal struct DROPFILES
    {
        public uint pFiles;
        public int ptX;
        public int ptY;
        public int fNC;
        public int fWide;
    }
}

[ComVisible(true)]
[ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativePersistFile
{
    void GetClassID(out Guid pClassID);
    [PreserveSig] int IsDirty();
    void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
    void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
    void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
    void GetCurFileName([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
}

[ComVisible(true)]
[ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeDropTarget
{
    void DragEnter([MarshalAs(UnmanagedType.Interface)] object pDataObj, int grfKeyState, long pt, ref int pdwEffect);
    void DragOver(int grfKeyState, long pt, ref int pdwEffect);
    void DragLeave();
    void Drop([MarshalAs(UnmanagedType.Interface)] object pDataObj, int grfKeyState, long pt, ref int pdwEffect);
}

internal class BaseDataObject : STG.IDataObject
{
    protected const short CF_HDROP = 15;
    protected const int DV_E_FORMATETC = unchecked((int)0x80040064);

    public virtual void GetData(ref STG.FORMATETC format, out STG.STGMEDIUM medium)
    {
        medium = new STG.STGMEDIUM();
        throw new COMException("no data", DV_E_FORMATETC);
    }
    public virtual int QueryGetData(ref STG.FORMATETC format) { return DV_E_FORMATETC; }
    public void GetDataHere(ref STG.FORMATETC format, ref STG.STGMEDIUM medium) { throw new COMException("not supported", DV_E_FORMATETC); }
    public int GetCanonicalFormatEtc(ref STG.FORMATETC formatIn, out STG.FORMATETC formatOut) { formatOut = formatIn; return DV_E_FORMATETC; }
    public STG.IEnumFORMATETC EnumFormatEtc(STG.DATADIR direction) { return null; }
    public int DAdvise(ref STG.FORMATETC pFormatetc, STG.ADVF advf, STG.IAdviseSink adviseSink, out int connection) { connection = 0; return DV_E_FORMATETC; }
    public void DUnadvise(int dwConnection) { }
    public int EnumDAdvise(out STG.IEnumSTATDATA enumAdvise) { enumAdvise = null; return DV_E_FORMATETC; }
    public void SetData(ref STG.FORMATETC pFormatetc, ref STG.STGMEDIUM pmedium, bool fRelease) { }
}

// Minimal CF_HDROP IDataObject. Each GetData hands out a freshly allocated HGLOBAL so the
// consumer (PrysmDrop Files()) owns and releases it via ReleaseStgMedium as on a real shell drag.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class HdropDataObject : BaseDataObject
{
    private readonly string path;
    internal HdropDataObject(string path) { this.path = path; }

    public override void GetData(ref STG.FORMATETC format, out STG.STGMEDIUM medium)
    {
        if (format.cfFormat != CF_HDROP || (format.tymed & STG.TYMED.TYMED_HGLOBAL) == 0)
            throw new COMException("FORMATETC not supported", DV_E_FORMATETC);
        medium = new STG.STGMEDIUM();
        byte[] chars = Encoding.Unicode.GetBytes(path);
        uint hdrSize = (uint)Marshal.SizeOf(typeof(Native.DROPFILES));
        int bytes = (int)hdrSize + chars.Length + 4;
        IntPtr h = Native.GlobalAlloc(0x0042, (UIntPtr)bytes); // GMEM_MOVEABLE | GMEM_ZEROINIT
        if (h == IntPtr.Zero) throw new OutOfMemoryException();
        IntPtr ptr = Native.GlobalLock(h);
        try
        {
            Native.DROPFILES df = new Native.DROPFILES();
            df.pFiles = hdrSize;
            df.fWide = 1;
            Marshal.StructureToPtr(df, ptr, false);
            Marshal.Copy(chars, 0, new IntPtr(ptr.ToInt64() + (long)hdrSize), chars.Length);
        }
        finally { Native.GlobalUnlock(h); }
        medium.tymed = STG.TYMED.TYMED_HGLOBAL;
        medium.unionmember = h;
        medium.pUnkForRelease = null;
    }

    public override int QueryGetData(ref STG.FORMATETC format)
    {
        return (format.cfFormat == CF_HDROP) ? 0 : DV_E_FORMATETC;
    }
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class InvalidDataObject : BaseDataObject { }

#if !DROP_TIMING
internal static class Program
{
    private static string Sha256Of(string file)
    {
        using (FileStream fs = File.OpenRead(file))
        using (SHA256 sha = SHA256.Create())
        {
            byte[] h = sha.ComputeHash(fs);
            StringBuilder sb = new StringBuilder(h.Length * 2);
            foreach (byte b in h) sb.Append(b.ToString("X2"));
            return sb.ToString();
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.WriteLine("USAGE: PrysmComProbe.exe <basket> <hdropSource> <installedDll> <approvedLegacyDll>");
            Console.WriteLine("G142_HELPER_RESULT=FAIL");
            return 2;
        }
        string basket = Path.GetFullPath(args[0]);
        string hdropSource = Path.GetFullPath(args[1]);
        Guid clsid = new Guid("8B6D3F2A-4C71-4E58-9A3D-1F27C5E0B4A6");
        bool coInit = false;
        object comObj = null;
        bool ok = true;
        bool dropCalled = false;
        try
        {
            int hr = Native.CoInitializeEx(IntPtr.Zero, 2);
            coInit = (hr >= 0);
            Type comType = Type.GetTypeFromCLSID(clsid, true);
            comObj = Activator.CreateInstance(comType);
            Console.WriteLine("COM_ACTIVATION=SUCCESS");

            System.Reflection.Assembly asm = comObj.GetType().Assembly;
            string loc = asm.Location;
            string hash = Sha256Of(loc);
            Console.WriteLine("LOADED_ASSEMBLY_PATH=" + loc);
            Console.WriteLine("LOADED_ASSEMBLY_SHA256=" + hash);

            Type t = comObj.GetType();
            const System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

            object[] gcArgs = new object[] { Guid.Empty };
            t.InvokeMember("GetClassID", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, gcArgs);
            Guid pg = (Guid)gcArgs[0];
            Console.WriteLine("NATIVE_IPERSIST_GETCLASSID=" + pg.ToString("B").ToUpperInvariant());

            t.InvokeMember("Load", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, new object[] { basket, (uint)0 });
            object[] curArgs = new object[] { null };
            t.InvokeMember("GetCurFileName", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, curArgs);
            string cur = curArgs[0] as string;
            bool loadOk = string.Equals(cur, basket, StringComparison.OrdinalIgnoreCase);

            HdropDataObject validDrop = new HdropDataObject(hdropSource);
            InvalidDataObject badDrop = new InvalidDataObject();

            object[] deArgs = new object[] { validDrop, 0, 0L, 0 };
            t.InvokeMember("DragEnter", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, deArgs);
            int enterEffect = (int)deArgs[3];
            Console.WriteLine("NATIVE_IDROPTARGET_DRAGENTER_EFFECT=" + enterEffect);

            object[] doArgs = new object[] { 0, 0L, 0 };
            t.InvokeMember("DragOver", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, doArgs);
            int overEffect = (int)doArgs[2];
            Console.WriteLine("NATIVE_IDROPTARGET_DRAGOVER_EFFECT=" + overEffect);

            t.InvokeMember("DragLeave", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, new object[0]);
            Console.WriteLine("NATIVE_IDROPTARGET_DRAGLEAVE=SUCCESS");

            object[] badDeArgs = new object[] { badDrop, 0, 0L, 99 };
            t.InvokeMember("DragEnter", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, badDeArgs);
            int badEnter = (int)badDeArgs[3];
            Console.WriteLine("NATIVE_IDROPTARGET_INVALID_HDROP_EFFECT=" + badEnter);

            object[] badDoArgs = new object[] { 0, 0L, 0 };
            t.InvokeMember("DragOver", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, badDoArgs);
            int badOver = (int)badDoArgs[2];
            Console.WriteLine("NATIVE_IDROPTARGET_INVALID_DRAGOVER_EFFECT=" + badOver);

            t.InvokeMember("DragLeave", bf | System.Reflection.BindingFlags.InvokeMethod, null, comObj, new object[0]);

            ok = (pg == clsid) && loadOk && (enterEffect == 1) && (overEffect == 1)
                && (badEnter == 0) && (badOver == 0) && File.Exists(hdropSource);
            Console.WriteLine("NATIVE_INTERFACE_RESULT=" + (ok ? "PASS" : "FAIL"));
            Console.WriteLine("DROP_CALLED=" + (dropCalled ? "True" : "False"));
        }
        catch (Exception ex)
        {
            ok = false;
            Console.WriteLine("EXCEPTION=" + ex.GetType().FullName + ": " + ex.Message);
        }
        finally
        {
            if (comObj != null) { try { Marshal.FinalReleaseComObject(comObj); } catch { } }
            if (coInit) Native.CoUninitialize();
        }
        Console.WriteLine("G142_HELPER_RESULT=" + (ok && !dropCalled ? "PASS" : "FAIL"));
        return (ok && !dropCalled) ? 0 : 1;
    }
}
#endif
