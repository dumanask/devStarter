using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using DevStarter.Discovery;
using DevStarter.Services;

namespace DevStarter.Launchers;

// "Zaten açıksa yeniden açma, öne getir" yardımcıları
static class OpenWindows
{
    public const string AlreadyOpen = "Zaten açıktı, öne getirildi";

    // ---------- devStarter'ın açtığı pencereleri hatırlama (Chrome, Terminal) ----------

    static readonly ConcurrentDictionary<string, IntPtr> tracked = new();

    // Daha önce bu hedef için açılan pencere hâlâ duruyorsa öne getirir
    public static bool FocusTracked(string key, string className)
    {
        if (!tracked.TryGetValue(key, out var h)) return false;
        if (!IsWindow(h) || !IsWindowVisible(h) || ClassOf(h) != className)
        {
            tracked.TryRemove(key, out _);
            return false;
        }
        WindowFocus.Activate(h);
        return true;
    }

    public static void Remember(string key, IntPtr hwnd) => tracked[key] = hwnd;

    // processName: aynı pencere sınıfını kullanan başka programlar karışmasın (VS Code da Chrome_WidgetWin_1'dir)
    public static HashSet<IntPtr> Snapshot(string className, string? processName) => Windows(className, processName).ToHashSet();

    // Program başlatıldıktan sonra beliren yeni pencereyi arka planda bulup hedefe bağlar
    public static void TrackNew(string key, string className, string? processName, HashSet<IntPtr> before)
    {
        _ = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(300);
                var fresh = Windows(className, processName).FirstOrDefault(h => !before.Contains(h));
                if (fresh != IntPtr.Zero)
                {
                    tracked[key] = fresh;
                    return;
                }
            }
        });
    }

    // ---------- pencere başlığıyla ----------

    // Başlığın ilk parçası (" - " öncesi) ada eşitse; "(Running)" gibi ekler ve "●" kirli işareti yok sayılır
    public static bool FocusByTitle(string processName, string name, bool anyPart = false)
    {
        if (name.Length == 0) return false;
        return WindowFocus.Focus(processName, title =>
        {
            var parts = title.Split(" - ");
            foreach (var raw in anyPart ? parts : parts.Take(1))
            {
                var part = raw.Trim().TrimStart('●', '•', '*').Trim();
                part = Regex.Replace(part, @"\s*\([^)]*\)$", "");
                if (part.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        });
    }

    // Başlıkta dosya adı geçiyorsa (Blender: "dosya.blend - Blender 4.5" veya "Blender [C:\...\dosya.blend]")
    public static bool FocusByTitleContains(string processName, string text)
        => text.Length > 0 && WindowFocus.Focus(processName, title => title.Contains(text, StringComparison.OrdinalIgnoreCase));

    // ---------- Gezgin ----------

    // Açık Gezgin pencerelerinden (sekmeler dahil) bu klasörü gösteren varsa öne getirir
    public static bool FocusExplorerFolder(string dir)
    {
        var want = Norm(dir);
        if (want.Length == 0) return false;
        long found = 0;
        var thread = new Thread(() =>
        {
            try
            {
                var type = Type.GetTypeFromProgID("Shell.Application");
                if (type == null) return;
                dynamic shell = Activator.CreateInstance(type)!;
                try
                {
                    foreach (dynamic w in shell.Windows())
                    {
                        try
                        {
                            string url = w.LocationURL ?? "";
                            if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) continue;
                            var path = new Uri(url).LocalPath;
                            if (!string.Equals(Norm(path), want, StringComparison.OrdinalIgnoreCase)) continue;
                            found = (long)w.HWND;
                            return;
                        }
                        catch { }
                    }
                }
                finally { Marshal.FinalReleaseComObject(shell); }
            }
            catch (Exception ex) { Log.Error(ex, "explorer windows"); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(3));
        if (found == 0) return false;
        WindowFocus.Activate(new IntPtr(found));
        return true;
    }

    // ---------- program yoluyla ----------

    // Aynı exe çalışıyor ve görünür bir penceresi varsa öne getirir (.lnk kısayolun hedefi çözülür)
    public static bool FocusRunningExe(string path)
    {
        var exe = ResolveExe(path);
        if (exe == null) return false;
        var name = Path.GetFileNameWithoutExtension(exe);
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName(name))
        {
            using (p)
            {
                var image = ImagePath(p.Id);
                if (image != null && string.Equals(image, exe, StringComparison.OrdinalIgnoreCase)) pids.Add((uint)p.Id);
            }
        }
        if (pids.Count == 0) return false;

        IntPtr target = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (!pids.Contains(pid)) return true;
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            target = h;
            return false;
        }, IntPtr.Zero);
        if (target == IntPtr.Zero) return false;
        WindowFocus.Activate(target);
        return true;
    }

    static string? ResolveExe(string path)
    {
        try
        {
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return File.Exists(path) ? Path.GetFullPath(path) : null;
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return null;
            dynamic shell = Activator.CreateInstance(type)!;
            try
            {
                dynamic link = shell.CreateShortcut(path);
                string target = link.TargetPath ?? "";
                return target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(target) ? Path.GetFullPath(target) : null;
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }
        catch { return null; }
    }

    static string? ImagePath(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    // ---------- Win32 ----------

    static List<IntPtr> Windows(string className, string? processName)
    {
        HashSet<uint>? pids = null;
        if (processName != null)
        {
            pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName(processName))
            {
                pids.Add((uint)p.Id);
                p.Dispose();
            }
        }
        var list = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || ClassOf(h) != className) return true;
            if (pids != null)
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (!pids.Contains(pid)) return true;
            }
            list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(128);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static string Norm(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return path; }
    }

    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x80;
    const uint GW_OWNER = 4;
    const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
}
