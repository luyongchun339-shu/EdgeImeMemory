// Copyright (c) 2026. MIT License. See LICENSE.txt.
// Per-user installer. It does not elevate, install services, or modify browser policies.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace EdgeImeMemory.Installation
{
    internal static class Program
    {
        internal const string HostName = "com.edgeimememory.host";
        internal const string ExpectedId = "bkcgggleanohfompgnmoolndjonjghob";
        internal static readonly string InstallRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EdgeImeMemory");
        internal static readonly string Marker = Path.Combine(InstallRoot, "installed.json");
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool uninstall = Array.IndexOf(args, "--uninstall") >= 0 || Path.GetFileName(Application.ExecutablePath).IndexOf("Uninstall", StringComparison.OrdinalIgnoreCase) >= 0;
            Application.Run(new InstallForm(uninstall));
            return 0;
        }

        internal static string ExtensionId(string key)
        {
            byte[] bytes = Convert.FromBase64String(key);
            byte[] hash;
            using (SHA256 sha = SHA256.Create()) hash = sha.ComputeHash(bytes);
            StringBuilder id = new StringBuilder(32);
            for (int i = 0; i < 16; i++)
            {
                id.Append((char)('a' + (hash[i] >> 4)));
                id.Append((char)('a' + (hash[i] & 15)));
            }
            return id.ToString();
        }

        internal static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("安装文件中含有不支持的链接。");
                string target = Path.Combine(destination, Path.GetFileName(file));
                if (!String.Equals(Path.GetFullPath(file), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) File.Copy(file, target, true);
            }
            foreach (string folder in Directory.GetDirectories(source))
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException("安装目录中含有不支持的链接。");
                CopyDirectory(folder, Path.Combine(destination, Path.GetFileName(folder)));
            }
        }

        internal static RegistryView[] Views()
        {
            return Environment.Is64BitOperatingSystem ? new RegistryView[] { RegistryView.Registry32, RegistryView.Registry64 } : new RegistryView[] { RegistryView.Registry32 };
        }

        internal static void Register(string manifestPath)
        {
            foreach (RegistryView view in Views())
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
                using (RegistryKey key = root.CreateSubKey(@"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName))
                    key.SetValue("", manifestPath, RegistryValueKind.String);
        }

        internal static void CheckOwnership()
        {
            foreach (RegistryView view in Views())
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
                using (RegistryKey key = root.OpenSubKey(@"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName))
                {
                    if (key == null) continue;
                    string value = key.GetValue("") as string;
                    if (!String.IsNullOrEmpty(value) && !IsInside(value, InstallRoot)) throw new IOException("检测到同名后台程序位于其他目录。请先卸载旧版，避免覆盖其他安装。");
                }
        }

        internal static bool IsInside(string file, string folder)
        {
            return Path.GetFullPath(file).StartsWith(Path.GetFullPath(folder).TrimEnd(new char[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        internal static void RemoveRegistration()
        {
            foreach (RegistryView view in Views())
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
                {
                    string name = @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName;
                    using (RegistryKey key = root.OpenSubKey(name))
                    {
                        if (key == null) continue;
                        string value = key.GetValue("") as string;
                        if (String.IsNullOrEmpty(value) || !IsInside(value, InstallRoot)) continue;
                    }
                    root.DeleteSubKeyTree(name, false);
                }
        }

        internal static bool OwnedHostRunning()
        {
            foreach (Process process in Process.GetProcessesByName("EdgeImeMemory.Host"))
            {
                try { if (IsInside(process.MainModule.FileName, InstallRoot)) return true; }
                catch { return true; }
                finally { process.Dispose(); }
            }
            return false;
        }

        // Test the actual Windows process and its redirected native-messaging pipe.
        internal static void CheckNativePipe(string hostPath)
        {
            ProcessStartInfo start = new ProcessStartInfo(hostPath, "chrome-extension://" + ExpectedId + "/ --parent-window=0") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
            };
            using (Process process = Process.Start(start))
            {
                try
                {
                    Task<string> read = Task.Factory.StartNew(delegate {
                        using (BinaryReader reader = new BinaryReader(process.StandardOutput.BaseStream, Encoding.UTF8, true))
                        {
                            int length = reader.ReadInt32();
                            if (length <= 0 || length > 65536) throw new IOException("Invalid native message length.");
                            byte[] body = reader.ReadBytes(length);
                            if (body.Length != length) throw new IOException("Incomplete native message.");
                            return Encoding.UTF8.GetString(body);
                        }
                    });
                    if (!read.Wait(5000)) throw new IOException("后台程序通信自检超时。");
                    Dictionary<string, object> hello = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(read.Result);
                    object type;
                    if (!hello.TryGetValue("type", out type) || !String.Equals(type as string, "hello", StringComparison.Ordinal))
                        throw new IOException("后台程序没有返回连接确认：" + read.Result);
                    process.StandardInput.Close();
                    if (!process.WaitForExit(5000) || process.ExitCode != 0) throw new IOException("后台程序通信自检退出异常。");
                }
                catch (AggregateException error) { throw new IOException("后台程序通信自检失败：" + error.GetBaseException().Message, error); }
                finally { try { if (!process.HasExited) process.Kill(); } catch { } }
            }
        }

        internal static void Install()
        {
            string source = AppDomain.CurrentDomain.BaseDirectory;
            string manifestSource = Path.Combine(source, "extension", "manifest.json");
            string hostSource = Path.Combine(source, "native", "EdgeImeMemory.Host.exe");
            if (!File.Exists(manifestSource) || !File.Exists(hostSource)) throw new IOException("请先将整个 ZIP 压缩包全部解压到一个文件夹，再运行 Install.exe。不要在压缩包内直接运行。");
            JavaScriptSerializer json = new JavaScriptSerializer();
            Dictionary<string, object> extension = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(manifestSource, Encoding.UTF8));
            if (!extension.ContainsKey("key") || ExtensionId((string)extension["key"]) != ExpectedId) throw new IOException("扩展标识与安装程序不一致。请使用同一份完整安装包。");
            CheckOwnership();
            if (OwnedHostRunning()) throw new IOException("后台程序正在运行。请在 edge://extensions 中先停用“网站输入法记忆”，再安装或更新。安装完成后重新启用。");
            Directory.CreateDirectory(InstallRoot);
            CopyDirectory(Path.Combine(source, "extension"), Path.Combine(InstallRoot, "extension"));
            CopyDirectory(Path.Combine(source, "native"), Path.Combine(InstallRoot, "native"));
            string docs = Path.Combine(source, "docs");
            if (Directory.Exists(docs)) CopyDirectory(docs, Path.Combine(InstallRoot, "docs"));
            foreach (string name in new string[] { "README.html", "README.txt", "LICENSE.txt", "THIRD_PARTY_NOTICES.txt", "Uninstall.exe.config" })
            {
                string from = Path.Combine(source, name);
                if (File.Exists(from)) File.Copy(from, Path.Combine(InstallRoot, name), true);
            }
            string uninstaller = Path.Combine(source, "Uninstall.exe");
            if (File.Exists(uninstaller) && !String.Equals(Path.GetFullPath(uninstaller), Path.Combine(InstallRoot, "Uninstall.exe"), StringComparison.OrdinalIgnoreCase)) File.Copy(uninstaller, Path.Combine(InstallRoot, "Uninstall.exe"), true);
            string hostTarget = Path.Combine(InstallRoot, "native", "EdgeImeMemory.Host.exe");
            // Run pure self-tests before writing the browser registration.
            using (Process test = Process.Start(new ProcessStartInfo(hostTarget, "--self-test") { UseShellExecute = false, CreateNoWindow = true }))
            {
                if (!test.WaitForExit(15000)) { try { test.Kill(); } catch { } throw new IOException("后台程序自检超时，尚未注册。请查看安装说明。"); }
                if (test.ExitCode != 0) throw new IOException("后台程序自检没有通过，尚未注册。请查看安装说明。");
            }
            CheckNativePipe(hostTarget);
            string manifestPath = Path.Combine(InstallRoot, HostName + ".json");
            Dictionary<string, object> manifest = new Dictionary<string, object> {
                {"name",HostName}, {"description","Per-website Microsoft Pinyin mode memory for Microsoft Edge"},
                {"path",hostTarget}, {"type","stdio"}, {"allowed_origins",new string[] { "chrome-extension://" + ExpectedId + "/" }}
            };
            File.WriteAllText(manifestPath, json.Serialize(manifest), Utf8);
            File.WriteAllText(Marker, json.Serialize(new Dictionary<string, object> { {"product","EdgeImeMemory"}, {"version","0.1.1"}, {"extensionId",ExpectedId}, {"installedUtc",DateTime.UtcNow.ToString("o")} }), Utf8);
            Register(manifestPath);
        }

        internal static string Uninstall()
        {
            if (!File.Exists(Marker)) throw new IOException("未找到本程序的安装标记。为避免误删其他文件，没有删除该目录。");
            if (OwnedHostRunning()) throw new IOException("请先在 edge://extensions 中移除“网站输入法记忆”扩展，然后再次点击卸载。无需关闭其他应用。");
            RemoveRegistration();
            // Extension removal is a browser action: never edit Edge's profile database.
            List<string> leftovers = new List<string>();
            foreach (string folder in new string[] { "extension", "native", "docs" })
            {
                string path = Path.Combine(InstallRoot, folder);
                if (Directory.Exists(path)) try { Directory.Delete(path, true); } catch { leftovers.Add(path); }
            }
            foreach (string name in new string[] { HostName + ".json", "installed.json", "README.html", "README.txt", "LICENSE.txt", "THIRD_PARTY_NOTICES.txt", "Uninstall.exe", "Uninstall.exe.config" })
            {
                string path = Path.Combine(InstallRoot, name);
                if (File.Exists(path)) try { File.Delete(path); } catch { leftovers.Add(path); }
            }
            try { if (Directory.Exists(InstallRoot) && Directory.GetFileSystemEntries(InstallRoot).Length == 0) Directory.Delete(InstallRoot); } catch { }
            return leftovers.Count == 0 ? "后台程序和注册信息已移除。\r\n\r\n若尚未移除 Edge 扩展，请在扩展管理页面点击“移除”。该操作会清除扩展保存的网站记录。" : "注册信息已移除，后台程序不会再启动。\r\n\r\n以下文件仍在使用，可关闭本窗口后手动删除：\r\n" + String.Join("\r\n", leftovers.ToArray()) + "\r\n\r\n请同时在 Edge 中移除扩展。";
        }

        internal static void OpenEdgeExtensions()
        {
            try { Process.Start(new ProcessStartInfo("msedge.exe", "edge://extensions/") { UseShellExecute = true }); }
            catch { MessageBox.Show("请在 Edge 地址栏输入：edge://extensions/", "打开扩展管理页面", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }
    }

    internal sealed class InstallForm : Form
    {
        private readonly TextBox status;
        private readonly Button action;
        private readonly bool uninstall;

        internal InstallForm(bool uninstallMode)
        {
            uninstall = uninstallMode;
            Text = uninstall ? "卸载 · 网站输入法记忆" : "安装 · 网站输入法记忆";
            ClientSize = new Size(710, 560);
            MinimumSize = new Size(650, 590);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 10F);
            BackColor = Color.FromArgb(246, 248, 252);
            AutoScaleMode = AutoScaleMode.Dpi;
            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(26), ColumnCount = 1, RowCount = 6 };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 75));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
            layout.Controls.Add(new Label { Text = "网站输入法记忆", Font = new Font(Font.FontFamily, 21F, FontStyle.Bold), AutoSize = true, Dock = DockStyle.Fill }, 0, 0);
            layout.Controls.Add(new Label { Text = uninstall ? "先在 Edge 扩展管理页面移除扩展，再卸载后台程序。" : "为 Edge 记住每个网站的微软拼音“中／英”状态。\r\n首次使用需要检查两种状态是否可识别。", AutoSize = true, Dock = DockStyle.Fill }, 0, 1);
            layout.Controls.Add(new Label { Text = "安装位置：" + Program.InstallRoot, AutoEllipsis = true, Dock = DockStyle.Fill }, 0, 2);
            status = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White, Text = uninstall ? "1. 点击下方“打开 Edge 扩展页面”。\r\n2. 移除“网站输入法记忆”扩展。\r\n3. 回到这里点击“卸载后台程序”。" : "1. 点击“安装后台程序”。无需管理员权限。\r\n\r\n2. 在 Edge 扩展页面开启“开发人员模式”，点击“加载解压缩的扩展”，选择安装目录中的 extension 文件夹。\r\n\r\n3. 打开扩展的“首次检查”页面，在输入框中分别切换为中文和英文，完成识别检查。\r\n\r\n开始测试前，请退出 InputTip 和 KeyLayoutAutoSwitch，避免同时切换输入法。" };
            layout.Controls.Add(status, 0, 3);
            FlowLayoutPanel buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(0, 8, 0, 0) };
            action = new Button { Text = uninstall ? "卸载后台程序" : "安装后台程序", AutoSize = true, Height = 36, BackColor = Color.FromArgb(24, 93, 192), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            action.Click += PerformAction;
            Button edge = new Button { Text = "打开 Edge 扩展页面", AutoSize = true, Height = 36 };
            edge.Click += delegate { Program.OpenEdgeExtensions(); };
            Button copy = new Button { Text = "复制扩展目录", AutoSize = true, Height = 36 };
            copy.Click += delegate { try { Clipboard.SetText(Path.Combine(Program.InstallRoot, "extension")); status.AppendText("\r\n\r\n扩展目录已复制。选择文件夹时可粘贴到地址栏。"); } catch (Exception e) { MessageBox.Show(e.Message); } };
            buttons.Controls.Add(action); buttons.Controls.Add(edge); if (!uninstall) buttons.Controls.Add(copy);
            layout.Controls.Add(buttons, 0, 4);
            layout.Controls.Add(new Label { Text = "个人测试版 0.1.1 · 数据仅保存在本机 · 不安装系统服务", AutoSize = true, ForeColor = Color.FromArgb(80, 91, 110), Dock = DockStyle.Fill, Padding = new Padding(0, 10, 0, 0) }, 0, 5);
            Controls.Add(layout);
        }

        private void PerformAction(object sender, EventArgs e)
        {
            action.Enabled = false;
            Cursor = Cursors.WaitCursor;
            try
            {
                if (uninstall) status.Text = Program.Uninstall();
                else
                {
                    Program.Install();
                    status.Text = "后台程序已安装，逻辑与本机通信自检通过。\r\n\r\n下一步：\r\n1. 打开 Edge 扩展页面，开启“开发人员模式”。\r\n2. 点击“加载解压缩的扩展”。\r\n3. 选择以下文件夹：\r\n" + Path.Combine(Program.InstallRoot, "extension") + "\r\n\r\n可点击下方“复制扩展目录”再粘贴。\r\n\r\n加载扩展后，在“首次检查”页面完成中英文识别检查。实际输入法切换效果需要在这台电脑上验证。";
                    action.Text = "已安装";
                }
            }
            catch (Exception error)
            {
                status.Text = "操作没有完成：\r\n\r\n" + error.Message + "\r\n\r\n没有修改 Edge 的安全策略。若电脑由单位管理，请遵循现有软件安装要求。";
                action.Enabled = true;
            }
            finally { Cursor = Cursors.Default; }
        }
    }
}
