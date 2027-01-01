// 触摸设备托盘开关：常驻通知区域，左键弹出面板，可逐个启用/禁用触摸屏、手写笔、触摸板，支持开机自启动。
// 托盘程序以普通权限运行；开关设备由安装时注册的“后台助手”计划任务以最高权限代为执行，只在安装时需要一次管理员授权。
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("TouchToggle")]
[assembly: AssemblyDescription("触摸设备开关与屏幕亮度托盘工具")]
[assembly: AssemblyProduct("TouchToggle")]
[assembly: AssemblyCompany("willlllliams")]
[assembly: AssemblyCopyright("Copyright © 2026 TouchToggle contributors · MIT License")]
[assembly: AssemblyVersion("1.4.0.0")]
[assembly: AssemblyFileVersion("1.4.0.0")]
[assembly: AssemblyInformationalVersion("1.4.0")]

namespace TouchToggle
{
    class TouchDevice
    {
        public string InstanceId;
        public string Kind;
        public string Title;
        public string Detail;
        public bool Enabled;      // 现在是否在工作
        public bool PendingOff;   // 现在仍在工作，但已标记为禁用，重启后关闭（停用时设备被其他程序占用）

        // 用户选择的状态，即开关应该显示的位置
        public bool On { get { return Enabled && !PendingOff; } }

        public string StateText { get { return PendingOff ? "重启后关闭" : Enabled ? "开启" : "关闭"; } }
    }

    // 运行日志。托盘程序写在 %LocalAppData%\TouchToggle，后台助手写在只有管理员可写的 %ProgramData%\TouchToggle；
    // “查看日志”时按时间合并成一个文件。每条一行，以时间开头。File 为 null 时不记录
    static class Log
    {
        const long MaxSize = 512 * 1024;
        static readonly object gate = new object();
        static string file, tag;

        public static string UserDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TouchToggle"); }
        }

        public static string UserFile { get { return Path.Combine(UserDir, "touchtoggle.log"); } }
        static string ViewFile { get { return Path.Combine(UserDir, "log-view.txt"); } }

        public static void Open(string path, string name)
        {
            lock (gate) { file = path; tag = name; }
        }

        public static void Write(string message)
        {
            lock (gate)
            {
                if (file == null) return;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > MaxSize)
                    {
                        File.Delete(file + ".old");
                        File.Move(file, file + ".old");
                    }
                    File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)
                        + "  [" + tag + "] " + OneLine(message) + "\r\n", Encoding.UTF8);
                }
                catch (Exception) { }   // 日志写不进去不应影响功能
            }
        }

        public static void Error(string what, Exception ex) { Write("错误：" + what + "：" + ex); }

        static string OneLine(string s)
        {
            var parts = s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" | ", Array.ConvertAll(parts, p => p.Trim()));
        }

        public static List<string> Merge(params string[] files)
        {
            var lines = new List<KeyValuePair<string, int>>();
            foreach (string f in files)
                foreach (string p in new[] { f + ".old", f })
                {
                    if (!File.Exists(p)) continue;
                    try
                    {
                        // 另一个进程可能正在写
                        using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var r = new StreamReader(fs, Encoding.UTF8))
                            for (string line; (line = r.ReadLine()) != null;)
                                if (line.Length > 0) lines.Add(new KeyValuePair<string, int>(line, lines.Count));
                    }
                    catch (Exception ex) { lines.Add(new KeyValuePair<string, int>("无法读取 " + p + "：" + ex.Message, lines.Count)); }
                }
            // 时间相同的保持原来的先后
            lines.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(Stamp(a.Key), Stamp(b.Key));
                return c != 0 ? c : a.Value.CompareTo(b.Value);
            });
            return lines.ConvertAll(l => l.Key);
        }

        static string Stamp(string line) { return line.Length > 23 ? line.Substring(0, 23) : line; }

        // 合并两份日志并用记事本打开。返回 null 表示成功
        public static string View()
        {
            try
            {
                var lines = Merge(UserFile, Helper.LogFile);
                if (lines.Count == 0) lines.Add("还没有日志");
                Directory.CreateDirectory(UserDir);
                File.WriteAllLines(ViewFile, lines.ToArray(), Encoding.UTF8);
                using (Process.Start(new ProcessStartInfo(Shell.Sys("notepad.exe"), "\"" + ViewFile + "\"") { UseShellExecute = false })) { }
                return null;
            }
            catch (Exception ex)
            {
                Error("打开日志失败", ex);
                return "无法打开日志";
            }
        }

        // 卸载时清除当前用户的日志，之后不再记录
        public static void Clear()
        {
            lock (gate)
            {
                file = null;
                foreach (string f in new[] { UserFile, UserFile + ".old", ViewFile })
                    try { File.Delete(f); } catch (Exception) { }
                try { Directory.Delete(UserDir); } catch (Exception) { }
            }
        }
    }

    static class Devices
    {
        // HID 数字化仪 (Usage Page 0x0D) 的用途编号 → 类型
        static readonly string[][] Kinds =
        {
            new[] { "HID_DEVICE_UP:000D_U:0004", "触摸屏" },
            new[] { "HID_DEVICE_UP:000D_U:0002", "手写笔" },
            new[] { "HID_DEVICE_UP:000D_U:0005", "触摸板" },
        };

        public static readonly string[] KindOrder = { "触摸屏", "手写笔", "触摸板" };

        public static List<TouchDevice> Load()
        {
            var screens = TouchToScreen();
            var list = new List<TouchDevice>();
            using (var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Name, HardwareID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass='HIDClass'"))
            {
                foreach (ManagementObject mo in searcher.Get())
                {
                    var ids = mo["HardwareID"] as string[];
                    if (ids == null) continue;
                    string kind = null;
                    foreach (var k in Kinds)
                        if (Array.IndexOf(ids, k[0]) >= 0) { kind = k[1]; break; }
                    if (kind == null) continue;

                    string id = (string)mo["DeviceID"];
                    string name = (string)mo["Name"] ?? "";
                    object err = mo["ConfigManagerErrorCode"];
                    var d = new TouchDevice
                    {
                        InstanceId = id,
                        Kind = kind,
                        Enabled = err == null || Convert.ToUInt32(err) != 22,   // 22 = 设备已禁用
                    };
                    d.PendingOff = d.Enabled && MarkedDisabled(id);
                    Describe(d, name, screens);
                    list.Add(d);
                }
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Title + a.InstanceId, b.Title + b.InstanceId));
            return list;
        }

        // 停用设备时 Windows 先写下“已禁用”标记，再停止设备；设备被占用时只完成前一步，重启后才真正关闭。
        // 普通权限即可读取
        static bool MarkedDisabled(string id)
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + id))
                {
                    object v = k == null ? null : k.GetValue("ConfigFlags");
                    return v is int && ((int)v & 1) != 0;   // CONFIGFLAG_DISABLED
                }
            }
            catch (Exception) { return false; }
        }

        static void Describe(TouchDevice d, string name, Dictionary<string, string[]> screens)
        {
            // HID\ELAN9009&COL01\5&... → ELAN9009
            string[] parts = d.InstanceId.Split('\\');
            string hw = parts.Length > 1 ? parts[1].Split('&')[0] : d.InstanceId;
            bool generic = name.Length == 0 || name.StartsWith("符合") || name.StartsWith("HID-compliant");

            string[] scr;
            if (screens.TryGetValue(d.InstanceId.ToUpperInvariant(), out scr))
            {
                d.Title = scr[0] + d.Kind;
                d.Detail = hw + " · " + scr[1];
            }
            else if (hw.IndexOf("VHF", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                d.Title = "系统虚拟" + d.Kind;
                d.Detail = "由驱动或软件创建 (VHF)";
            }
            else
            {
                d.Title = generic ? hw + " " + d.Kind : name;
                d.Detail = generic ? "未关联到屏幕" : hw;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplayDevices(string device, uint index, ref DISPLAY_DEVICE dd, uint flags);

        // 屏幕（\\.\DISPLAY1）上的显示器接口路径，如 \\?\DISPLAY#AUOA48F#4&33fd3a7c&0&UID8388688#{guid}
        public static List<string> MonitorPaths(string screenDeviceName)
        {
            var paths = new List<string>();
            var dd = new DISPLAY_DEVICE();
            dd.cb = Marshal.SizeOf(dd);
            for (uint i = 0; EnumDisplayDevices(screenDeviceName, i, ref dd, 1); i++)   // 1 = EDD_GET_DEVICE_INTERFACE_NAME
            {
                if (!string.IsNullOrEmpty(dd.DeviceID)) paths.Add(dd.DeviceID);
                dd.cb = Marshal.SizeOf(dd);
            }
            return paths;
        }

        // 触摸设备实例 ID → { "主屏幕"/"副屏幕", "1920×1080" }，依据“平板电脑设置”里的屏幕校准映射
        static Dictionary<string, string[]> TouchToScreen()
        {
            var monitors = new Dictionary<string, string[]>();
            foreach (Screen sc in Screen.AllScreens)
                foreach (string path in MonitorPaths(sc.DeviceName))
                    monitors[path.ToUpperInvariant()] = new[]
                    {
                        sc.Primary ? "主屏幕" : "副屏幕",
                        sc.Bounds.Width + "×" + sc.Bounds.Height,
                    };

            var result = new Dictionary<string, string[]>();
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Wisp\Pen\Digimon"))
            {
                if (key == null) return result;
                foreach (string valueName in key.GetValueNames())
                {
                    // 20-\\?\HID#ELAN9008&Col01#5&2bed5342&0&0000#{guid} → HID\ELAN9008&COL01\5&2BED5342&0&0000
                    int start = valueName.IndexOf(@"\\?\", StringComparison.Ordinal);
                    int end = valueName.LastIndexOf("#{", StringComparison.Ordinal);
                    if (start < 0 || end <= start) continue;
                    string inst = valueName.Substring(start + 4, end - start - 4).Replace('#', '\\').ToUpperInvariant();
                    string display = (key.GetValue(valueName) as string ?? "").ToUpperInvariant();
                    string[] mon;
                    if (monitors.TryGetValue(display, out mon)) result[inst] = mon;
                }
            }
            return result;
        }

        // 需要管理员权限，只在后台助手中调用。结果写入日志，由托盘程序重新读取设备状态来确认
        public static void SetEnabled(TouchDevice d, bool enable)
        {
            string what = (enable ? "开启 " : "关闭 ") + d.Title + " [" + d.InstanceId + "]";
            if (d.InstanceId.IndexOf('"') >= 0) { Log.Write(what + "：设备 ID 无效"); return; }

            DateTime start = DateTime.UtcNow;
            string output;
            int code = Shell.Run(Shell.Sys("pnputil.exe"),
                (enable ? "/enable-device " : "/disable-device ") + "\"" + d.InstanceId + "\"", out output);
            TouchDevice now = Load().Find(x => x.InstanceId == d.InstanceId);

            // 设备有尚未完成的更改（等待重启）时，pnputil 会拒绝操作，返回值却是 0。改用和设备管理器相同的接口
            if (now != null && now.On != enable)
            {
                int err = ChangeState(d.InstanceId, enable);
                Log.Write(what + "：pnputil 未生效，改用 SetupAPI，返回 " + err);
                now = Load().Find(x => x.InstanceId == d.InstanceId);
            }

            string state = now == null ? "设备已不存在" : now.StateText;
            bool ok = now != null && now.On == enable;
            Log.Write(what + (ok ? "：完成" : "：失败") + "，当前状态：" + state + "，pnputil 返回 " + code + (ok && code == 0 ? "" : "，输出：" + output));
            if (!enable && now != null && now.Enabled)
            {
                string apps = Blocking.Describe(d.InstanceId, start);
                if (apps != null) Log.Write(d.Title + " 正被以下程序占用，无法立即关闭：" + apps);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_PROPCHANGE_PARAMS { public int cbSize, InstallFunction, StateChange, Scope, HwProfile; }

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr hwnd);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string id, IntPtr hwnd, int flags, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiSetClassInstallParamsW(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_PROPCHANGE_PARAMS p, int size);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiCallClassInstaller(int function, IntPtr set, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out int dev, string id, int flags);
        [DllImport("cfgmgr32.dll")] static extern int CM_Get_Parent(out int parent, int dev, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_IDW(int dev, StringBuilder id, int length, int flags);
        [DllImport("cfgmgr32.dll")] static extern int CM_Disable_DevNode(int dev, int flags);
        [DllImport("cfgmgr32.dll")] static extern int CM_Enable_DevNode(int dev, int flags);
        [DllImport("cfgmgr32.dll")] static extern int CM_Reenumerate_DevNode(int dev, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Query_And_Remove_SubTreeW(int dev, out int vetoType, StringBuilder vetoName, int length, int flags);

        // 等设备变为关闭。重新加载时设备会短暂消失，所以多查几次
        static bool IsOff(string id)
        {
            for (int i = 0; i < 4; i++)
            {
                TouchDevice d = Load().Find(x => string.Equals(x.InstanceId, id, StringComparison.OrdinalIgnoreCase));
                if (d != null && !d.Enabled) return true;
                Thread.Sleep(300);
            }
            return false;
        }

        // 强制关闭：结束占用设备的程序，让设备重新加载（已标记禁用的设备重新加载后就不会再启动），最后恢复停止的服务
        public static void ForceOff(TouchDevice d, HashSet<int> confirmed)
        {
            string what = "强制关闭 " + d.Title + " [" + d.InstanceId + "]";
            Log.Write(what + "：开始");
            if (d.On)
            {
                SetEnabled(d, false);
                d = Load().Find(x => x.InstanceId == d.InstanceId) ?? d;
            }
            if (!d.Enabled) return;
            if (!d.PendingOff) { Log.Write(what + "：失败，无法标记为禁用"); return; }

            DateTime start = DateTime.UtcNow;
            var services = new List<string>();
            try
            {
                services = Blocking.Stop(d.InstanceId, confirmed);
                bool ok = StopNow(d.InstanceId);
                Log.Write(what + (ok ? "：完成" : "：失败，重启后仍会关闭"));
                string apps = ok ? null : Blocking.Describe(d.InstanceId, start);
                if (apps != null) Log.Write(d.Title + " 仍被以下程序占用：" + apps);
            }
            finally { Blocking.Restore(services); }
        }

        // 由轻到重依次尝试，成功即停
        static bool StopNow(string id)
        {
            int dev, parent, cr = CM_Locate_DevNodeW(out dev, id, 0);
            if (cr != 0) { Log.Write("找不到设备节点，返回 " + cr); return false; }

            cr = CM_Disable_DevNode(dev, 4 | 8);   // CM_DISABLE_UI_NOT_OK | CM_DISABLE_PERSIST
            bool ok = IsOff(id);
            Log.Write("强制关闭 1/3 直接停用：返回 " + cr + (ok ? "，已关闭" : "，未关闭"));
            if (ok) return true;

            cr = CM_Get_Parent(out parent, dev, 0);
            if (cr != 0) { Log.Write("找不到上级设备，返回 " + cr); return false; }
            int vetoType;
            var veto = new StringBuilder(512);
            cr = CM_Query_And_Remove_SubTreeW(dev, out vetoType, veto, veto.Capacity, 1 | 2);   // CM_REMOVE_UI_NOT_OK | CM_REMOVE_NO_RESTART
            int cr2 = CM_Reenumerate_DevNode(parent, 1);   // CM_REENUMERATE_SYNCHRONOUS
            ok = IsOff(id);
            Log.Write("强制关闭 2/3 重新加载设备：返回 " + cr + " / " + cr2
                + (cr == 0 ? "" : "，被阻止（类型 " + vetoType + "）：" + veto) + (ok ? "，已关闭" : "，未关闭"));
            if (ok) return true;

            // 重新加载整个触摸控制器（同一块屏幕的触摸和手写笔会中断一两秒）。
            // 只在上级是同一硬件时才做，避免影响其他设备
            var pid = new StringBuilder(512);
            if (CM_Get_Device_IDW(parent, pid, pid.Capacity, 0) != 0
                || pid.ToString().ToUpperInvariant().IndexOf(Blocking.Hardware(id), StringComparison.Ordinal) < 0)
            {
                Log.Write("上级设备 " + pid + " 不是同一硬件，不重新加载");
                return false;
            }
            try { cr = CM_Disable_DevNode(parent, 4); }   // 不带 PERSIST：万一没能重新启用，重启电脑也会恢复
            finally
            {
                cr2 = -1;
                for (int i = 0; i < 5 && cr2 != 0; i++)
                {
                    if (i > 0) Thread.Sleep(500);
                    cr2 = CM_Enable_DevNode(parent, 0);
                }
            }
            ok = IsOff(id);
            Log.Write("强制关闭 3/3 重新加载 " + pid + "：返回 " + cr + " / " + cr2 + (ok ? "，已关闭" : "，未关闭"));
            return ok;
        }

        // 返回 0 表示成功，否则为 Win32 错误码
        static int ChangeState(string id, bool enable)
        {
            const int DIF_PROPERTYCHANGE = 0x12;
            IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == new IntPtr(-1)) return Marshal.GetLastWin32Error();
            try
            {
                var data = new SP_DEVINFO_DATA();
                data.cbSize = Marshal.SizeOf(data);
                // cbSize 是开头 SP_CLASSINSTALL_HEADER 的大小；StateChange 1 = DICS_ENABLE、2 = DICS_DISABLE，Scope 1 = DICS_FLAG_GLOBAL
                var p = new SP_PROPCHANGE_PARAMS { cbSize = 8, InstallFunction = DIF_PROPERTYCHANGE, StateChange = enable ? 1 : 2, Scope = 1 };
                if (!SetupDiOpenDeviceInfoW(set, id, IntPtr.Zero, 0, ref data)
                    || !SetupDiSetClassInstallParamsW(set, ref data, ref p, Marshal.SizeOf(p))
                    || !SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref data)) return Marshal.GetLastWin32Error();
                return 0;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
    }

    // 占用触摸设备、使它无法立即关闭的程序
    class Blocker
    {
        public int Pid;
        public string Name;
        public bool Protected;        // Windows 系统程序，不会结束
        public string Service;        // 它所属的服务：先停止服务再结束它，否则服务会马上重新启动它；完成后恢复服务
        public int ServicePid;
        public string AppId;          // 应用商店应用的 ID，完成后用它重新打开

        public bool Restores { get { return Service != null || AppId != null; } }
    }

    static class Blocking
    {
        class Veto { public int Pid; public string Path, Instance; }

        class Proc { public int Pid, Parent; public string Name, Path, Created; }

        // HID\ELAN9008&COL01\5&... → ELAN9008，同一块屏幕的触摸、手写笔等设备相同
        public static string Hardware(string id)
        {
            string[] parts = id.Split('\\');
            return Regex.Replace(parts.Length > 1 ? parts[1] : id, "&(MI|COL).*", "", RegexOptions.IgnoreCase).ToUpperInvariant();
        }

        // Windows 每次因设备被占用而停用失败时，都会在系统日志里记下占用它的程序（Kernel-PnP 事件 225）
        static List<Veto> Vetoes(DateTime sinceUtc)
        {
            var list = new List<Veto>();
            try
            {
                string q = "*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP'] and EventID=225 and TimeCreated[@SystemTime>='"
                    + sinceUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture) + "']]]";
                using (var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, q)))
                    for (EventRecord e; (e = reader.ReadEvent()) != null;)
                        using (e)
                        {
                            // ProcessId, ProcessNameLength, ProcessName, DeviceInstanceLength, DeviceInstance
                            if (e.Properties.Count < 5) continue;
                            list.Add(new Veto
                            {
                                Pid = Convert.ToInt32(e.Properties[0].Value),
                                Path = e.Properties[2].Value as string ?? "",
                                Instance = e.Properties[4].Value as string ?? "",
                            });
                        }
            }
            catch (Exception ex) { Log.Error("读取系统日志失败", ex); }
            return list;
        }

        // 某个时间之后阻止停用该设备的程序，用于日志；没有则为 null
        public static string Describe(string id, DateTime sinceUtc)
        {
            var apps = new List<string>();
            foreach (var v in Vetoes(sinceUtc))
            {
                if (!string.Equals(v.Instance, id, StringComparison.OrdinalIgnoreCase)) continue;
                string app = FileName(v.Path) + " (PID " + v.Pid + ")";
                if (!apps.Contains(app)) apps.Add(app);
            }
            return apps.Count == 0 ? null : string.Join("、", apps.ToArray());
        }

        static string FileName(string path) { return path.Substring(path.LastIndexOf('\\') + 1); }

        // 去掉盘符或 \Device\HarddiskVolumeN，便于比较
        static string Tail(string path)
        {
            return Regex.Replace(path, @"^(\\Device\\HarddiskVolume\d+|[A-Za-z]:)", "", RegexOptions.IgnoreCase);
        }

        // Windows 目录下的都算系统程序；厂商驱动自带的程序放在 DriverStore 里，不算
        static bool IsSystem(string tail)
        {
            string win = Tail(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) + "\\";
            return tail.StartsWith(win, StringComparison.OrdinalIgnoreCase)
                && !tail.StartsWith(win + @"System32\DriverStore\", StringComparison.OrdinalIgnoreCase);
        }

        // 开机以来占用过这块屏幕、并且现在仍在运行的程序。
        // 程序可能重新启动过（PID 变了），所以按程序文件查找，不按 PID
        public static List<Blocker> Find(string id)
        {
            string hw = Hardware(id);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var boot = DateTime.UtcNow.AddSeconds(-(double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
            foreach (var v in Vetoes(boot))
                if (v.Path.Length > 0 && Hardware(v.Instance) == hw) paths.Add(Tail(v.Path));

            var found = new List<Blocker>();
            if (paths.Count == 0) return found;

            var procs = Processes();
            var services = Services();
            foreach (var p in procs.Values)
                foreach (string path in paths)
                {
                    if (!string.Equals(p.Name, FileName(path), StringComparison.OrdinalIgnoreCase)) continue;
                    // 普通权限读不到高权限进程的路径，只能比较文件名；助手以 SYSTEM 运行，会比较完整路径
                    if (!string.IsNullOrEmpty(p.Path) && !string.Equals(Tail(p.Path), path, StringComparison.OrdinalIgnoreCase)) continue;
                    var b = new Blocker { Pid = p.Pid, Name = p.Name, Protected = IsSystem(path) };
                    Proc parent;
                    string[] svc;
                    if (services.TryGetValue(p.Pid, out svc)) { b.Service = svc[0]; b.ServicePid = p.Pid; }
                    else if (procs.TryGetValue(p.Parent, out parent) && string.CompareOrdinal(parent.Created, p.Created) <= 0
                             && services.TryGetValue(parent.Pid, out svc)) { b.Service = svc[0]; b.ServicePid = parent.Pid; }
                    found.Add(b);
                    break;
                }
            found.Sort((x, y) => string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase));
            return found;
        }

        static Dictionary<int, Proc> Processes()
        {
            var result = new Dictionary<int, Proc>();
            using (var s = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, Name, ExecutablePath, CreationDate FROM Win32_Process"))
                foreach (ManagementObject mo in s.Get())
                {
                    var p = new Proc
                    {
                        Pid = Convert.ToInt32(mo["ProcessId"]),
                        Parent = Convert.ToInt32(mo["ParentProcessId"]),
                        Name = mo["Name"] as string ?? "",
                        Path = mo["ExecutablePath"] as string,
                        Created = mo["CreationDate"] as string ?? "",
                    };
                    result[p.Pid] = p;
                }
            return result;
        }

        // 可以停止的第三方服务：PID → { 服务名, 程序路径（不含盘符） }。排除系统服务和共用一个进程的服务
        static Dictionary<int, string[]> Services()
        {
            var result = new Dictionary<int, string[]>();
            var shared = new HashSet<int>();
            using (var s = new ManagementObjectSearcher("SELECT Name, ProcessId, PathName FROM Win32_Service WHERE ProcessId <> 0 AND AcceptStop = TRUE"))
                foreach (ManagementObject mo in s.Get())
                {
                    int pid = Convert.ToInt32(mo["ProcessId"]);
                    string path = Tail((mo["PathName"] as string ?? "").TrimStart('"'));
                    if (result.ContainsKey(pid)) { shared.Add(pid); continue; }
                    if (IsSystem(path)) continue;
                    int exe = path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                    result[pid] = new[] { (string)mo["Name"], exe < 0 ? path : path.Substring(0, exe + 4) };
                }
            foreach (int pid in shared) result.Remove(pid);
            return result;
        }

        // ---- 以下只在后台助手中调用 ----

        // 结束占用设备的程序。只结束用户在面板上确认过的（confirmed 是进程 ID），且助手自己也查到它占用了设备。
        // 返回停止了的服务，完成后要用 Restore 恢复
        public static List<string> Stop(string id, HashSet<int> confirmed)
        {
            var stopped = new List<string>();
            foreach (var b in Find(id))
            {
                string name = b.Name + " (PID " + b.Pid + ")";
                if (b.Protected) { Log.Write(name + " 是系统程序，不结束"); continue; }
                if (!confirmed.Contains(b.Pid)) { Log.Write(name + " 未经用户确认，不结束"); continue; }
                if (b.Service != null && !stopped.Contains(b.Service))
                {
                    stopped.Add(b.Service);   // 先记下，即使停止时出错也会尝试恢复
                    StopService(b.Service, b.ServicePid);
                }
                Kill(b.Pid, b.Name);
            }
            return stopped;
        }

        static void StopService(string service, int pid)
        {
            // 服务启动的同目录下的子进程也要结束，否则恢复服务后会有两份
            var children = new List<Proc>();
            try
            {
                var procs = Processes();
                Proc self;
                if (procs.TryGetValue(pid, out self) && !string.IsNullOrEmpty(self.Path))
                    foreach (var p in procs.Values)
                        if (p.Parent == pid && !string.IsNullOrEmpty(p.Path) && string.CompareOrdinal(self.Created, p.Created) <= 0
                            && Helper.SamePath(Path.GetDirectoryName(p.Path), Path.GetDirectoryName(self.Path))) children.Add(p);

                using (var sc = new ServiceController(service))
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                    Log.Write("已停止服务 " + service);
                }
            }
            catch (Exception ex) { Log.Error("停止服务 " + service + " 失败", ex); return; }
            foreach (var p in children) Kill(p.Pid, p.Name);
        }

        // 已经要求结束的进程。占用设备的程序往往也是服务的子进程，会被找到两次；
        // 对正在退出的进程再次 Kill 会报“拒绝访问”
        static readonly HashSet<int> killed = new HashSet<int>();

        static void Kill(int pid, string name)
        {
            if (killed.Contains(pid)) return;
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    // 防止 PID 已被别的程序重新使用
                    if (!string.Equals(p.ProcessName + ".exe", name, StringComparison.OrdinalIgnoreCase)) return;
                    p.Kill();
                    killed.Add(pid);
                    bool ok = p.WaitForExit(15000);   // 华硕的程序要 5 秒以上才能完全退出
                    Log.Write((ok ? "已结束 " : "15 秒后仍未退出：") + name + " (PID " + pid + ")");
                }
            }
            catch (ArgumentException) { }   // 已经退出
            catch (Exception ex) { Log.Error("结束 " + name + " 失败", ex); }
        }

        public static void Restore(List<string> services)
        {
            foreach (string service in services)
                try
                {
                    using (var sc = new ServiceController(service))
                    {
                        if (sc.Status == ServiceControllerStatus.Running) continue;
                        if (sc.Status == ServiceControllerStatus.StopPending) sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                        Log.Write("已恢复服务 " + service);
                    }
                }
                catch (Exception ex) { Log.Error("恢复服务 " + service + " 失败，重启电脑后会自动启动", ex); }
        }

        // ---- 以下在托盘程序中调用，以用户身份重新打开应用 ----

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern int GetApplicationUserModelId(IntPtr process, ref int length, StringBuilder id);

        public static void FindAppIds(List<Blocker> list)
        {
            foreach (var b in list)
            {
                IntPtr h = OpenProcess(0x1000, false, b.Pid);   // PROCESS_QUERY_LIMITED_INFORMATION
                if (h == IntPtr.Zero) continue;
                try
                {
                    int len = 512;
                    var sb = new StringBuilder(len);
                    if (GetApplicationUserModelId(h, ref len, sb) == 0) b.AppId = sb.ToString();
                }
                finally { CloseHandle(h); }
            }
        }

        // 重新打开被结束的应用。先等几秒，它可能已由恢复的服务启动
        public static void Reopen(List<Blocker> list)
        {
            var apps = list.FindAll(b => b.AppId != null && !b.Protected);
            for (int i = 0; i < 12 && apps.Exists(b => !Running(b.Name)); i++) Thread.Sleep(500);
            foreach (var b in apps)
            {
                if (Running(b.Name)) { Log.Write(b.Name + " 正在运行"); continue; }
                try
                {
                    string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    using (Process.Start(new ProcessStartInfo(explorer, "\"shell:AppsFolder\\" + b.AppId + "\"") { UseShellExecute = false })) { }
                    Log.Write("已重新打开 " + b.Name);
                }
                catch (Exception ex) { Log.Error("重新打开 " + b.Name + " 失败", ex); }
            }
        }

        static bool Running(string name)
        {
            var list = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name));
            foreach (var p in list) p.Dispose();
            return list.Length > 0;
        }
    }

    static class Shell
    {
        // 系统程序一律用 System32 下的完整路径，避免从程序所在目录或 PATH 中加载同名程序
        public static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }

        [DllImport("kernel32.dll")] static extern int GetOEMCP();

        public static int Run(string exe, string args, out string output)
        {
            // 命令行工具按系统 OEM 代码页输出（中文系统为 936）
            Encoding oem;
            try { oem = Encoding.GetEncoding(GetOEMCP()); }
            catch (Exception) { oem = Encoding.Default; }
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = oem,
                StandardErrorEncoding = oem,
            };
            using (var p = Process.Start(psi))
            {
                // 两个管道都异步读取，超时才能真正生效
                var buf = new StringBuilder();
                DataReceivedEventHandler collect = (o, e) => { if (e.Data != null) lock (buf) buf.AppendLine(e.Data); };
                p.OutputDataReceived += collect;
                p.ErrorDataReceived += collect;
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(30000))
                {
                    try { p.Kill(); } catch (Exception) { }
                    output = "";
                    return -1;
                }
                p.WaitForExit();
                lock (buf) output = buf.ToString();
                return p.ExitCode;
            }
        }
    }

    // 后台助手：安装时注册一个以 SYSTEM 身份运行、只允许当前用户按需启动的计划任务。
    // 托盘程序把请求写入 %ProgramData%\TouchToggle\queue\*.req（目录由安装程序创建，仅 SYSTEM、管理员和该用户可访问），
    // 再启动任务。助手对队列只读不写、不删，避免被符号链接利用；托盘程序轮询设备状态确认结果后自行删除请求。
    static class Helper
    {
        public const string TaskName = "TouchToggle-Helper";
        const string LegacyTaskName = "TouchToggle";   // 旧版本用于开机自启动的计划任务
        static readonly object requestLock = new object();

        public static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TouchToggle"); }
        }

        public static string InstalledExe { get { return Path.Combine(InstallDir, "TouchToggle.exe"); } }

        static string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TouchToggle");

        static string QueueDir { get { return Path.Combine(DataDir, "queue"); } }

        // 助手写回的状态（ScreenPad 亮度）。所在目录只有 SYSTEM 和管理员可写，用户只读
        static string StateFile { get { return Path.Combine(DataDir, "state.txt"); } }

        // 已经处理过的请求文件名，保证同一个请求不会执行两次
        static string DoneFile { get { return Path.Combine(DataDir, "done.txt"); } }

        public static string LogFile { get { return Path.Combine(DataDir, "helper.log"); } }

        // 从别处运行的新版本与已安装的后台助手不同，需要重新安装（更新）
        public static bool NeedsUpdate()
        {
            if (RunningInstalled || !File.Exists(InstalledExe)) return false;
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    byte[] a, b;
                    using (var f = File.OpenRead(Application.ExecutablePath)) a = sha.ComputeHash(f);
                    using (var f = File.OpenRead(InstalledExe)) b = sha.ComputeHash(f);
                    return Convert.ToBase64String(a) != Convert.ToBase64String(b);
                }
            }
            catch (Exception) { return false; }
        }

        public static bool SamePath(string a, string b)
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }

        public static bool RunningInstalled { get { return SamePath(Application.ExecutablePath, InstalledExe); } }

        // 用安装程序（Inno Setup）安装时生成的卸载程序；用面板安装时为 null
        public static string SetupUninstaller
        {
            get
            {
                string p = Path.Combine(InstallDir, "unins000.exe");
                return File.Exists(p) ? p : null;
            }
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
        static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);

        static string SessionInfo(int sessionId, int infoClass)
        {
            IntPtr buf;
            int bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out buf, out bytes)) return null;
            try { return Marshal.PtrToStringUni(buf); }
            finally { WTSFreeMemory(buf); }
        }

        // 当前会话里登录的用户（域\用户名）。UAC 用另一个管理员账户授权时，进程身份是那个管理员，
        // 但应当把权限授予实际坐在电脑前的用户
        public static string SessionUser()
        {
            int session = Process.GetCurrentProcess().SessionId;
            string user = SessionInfo(session, 5);     // WTSUserName
            string domain = SessionInfo(session, 7);   // WTSDomainName
            if (string.IsNullOrEmpty(user)) return Environment.UserDomainName + "\\" + Environment.UserName;
            return string.IsNullOrEmpty(domain) ? user : domain + "\\" + user;
        }

        public static bool IsInstalled()
        {
            string o;
            return File.Exists(InstalledExe) && Directory.Exists(QueueDir)
                && Shell.Run(Shell.Sys("schtasks.exe"), "/query /tn " + TaskName, out o) == 0;
        }

        // ---- 托盘程序（普通权限）一侧 ----

        public static string Install()
        {
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            return Elevate(Application.ExecutablePath, "--install \"" + user + "\"", "安装");
        }

        public static string Uninstall()
        {
            string exe = File.Exists(InstalledExe) ? InstalledExe : Application.ExecutablePath;
            return Elevate(exe, "--uninstall", "卸载");
        }

        static string Elevate(string exe, string args, string what)
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas" };
            try
            {
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit();
                    return p.ExitCode == 0 ? null : what + "失败 (" + p.ExitCode + ")";
                }
            }
            catch (Win32Exception) { return "已取消" + what; }
        }

        // 写入请求文件，返回路径。顺便清除以前残留的请求（程序在等待结果时退出就会留下），
        // 所有请求都会在两分钟内结束等待，更早的一定是残留
        static string Submit(string content)
        {
            try
            {
                foreach (var f in new DirectoryInfo(QueueDir).GetFiles("*.req"))
                    if (DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromMinutes(2))
                    {
                        f.Delete();
                        Log.Write("已清除残留的请求 " + f.Name);
                    }
            }
            catch (Exception ex) { Log.Error("清除残留请求失败", ex); }

            string req = Path.Combine(QueueDir, Guid.NewGuid().ToString("N") + ".req");
            File.WriteAllText(req, content, Encoding.UTF8);
            return req;
        }

        // 同一时间只发出一个请求，助手按顺序处理，不会出现先后颠倒
        public static string Request(List<TouchDevice> targets, bool on)
        {
            string what = (on ? "开启 " : "关闭 ") + string.Join("、", targets.ConvertAll(d => d.Title).ToArray());
            Log.Write("请求" + what);
            var sb = new StringBuilder();
            foreach (var d in targets) sb.AppendLine((on ? "1 " : "0 ") + d.InstanceId);
            // 停用过程中“重启后关闭”可能只是一瞬间的中间状态，要等助手处理完才算数
            string err = SendRequest(sb.ToString(), targets, 25000, (d, finished) => finished ? d.On == on : d.Enabled == on && !d.PendingOff);
            Log.Write("请求" + what + (err == null ? "：已完成" : "：" + err));
            return err;
        }

        // 强制关闭一个设备。blockers 是用户在面板上确认过要结束的程序
        public static string ForceOff(TouchDevice target, List<Blocker> blockers)
        {
            string names = string.Join("、", blockers.ConvertAll(b => b.Name + " (PID " + b.Pid + ")").ToArray());
            Log.Write("请求强制关闭 " + target.Title + "，用户已确认结束：" + (names.Length == 0 ? "（无）" : names));
            string content = "F " + target.InstanceId + "|" + string.Join(",", blockers.ConvertAll(b => b.Pid.ToString()).ToArray()) + "\r\n";
            // 即使设备已经关闭，也要等助手恢复完服务
            string err = SendRequest(content, new List<TouchDevice> { target }, 100000, (d, finished) => finished && !d.Enabled);
            Log.Write("请求强制关闭 " + target.Title + (err == null ? "：已完成" : "：" + err));
            return err;
        }

        // done(设备, 助手是否已处理完) 判断一个设备是否已达到目标
        static string SendRequest(string content, List<TouchDevice> targets, int timeout, Func<TouchDevice, bool, bool> done)
        {
            lock (requestLock)
            {
                DateTime start = DateTime.UtcNow;
                string req;
                try { req = Submit(content); }
                catch (Exception ex) { Log.Error("写入请求失败", ex); return "无法提交请求，请重新安装后台助手"; }

                try
                {
                    string o;
                    int code = Shell.Run(Shell.Sys("schtasks.exe"), "/run /tn " + TaskName, out o);
                    if (code != 0)
                    {
                        Log.Write("启动后台助手失败，schtasks 返回 " + code + "，输出：" + o);
                        return "无法启动后台助手，请重新安装";
                    }

                    // 轮询设备状态，直到全部生效或超时。助手处理完会更新 state.txt
                    var pending = new List<TouchDevice>(targets);
                    var sw = Stopwatch.StartNew();
                    long finishedAt = -1;
                    while (sw.ElapsedMilliseconds < timeout)
                    {
                        Thread.Sleep(250);
                        var fi = new FileInfo(StateFile);
                        bool finished = fi.Exists && fi.LastWriteTimeUtc >= start;
                        var now = Devices.Load();
                        pending = targets.FindAll(d =>
                        {
                            TouchDevice cur = now.Find(x => x.InstanceId == d.InstanceId);
                            return cur != null && !done(cur, finished);
                        });
                        if (pending.Count == 0) return null;
                        if (!finished) continue;
                        // 助手已处理完，再留一点时间让设备完成启动
                        if (finishedAt < 0) finishedAt = sw.ElapsedMilliseconds;
                        if (sw.ElapsedMilliseconds - finishedAt > 1500) break;
                    }
                    return string.Join("、", pending.ConvertAll(d => d.Title).ToArray()) + "：操作失败，详见日志";
                }
                finally
                {
                    try { File.Delete(req); } catch (Exception) { }
                }
            }
        }

        // 设置 ScreenPad 背光原始值（20-255），raw < 0 表示只查询。
        // 返回助手读到的当前值；-1 = 没有 ScreenPad；-2 = 助手不可用或超时
        public static int ScreenPad(int raw)
        {
            lock (requestLock)
            {
                DateTime start = DateTime.UtcNow;
                string req;
                try { req = Submit(raw < 0 ? "Q\r\n" : "B " + raw + "\r\n"); }
                catch (Exception ex) { Log.Error("写入请求失败", ex); return -2; }
                try
                {
                    string o;
                    int code = Shell.Run(Shell.Sys("schtasks.exe"), "/run /tn " + TaskName, out o);
                    if (code != 0)
                    {
                        Log.Write("启动后台助手失败，schtasks 返回 " + code + "，输出：" + o);
                        return -2;
                    }
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 8000)
                    {
                        Thread.Sleep(80);
                        var fi = new FileInfo(StateFile);
                        if (!fi.Exists || fi.LastWriteTimeUtc < start) continue;
                        int v = ReadState();
                        if (v != -2) return v;
                    }
                    Log.Write("后台助手 8 秒内没有返回 ScreenPad 亮度");
                    return -2;
                }
                finally
                {
                    try { File.Delete(req); } catch (Exception) { }
                }
            }
        }

        static int ReadState()
        {
            try
            {
                string t = File.ReadAllText(StateFile, Encoding.ASCII).Trim();
                int v;
                if (t.StartsWith("screenpad=") && int.TryParse(t.Substring(10), out v)) return v;
            }
            catch (Exception) { }
            return -2;
        }

        static bool IsLink(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

        // ---- 管理员一侧 ----

        public static int DoInstall(string user)
        {
            try
            {
                var sid = (SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier));

                Directory.CreateDirectory(InstallDir);
                foreach (string f in Directory.GetFiles(InstallDir, "*.old"))
                    try { File.Delete(f); } catch (Exception) { }
                if (!RunningInstalled)
                {
                    try { File.Copy(Application.ExecutablePath, InstalledExe, true); }
                    catch (IOException)
                    {
                        // 旧版本正在运行时无法覆盖，但可以改名
                        File.Move(InstalledExe, InstalledExe + "." + Guid.NewGuid().ToString("N") + ".old");
                        File.Copy(Application.ExecutablePath, InstalledExe, true);
                    }
                }

                CreateDataDir(sid);
                Log.Open(LogFile, "助手");   // 目录重建之后才能确定它可信

                // 任务以 SYSTEM 运行（不继承用户环境变量）；只授予该用户读取和运行任务的权限
                string xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
                    "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
                    "  <RegistrationInfo><Description>TouchToggle 后台助手：按托盘程序的请求启用/禁用触摸设备、调节 ScreenPad 亮度</Description>" +
                    "<SecurityDescriptor>D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;GRGX;;;" + sid.Value + ")</SecurityDescriptor></RegistrationInfo>\n" +
                    "  <Principals><Principal id=\"Author\"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\n" +
                    "  <Settings><MultipleInstancesPolicy>Queue</MultipleInstancesPolicy><AllowStartOnDemand>true</AllowStartOnDemand>" +
                    "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                    "<ExecutionTimeLimit>PT5M</ExecutionTimeLimit><Hidden>true</Hidden><Priority>5</Priority></Settings>\n" +
                    "  <Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(InstalledExe) + "</Command>" +
                    "<Arguments>--helper</Arguments></Exec></Actions>\n" +
                    "</Task>\n";
                // 写在只有管理员可写的安装目录里，避免注册前被篡改
                string tmp = Path.Combine(InstallDir, "task.xml");
                File.WriteAllText(tmp, xml, Encoding.Unicode);
                string o;
                int code;
                try { code = Shell.Run(Shell.Sys("schtasks.exe"), "/create /tn " + TaskName + " /xml \"" + tmp + "\" /f", out o); }
                finally { File.Delete(tmp); }
                if (code != 0)
                {
                    Log.Write("注册计划任务失败，schtasks 返回 " + code + "，输出：" + o);
                    return 2;
                }

                Shell.Run(Shell.Sys("schtasks.exe"), "/delete /tn " + LegacyTaskName + " /f", out o);
                Log.Write("后台助手已安装，版本 " + Application.ProductVersion);
                return 0;
            }
            catch (Exception ex) { Log.Error("安装后台助手失败", ex); return 1; }
        }

        // %ProgramData%\TouchToggle：SYSTEM 和管理员完全控制，该用户只读；queue 子目录该用户可修改
        static void CreateDataDir(SecurityIdentifier user)
        {
            // ProgramData 下普通用户也能建目录，若已存在（可能被抢先创建或是联接），删掉重建，确保所有者是管理员
            if (Directory.Exists(DataDir))
            {
                if (IsLink(DataDir)) Directory.Delete(DataDir);
                else Directory.Delete(DataDir, true);
            }

            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            var top = new DirectorySecurity();
            top.SetAccessRuleProtection(true, false);
            top.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            top.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            top.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            top.SetOwner(admins);
            Directory.CreateDirectory(DataDir, top);

            var queue = new DirectorySecurity();
            queue.SetAccessRuleProtection(true, false);
            queue.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            queue.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            queue.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
            queue.SetOwner(admins);
            Directory.CreateDirectory(QueueDir, queue);
        }

        // keepFiles：由安装程序的卸载程序调用时为 true，程序文件交给它删除
        public static int DoUninstall(bool keepFiles)
        {
            string o;
            Shell.Run(Shell.Sys("schtasks.exe"), "/delete /tn " + TaskName + " /f", out o);
            Shell.Run(Shell.Sys("schtasks.exe"), "/delete /tn " + LegacyTaskName + " /f", out o);
            try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch (Exception) { }
            if (keepFiles) return 0;
            // 等托盘程序退出后再删除安装目录
            var psi = new ProcessStartInfo(Shell.Sys("cmd.exe"),
                "/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"" + InstallDir + "\"")
            { UseShellExecute = false, CreateNoWindow = true };
            Process.Start(psi);
            return 0;
        }

        // 由计划任务以 SYSTEM 身份启动：执行队列中的请求。对队列只读；只接受当前枚举到的触摸类设备；
        // 忽略两分钟前的旧请求，处理过的请求记在 done.txt 里，不会因为文件残留而重复执行。请求格式（每行一条）：
        //   1 <设备实例ID> / 0 <设备实例ID>   启用 / 禁用触摸设备
        //   F <设备实例ID>|<PID>,<PID>        强制关闭，竖线后是用户确认过可以结束的程序
        //   B <20-255>                        设置 ScreenPad 背光
        //   Q                                 只查询 ScreenPad 背光
        // 处理完后把 ScreenPad 背光写入 state.txt（管理员所有的目录）。
        public static int Serve()
        {
            string dir = QueueDir;
            if (!Directory.Exists(dir) || IsLink(dir) || IsLink(DataDir)) return 0;
            Log.Open(LogFile, "助手");
            List<TouchDevice> devices = null;
            var files = new List<FileInfo>(new DirectoryInfo(dir).GetFiles("*.req"));
            files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            files = TakeNew(files);
            foreach (var f in files)
            {
                try
                {
                    if ((f.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromMinutes(2)) continue;
                    foreach (string line in File.ReadAllLines(f.FullName, Encoding.UTF8))
                    {
                        int raw;
                        if (line.StartsWith("B ") && int.TryParse(line.Substring(2).Trim(), out raw))
                        {
                            try { Atk.SetScreenPad(raw); } catch (Exception ex) { Log.Error("设置 ScreenPad 亮度失败", ex); }
                            continue;
                        }
                        if (line.Length < 3 || "01F".IndexOf(line[0]) < 0 || line[1] != ' ') continue;
                        string id = line.Substring(2).Trim();
                        HashSet<int> confirmed = null;
                        if (line[0] == 'F')
                        {
                            confirmed = new HashSet<int>();
                            int bar = id.LastIndexOf('|'), n;
                            if (bar < 0) continue;
                            foreach (string s in id.Substring(bar + 1).Split(','))
                                if (int.TryParse(s, out n)) confirmed.Add(n);
                            id = id.Substring(0, bar);
                        }
                        if (devices == null) devices = Devices.Load();
                        TouchDevice d = devices.Find(x => string.Equals(x.InstanceId, id, StringComparison.OrdinalIgnoreCase));
                        if (d == null) { Log.Write("忽略请求，找不到触摸设备：" + id); continue; }
                        if (confirmed != null) { Devices.ForceOff(d, confirmed); devices = null; }   // 设备已重新加载，下一条重新枚举
                        else if (d.On != (line[0] == '1')) Devices.SetEnabled(d, line[0] == '1');
                    }
                }
                catch (Exception ex) { Log.Error("处理请求失败", ex); }
            }

            try
            {
                int sp = -1;
                try { sp = Atk.GetScreenPad(); } catch (Exception) { }
                string tmp = Path.Combine(DataDir, "state.tmp");
                File.WriteAllText(tmp, "screenpad=" + sp, Encoding.ASCII);
                if (File.Exists(StateFile)) File.Replace(tmp, StateFile, null);
                else File.Move(tmp, StateFile);
            }
            catch (Exception ex) { Log.Error("写入状态失败", ex); }
            return 0;
        }

        // 去掉已经处理过的请求，并在执行前先记下这一批。记录只保留仍在队列里的文件名，不会越来越长
        static List<FileInfo> TakeNew(List<FileInfo> files)
        {
            var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { if (File.Exists(DoneFile)) done.UnionWith(File.ReadAllLines(DoneFile, Encoding.UTF8)); }
            catch (Exception ex) { Log.Error("读取请求记录失败", ex); }
            var fresh = files.FindAll(f => !done.Contains(f.Name));
            try { File.WriteAllLines(DoneFile, files.ConvertAll(f => f.Name).ToArray(), Encoding.UTF8); }
            catch (Exception ex) { Log.Error("写入请求记录失败", ex); }
            return fresh;
        }
    }

    // 开机自启动写在当前用户的 Run 键，无需管理员
    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "TouchToggle";

        public static bool IsEnabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(ValueName) != null;
        }

        public static string Set(bool on, string exe = null)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (!on) { k.DeleteValue(ValueName, false); return null; }
                    if (exe == null) exe = File.Exists(Helper.InstalledExe) ? Helper.InstalledExe : Application.ExecutablePath;
                    k.SetValue(ValueName, "\"" + exe + "\"");
                    return null;
                }
            }
            catch (Exception) { return on ? "开启开机自启动失败" : "关闭开机自启动失败"; }
        }
    }

    enum BrightnessKind { Wmi, Ddc, ScreenPad }

    class Display
    {
        public string Key, Name, Detail;
        public BrightnessKind Kind;
        public int Value = -1;          // 0-100，界面上显示的值
        public string WmiInstance;      // Wmi
        public string DeviceName;       // Ddc：\\.\DISPLAY2
        public int PhysicalIndex;       // Ddc：同一个 HMONITOR 下的第几个物理显示器
        public uint DdcMin, DdcMax;

        // 以下由 lock(this) 保护：界面线程写 Pending，后台线程把它应用到硬件
        public int Pending, Applied;
        public bool Applying;
    }

    // 屏幕亮度，参考 Monitorian：
    //   笔记本内置屏 → WMI (WmiMonitorBrightness)，普通权限即可
    //   外接显示器   → DDC/CI (dxva2)，普通权限即可
    //   华硕 ScreenPad → ASUS ATK ACPI WMI，需要管理员，由后台助手代为执行
    static class Brightness
    {
        // ScreenPad 背光原始值范围。低于 20 时背光实际已不可见（与 Linux asus-wmi 驱动一致）
        public const int ScreenPadMin = 20, ScreenPadMax = 255;

        public static int FromScreenPadRaw(int raw)
        {
            return Math.Max(0, Math.Min(100, (int)Math.Round((raw - ScreenPadMin) * 100.0 / (ScreenPadMax - ScreenPadMin))));
        }

        public static int ToScreenPadRaw(int value)
        {
            return ScreenPadMin + (int)Math.Round(value * (ScreenPadMax - ScreenPadMin) / 100.0);
        }

        // screenPadRaw：后台助手读到的 ScreenPad 背光值，-1 表示没有 ScreenPad 或未知
        public static List<Display> Load(int screenPadRaw)
        {
            var wmi = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness"))
                    foreach (ManagementObject mo in s.Get())
                        wmi[(string)mo["InstanceName"]] = Convert.ToInt32(mo["CurrentBrightness"]);
            }
            catch (Exception) { }   // 没有支持亮度的屏幕时 WMI 会报“不支持”

            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, UserFriendlyName FROM WmiMonitorID"))
                    foreach (ManagementObject mo in s.Get())
                    {
                        var chars = mo["UserFriendlyName"] as ushort[];
                        if (chars == null) continue;
                        var sb = new StringBuilder();
                        foreach (ushort c in chars) if (c != 0) sb.Append((char)c);
                        if (sb.Length > 0) names[(string)mo["InstanceName"]] = sb.ToString();
                    }
            }
            catch (Exception) { }

            var screens = new List<Screen>(Screen.AllScreens);
            screens.Sort((a, b) => a.Primary != b.Primary ? (a.Primary ? -1 : 1)
                                 : a.Bounds.Y != b.Bounds.Y ? a.Bounds.Y.CompareTo(b.Bounds.Y) : a.Bounds.X.CompareTo(b.Bounds.X));

            var list = new List<Display>();
            var rest = new List<KeyValuePair<Screen, string>>();   // 不支持 WMI 亮度的屏幕及其 WMI 实例名
            foreach (Screen sc in screens)
            {
                foreach (string path in Devices.MonitorPaths(sc.DeviceName))
                {
                    string inst = ToWmiInstance(path);
                    int v;
                    if (inst != null && wmi.TryGetValue(inst, out v))
                        list.Add(new Display
                        {
                            Key = "wmi:" + inst, Kind = BrightnessKind.Wmi, WmiInstance = inst, Value = v,
                            Name = sc.Primary ? "主屏幕" : NameOf(inst, names),
                            Detail = Res(sc) + " · 系统",
                        });
                    else rest.Add(new KeyValuePair<Screen, string>(sc, inst));
                }
            }

            // DDC/CI：外接显示器
            var noDdc = new List<KeyValuePair<Screen, string>>(rest);
            if (rest.Count > 0)
            {
                ForEachPhysical((dev, index, h) =>
                {
                    var hit = rest.Find(p => string.Equals(p.Key.DeviceName, dev, StringComparison.OrdinalIgnoreCase));
                    if (hit.Key == null) return;
                    uint min, cur, max;
                    if (!GetMonitorBrightness(h, out min, out cur, out max) || max <= min) return;
                    noDdc.RemoveAll(p => p.Key == hit.Key);
                    list.Add(new Display
                    {
                        Key = "ddc:" + dev + "#" + index, Kind = BrightnessKind.Ddc, DeviceName = dev, PhysicalIndex = index,
                        DdcMin = min, DdcMax = max, Value = (int)Math.Round((cur - min) * 100.0 / (max - min)),
                        Name = hit.Key.Primary ? "主屏幕" : NameOf(hit.Value, names),
                        Detail = Res(hit.Key) + " · DDC/CI",
                    });
                });
            }

            // ScreenPad：剩下的屏幕中优先选超宽的那块（ScreenPad Plus 为 1920×515）
            if (screenPadRaw >= 0 && noDdc.Count > 0)
            {
                noDdc.Sort((a, b) => Ratio(b.Key).CompareTo(Ratio(a.Key)));
                var sp = noDdc[0];
                if (noDdc.Count == 1 || Ratio(sp.Key) >= 3)
                    list.Add(new Display
                    {
                        Key = "screenpad", Kind = BrightnessKind.ScreenPad, Value = FromScreenPadRaw(screenPadRaw),
                        Name = "ScreenPad 副屏", Detail = Res(sp.Key) + " · 华硕",
                    });
            }

            foreach (var d in list) { d.Pending = d.Value; d.Applied = d.Value; }
            return list;
        }

        // 返回是否成功；在后台线程调用
        public static bool Set(Display d, int value)
        {
            value = Math.Max(0, Math.Min(100, value));
            switch (d.Kind)
            {
                case BrightnessKind.Wmi:
                    using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods"))
                        foreach (ManagementObject mo in s.Get())
                            if (string.Equals((string)mo["InstanceName"], d.WmiInstance, StringComparison.OrdinalIgnoreCase))
                            {
                                mo.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)value });
                                return true;
                            }
                    return false;

                case BrightnessKind.Ddc:
                    bool ok = false;
                    ForEachPhysical((dev, index, h) =>
                    {
                        if (index == d.PhysicalIndex && string.Equals(dev, d.DeviceName, StringComparison.OrdinalIgnoreCase))
                            ok = SetMonitorBrightness(h, (uint)(d.DdcMin + Math.Round((d.DdcMax - d.DdcMin) * value / 100.0)));
                    });
                    return ok;

                default:
                    return Helper.ScreenPad(ToScreenPadRaw(value)) >= 0;
            }
        }

        // \\?\DISPLAY#AUOA48F#4&33fd3a7c&0&UID8388688#{guid} → DISPLAY\AUOA48F\4&33fd3a7c&0&UID8388688_0
        static string ToWmiInstance(string path)
        {
            int start = path.IndexOf(@"\\?\", StringComparison.Ordinal);
            int end = path.LastIndexOf("#{", StringComparison.Ordinal);
            if (start < 0 || end <= start) return null;
            return path.Substring(start + 4, end - start - 4).Replace('#', '\\') + "_0";
        }

        static string NameOf(string inst, Dictionary<string, string> names)
        {
            string n;
            return inst != null && names.TryGetValue(inst, out n) ? n : "显示器";
        }

        static string Res(Screen sc) { return sc.Bounds.Width + "×" + sc.Bounds.Height; }

        static double Ratio(Screen sc) { return (double)sc.Bounds.Width / Math.Max(1, sc.Bounds.Height); }

        // ---- DDC/CI ----

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PHYSICAL_MONITOR
        {
            public IntPtr Handle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor, rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }

        delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);

        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);
        [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);
        [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);
        [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint count, PHYSICAL_MONITOR[] monitors);
        [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
        [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr h, uint value);

        // 依次打开每个物理显示器的句柄交给 f，用完立即释放
        static void ForEachPhysical(Action<string, int, IntPtr> f)
        {
            var monitors = new List<IntPtr>();
            MonitorEnumProc proc = (h, dc, r, data) => { monitors.Add(h); return true; };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            GC.KeepAlive(proc);

            foreach (IntPtr hMon in monitors)
            {
                var info = new MONITORINFOEX();
                info.cbSize = Marshal.SizeOf(info);
                uint n;
                if (!GetMonitorInfo(hMon, ref info) || !GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out n) || n == 0) continue;
                var arr = new PHYSICAL_MONITOR[n];
                if (!GetPhysicalMonitorsFromHMONITOR(hMon, n, arr)) continue;
                try
                {
                    for (int i = 0; i < n; i++) f(info.szDevice, i, arr[i].Handle);
                }
                finally { DestroyPhysicalMonitors(n, arr); }
            }
        }
    }

    // 华硕 ATK ACPI WMI（需要管理员），设备号与 Linux asus-wmi 驱动一致
    static class Atk
    {
        const uint ScreenPadLight = 0x00050032;

        static ManagementObject Instance()
        {
            using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM AsusAtkWmi_WMNB"))
                foreach (ManagementObject mo in s.Get()) return mo;
            return null;
        }

        // 返回 ScreenPad 背光原始值 0-255；没有 ScreenPad 返回 -1
        public static int GetScreenPad()
        {
            var mo = Instance();
            if (mo == null) return -1;
            var args = mo.GetMethodParameters("DSTS");
            args["Device_ID"] = ScreenPadLight;
            uint status = Convert.ToUInt32(mo.InvokeMethod("DSTS", args, null)["device_status"]);
            if ((status & 0x00010000) == 0) return -1;   // 0x10000 = 设备存在
            return (int)(status & 0xFF);
        }

        public static void SetScreenPad(int raw)
        {
            var mo = Instance();
            if (mo == null) return;
            var args = mo.GetMethodParameters("DEVS");
            args["Device_ID"] = ScreenPadLight;
            args["Control_status"] = (uint)Math.Max(Brightness.ScreenPadMin, Math.Min(Brightness.ScreenPadMax, raw));
            mo.InvokeMethod("DEVS", args, null);
        }
    }

    // 跟随系统深色/浅色模式与强调色
    class Theme
    {
        public bool Dark;
        public Color Bg, Card, Hover, Text, Sub, Divider, Border, IconOff, ToggleOff, KnobOn, Footer, Accent, AccentSoft, ErrBg, ErrText;

        public static Theme Current(bool? forceDark)
        {
            bool dark = true;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("SystemUsesLightTheme");
                    if (v is int) dark = (int)v == 0;
                }
            }
            catch (Exception) { }
            if (forceDark.HasValue) dark = forceDark.Value;

            var t = new Theme { Dark = dark };
            if (dark)
            {
                t.Bg = Rgb(32, 32, 32); t.Card = Rgb(43, 43, 43); t.Hover = Rgb(52, 52, 52);
                t.Text = Rgb(255, 255, 255); t.Sub = Rgb(160, 160, 160); t.Divider = Rgb(30, 30, 30);
                t.Border = Rgb(64, 64, 64); t.IconOff = Rgb(58, 58, 58); t.ToggleOff = Rgb(205, 205, 205);
                t.KnobOn = Rgb(0, 0, 0); t.Footer = Rgb(28, 28, 28);
                t.ErrBg = Rgb(68, 39, 38); t.ErrText = Rgb(255, 153, 164);
            }
            else
            {
                t.Bg = Rgb(243, 243, 243); t.Card = Rgb(255, 255, 255); t.Hover = Rgb(245, 245, 245);
                t.Text = Rgb(27, 27, 27); t.Sub = Rgb(96, 96, 96); t.Divider = Rgb(234, 234, 234);
                t.Border = Rgb(214, 214, 214); t.IconOff = Rgb(236, 236, 236); t.ToggleOff = Rgb(135, 135, 135);
                t.KnobOn = Rgb(255, 255, 255); t.Footer = Rgb(236, 236, 236);
                t.ErrBg = Rgb(253, 231, 233); t.ErrText = Rgb(196, 43, 28);
            }
            t.Accent = ReadAccent(dark);
            t.AccentSoft = Blend(t.Card, t.Accent, dark ? 0.22f : 0.14f);
            return t;
        }

        static Color ReadAccent(bool dark)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent"))
                {
                    var p = k == null ? null : k.GetValue("AccentPalette") as byte[];
                    if (p != null && p.Length >= 32)
                    {
                        int i = dark ? 1 : 4;   // 深色用 Light2，浅色用 Dark1，和系统开关一致
                        return Rgb(p[i * 4], p[i * 4 + 1], p[i * 4 + 2]);
                    }
                }
            }
            catch (Exception) { }
            return dark ? Rgb(96, 205, 255) : Rgb(0, 95, 184);
        }

        public static Color Rgb(int r, int g, int b) { return Color.FromArgb(r, g, b); }

        public static Color Blend(Color a, Color b, float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }
    }

    class Item
    {
        public RectangleF R;
        public bool Hover;
        public Action Click;
    }

    class RowItem : Item
    {
        public string Key, Glyph, Title, Detail;
        public bool On, Busy, Last, NoToggle, Pending;
        public float Anim;
        public bool Seen;
        public TouchDevice Device;
    }

    class LinkItem : Item
    {
        public string Glyph, Text;
        public bool Accent, Filled;
    }

    class SliderItem : Item
    {
        public Display D;
        public RectangleF Track;   // 可拖动区域
        public bool Last;
    }

    // 仿 Windows 快速设置的弹出面板，全部自绘
    class Flyout : Form
    {
        [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);

        const string GlyphTouch = "\uE7C9", GlyphPen = "\uEDC6", GlyphTouchpad = "\uEFA5", GlyphShield = "\uEA18",
                     GlyphRefresh = "\uE72C", GlyphPower = "\uE7E8", GlyphStartup = "\uE7B5",
                     GlyphBrightness = "\uE706", GlyphLink = "\uE71B", GlyphLog = "\uE7C3";
        const string SettingsKey = @"Software\TouchToggle";

        public event Action<List<TouchDevice>> DevicesChanged;
        public event Action Installed;
        public event Action Uninstalled;
        public event Action<string> Notify;   // 面板已收起时，用托盘气泡告知结果

        Theme T;
        float s = 1;
        Font fTitle, fSub, fRow, fSmall, fSection, fGlyph, fGlyphSmall;

        List<TouchDevice> devices = new List<TouchDevice>();
        List<Display> displays = new List<Display>();
        int screenPadRaw = -1;
        bool autoStart, installed = true, needsUpdate, installing, unison;
        string error;
        SliderItem dragging;
        readonly LinkItem unisonBtn = new LinkItem { Glyph = GlyphLink, Text = "联动" };
        readonly Dictionary<string, RowItem> rows = new Dictionary<string, RowItem>();
        readonly List<RowItem> drawRows = new List<RowItem>();
        readonly List<SliderItem> sliders = new List<SliderItem>();
        readonly List<Item> clickables = new List<Item>();
        readonly List<KeyValuePair<RectangleF, string>> sections = new List<KeyValuePair<RectangleF, string>>();
        readonly List<RectangleF> cards = new List<RectangleF>();
        readonly LinkItem refreshBtn = new LinkItem { Glyph = GlyphRefresh };
        readonly LinkItem exitBtn = new LinkItem { Glyph = GlyphPower, Text = "退出" };
        readonly LinkItem logBtn = new LinkItem { Glyph = GlyphLog, Text = "日志" };
        readonly LinkItem installBtn = new LinkItem { Text = "立即安装", Filled = true };
        readonly LinkItem uninstallBtn = new LinkItem { Text = "卸载" };
        // 强制关闭前的二次确认：要关闭的设备和占用它的程序。forceTarget 为 null 时不显示
        TouchDevice forceTarget;
        List<Blocker> forceBlockers = new List<Blocker>();
        bool forcing;
        readonly LinkItem forceBtn = new LinkItem { Text = "强制关闭", Filled = true };
        readonly LinkItem forceCancelBtn = new LinkItem { Text = "取消" };
        RectangleF errorRect, installRect, forceRect, footerRect, viewRect;
        Item hovered;
        float scroll, scrollMax;
        Size layoutSize;         // 布局算出的尺寸（窗口可能被系统限制得比它小，截图按它来画）
        public bool Unbounded;   // 截图用：不限制高度，不滚动

        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 15 };
        Point anchor;
        float slide;        // 弹出时的上滑距离（逻辑像素）
        DateTime hiddenAt = DateTime.MinValue;

        public Flyout()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Text = "触摸设备";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            refreshBtn.Click = () => { error = null; Reload(); };
            exitBtn.Click = () => Application.Exit();
            logBtn.Click = () => { error = Log.View(); LayoutItems(); };
            installBtn.Click = Install;
            uninstallBtn.Click = Uninstall;
            forceBtn.Click = ForceOff;
            forceCancelBtn.Click = () => { forceTarget = null; LayoutItems(); };
            unison = ReadSetting("Unison") == 1;
            unisonBtn.Click = () =>
            {
                unison = !unison;
                WriteSetting("Unison", unison ? 1 : 0);
                LayoutItems();
            };
            anim.Tick += (o, e) => Animate();
            ApplyTheme(null, 1);
            CreateHandle();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= 0x20000;   // CS_DROPSHADOW
                cp.ExStyle |= 0x80;         // WS_EX_TOOLWINDOW：不出现在 Alt+Tab
                return cp;
            }
        }

        public void ApplyTheme(bool? forceDark, float scale)
        {
            T = Theme.Current(forceDark);
            s = scale;
            string ui = "Microsoft YaHei UI";
            Font[] old = { fTitle, fSub, fRow, fSmall, fSection, fGlyph, fGlyphSmall };
            fTitle = new Font(ui, 15 * s, FontStyle.Bold, GraphicsUnit.Pixel);
            fSub = new Font(ui, 12 * s, GraphicsUnit.Pixel);
            fRow = new Font(ui, 14 * s, GraphicsUnit.Pixel);
            fSmall = new Font(ui, 12 * s, GraphicsUnit.Pixel);
            fSection = new Font(ui, 12 * s, FontStyle.Bold, GraphicsUnit.Pixel);
            fGlyph = new Font("Segoe MDL2 Assets", 16 * s, GraphicsUnit.Pixel);
            fGlyphSmall = new Font("Segoe MDL2 Assets", 14 * s, GraphicsUnit.Pixel);
            foreach (var f in old) if (f != null) f.Dispose();
            BackColor = T.Bg;
            LayoutItems();
        }

        float S(float v) { return v * s; }

        // ---------- 数据 ----------

        public void Reload() { Reload(true); }

        // full 为 false 时只刷新触摸设备（用于后台定时刷新托盘图标）；
        // 为 true 时还会查询安装状态、屏幕亮度，并让后台助手读取 ScreenPad 亮度
        public void Reload(bool full)
        {
            List<TouchDevice> list = null;
            List<Display> disp = null;
            bool auto = autoStart, inst = installed, update = needsUpdate;
            int sp = screenPadRaw;
            Background(() =>
            {
                list = Devices.Load();
                auto = AutoStart.IsEnabled();
                if (!full) return;
                inst = Helper.IsInstalled();
                update = inst && Helper.NeedsUpdate();
                disp = Brightness.Load(sp);
            }, () =>
            {
                if (list == null) error = "读取设备列表失败";
                else SetDevices(list);
                autoStart = auto;
                installed = inst;
                needsUpdate = update;
                if (disp != null) MergeDisplays(disp);
                LayoutItems();
                if (full && installed && !needsUpdate) RefreshScreenPad();
            });
        }

        // ScreenPad 亮度只能由后台助手读取，单独异步进行，不拖慢面板打开
        void RefreshScreenPad()
        {
            int raw = -2;
            List<Display> disp = null;
            Background(() =>
            {
                raw = Helper.ScreenPad(-1);
                if (raw != -2) disp = Brightness.Load(raw);
            }, () =>
            {
                if (raw == -2) return;
                screenPadRaw = raw;
                MergeDisplays(disp);
                LayoutItems();
            });
        }

        // 用新读到的列表更新显示器；正在拖动或正在写入的保留界面上的值，避免滑块跳回去
        void MergeDisplays(List<Display> fresh)
        {
            var merged = new List<Display>();
            foreach (var f in fresh)
            {
                var old = displays.Find(d => d.Key == f.Key);
                if (old == null) { merged.Add(f); continue; }
                old.Name = f.Name;
                old.Detail = f.Detail;
                old.DeviceName = f.DeviceName;
                old.PhysicalIndex = f.PhysicalIndex;
                old.DdcMin = f.DdcMin;
                old.DdcMax = f.DdcMax;
                lock (old)
                {
                    bool busy = old.Applying || (dragging != null && dragging.D == old);
                    if (!busy) { old.Value = f.Value; old.Pending = f.Value; old.Applied = f.Value; }
                }
                merged.Add(old);
            }
            displays = merged;
        }

        // 界面上改了亮度：立即更新显示，硬件写入在后台合并进行（拖动时只写最新值）
        void SetBrightness(Display d, int value)
        {
            value = Math.Max(0, Math.Min(100, value));
            if (d.Value < 0 || value == d.Value) return;
            d.Value = value;
            lock (d)
            {
                d.Pending = value;
                if (d.Applying) return;
                d.Applying = true;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool failed = false;
                while (true)
                {
                    int target;
                    lock (d)
                    {
                        if (d.Pending == d.Applied) { d.Applying = false; break; }
                        target = d.Pending;
                    }
                    bool ok = false;
                    try { ok = Brightness.Set(d, target); }
                    catch (Exception ex) { Log.Error("调节亮度出错", ex); }
                    if (!ok) { failed = true; Log.Write(d.Name + "：亮度调到 " + target + " 失败"); }
                    lock (d) d.Applied = target;
                }
                if (failed)
                    Post(() =>
                    {
                        error = d.Kind == BrightnessKind.ScreenPad && !installed ? "调节 ScreenPad 亮度需要先安装后台助手" : d.Name + "：调节亮度失败";
                        LayoutItems();
                    });
            });
        }

        // 拖动一个滑块；开启联动时其他屏幕按相同幅度一起变化
        void ChangeBrightness(SliderItem s, int value)
        {
            int delta = Math.Max(0, Math.Min(100, value)) - s.D.Value;
            if (delta == 0) return;
            if (unison)
                foreach (var d in displays)
                    if (d != s.D) SetBrightness(d, d.Value + delta);
            SetBrightness(s.D, s.D.Value + delta);
            Invalidate();
        }

        // 在后台线程执行 work，再回到界面线程执行 done；异常不会让程序崩溃，程序退出后不再回调
        void Background(Action work, Action done)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { work(); }
                catch (Exception ex) { Log.Error("后台操作出错", ex); }
                Post(done);
            });
        }

        void Post(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (InvalidOperationException) { }   // 程序正在退出
        }

        static int ReadSetting(string name)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    object v = k == null ? null : k.GetValue(name);
                    return v is int ? (int)v : 0;
                }
            }
            catch (Exception) { return 0; }
        }

        static void WriteSetting(string name, int value)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey)) k.SetValue(name, value, RegistryValueKind.DWord);
            }
            catch (Exception) { }
        }

        // 截图模式用：同步加载，不检查是否需要更新（截图程序本身总是与已安装的版本不同）
        public void LoadNow()
        {
            SetDevices(Devices.Load());
            autoStart = AutoStart.IsEnabled();
            installed = Helper.IsInstalled();
            MergeDisplays(Brightness.Load(installed ? Helper.ScreenPad(-1) : -1));
            LayoutItems();
            foreach (var r in rows.Values) r.Anim = r.On ? 1 : 0;   // 截图不播放动画，直接停在最终位置
        }

        void SetDevices(List<TouchDevice> list)
        {
            LogChanges(devices, list);
            devices = list;
            if (DevicesChanged != null) DevicesChanged(list);
        }

        // 记录设备状态的每次变化，包括不是由本程序引起的
        static void LogChanges(List<TouchDevice> before, List<TouchDevice> after)
        {
            foreach (var d in after)
            {
                var old = before.Find(x => x.InstanceId == d.InstanceId);
                if (old == null) Log.Write("发现设备 " + d.Title + " [" + d.InstanceId + "]：" + d.StateText);
                else if (old.StateText != d.StateText) Log.Write("状态变化 " + d.Title + " [" + d.InstanceId + "]：" + old.StateText + " → " + d.StateText);
            }
            foreach (var d in before)
                if (!after.Exists(x => x.InstanceId == d.InstanceId)) Log.Write("设备消失 " + d.Title + " [" + d.InstanceId + "]");
        }

        void Run(List<RowItem> targets, bool on)
        {
            if (!installed)
            {
                error = "请先点击上方的“立即安装”";
                LayoutItems();
                return;
            }
            var todo = targets.FindAll(r => !r.Busy && r.On != on);
            if (todo.Count == 0) return;
            foreach (var r in todo) { r.On = on; r.Busy = true; }
            anim.Start();
            Invalidate();

            var list = todo.ConvertAll(r => r.Device);
            string err = "操作失败";
            List<TouchDevice> fresh = null;
            Background(() =>
            {
                err = Helper.Request(list, on);
                fresh = Devices.Load();
            }, () =>
            {
                foreach (var r in todo) r.Busy = false;
                error = err;
                if (fresh != null) SetDevices(fresh);
                LayoutItems();
                anim.Start();
            });
        }

        // 第一步：查出占用设备的程序，显示确认卡片
        void AskForce(TouchDevice d)
        {
            if (forcing) return;
            forcing = true;
            error = null;
            List<Blocker> found = null;
            Background(() =>
            {
                var list = Blocking.Find(d.InstanceId);
                Blocking.FindAppIds(list);
                found = list;
            }, () =>
            {
                forcing = false;
                if (found == null) error = "无法查询占用设备的程序，详见日志";
                else { forceTarget = d; forceBlockers = found; }
                scroll = 0;
                LayoutItems();
            });
        }

        // 第二步：用户确认后执行
        void ForceOff()
        {
            var d = forceTarget;
            RowItem row;
            if (d == null || forcing || !rows.TryGetValue(d.InstanceId, out row) || row.Busy) return;
            var blockers = forceBlockers.FindAll(b => !b.Protected);
            forceTarget = null;
            forcing = true;
            row.Busy = true;
            LayoutItems();
            anim.Start();

            string err = "强制关闭失败，详见日志";
            List<TouchDevice> fresh = null;
            Background(() =>
            {
                err = Helper.ForceOff(d, blockers);
                fresh = Devices.Load();
            }, () =>
            {
                forcing = false;
                row.Busy = false;
                error = err;
                if (fresh != null) SetDevices(fresh);
                LayoutItems();
                anim.Start();
                if (!Visible && Notify != null) Notify(err ?? d.Title + "已关闭");
                Background(() => Blocking.Reopen(blockers), () => { });
            });
        }

        // 确认卡片上的清单：占用设备的程序，以及会一起停止的服务
        static List<string> ForceLines(List<Blocker> blockers)
        {
            var lines = new List<string>();
            foreach (var b in blockers)
                lines.Add(b.Name + " · " + (b.Protected ? "系统程序，不会结束" : b.Restores ? "稍后自动恢复" : "需要自己重新打开"));
            foreach (var b in blockers)
            {
                string line = "服务 " + b.Service + " · 稍后自动恢复";
                if (b.Service != null && !b.Protected && !lines.Contains(line)) lines.Add(line);
            }
            return lines;
        }

        void ToggleAutoStart(RowItem r)
        {
            bool on = !r.On;
            error = AutoStart.Set(on);
            autoStart = AutoStart.IsEnabled();
            LayoutItems();
            anim.Start();
        }

        void Install()
        {
            if (installing) return;
            installing = true;
            installBtn.Text = "等待授权…";
            Invalidate();
            string err = "安装失败";
            Background(() => err = Helper.Install(), () =>
            {
                installing = false;
                installBtn.Text = "立即安装";
                error = err;
                // 成功时 Installed 可能会让程序换到安装目录重新启动，之后不再刷新
                if (err == null && Installed != null) Installed();
                else Reload();
            });
        }

        void Uninstall()
        {
            if (installing) return;
            // 用安装程序安装的：交给正式的卸载程序（它会自己请求管理员权限并关闭本程序）
            string uninstaller = Helper.SetupUninstaller;
            if (uninstaller != null)
            {
                HideFlyout();
                try { Process.Start(new ProcessStartInfo(uninstaller) { UseShellExecute = true }); }
                catch (Exception) { error = "无法启动卸载程序"; }
                return;
            }
            installing = true;
            string err = "卸载失败";
            Background(() => err = Helper.Uninstall(), () =>
            {
                installing = false;
                error = err;
                if (err == null && Uninstalled != null) Uninstalled();
                if (!IsDisposed) Reload();
            });
        }

        // ---------- 布局 ----------

        RowItem GetRow(string key)
        {
            RowItem r;
            if (!rows.TryGetValue(key, out r))
            {
                r = new RowItem { Key = key };
                rows[key] = r;
            }
            return r;
        }

        // 新出现的行直接停在当前状态，不播放开关动画
        static void Settle(RowItem r)
        {
            if (!r.Seen) { r.Anim = r.On ? 1 : 0; r.Seen = true; }
        }

        void LayoutItems()
        {
            float W = S(360), pad = S(12), rowH = S(62);
            clickables.Clear(); drawRows.Clear(); sections.Clear(); cards.Clear();
            float y = S(18);

            refreshBtn.R = new RectangleF(W - S(16) - S(34), y + S(2), S(34), S(34));
            clickables.Add(refreshBtn);
            y += S(52);

            // 标题和底栏固定，中间内容超出屏幕高度时可滚动；中间部分的坐标直接减去滚动量
            float viewTop = y;
            y -= scroll;

            if (error != null)
            {
                errorRect = new RectangleF(pad, y, W - 2 * pad, S(40));
                y += S(50);
            }
            else errorRect = RectangleF.Empty;

            if (!installed || needsUpdate)
            {
                installRect = new RectangleF(pad, y, W - 2 * pad, S(120));
                installBtn.R = new RectangleF(installRect.Right - S(16) - S(104), installRect.Bottom - S(16) - S(32), S(104), S(32));
                if (!installing) installBtn.Text = needsUpdate ? "立即更新" : "立即安装";
                clickables.Add(installBtn);
                y += installRect.Height + S(16);
            }
            else installRect = RectangleF.Empty;

            // 强制关闭的确认卡片。设备已不是“重启后关闭”时自动收起
            if (forceTarget != null && !devices.Exists(d => d.InstanceId == forceTarget.InstanceId && d.PendingOff)) forceTarget = null;
            if (forceTarget != null)
            {
                forceRect = new RectangleF(pad, y, W - 2 * pad, S(138) + ForceLines(forceBlockers).Count * S(20));
                float by = forceRect.Bottom - S(16) - S(32);
                forceBtn.R = new RectangleF(forceRect.Right - S(16) - S(92), by, S(92), S(32));
                forceCancelBtn.R = new RectangleF(forceBtn.R.X - S(8) - S(64), by, S(64), S(32));
                clickables.Add(forceBtn);
                clickables.Add(forceCancelBtn);
                y += forceRect.Height + S(16);
            }
            else forceRect = RectangleF.Empty;

            // 亮度
            sliders.Clear();
            if (displays.Count > 0)
            {
                var sec = new RectangleF(S(20), y, W - S(40), S(22));
                sections.Add(new KeyValuePair<RectangleF, string>(sec, "亮度"));
                if (displays.Count > 1)
                {
                    unisonBtn.Accent = unison;
                    unisonBtn.R = new RectangleF(sec.Right - S(68), sec.Y - S(4), S(72), S(28));
                    clickables.Add(unisonBtn);
                }
                y += S(26);
                float sliderH = S(70);
                cards.Add(new RectangleF(pad, y, W - 2 * pad, displays.Count * sliderH));
                for (int i = 0; i < displays.Count; i++)
                {
                    var R = new RectangleF(pad, y + i * sliderH, W - 2 * pad, sliderH);
                    var item = new SliderItem
                    {
                        D = displays[i],
                        R = R,
                        Track = new RectangleF(R.X + S(52), R.Y + S(36), R.Width - S(52) - S(16), S(26)),
                        Last = i == displays.Count - 1,
                    };
                    if (dragging != null && dragging.D == item.D) dragging = item;
                    sliders.Add(item);
                    clickables.Add(item);
                }
                y += displays.Count * sliderH + S(16);
            }

            var live = new HashSet<string>();
            foreach (string kind in Devices.KindOrder)
            {
                var group = devices.FindAll(d => d.Kind == kind);
                if (group.Count == 0) continue;

                var sec = new RectangleF(S(20), y, W - S(40), S(22));
                sections.Add(new KeyValuePair<RectangleF, string>(sec, kind));
                var groupRows = new List<RowItem>();
                y += S(26);

                var card = new RectangleF(pad, y, W - 2 * pad, group.Count * rowH);
                cards.Add(card);
                for (int i = 0; i < group.Count; i++)
                {
                    var d = group[i];
                    var r = GetRow(d.InstanceId);
                    live.Add(r.Key);
                    if (!r.Busy) r.On = d.On;
                    Settle(r);
                    r.Device = d;
                    r.Title = d.Title;
                    r.Pending = d.PendingOff;
                    r.Detail = d.PendingOff ? "重启后关闭" : d.Detail;
                    r.Glyph = kind == "触摸屏" ? GlyphTouch : kind == "手写笔" ? GlyphPen : GlyphTouchpad;
                    r.Last = i == group.Count - 1;
                    r.R = new RectangleF(card.X, y + i * rowH, card.Width, rowH);
                    var row = r;
                    r.Click = () => Run(new List<RowItem> { row }, !row.On);
                    if (d.PendingOff && !r.Busy && installed && !needsUpdate)
                    {
                        // 加在这一行之前，点击时优先命中
                        var force = new LinkItem { Text = "强制关闭", Accent = true };
                        force.R = new RectangleF(r.R.Right - S(16) - S(40) - S(8) - S(72), r.R.Y + (rowH - S(30)) / 2, S(72), S(30));
                        force.Click = () => AskForce(d);
                        clickables.Add(force);
                    }
                    clickables.Add(r);
                    drawRows.Add(r);
                    groupRows.Add(r);
                }

                if (group.Count > 1)
                {
                    bool anyOn = group.Exists(d => d.On);
                    var all = new LinkItem { Text = anyOn ? "全部关闭" : "全部开启", Accent = true };
                    all.R = new RectangleF(sec.Right - S(76), sec.Y - S(4), S(80), S(28));
                    all.Click = () => Run(groupRows, !anyOn);
                    clickables.Add(all);
                }
                y += card.Height + S(16);
            }

            if (devices.Count == 0)
            {
                sections.Add(new KeyValuePair<RectangleF, string>(new RectangleF(S(20), y, W - S(40), S(22)), "设备"));
                y += S(26);
                cards.Add(new RectangleF(pad, y, W - 2 * pad, rowH));
                sections.Add(new KeyValuePair<RectangleF, string>(new RectangleF(pad + S(16), y, W - 2 * pad, rowH), "\0未检测到触摸设备"));
                y += rowH + S(16);
            }

            // 设置
            sections.Add(new KeyValuePair<RectangleF, string>(new RectangleF(S(20), y, W - S(40), S(22)), "设置"));
            y += S(26);
            var setCard = new RectangleF(pad, y, W - 2 * pad, (installed ? 2 : 1) * rowH);
            cards.Add(setCard);

            var auto = GetRow("::autostart");
            live.Add(auto.Key);
            auto.On = autoStart;
            Settle(auto);
            auto.Title = "开机自启动";
            auto.Detail = "登录 Windows 后自动在托盘运行";
            auto.Glyph = GlyphStartup;
            auto.Last = !installed;
            auto.R = new RectangleF(setCard.X, y, setCard.Width, rowH);
            auto.Click = () => ToggleAutoStart(auto);
            clickables.Add(auto);
            drawRows.Add(auto);

            if (installed)
            {
                var helper = GetRow("::helper");
                live.Add(helper.Key);
                helper.On = true;
                helper.NoToggle = true;
                Settle(helper);
                helper.Title = "后台助手";
                bool viaSetup = Helper.SetupUninstaller != null;
                helper.Detail = needsUpdate ? "需要更新" : "已安装 · v" + Application.ProductVersion;
                helper.Glyph = GlyphShield;
                helper.Last = true;
                helper.R = new RectangleF(setCard.X, y + rowH, setCard.Width, rowH);
                drawRows.Add(helper);
                // 用安装程序安装的，卸载的是整个程序
                uninstallBtn.Text = viaSetup ? "卸载程序" : "卸载";
                float ub = viaSetup ? S(84) : S(56);
                uninstallBtn.R = new RectangleF(setCard.Right - S(12) - ub, helper.R.Y + (rowH - S(30)) / 2, ub, S(30));
                clickables.Add(uninstallBtn);
            }
            y += setCard.Height + S(18);

            float footerH = S(56);
            float full = y + scroll + footerH;
            float maxH = Unbounded ? float.MaxValue : Screen.FromPoint(anchor).WorkingArea.Height - 2 * S(12);
            float height = Math.Min(full, maxH);
            scrollMax = Math.Max(0, full - height);
            if (scroll > scrollMax) { scroll = scrollMax; LayoutItems(); return; }

            viewRect = new RectangleF(0, viewTop, W, height - footerH - viewTop);
            footerRect = new RectangleF(0, height - footerH, W, footerH);
            exitBtn.R = new RectangleF(W - S(16) - S(84), footerRect.Y + S(12), S(84), S(32));
            clickables.Add(exitBtn);
            logBtn.R = new RectangleF(exitBtn.R.X - S(4) - S(84), exitBtn.R.Y, S(84), S(32));
            clickables.Add(logBtn);
            y = height;

            foreach (var k in new List<string>(rows.Keys))
                if (!live.Contains(k)) rows.Remove(k);
            if (hovered != null && !clickables.Contains(hovered)) hovered = null;

            var size = new Size((int)Math.Ceiling(W), (int)Math.Ceiling(y));
            layoutSize = size;
            if (Size != size)
            {
                Size = size;
                IntPtr rgn = CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, (int)S(16), (int)S(16));
                Region = Region.FromHrgn(rgn);
                DeleteObject(rgn);   // Region.FromHrgn 会复制一份
            }
            if (Visible) Place();
            Invalidate();
        }

        // ---------- 显示 / 隐藏 ----------

        public void ToggleAt(Point cursor)
        {
            if (Visible) { HideFlyout(); return; }
            // 点托盘图标会先让面板失焦隐藏，紧接着的这次点击不应再次打开
            if ((DateTime.Now - hiddenAt).TotalMilliseconds < 300) return;

            uint dx, dy;
            float scale = 1;
            try { if (GetDpiForMonitor(MonitorFromPoint(cursor, 2), 0, out dx, out dy) == 0) scale = dx / 96f; }
            catch (Exception) { }   // Windows 8.1 之前没有该函数
            error = null;
            forceTarget = null;
            scroll = 0;
            anchor = cursor;
            ApplyTheme(null, scale);
            Reload();

            slide = 14;
            Opacity = 0;
            Place();
            Show();
            Activate();
            SetForegroundWindow(Handle);
            anim.Start();
        }

        void Place()
        {
            Rectangle wa = Screen.FromPoint(anchor).WorkingArea;
            int m = (int)S(12);
            bool right = anchor.X > wa.Left + wa.Width / 2;
            bool bottom = anchor.Y > wa.Top + wa.Height / 2;
            int x = right ? wa.Right - Width - m : wa.Left + m;
            int y = bottom ? wa.Bottom - Height - m : wa.Top + m;
            y += (int)(S(slide) * (bottom ? 1 : -1));
            Location = new Point(x, y);
        }

        void HideFlyout()
        {
            Hide();
            hiddenAt = DateTime.Now;
            if (hovered != null) hovered.Hover = false;
            hovered = null;
            dragging = null;
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            HideFlyout();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { HideFlyout(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        void Animate()
        {
            bool busy = false;
            if (Visible && (Opacity < 1 || slide > 0))
            {
                Opacity = Math.Min(1, Opacity + 0.14);
                slide = Math.Max(0, slide * 0.7f - 0.3f);
                Place();
                busy = true;
            }
            foreach (var r in rows.Values)
            {
                float target = r.On ? 1 : 0;
                if (Math.Abs(r.Anim - target) > 0.01f)
                {
                    r.Anim += (target - r.Anim) * 0.3f;
                    busy = true;
                }
                else r.Anim = target;
                if (r.Busy) busy = true;
            }
            Invalidate();
            if (!busy) anim.Stop();
        }

        // ---------- 鼠标 ----------

        int SliderValueAt(SliderItem s, float x)
        {
            float knob = S(10);   // 滑块圆点半径：两端各留出这么多
            float t = (x - s.Track.X - knob) / Math.Max(1, s.Track.Width - 2 * knob);
            return (int)Math.Round(Math.Max(0, Math.Min(1, t)) * 100);
        }

        // 滚动区域外只能点到固定在标题栏、底栏上的按钮
        Item HitTest(Point p)
        {
            bool inView = viewRect.Contains(p);
            return clickables.Find(c => c.R.Contains(p) && (inView || c == refreshBtn || c == exitBtn || c == logBtn));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !viewRect.Contains(e.Location)) return;
            var s = sliders.Find(x => x.Track.Contains(e.Location));
            if (s == null || s.D.Value < 0) return;
            dragging = s;
            Capture = true;
            ChangeBrightness(s, SliderValueAt(s, e.X));
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            // 触摸板的平滑滚动每次只有几十，累计满一格再处理
            wheelAccum += e.Delta;
            int steps = wheelAccum / 120;
            wheelAccum -= steps * 120;
            if (steps == 0) return;

            // 在亮度行上：调亮度，每格 2%；其他地方：滚动面板
            var s = viewRect.Contains(e.Location) ? sliders.Find(x => x.R.Contains(e.Location)) : null;
            if (s != null && s.D.Value >= 0) ChangeBrightness(s, s.D.Value + steps * 2);
            else if (scrollMax > 0)
            {
                scroll = Math.Max(0, Math.Min(scrollMax, scroll - steps * S(64)));
                LayoutItems();
                hovered = null;
            }
        }

        int wheelAccum;

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging != null)
            {
                ChangeBrightness(dragging, SliderValueAt(dragging, e.X));
                return;
            }
            Item hit = HitTest(e.Location);
            if (hit == hovered) return;
            if (hovered != null) hovered.Hover = false;
            hovered = hit;
            if (hit != null) hit.Hover = true;
            Cursor = hit != null ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hovered != null) { hovered.Hover = false; hovered = null; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (dragging != null)
            {
                dragging = null;
                Capture = false;
                Invalidate();
                return;
            }
            Item hit = HitTest(e.Location);
            if (hit != null && hit.Click != null) hit.Click();
        }

        // ---------- 绘制 ----------

        protected override void OnPaint(PaintEventArgs e) { Render(e.Graphics); }

        public Bitmap Snapshot()
        {
            var bmp = new Bitmap(layoutSize.Width, layoutSize.Height);
            using (var g = Graphics.FromImage(bmp)) Render(g);
            return bmp;
        }

        void Render(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(T.Bg);

            // 标题
            int on = 0, total = 0;
            foreach (var d in devices) if (d.Kind == "触摸屏") { total++; if (d.Enabled) on++; }
            Text_(g, "触摸与亮度", fTitle, T.Text, new RectangleF(S(20), S(16), S(260), S(24)));
            string status = total == 0 ? "未检测到触摸屏" : on == total ? "所有触摸屏已开启" : on == 0 ? "所有触摸屏已关闭" : on + " / " + total + " 块触摸屏已开启";
            int pending = devices.FindAll(d => d.Kind == "触摸屏" && d.PendingOff).Count;
            if (pending > 0) status += "，" + pending + " 块重启后关闭";
            Text_(g, status, fSub, T.Sub, new RectangleF(S(20), S(40), S(260), S(20)));
            DrawLink(g, refreshBtn);

            g.SetClip(viewRect);
            if (!errorRect.IsEmpty)
            {
                Fill(g, errorRect, S(6), T.ErrBg);
                Text_(g, error, fSmall, T.ErrText, new RectangleF(errorRect.X + S(14), errorRect.Y, errorRect.Width - S(28), errorRect.Height));
            }

            if (!installRect.IsEmpty)
            {
                Fill(g, installRect, S(8), T.AccentSoft);
                using (var p = Round(Inset(installRect, 0.5f), S(8)))
                using (var pen = new Pen(Color.FromArgb(90, T.Accent)))
                    g.DrawPath(pen, p);
                Glyph(g, GlyphShield, fGlyph, T.Accent, new RectangleF(installRect.X + S(14), installRect.Y + S(14), S(24), S(24)));
                Text_(g, needsUpdate ? "后台助手需要更新" : "首次使用需安装后台助手", fRow, T.Text,
                    new RectangleF(installRect.X + S(46), installRect.Y + S(14), installRect.Width - S(60), S(24)));
                TextRenderer.DrawText(g, needsUpdate
                        ? "当前程序比已安装的版本新。更新需要授权一次管理员权限，请先退出旧版本。"
                        : "只需授权一次管理员权限，之后开关触摸设备、调节 ScreenPad 亮度不再弹出提示。", fSmall,
                    Rect(new RectangleF(installRect.X + S(46), installRect.Y + S(40), installRect.Width - S(60), S(36))), T.Sub,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | Clip);
            }

            if (!forceRect.IsEmpty)
            {
                Fill(g, forceRect, S(8), T.Card);
                using (var p = Round(Inset(forceRect, 0.5f), S(8)))
                using (var pen = new Pen(Color.FromArgb(90, T.Accent)))
                    g.DrawPath(pen, p);
                float fx = forceRect.X + S(16), fw = forceRect.Width - S(32), fy = forceRect.Y + S(14);
                Text_(g, "强制关闭" + forceTarget.Title + "？", fRow, T.Text, new RectangleF(fx, fy, fw, S(24)));
                fy += S(28);
                bool none = forceBlockers.Count == 0;
                Text_(g, none ? "没有查到占用它的程序，可以直接尝试。" : "以下程序正在占用它，会先被结束：", fSmall, T.Sub, new RectangleF(fx, fy, fw, S(20)));
                fy += S(20);
                foreach (string line in ForceLines(forceBlockers))
                {
                    Text_(g, line, fSmall, T.Text, new RectangleF(fx + S(8), fy, fw - S(8), S(20)));
                    fy += S(20);
                }
                Text_(g, none ? "这块屏幕的触摸和手写笔会短暂中断。" : "相关功能会短暂中断，未保存的内容会丢失。", fSmall, T.Sub, new RectangleF(fx, fy, fw, S(20)));
            }

            foreach (var sec in sections)
            {
                if (sec.Value.StartsWith("\0")) continue;
                Text_(g, sec.Value, fSection, T.Sub, sec.Key);
            }
            foreach (var card in cards)
            {
                Fill(g, card, S(8), T.Card);
                using (var p = Round(Inset(card, 0.5f), S(8)))
                using (var pen = new Pen(T.Dark ? Theme.Rgb(52, 52, 52) : Theme.Rgb(229, 229, 229)))
                    g.DrawPath(pen, p);
            }
            foreach (var sec in sections)
                if (sec.Value.StartsWith("\0")) Text_(g, sec.Value.Substring(1), fRow, T.Sub, sec.Key);

            foreach (var sl in sliders) DrawSlider(g, sl);
            foreach (var r in drawRows) DrawRow(g, r);
            foreach (var c in clickables)
            {
                var l = c as LinkItem;
                if (l != null && l != refreshBtn && l != exitBtn && l != logBtn) DrawLink(g, l);
            }
            g.ResetClip();

            // 滚动条
            if (scrollMax > 0)
            {
                float trackY = viewRect.Y + S(4), trackH = viewRect.Height - S(8);
                float thumbH = Math.Max(S(24), trackH * viewRect.Height / (viewRect.Height + scrollMax));
                float thumbY = trackY + (trackH - thumbH) * (scroll / scrollMax);
                Fill(g, new RectangleF(layoutSize.Width - S(7), thumbY, S(3), thumbH), S(1.5f), Color.FromArgb(120, T.Sub));
            }

            // 底栏
            using (var b = new SolidBrush(T.Footer)) g.FillRectangle(b, footerRect);
            using (var pen = new Pen(T.Dark ? Theme.Rgb(44, 44, 44) : Theme.Rgb(224, 224, 224)))
                g.DrawLine(pen, footerRect.X, footerRect.Y, footerRect.Right, footerRect.Y);
            Text_(g, devices.Exists(d => d.PendingOff) ? "部分更改重启后生效" : "更改立即生效", fSmall, T.Sub,
                new RectangleF(S(20), footerRect.Y, logBtn.R.X - S(24), footerRect.Height));
            DrawLink(g, logBtn);
            DrawLink(g, exitBtn);

            // 窗口描边
            using (var p = Round(new RectangleF(0.5f, 0.5f, layoutSize.Width - 1.5f, layoutSize.Height - 1.5f), S(8)))
            using (var pen = new Pen(T.Border))
                g.DrawPath(pen, p);
        }

        void DrawRow(Graphics g, RowItem r)
        {
            RectangleF R = r.R;
            if (r.Hover && !r.Busy) Fill(g, Inset(R, S(3)), S(6), T.Hover);
            if (!r.Last)
                using (var pen = new Pen(T.Divider, Math.Max(1, S(1))))
                    g.DrawLine(pen, R.X + S(62), R.Bottom, R.Right - S(16), R.Bottom);

            var ic = new RectangleF(R.X + S(14), R.Y + (R.Height - S(36)) / 2, S(36), S(36));
            using (var b = new SolidBrush(Theme.Blend(T.IconOff, T.AccentSoft, r.Anim))) g.FillEllipse(b, ic);
            Glyph(g, r.Glyph, fGlyph, Theme.Blend(T.Sub, T.Accent, r.Anim), ic);

            float tx = R.X + S(62), tw = R.Right - S(r.NoToggle ? 84 : 72) - tx;
            Text_(g, r.Title, fRow, T.Text, new RectangleF(tx, R.Y + S(10), tw, S(22)));
            Text_(g, r.Busy ? "正在应用…" : r.Detail, fSmall, r.Busy || r.Pending ? T.Accent : T.Sub, new RectangleF(tx, R.Y + S(32), tw, S(18)));

            if (!r.NoToggle)
                DrawToggle(g, new RectangleF(R.Right - S(16) - S(40), R.Y + (R.Height - S(20)) / 2, S(40), S(20)), r.Anim, r.Busy, r.Hover);
        }

        // 亮度行：图标 + 名称 · 说明 + 数值，下方是 Windows 11 风格的滑块
        void DrawSlider(Graphics g, SliderItem s)
        {
            RectangleF R = s.R;
            Display d = s.D;
            bool active = dragging == s;
            if (!s.Last)
                using (var pen = new Pen(T.Divider, Math.Max(1, S(1))))
                    g.DrawLine(pen, R.X + S(52), R.Bottom, R.Right - S(16), R.Bottom);

            bool known = d.Value >= 0;
            float t = known ? d.Value / 100f : 0;

            // 图标随亮度变亮
            var ic = new RectangleF(R.X + S(12), R.Y + S(12), S(32), S(32));
            using (var b = new SolidBrush(Theme.Blend(T.IconOff, T.AccentSoft, 0.35f + 0.65f * t))) g.FillEllipse(b, ic);
            Glyph(g, GlyphBrightness, fGlyph, Theme.Blend(T.Sub, T.Accent, 0.4f + 0.6f * t), ic);

            float tx = R.X + S(52);
            var valueRect = new RectangleF(R.Right - S(16) - S(44), R.Y + S(12), S(44), S(22));
            TextRenderer.DrawText(g, known ? d.Value.ToString() : "—", fRow, Rect(valueRect), active ? T.Accent : T.Text,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | Clip);

            float nameW = Math.Min(TextRenderer.MeasureText(g, d.Name, fRow, Size.Empty, TextFormatFlags.NoPadding).Width,
                                   valueRect.X - tx - S(8));
            Text_(g, d.Name, fRow, T.Text, new RectangleF(tx, R.Y + S(12), nameW, S(22)));
            Text_(g, d.Detail, fSmall, T.Sub, new RectangleF(tx + nameW + S(8), R.Y + S(13), valueRect.X - tx - nameW - S(16), S(22)));

            // 轨道
            float knobR = S(10);
            float x0 = s.Track.X + knobR, x1 = s.Track.Right - knobR;
            float cy = s.Track.Y + s.Track.Height / 2;
            float cx = x0 + (x1 - x0) * t;
            float th = S(4);
            Fill(g, new RectangleF(x0, cy - th / 2, x1 - x0, th), th / 2,
                Color.FromArgb(T.Dark ? 140 : 120, T.ToggleOff));
            if (known && cx > x0)
                Fill(g, new RectangleF(x0, cy - th / 2, cx - x0, th), th / 2, T.Accent);

            // 圆点：外圈 + 强调色内点，悬停变大、按下变小
            if (!known) return;
            using (var b = new SolidBrush(T.Dark ? Theme.Rgb(69, 69, 69) : Color.White))
                g.FillEllipse(b, cx - knobR, cy - knobR, knobR * 2, knobR * 2);
            using (var pen = new Pen(T.Dark ? Theme.Rgb(80, 80, 80) : Theme.Rgb(218, 218, 218), Math.Max(1, S(1))))
                g.DrawEllipse(pen, cx - knobR, cy - knobR, knobR * 2, knobR * 2);
            float inner = active ? S(4.5f) : s.Hover ? S(7) : S(6);
            using (var b = new SolidBrush(T.Accent))
                g.FillEllipse(b, cx - inner, cy - inner, inner * 2, inner * 2);
        }

        void DrawToggle(Graphics g, RectangleF r, float t, bool busy, bool hover)
        {
            int a = busy ? 110 : 255;
            using (var path = Round(r, r.Height / 2))
            {
                if (t < 1)
                    using (var pen = new Pen(Color.FromArgb((int)(a * (1 - t)), T.ToggleOff), Math.Max(1, S(1))))
                    using (var inner = Round(Inset(r, S(0.5f)), r.Height / 2 - S(0.5f)))
                        g.DrawPath(pen, inner);
                if (t > 0)
                    using (var b = new SolidBrush(Color.FromArgb((int)(a * t), T.Accent)))
                        g.FillPath(b, path);
            }
            float d = S(12) + S(2) * t + (hover && !busy ? S(1) : 0);
            float cx = r.X + S(10) + (r.Width - S(20)) * t;
            float cy = r.Y + r.Height / 2;
            using (var b = new SolidBrush(Color.FromArgb(a, Theme.Blend(T.ToggleOff, T.KnobOn, t))))
                g.FillEllipse(b, cx - d / 2, cy - d / 2, d, d);
        }

        void DrawLink(Graphics g, LinkItem l)
        {
            Color c = l.Accent ? T.Accent : T.Text;
            if (l.Filled)
            {
                Fill(g, l.R, S(6), l.Hover ? Theme.Blend(T.Accent, T.Dark ? Color.White : Color.Black, 0.1f) : T.Accent);
                c = T.Dark ? Color.Black : Color.White;
            }
            else if (l.Hover)
                Fill(g, l.R, S(6), T.Dark ? Color.FromArgb(18, 255, 255, 255) : Color.FromArgb(12, 0, 0, 0));

            if (l.Text == null)
            {
                Glyph(g, l.Glyph, fGlyphSmall, c, l.R);
                return;
            }
            if (l.Glyph == null)
            {
                TextRenderer.DrawText(g, l.Text, fSmall, Rect(l.R), c,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | Clip);
                return;
            }
            var gr = new RectangleF(l.R.X + S(8), l.R.Y, S(20), l.R.Height);
            Glyph(g, l.Glyph, fGlyphSmall, c, gr);
            Text_(g, l.Text, fSmall, c, new RectangleF(gr.Right + S(6), l.R.Y, l.R.Right - gr.Right - S(6), l.R.Height));
        }

        // TextRenderer 走 GDI，默认不遵守 Graphics 的裁剪区域，所有文字都要带上这个标志
        const TextFormatFlags Clip = TextFormatFlags.PreserveGraphicsClipping;

        static void Text_(Graphics g, string text, Font f, Color c, RectangleF r)
        {
            TextRenderer.DrawText(g, text, f, Rect(r), c,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | Clip);
        }

        static void Glyph(Graphics g, string glyph, Font f, Color c, RectangleF r)
        {
            TextRenderer.DrawText(g, glyph, f, Rect(r), c,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | Clip);
        }

        static void Fill(Graphics g, RectangleF r, float radius, Color c)
        {
            using (var p = Round(r, radius))
            using (var b = new SolidBrush(c))
                g.FillPath(b, p);
        }

        static Rectangle Rect(RectangleF r)
        {
            return Rectangle.Round(r);
        }

        static RectangleF Inset(RectangleF r, float d)
        {
            return new RectangleF(r.X + d, r.Y + d, r.Width - 2 * d, r.Height - 2 * d);
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    class TrayApp : ApplicationContext
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        readonly NotifyIcon tray = new NotifyIcon();
        readonly Flyout flyout = new Flyout();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 10000 };
        IntPtr iconHandle = IntPtr.Zero;

        public TrayApp(bool justInstalled)
        {
            flyout.DevicesChanged += UpdateTray;
            flyout.Installed += OnInstalled;
            flyout.Uninstalled += OnUninstalled;
            flyout.Notify += text => tray.ShowBalloonTip(4000, "TouchToggle", text, ToolTipIcon.Info);

            var renderer = new MenuRenderer();
            var menu = new ContextMenuStrip { Renderer = renderer, ShowImageMargin = false, Padding = new Padding(4) };
            menu.Items.Add("打开面板", null, (o, e) => flyout.ToggleAt(Cursor.Position));
            menu.Items.Add("查看日志", null, (o, e) => Log.View());
            menu.Items.Add("退出", null, (o, e) => Application.Exit());
            menu.Opening += (o, e) => renderer.T = Theme.Current(null);
            tray.ContextMenuStrip = menu;
            tray.MouseUp += (o, e) => { if (e.Button == MouseButtons.Left) flyout.ToggleAt(Cursor.Position); };

            UpdateTray(new List<TouchDevice>());
            tray.Visible = true;
            if (justInstalled)
                tray.ShowBalloonTip(4000, "触摸设备", "后台助手已安装，点击托盘图标即可开关触摸设备。", ToolTipIcon.Info);

            timer.Tick += (o, e) => { if (!flyout.Visible) flyout.Reload(false); };
            timer.Start();
            flyout.Reload();
        }

        void OnInstalled()
        {
            if (AutoStart.IsEnabled()) AutoStart.Set(true);   // 指向安装后的位置
            if (Helper.RunningInstalled) return;
            // 改由 Program Files 中的副本继续运行
            try { Process.Start(new ProcessStartInfo(Helper.InstalledExe, "--relaunch --installed") { UseShellExecute = false }); }
            catch (Exception) { flyout.Reload(); return; }
            Application.Exit();
        }

        void OnUninstalled()
        {
            Log.Clear();
            if (Helper.RunningInstalled)
            {
                // 安装目录即将被删除
                AutoStart.Set(false);
                Application.Exit();
            }
            else if (AutoStart.IsEnabled()) AutoStart.Set(true, Application.ExecutablePath);
        }

        void UpdateTray(List<TouchDevice> devices)
        {
            var screens = devices.FindAll(d => d.Kind == "触摸屏");
            int on = screens.FindAll(d => d.Enabled).Count;
            Color c = screens.Count == 0 ? Color.Gray
                    : on == screens.Count ? Color.FromArgb(46, 160, 67)
                    : on == 0 ? Color.FromArgb(207, 34, 46)
                    : Color.FromArgb(219, 140, 0);

            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var path = Flyout.Round(new RectangleF(1, 3, 30, 21), 4))
                using (var fill = new SolidBrush(c))
                    g.FillPath(fill, path);
                using (var stand = new SolidBrush(c))
                    g.FillRectangle(stand, 10, 26, 12, 4);
                using (var white = new SolidBrush(Color.White))
                    g.FillEllipse(white, 10, 7, 12, 12);
                if (screens.Count > 0 && on == 0)
                    using (var pen = new Pen(c, 3))
                        g.DrawLine(pen, 8, 21, 24, 5);

                IntPtr h = bmp.GetHicon();
                Icon old = tray.Icon;
                tray.Icon = Icon.FromHandle(h);
                if (old != null) old.Dispose();
                if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
                iconHandle = h;
            }

            string text = screens.Count == 0 ? "触摸设备：未检测到触摸屏" : "触摸屏 " + on + "/" + screens.Count + " 已开启";
            int pending = screens.FindAll(d => d.PendingOff).Count;
            if (pending > 0) text += "，" + pending + " 块重启后关闭";
            tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        protected override void ExitThreadCore()
        {
            Log.Write("程序退出");
            timer.Stop();
            tray.Visible = false;
            tray.Dispose();
            if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
            base.ExitThreadCore();
        }
    }

    // 右键菜单配色与面板一致
    class MenuRenderer : ToolStripProfessionalRenderer
    {
        public Theme T = Theme.Current(null);

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(T.Bg)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var pen = new Pen(T.Border))
                e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Flyout.Round(new RectangleF(2, 1, e.Item.Width - 4, e.Item.Height - 2), 4))
            using (var b = new SolidBrush(T.Hover))
                e.Graphics.FillPath(b, p);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = T.Text;
            base.OnRenderItemText(e);
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            string mode = args.Length > 0 ? args[0] : "";
            if (mode == "--helper") return Helper.Serve();
            if (mode == "--install") return Helper.DoInstall(args.Length > 1 ? args[1] : Helper.SessionUser());
            if (mode == "--uninstall") return Helper.DoUninstall(Array.IndexOf(args, "--keep-files") >= 0);
            // 安装程序以当前用户身份调用，设置开机自启动
            if (mode == "--autostart") return AutoStart.Set(args.Length > 1 && args[1] == "on") == null ? 0 : 1;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 调试用：TouchToggle.exe --snapshot out.png [dark|light] [缩放]，把面板渲染成图片
            if (mode == "--snapshot" && args.Length >= 2)
            {
                var f = new Flyout { Unbounded = args.Length <= 4 || args[4] != "bounded" };
                bool? dark = args.Length > 2 ? (bool?)(args[2] == "dark") : null;
                f.ApplyTheme(dark, args.Length > 3 ? float.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 1.5f);
                f.LoadNow();
                using (var bmp = f.Snapshot()) bmp.Save(args[1], ImageFormat.Png);
                return 0;
            }

            bool relaunch = Array.IndexOf(args, "--relaunch") >= 0;
            using (var mutex = new Mutex(false, "Local\\TouchToggleTray"))
            {
                bool owned;
                try { owned = mutex.WaitOne(relaunch ? 5000 : 0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned) return 0;
                Log.Open(Log.UserFile, "界面");
                Log.Write("程序启动，版本 " + Application.ProductVersion + "，" + Environment.OSVersion.VersionString);
                AppDomain.CurrentDomain.UnhandledException += (o, e) => Log.Write("程序崩溃：" + e.ExceptionObject);
                Application.ThreadException += (o, e) =>
                {
                    Log.Error("界面出错", e.Exception);
                    MessageBox.Show("发生错误，详情已写入日志：\n" + e.Exception.Message, "TouchToggle", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                };
                try { Application.Run(new TrayApp(Array.IndexOf(args, "--installed") >= 0)); }
                finally { mutex.ReleaseMutex(); }
            }
            return 0;
        }
    }
}
