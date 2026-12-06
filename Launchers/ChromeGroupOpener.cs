using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using DevStarter.Discovery;
using DevStarter.Services;

namespace DevStarter.Launchers;

// Kayıtlı bir Chrome sekme grubunu gerçek bir grup olarak açar. Chrome'un komut satırı bunu desteklemiyor;
// bunun yerine yer imleri çubuğundaki kayıtlı grup düğmesinin (SavedTabGroupButton) varsayılan eylemi
// Windows erişilebilirlik arayüzüyle (MSAA accDoDefaultAction) tetiklenir — klavye ya da fare kullanılmaz.
// Grup kapalıysa Chrome onu o pencerede grup olarak açar, açıksa yenisini açmadan gruba geçer.
static class ChromeGroupOpener
{
    public sealed record Result(bool Opened, bool WasAlreadyOpen);

    // Arka plan iş parçacığından çağrılabilir: işi kendi STA iş parçacığında, süre sınırıyla yapar
    public static Result TryOpen(string title, string profileDir, string chromeExe)
    {
        Result result = new(false, false);
        var thread = new Thread(() =>
        {
            try { result = Open(title, profileDir, chromeExe); }
            catch (Exception ex) { Log.Error(ex, "chrome group open"); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(20));
        return result;
    }

    static Result Open(string title, string profileDir, string chromeExe)
    {
        var windows = ChromeWindows.WindowsOfProfile(profileDir);
        foreach (var hwnd in windows)
            if (Press(hwnd, title, out bool wasOpen))
            {
                FocusGroupWindow(title, hwnd);
                return new Result(true, wasOpen);
            }
        if (windows.Count > 0) return new Result(false, false);   // pencere var ama düğme yok (çubuk gizli / grup sabitlenmemiş)

        // Bu profilde açık pencere yok: profili aç, yeni pencere ve yer imleri çubuğu gelince grubu aç
        var before = new HashSet<IntPtr>(ChromeWindows.WindowsOfProfile(""));
        var args = new List<string>();
        if (profileDir.Length > 0) args.Add("--profile-directory=" + profileDir);
        ProcessService.Start(chromeExe, ProcessService.Join(args));
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(12))
        {
            Thread.Sleep(500);
            foreach (var h in ChromeWindows.WindowsOfProfile("").Where(h => !before.Contains(h)))
                if (Press(h, title, out bool wasOpen))
                {
                    FocusGroupWindow(title, h);
                    return new Result(true, wasOpen);
                }
        }
        return new Result(false, false);
    }

    // Penceredeki kayıtlı grup düğmesini bulup varsayılan eylemini tetikler
    static bool Press(IntPtr hwnd, string title, out bool wasOpen)
    {
        wasOpen = false;
        string? buttonName = null;
        try
        {
            // UIA: sınıf adıyla (dil bağımsız). Çubuk web içeriğinden önce gelir; FindFirst ilk eşleşmede durur.
            var window = AutomationElement.FromHandle(hwnd);
            var bar = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ClassNameProperty, "SavedTabGroupBar"));
            if (bar == null) return false;
            foreach (AutomationElement b in bar.FindAll(TreeScope.Children,
                         new PropertyCondition(AutomationElement.ClassNameProperty, "SavedTabGroupButton")))
            {
                // Ad biçimi: " MT group - Closed" (dile göre değişir); başta grup adı gelir
                var name = b.Current.Name ?? "";
                var trimmed = name.Trim();
                if (trimmed == title || trimmed.StartsWith(title + " ", StringComparison.Ordinal))
                {
                    buttonName = name;
                    break;
                }
            }
        }
        catch (ElementNotAvailableException) { return false; }
        if (buttonName == null) return false;
        wasOpen = buttonName.Contains("Opened", StringComparison.OrdinalIgnoreCase)
                  || buttonName.Contains("Açık", StringComparison.OrdinalIgnoreCase);

        // MSAA: aynı adlı düğmenin varsayılan eylemi ("open")
        var acc = Msaa.FindByName(hwnd, buttonName);
        if (acc == null) return false;
        try
        {
            acc.accDoDefaultAction(0);
            return true;
        }
        catch (COMException) { return false; }
    }

    // Grubun açık olduğu pencereyi (sekme şeridinde grup başlığı) öne getirir; bulunamazsa düğmeye basılan pencere
    static void FocusGroupWindow(string title, IntPtr pressed)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(3))
        {
            foreach (var h in ChromeWindows.WindowsOfProfile(""))
                if (HasGroupHeader(h, title))
                {
                    WindowFocus.Activate(h);
                    return;
                }
            Thread.Sleep(250);
        }
        WindowFocus.Activate(pressed);
    }

    // Başlık adı: " group MT - 5 tabs, …" — grup adı boşluklarla çevrili geçer
    static bool HasGroupHeader(IntPtr hwnd, string title)
    {
        try
        {
            var strip = AutomationElement.FromHandle(hwnd).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ClassNameProperty, "TabStrip"));
            if (strip == null) return false;
            foreach (AutomationElement h in strip.FindAll(TreeScope.Descendants,
                         new PropertyCondition(AutomationElement.ClassNameProperty, "TabGroupHeader")))
            {
                var name = " " + (h.Current.Name ?? "").Replace(",", " ") + " ";
                if (name.Contains(" " + title + " ", StringComparison.Ordinal)) return true;
            }
        }
        catch (ElementNotAvailableException) { }
        return false;
    }
}

// Windows'un eski erişilebilirlik arayüzü (MSAA / IAccessible): web içeriğine inmeden pencere ağacında arama
static class Msaa
{
    const uint OBJID_CLIENT = 0xFFFFFFFC;
    const int ROLE_SYSTEM_DOCUMENT = 0x0F;
    static Guid IID_IAccessible = new("618736E0-3C3D-11CF-810C-00AA00389B71");

    public static Accessibility.IAccessible? FindByName(IntPtr hwnd, string name)
    {
        if (AccessibleObjectFromWindow(hwnd, OBJID_CLIENT, ref IID_IAccessible, out var root) != 0 || root == null) return null;
        int visited = 0;
        return Find(root, name, 0, ref visited);
    }

    static Accessibility.IAccessible? Find(Accessibility.IAccessible node, string name, int depth, ref int visited)
    {
        if (depth > 30 || visited > 4000) return null;
        int count;
        try { count = node.accChildCount; }
        catch { return null; }
        if (count <= 0) return null;
        var children = new object[count];
        if (AccessibleChildren(node, 0, count, children, out int got) != 0) return null;
        for (int i = 0; i < got; i++)
        {
            if (children[i] is not Accessibility.IAccessible child) continue;
            visited++;
            string childName = "";
            int role = 0;
            try { childName = child.get_accName(0) ?? ""; } catch { }
            try { role = child.get_accRole(0) is int r ? r : 0; } catch { }
            if (role == ROLE_SYSTEM_DOCUMENT) continue;   // sayfa içeriği: Chrome'u yormamak için inme
            if (childName == name) return child;
            var deeper = Find(child, name, depth + 1, ref visited);
            if (deeper != null) return deeper;
        }
        return null;
    }

    [DllImport("oleacc.dll")]
    static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out Accessibility.IAccessible acc);

    [DllImport("oleacc.dll")]
    static extern int AccessibleChildren(Accessibility.IAccessible container, int start, int count, [Out] object[] children, out int obtained);
}
