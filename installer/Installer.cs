// Prysm Folder single-file installer (per-user, no admin required).
// Embeds "Prysm Folder.exe" and "PrysmDrop.dll" as managed resources and installs them
// into %LOCALAPPDATA%\Programs\Prysm Folder (or --target <dir>), registers the shell
// drop handler via the payload's --install --quiet, and optionally creates a shortcut.
//
// Exit codes: 0 = installed, 2 = failure, 1223 = cancelled by user.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

internal static class InstallerProgram
{
    const string AppTitle = "Prysm Folder";
    const string DefaultDirName = "Programs\\Prysm Folder";
    const string ExeResource = "Payload.PrysmFolderExe";
    const string DllResource = "Payload.PrysmDropDll";

    internal static string DefaultTargetDir
    {
        get { return Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DefaultDirName)); }
    }

    internal static int Run(string targetDir, bool createShortcut, bool registerCom, bool launchAfter, out string error)
    {
        error = null;
        try
        {
            if (string.IsNullOrEmpty(targetDir)) throw new ArgumentException("target directory is empty");
            targetDir = Path.GetFullPath(targetDir);
            Directory.CreateDirectory(targetDir);

            string exePath = Path.Combine(targetDir, AppTitle + ".exe");
            string dllPath = Path.Combine(targetDir, "PrysmDrop.dll");

            // Stop only helper instances running from this exact install directory.
            foreach (Process p in Process.GetProcessesByName("Prysm Folder"))
            {
                try
                {
                    if (p.SessionId == Process.GetCurrentProcess().SessionId &&
                        string.Equals(Path.GetFullPath(p.MainModule.FileName), exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill();
                        p.WaitForExit(10000);
                    }
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            WriteResourceAtomically(ExeResource, exePath);
            WriteResourceAtomically(DllResource, dllPath);

            if (registerCom)
            {
                int rc = RunHiddenAndWait(exePath, "--install --quiet", 90000);
                if (rc != 0) throw new Exception("COM registration failed (exit " + rc + ")");

                // Start background hover/absorb helper detached from this installer.
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(exePath, "--watch");
                    psi.WorkingDirectory = targetDir;
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                }
                catch { }
            }

            if (createShortcut) CreateDesktopShortcut(exePath, targetDir);
            if (launchAfter)
            {
                try { Process.Start(new ProcessStartInfo(exePath) { WorkingDirectory = targetDir, UseShellExecute = true }); }
                catch { }
            }
            return 0;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return 2;
        }
    }

    static void WriteResourceAtomically(string resourceName, string destPath)
    {
        string tmp = destPath + ".new-" + Guid.NewGuid().ToString("N");
        try
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (s == null) throw new Exception("embedded payload missing: " + resourceName);
                using (FileStream fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    s.CopyTo(fs);
            }
            string bak = destPath + ".prev";
            if (File.Exists(destPath))
            {
                try { File.Replace(tmp, destPath, bak, true); File.Delete(bak); }
                catch { File.Copy(tmp, destPath, true); File.Delete(tmp); }
            }
            else
            {
                File.Move(tmp, destPath);
            }
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { } }
        }
    }

    internal static int RunHiddenAndWait(string file, string args, int timeoutMs)
    {
        ProcessStartInfo psi = new ProcessStartInfo(file, args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.WindowStyle = ProcessWindowStyle.Hidden;
        psi.WorkingDirectory = Path.GetDirectoryName(file);
        using (Process p = Process.Start(psi))
        {
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                throw new Exception("payload step timed out: " + args);
            }
            return p.ExitCode;
        }
    }

    static void CreateDesktopShortcut(string exePath, string workingDir)
    {
        try
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppTitle + ".lnk");
            object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            Type scType = sc.GetType();
            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { exePath });
            scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workingDir });
            scType.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "Prysm Folder - 桌面收纳篮" });
            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, new object[0]);
            Marshal.FinalReleaseComObject(sc);
            Marshal.FinalReleaseComObject(shell);
        }
        catch { }
    }

    [STAThread]
    static int Main(string[] args)
    {
        string targetDir = DefaultTargetDir;
        bool createShortcut = false;
        bool registerCom = true;
        bool silent = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "/silent", StringComparison.OrdinalIgnoreCase))
                silent = true;
            else if (string.Equals(a, "--shortcut", StringComparison.OrdinalIgnoreCase)) createShortcut = true;
            else if (string.Equals(a, "--no-shortcut", StringComparison.OrdinalIgnoreCase)) createShortcut = false;
            else if (string.Equals(a, "--no-register", StringComparison.OrdinalIgnoreCase)) registerCom = false;
            else if (string.Equals(a, "--target", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) targetDir = args[++i];
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (silent)
        {
            string err;
            int rc = Run(targetDir, createShortcut, registerCom, false, out err);
            if (rc != 0) Console.Error.WriteLine(err);
            return rc;
        }

        using (Form form = new Form())
        {
            form.Text = "安装 " + AppTitle;
            form.ClientSize = new Size(480, 250);
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.MaximizeBox = false;
            form.StartPosition = FormStartPosition.CenterScreen;

            Label head = new Label();
            head.Text = AppTitle + " · 桌面收纳篮";
            head.Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold);
            head.Location = new Point(24, 20);
            head.AutoSize = true;
            form.Controls.Add(head);

            Label desc = new Label();
            desc.Text = "将把程序安装到当前用户目录（无需管理员权限），并注册资源管理器拖放收纳支持。";
            desc.Font = new Font("Microsoft YaHei UI", 9F);
            desc.Location = new Point(26, 62);
            desc.Size = new Size(430, 40);
            form.Controls.Add(desc);

            Label dirLabel = new Label();
            dirLabel.Text = "安装位置：" + targetDir;
            dirLabel.Font = new Font("Microsoft YaHei UI", 8.5F);
            dirLabel.ForeColor = Color.DimGray;
            dirLabel.Location = new Point(26, 106);
            dirLabel.Size = new Size(430, 34);
            form.Controls.Add(dirLabel);

            CheckBox chkShortcut = new CheckBox();
            chkShortcut.Text = "在桌面创建快捷方式";
            chkShortcut.Checked = createShortcut;
            chkShortcut.Font = new Font("Microsoft YaHei UI", 9F);
            chkShortcut.Location = new Point(26, 142);
            chkShortcut.AutoSize = true;
            form.Controls.Add(chkShortcut);

            Label status = new Label();
            status.Text = "";
            status.Font = new Font("Microsoft YaHei UI", 9F);
            status.Location = new Point(26, 174);
            status.Size = new Size(430, 24);
            form.Controls.Add(status);

            Button btnInstall = new Button();
            btnInstall.Text = "立即安装";
            btnInstall.Size = new Size(130, 36);
            btnInstall.Location = new Point(208, 198);
            btnInstall.DialogResult = DialogResult.None;
            form.Controls.Add(btnInstall);

            Button btnCancel = new Button();
            btnCancel.Text = "取消";
            btnCancel.Size = new Size(110, 36);
            btnCancel.Location = new Point(346, 198);
            form.Controls.Add(btnCancel);

            bool installed = false;
            btnCancel.Click += delegate { if (!installed) form.DialogResult = DialogResult.Cancel; form.Close(); };
            btnInstall.Click += delegate
            {
                btnInstall.Enabled = false;
                btnCancel.Enabled = false;
                chkShortcut.Enabled = false;
                status.ForeColor = Color.DimGray;
                status.Text = "正在安装，请稍候...";
                Application.DoEvents();

                string err;
                int rc = Run(targetDir, chkShortcut.Checked, registerCom, false, out err);
                if (rc != 0)
                {
                    status.ForeColor = Color.Firebrick;
                    status.Text = "安装失败：" + err;
                    btnInstall.Enabled = true;
                    btnCancel.Enabled = true;
                    chkShortcut.Enabled = true;
                    return;
                }

                installed = true;
                status.ForeColor = Color.ForestGreen;
                status.Text = "安装完成！";
                DialogResult r = MessageBox.Show(form, "Prysm Folder 已安装到：\n" + targetDir + "\n\n是否立即运行？", AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (r == DialogResult.Yes)
                {
                    try { Process.Start(new ProcessStartInfo(Path.Combine(targetDir, AppTitle + ".exe")) { UseShellExecute = true }); } catch { }
                }
                form.DialogResult = DialogResult.OK;
                form.Close();
            };

            form.AcceptButton = btnInstall;
            form.CancelButton = btnCancel;
            DialogResult result = form.ShowDialog();
            if (result == DialogResult.OK) return 0;
            return 1223;
        }
    }
}
