using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DevStarter.Models;

namespace DevStarter.Services;

// Fiziksel piksel cinsinden dikdörtgen (uygulama Per-Monitor-V2 DPI farkında olduğu için Win32 değerleri fizikseldir)
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

public sealed record MonitorInfo(string Device, PixelRect Bounds, PixelRect Work, uint Dpi, bool Primary)
{
    public double Scale => Dpi / 96.0;

    // Bu ekranın çalışma alanı, WPF birimiyle (DIP)
    public Rect WorkDip => new(Work.Left / Scale, Work.Top / Scale, Work.Width / Scale, Work.Height / Scale);
}

// Bağlı ekranlar ve kenar çubuğunun hangisinde duracağı
public static class Monitors
{
    public static List<MonitorInfo> All()
    {
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(h, ref info)) return true;
            uint dpi = 96;
            try { if (GetDpiForMonitor(h, 0, out var dx, out _) == 0 && dx > 0) dpi = dx; } catch { }
            list.Add(new MonitorInfo(info.szDevice,
                new PixelRect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom),
                new PixelRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom),
                dpi, (info.dwFlags & MONITORINFOF_PRIMARY) != 0));
            return true;
        }, IntPtr.Zero);
        // Soldan sağa, yukarıdan aşağıya: menüdeki "Ekran 1, 2…" numaraları fiziksel diziliş sırasıyla
        return list.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();
    }

    // Tercih edilen ekran: önce aygıt adıyla, o değişmişse aynı konum/çözünürlükle; bulunamazsa ana ekran
    public static MonitorInfo Resolve(MonitorPref? pref)
    {
        var all = All();
        var primary = all.FirstOrDefault(m => m.Primary) ?? all.FirstOrDefault()
                      ?? new MonitorInfo("", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 96, true);
        if (pref == null || pref.Device.Length == 0) return primary;
        return all.FirstOrDefault(m => m.Device == pref.Device && m.Bounds.Width == pref.Width && m.Bounds.Height == pref.Height)
               ?? all.FirstOrDefault(m => m.Bounds.Left == pref.X && m.Bounds.Top == pref.Y && m.Bounds.Width == pref.Width && m.Bounds.Height == pref.Height)
               ?? all.FirstOrDefault(m => m.Device == pref.Device)
               ?? primary;
    }

    // Ekran düzeni değişti mi? (ekleme/çıkarma, çözünürlük, ölçek, görev çubuğu)
    public static string Fingerprint()
        => string.Join(";", All().Select(m => $"{m.Device}:{m.Bounds}:{m.Work}:{m.Dpi}"));

    // Kenar çubuğunun kenarı başka bir ekrana bitişikse fare orada durmaz, şeridi bulmak zorlaşır
    public static bool EdgeShared(MonitorInfo m, DockSide side)
    {
        foreach (var o in All())
        {
            if (o.Device == m.Device) continue;
            bool verticalOverlap = o.Bounds.Top < m.Bounds.Bottom && o.Bounds.Bottom > m.Bounds.Top;
            bool horizontalOverlap = o.Bounds.Left < m.Bounds.Right && o.Bounds.Right > m.Bounds.Left;
            switch (side)
            {
                case DockSide.Right when verticalOverlap && o.Bounds.Left == m.Bounds.Right: return true;
                case DockSide.Left when verticalOverlap && o.Bounds.Right == m.Bounds.Left: return true;
                case DockSide.Top when horizontalOverlap && o.Bounds.Bottom == m.Bounds.Top: return true;
            }
        }
        return false;
    }

    // Bir pencerenin bulunduğu ekranın çalışma alanı (o pencerenin DIP birimiyle)
    public static Rect WorkAreaOf(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        if (h == IntPtr.Zero) return SystemParameters.WorkArea;
        var mon = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfo(mon, ref info)) return SystemParameters.WorkArea;
        var scale = VisualTreeHelper.GetDpi(w).DpiScaleX;
        if (scale <= 0) scale = 1;
        var r = info.rcWork;
        return new Rect(r.Left / scale, r.Top / scale, (r.Right - r.Left) / scale, (r.Bottom - r.Top) / scale);
    }

    // "Ekran 2 — 1920×1080, ana ekranın sağında"
    public static string Label(MonitorInfo m, int index, MonitorInfo? primary)
    {
        var text = $"Ekran {index} — {m.Bounds.Width}×{m.Bounds.Height}" + (m.Scale != 1 ? $" (%{m.Scale * 100:0})" : "");
        if (m.Primary || primary == null) return text + (m.Primary ? ", ana ekran" : "");
        var p = primary.Bounds;
        var where = m.Bounds.Left >= p.Right ? "sağında"
            : m.Bounds.Right <= p.Left ? "solunda"
            : m.Bounds.Bottom <= p.Top ? "üstünde"
            : m.Bounds.Top >= p.Bottom ? "altında"
            : "";
        return where.Length > 0 ? $"{text}, ana ekranın {where}" : text;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    const uint MONITORINFOF_PRIMARY = 1;
    const uint MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
}
