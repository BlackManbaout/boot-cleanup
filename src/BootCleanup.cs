// BootCleanup — 开机后清理多余常驻进程
// 设计原则：只碰白名单里的厂商常驻程序；每个进程动手前过四道安全闸门；关完再核对系统是否完好。
// 编译：build.cmd（只依赖 .NET Framework 4.x 的 csc，无第三方依赖）

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace BootCleanup
{
    internal static class Program
    {
        private const uint WM_CLOSE = 0x0010;
        private const int GW_OWNER = 4;
        private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const int ProcessBreakOnTermination = 29;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, int cmd);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr handle, int infoClass, ref uint buffer, int length, out int returned);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

        // 默认清理清单：都是开机就起、只占资源、关掉不影响系统功能的厂商常驻程序。
        // 需要更激进（Wallpaper Engine、Rainmeter、Steam++、豆包）请用 --add=名称 或改 config.json。
        private static readonly string[] DefaultTargets =
        {
            "LenovoAppStore",                    // 联想应用商店
            "LenovoTray",                        // 联想托盘
            "LenovoInternetSoftwareFramework",   // 联想推送/更新框架
            "GameViewer",                        // 联想游戏中心
            "Nahimic3",                          // Nahimic 音效前端（关掉不影响驱动出声）
            "nahimicNotifSys",
            "SOGOUSmartAssistant",               // 搜狗智能助手
            "fastpdf",                           // 极速 PDF 后台
            "\u54D2\u54C9\u54D2\u54C9"           // 哔哩哔哩（托盘端）
        };

        // 永不动：外壳、会话、输入、音频、网络、安全组件。命中这里一律放过。
        private static readonly string[] DefaultNeverKill =
        {
            "explorer", "dwm", "csrss", "winlogon", "wininit", "services", "lsass", "smss",
            "svchost", "System", "Registry", "Idle", "Memory Compression", "fontdrvhost",
            "sihost", "taskhostw", "RuntimeBroker", "ShellExperienceHost", "StartMenuExperienceHost",
            "SearchApp", "SearchHost", "TextInputHost", "LockApp", "LogonUI", "ctfmon",
            "conhost", "audiodg", "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray",
            "WUDFHost", "spoolsv", "powershell", "pwsh", "cmd", "BootCleanup", "ShutdownCleanup"
        };

        private static readonly List<string> LogBuffer = new List<string>();
        private static string _logFile;
        private static int _graceMs = 2000;
        private static bool _quiet;
        private static bool _verbose;
        private static bool _skipVisible = true;
        private static bool _skipDialogs = true;
        private static bool _noKill;

        private static int Main(string[] args)
        {
            bool report = args.Any(a => a.Equals("--report", StringComparison.OrdinalIgnoreCase) || a.Equals("--list", StringComparison.OrdinalIgnoreCase) || a.Equals("-r", StringComparison.OrdinalIgnoreCase));
            bool dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase) || a.Equals("-n", StringComparison.OrdinalIgnoreCase));
            _quiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase) || a.Equals("-q", StringComparison.OrdinalIgnoreCase));
            _verbose = args.Any(a => a.Equals("--verbose", StringComparison.OrdinalIgnoreCase) || a.Equals("-v", StringComparison.OrdinalIgnoreCase));
            _noKill = args.Any(a => a.Equals("--no-kill", StringComparison.OrdinalIgnoreCase));
            bool showHelp = args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) || a.Equals("-h", StringComparison.OrdinalIgnoreCase));

            Console.OutputEncoding = Encoding.UTF8;

            if (showHelp)
            {
                Console.WriteLine(Usage());
                return 0;
            }

            List<string> targets, neverKill;
            LoadConfig(out targets, out neverKill);

            string extra = args.FirstOrDefault(a => a.StartsWith("--add=", StringComparison.OrdinalIgnoreCase));
            if (extra != null)
            {
                string name = extra.Substring("--add=".Length).Trim();
                if (name.Length > 0)
                {
                    AppendTargetToConfig(name);
                    Log("Added target: " + name, true);
                    return 0;
                }
            }

            var started = Stopwatch.StartNew();
            int myPid = Process.GetCurrentProcess().Id;
            var neverSet = new HashSet<string>(neverKill, StringComparer.OrdinalIgnoreCase);
            var targetSet = new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);

            int procCountBefore = Process.GetProcesses().Length;
            ulong memBefore = AvailablePhys();

            // 一次快照 + 逐项体检，后面所有判断都用这份结果。
            var snapshot = Process.GetProcesses();
            var candidates = new List<Candidate>();
            foreach (var p in snapshot)
            {
                string name;
                try { name = p.ProcessName; } catch { continue; }
                if (!targetSet.Contains(name)) continue;
                if (neverSet.Contains(name)) continue;
                if (p.Id == myPid) continue;

                int session;
                try { session = p.SessionId; } catch { session = -1; }
                if (session == 0) continue;   // 服务会话，不是开机常驻的桌面程序

                var c = new Candidate { Process = p, Name = name, Id = p.Id };
                try { c.RamMb = p.WorkingSet64 / 1048576; } catch { c.RamMb = 0; }
                c.HasVisibleWindow = HasVisibleWindow(p.Id);
                c.HasDialog = HasDialog(p.Id);
                c.IsCritical = IsCritical(p.Id);
                candidates.Add(c);
            }

            Log(string.Format("Scan: {0} processes, {1} candidates ({2} ms)", procCountBefore, candidates.Count, started.ElapsedMilliseconds), false);

            if (candidates.Count == 0)
            {
                Log("Done. nothing to clean.", true);
                FlushLog();
                return 0;
            }

            PrintTable(candidates, report || dryRun);

            if (report || dryRun)
            {
                PrintTopProcesses(snapshot, neverSet, 10);
                Log(string.Format("Report only. {0} candidates, ~{1} MB resident.", candidates.Count, candidates.Sum(c => (long)c.RamMb)), true);
                FlushLog();
                return 0;
            }

            // 安全闸门 1：关键进程（被系统标记为 BreakOnTermination）绝不杀。
            // 安全闸门 2：用户正在使用的程序（有可见主窗口）不动。
            // 安全闸门 3：正在弹「是否保存」对话框的程序不动。
            var guarded = new List<Candidate>();
            var actionable = new List<Candidate>();
            foreach (var c in candidates)
            {
                if (c.IsCritical) { c.Verdict = "skip: 系统关键进程"; guarded.Add(c); continue; }
                if (_skipVisible && c.HasVisibleWindow) { c.Verdict = "skip: 正在使用（有可见窗口）"; guarded.Add(c); continue; }
                if (c.HasDialog) { c.Verdict = "skip: 有保存/确认弹窗"; guarded.Add(c); continue; }
                c.Verdict = "close";
                actionable.Add(c);
            }

            foreach (var c in guarded)
                Log(string.Format("Guard {0}#{1} -> {2}", c.Name, c.Id, c.Verdict), true);

            if (actionable.Count == 0)
            {
                Log("Done. all candidates are protected, nothing closed.", true);
                FlushLog();
                return 0;
            }

            // 第一阶段：礼貌关闭，给程序自己退出的机会。
            int asked = 0;
            foreach (var c in actionable)
            {
                try
                {
                    if (c.Process.MainWindowHandle != IntPtr.Zero &&
                        PostMessage(c.Process.MainWindowHandle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                        asked++;
                }
                catch { }
            }

            var alive = actionable.Where(c => IsAlive(c.Process)).ToList();
            while (alive.Count > 0 && started.ElapsedMilliseconds < _graceMs)
            {
                Thread.Sleep(100);
                alive = alive.Where(c => IsAlive(c.Process)).ToList();
            }

            long closeMs = started.ElapsedMilliseconds;
            Log(string.Format("Close phase: asked {0}, still alive {1} ({2} ms)", asked, alive.Count, closeMs), false);

            // 第二阶段：对幸存者再体检一次，仍然安全的才强杀（连同子进程）。
            int killed = 0, lateGuarded = 0;
            if (alive.Count > 0 && !_noKill)
            {
                var killList = new List<Candidate>();
                foreach (var c in alive)
                {
                    if (IsCritical(c.Id)) { Log("Guard " + c.Name + "#" + c.Id + " -> 关键进程，不杀", true); lateGuarded++; continue; }
                    if (_skipVisible && HasVisibleWindow(c.Id)) { Log("Guard " + c.Name + "#" + c.Id + " -> 刚出现窗口，按在用处理", true); lateGuarded++; continue; }
                    if (_skipDialogs && HasDialog(c.Id)) { Log("Guard " + c.Name + "#" + c.Id + " -> 刚弹出保存框，不杀", true); lateGuarded++; continue; }
                    killList.Add(c);
                }

                var procs = new List<Process>();
                foreach (var c in killList)
                {
                    var tk = StartTaskkill(c.Id);
                    if (tk != null) procs.Add(tk);
                    Log("Kill-tree " + c.Name + "#" + c.Id, true);
                }
                foreach (var tk in procs)
                {
                    try { tk.WaitForExit(3000); } catch { }
                }
                killed = killList.Count(c => !IsAlive(c.Process));

                // 强杀没成功的，再直接 Kill 一次并记录真实原因：多数是厂商自我保护，只能靠禁自启动解决。
                foreach (var c in killList.Where(c => IsAlive(c.Process)))
                {
                    string reason = "";
                    try { c.Process.Kill(); }
                    catch (Exception ex) { reason = ex.Message; }
                    if (IsAlive(c.Process))
                        Log("Cannot kill " + c.Name + "#" + c.Id + " -> " + (reason.Length > 0 ? reason : "仍未退出") + "（受保护的话需禁自启或软件内关闭）", true);
                }
            }
            else if (alive.Count > 0 && _noKill)
            {
                Log("--no-kill: 只礼貌关闭，幸存者全部放过。", true);
            }

            // 第三阶段：结果核对 —— 系统外壳是否还在、有多少残留。
            Thread.Sleep(300);
            var leftovers = candidates.Where(c => IsAlive(c.Process)).Select(c => c.Name + "#" + c.Id).ToList();
            int procCountAfter = Process.GetProcesses().Length;
            ulong memAfter = AvailablePhys();

            long freedMb = (long)((memAfter > memBefore ? memAfter - memBefore : 0) / 1048576);
            bool shellAlive = IsAliveByName("explorer") && IsAliveByName("dwm");

            Log(string.Format("Done. closed {0}, killed {1}, guarded {2}, leftovers {3}, processes {4}->{5}, free RAM +{6} MB, shell={7}, total {8} ms",
                asked + (actionable.Count - alive.Count), killed, guarded.Count + lateGuarded, leftovers.Count,
                procCountBefore, procCountAfter, freedMb, shellAlive ? "ok" : "MISSING!", started.ElapsedMilliseconds), true);

            if (leftovers.Count > 0)
                Log("Leftovers: " + string.Join(", ", leftovers), true);
            if (!shellAlive)
                Log("WARNING: explorer/dwm 不在运行，请检查（本工具不会结束外壳进程）", true);

            FlushLog();
            return 0;
        }

        private class Candidate
        {
            public Process Process;
            public string Name;
            public int Id;
            public long RamMb;
            public bool HasVisibleWindow;
            public bool HasDialog;
            public bool IsCritical;
            public string Verdict = "";
        }

        private static void PrintTable(List<Candidate> list, bool full)
        {
            if (_quiet) return;
            Console.WriteLine("  进程名                              PID     内存MB   窗口  弹窗  关键   判定");
            foreach (var c in list.OrderByDescending(c => c.RamMb))
            {
                Console.WriteLine(string.Format("  {0,-34} {1,-8} {2,-8} {3,-6} {4,-5} {5,-5} {6}",
                    c.Name, c.Id, c.RamMb,
                    c.HasVisibleWindow ? "有" : "-",
                    c.HasDialog ? "有" : "-",
                    c.IsCritical ? "是" : "-",
                    c.Verdict));
            }
            if (!full && list.Count > 0) Console.WriteLine();
        }

        // 体检时顺带列出内存占用最高的一批用户态进程，方便决定还要不要 --add 名字。
        private static void PrintTopProcesses(Process[] snapshot, HashSet<string> neverSet, int take)
        {
            if (_quiet) return;
            int myPid = Process.GetCurrentProcess().Id;
            var rows = new List<Tuple<long, string, int>>();
            foreach (var p in snapshot)
            {
                try
                {
                    if (p.Id == myPid) continue;
                    string n = p.ProcessName;
                    if (neverSet.Contains(n)) continue;
                    if (p.SessionId == 0) continue;
                    rows.Add(Tuple.Create(p.WorkingSet64 / 1048576, n, p.Id));
                }
                catch { }
            }

            Console.WriteLine("  内存占用 Top " + take + "（觉得多余可用 --add=名称 加进清单）:");
            foreach (var r in rows.OrderByDescending(x => x.Item1).Take(take))
                Console.WriteLine(string.Format("    {0,-34} {1,-8} {2} MB", r.Item2, r.Item3, r.Item1));
            Console.WriteLine();
        }

        private static bool IsAliveByName(string name)
        {
            try { return Process.GetProcessesByName(name).Length > 0; } catch { return false; }
        }

        private static bool IsAlive(Process p)
        {
            // 受保护进程（带自我保护的厂商托盘/安全软件）访问 HasExited 会抛异常，
            // 这时不能当成「已退出」，否则会谎报关闭成功。
            try { if (!p.HasExited) return true; }
            catch { }
            return PidExists(p.Id);
        }

        // 用一次全量快照按 PID 复核存活，绕开受保护进程拒绝访问的问题。
        private static bool PidExists(int pid)
        {
            try
            {
                foreach (var q in Process.GetProcesses())
                {
                    if (q.Id == pid) return true;
                }
            }
            catch { }
            return false;
        }

        // 有可见且有标题的顶层窗口 = 用户大概率正在用，不动。
        private static bool HasVisibleWindow(int pid)
        {
            bool found = false;
            try
            {
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    uint wpid;
                    GetWindowThreadProcessId(hWnd, out wpid);
                    if (wpid != (uint)pid) return true;
                    if (!IsWindowVisible(hWnd)) return true;
                    if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;   // 只管主窗口，弹窗单独判断
                    if (GetWindowTextLength(hWnd) <= 0) return true;
                    found = true;
                    return false;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        // 标准对话框（#32770）+ 可见 + 有 owner = 正在等人点「是/否」。
        private static bool HasDialog(int pid)
        {
            bool found = false;
            try
            {
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    uint wpid;
                    GetWindowThreadProcessId(hWnd, out wpid);
                    if (wpid != (uint)pid) return true;
                    if (!IsWindowVisible(hWnd)) return true;
                    if (GetWindow(hWnd, GW_OWNER) == IntPtr.Zero) return true;
                    var cls = new StringBuilder(64);
                    GetClassName(hWnd, cls, cls.Capacity);
                    if (cls.ToString() == "#32770") { found = true; return false; }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        // 系统把进程标记为「终止会导致蓝屏」时，NtQuery 会返回非 0。
        private static bool IsCritical(int pid)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h == IntPtr.Zero) return false;
                uint value = 0;
                int returned;
                int status = NtQueryInformationProcess(h, ProcessBreakOnTermination, ref value, sizeof(uint), out returned);
                return status == 0 && value != 0;
            }
            catch { return false; }
            finally
            {
                if (h != IntPtr.Zero) try { CloseHandle(h); } catch { }
            }
        }

        // 优先用系统 taskkill /F /T 带走子进程；找不到就退回托管 Kill。
        private static Process StartTaskkill(int pid)
        {
            try
            {
                string full = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskkill.exe");
                if (!File.Exists(full)) return null;
                var psi = new ProcessStartInfo(full, "/F /T /PID " + pid)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                return Process.Start(psi);
            }
            catch { return null; }
        }

        private static ulong AvailablePhys()
        {
            try
            {
                var st = new MEMORYSTATUSEX();
                st.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (GlobalMemoryStatusEx(ref st)) return st.ullAvailPhys;
            }
            catch { }
            return 0;
        }

        private static string Usage()
        {
            return
                "BootCleanup — 开机后清理多余常驻进程（保守白名单 + 四道安全闸门）\n\n" +
                "用法:\n" +
                "  BootCleanup.exe               清理一次：礼貌关闭 → 缓冲等待 → 安全强杀\n" +
                "  BootCleanup.exe --report      只体检：列出候选进程、内存占用与判定，不动手\n" +
                "  BootCleanup.exe --dry-run     同 --report（保留旧习惯）\n" +
                "  BootCleanup.exe --no-kill     只礼貌关闭，绝不强杀\n" +
                "  BootCleanup.exe --add=名称    把进程名追加到 config.json 的 extra_targets\n" +
                "  BootCleanup.exe --quiet       不打印表格，只写日志\n" +
                "  BootCleanup.exe --verbose     额外打印配置路径\n" +
                "  BootCleanup.exe --help        显示本帮助\n\n" +
                "安全闸门：系统关键进程 / 有可见窗口正在使用 / 有保存弹窗 / 保护名单，一律放过。\n" +
                "配置文件: exe 同目录 config.json（找不到则 %LOCALAPPDATA%\\BootCleanup\\config.json）\n" +
                "日志:     %LOCALAPPDATA%\\BootCleanup\\boot-cleanup.log\n";
        }

        private static string DataDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BootCleanup");
        }

        private static string ConfigFile()
        {
            try
            {
                string beside = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
                if (File.Exists(beside)) return beside;
            }
            catch { }
            return Path.Combine(DataDir(), "config.json");
        }

        private static void LoadConfig(out List<string> targets, out List<string> neverKill)
        {
            targets = new List<string>(DefaultTargets);
            neverKill = new List<string>(DefaultNeverKill);

            string dir = DataDir();
            Directory.CreateDirectory(dir);
            string file = ConfigFile();
            _logFile = Path.Combine(dir, "boot-cleanup.log");

            if (!File.Exists(file))
            {
                Log("Config: " + file + " (not found, using built-in defaults)", _verbose);
                return;
            }
            Log("Config: " + file, _verbose);

            try
            {
                var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file, Encoding.UTF8));
                if (json == null) return;

                object o;
                if (json.TryGetValue("grace_ms", out o) && o != null)
                    _graceMs = Math.Max(200, Math.Min(10000, Convert.ToInt32(o, CultureInfo.InvariantCulture)));
                if (json.TryGetValue("skip_visible_windows", out o) && o != null)
                    _skipVisible = ToBool(o, true);
                if (json.TryGetValue("skip_dialogs", out o) && o != null)
                    _skipDialogs = ToBool(o, true);
                if (json.TryGetValue("targets", out o))
                {
                    var list = AsStringList(o);
                    if (list.Count > 0) targets = list;
                }
                if (json.TryGetValue("extra_targets", out o))
                    targets.AddRange(AsStringList(o));
                if (json.TryGetValue("never_kill", out o))
                    neverKill.AddRange(AsStringList(o));
            }
            catch (Exception ex)
            {
                Log("Config parse failed: " + ex.Message, false);
            }
        }

        private static bool ToBool(object o, bool fallback)
        {
            if (o == null) return fallback;
            if (o is bool) return (bool)o;
            string s = o.ToString().Trim();
            bool b;
            if (bool.TryParse(s, out b)) return b;
            if (s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
            if (s == "0" || s.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        private static void AppendTargetToConfig(string name)
        {
            string file = ConfigFile();
            if (!File.Exists(file))
            {
                var sb = new StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine("  \"grace_ms\": 2000,");
                sb.AppendLine("  \"skip_visible_windows\": true,");
                sb.AppendLine("  \"skip_dialogs\": true,");
                sb.AppendLine("  \"targets\": [" + string.Join(", ", DefaultTargets.Select(t => "\"" + t + "\"")) + "],");
                sb.AppendLine("  \"extra_targets\": [],");
                sb.AppendLine("  \"never_kill\": []");
                sb.AppendLine("}");
                File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
            }

            var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file, Encoding.UTF8))
                       ?? new Dictionary<string, object>();
            object cur;
            var names = new List<string>();
            if (root.TryGetValue("extra_targets", out cur)) names.AddRange(AsStringList(cur));
            if (!names.Contains(name)) names.Add(name);
            root["extra_targets"] = names.ToArray();
            File.WriteAllText(file, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(root), new UTF8Encoding(false));
        }

        private static List<string> AsStringList(object o)
        {
            var list = new List<string>();
            if (o == null) return list;
            if (o is string)
            {
                string one = ((string)o).Trim();
                if (one.Length > 0) list.Add(one);
                return list;
            }
            var en = o as System.Collections.IEnumerable;
            if (en == null) return list;
            foreach (object x in en)
            {
                if (x == null) continue;
                string v = x.ToString().Trim();
                if (v.Length > 0) list.Add(v);
            }
            return list;
        }

        private static void Log(string msg, bool echo)
        {
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            LogBuffer.Add(stamp + " " + msg);
            if (echo && !_quiet) Console.WriteLine(msg);
        }

        private static void FlushLog()
        {
            if (LogBuffer.Count == 0) return;
            try
            {
                if (_logFile == null) _logFile = Path.Combine(DataDir(), "boot-cleanup.log");
                Directory.CreateDirectory(Path.GetDirectoryName(_logFile));

                try
                {
                    var fi = new FileInfo(_logFile);
                    if (fi.Exists && fi.Length > 1024 * 1024)
                    {
                        string old = _logFile + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(_logFile, old);
                    }
                }
                catch { }

                File.AppendAllLines(_logFile, LogBuffer, new UTF8Encoding(false));
                LogBuffer.Clear();
            }
            catch { }
        }
    }
}
