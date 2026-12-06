using System.IO;
using DevStarter.Services;

namespace DevStarter.Discovery;

public record ChromeTabGroupTab(string Url, string Title, long Position);

public record ChromeTabGroup(string Id, string ProfileDir, string ProfileName, string Title, int Color, List<ChromeTabGroupTab> Tabs)
{
    public List<string> Urls => Tabs.OrderBy(t => t.Position).Select(t => t.Url).Where(u => u.Length > 0).ToList();

    // Adsız gruplar için: "Adsız grup (mavi)"
    public string DisplayTitle => Title.Length > 0 ? Title : $"Adsız grup ({ChromeTabGroups.ColorName(Color)})";
}

// Chrome'un kayıtlı sekme grupları: her profilin "Sync Data/LevelDB" veritabanındaki
// "saved_tab_group-dt-<guid>" kayıtları (SavedTabGroupSpecifics). Bir grup kaydı başlık ve rengi,
// sekme kayıtları grup kimliği, sıra, adres ve başlığı taşır. Chrome bir sekme grubunu kendiliğinden kaydeder.
public static class ChromeTabGroups
{
    const string Prefix = "saved_tab_group-dt-";

    public static List<ChromeTabGroup> Load()
    {
        var all = new List<ChromeTabGroup>();
        foreach (var profile in ChromeProfiles.Load())
        {
            try { all.AddRange(LoadProfile(profile.Dir, profile.Name)); }
            catch (Exception ex) { Log.Error(ex, $"chrome tab groups {profile.Dir}"); }
        }
        return all;
    }

    public static ChromeTabGroup? Find(string profileDir, string groupId)
    {
        try
        {
            if (profileDir.Length == 0) profileDir = "Default";
            var name = ChromeProfiles.NameOf(profileDir);
            return LoadProfile(profileDir, name).FirstOrDefault(g => g.Id == groupId);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "chrome tab group find");
            return null;
        }
    }

    static List<ChromeTabGroup> LoadProfile(string profileDir, string profileName)
    {
        var dir = Path.Combine(ChromeProfiles.UserDataDir, profileDir, "Sync Data", "LevelDB");
        if (!Directory.Exists(dir)) return new();

        var groups = new Dictionary<string, (string Title, int Color)>();
        var tabs = new List<(string Group, ChromeTabGroupTab Tab)>();
        foreach (var (_, value) in LevelDb.Read(dir, k => k.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            List<Proto.Field> wrapper;
            try { wrapper = Proto.Parse(value); }
            catch (InvalidDataException) { continue; }
            // Kayıt, SavedTabGroupSpecifics'i 2 numaralı alanda taşır (eski sürümlerde doğrudan kendisi)
            var specBytes = Proto.Bytes(wrapper, 2);
            var spec = specBytes != null ? Proto.Parse(specBytes) : wrapper;
            var id = Proto.Str(spec, 1);
            if (id.Length == 0) continue;

            if (Proto.Bytes(spec, 4) is byte[] g)
            {
                var gf = Proto.Parse(g);
                groups[id] = (Proto.Str(gf, 2), (int)Proto.Int(gf, 3));
            }
            else if (Proto.Bytes(spec, 5) is byte[] t)
            {
                var tf = Proto.Parse(t);
                tabs.Add((Proto.Str(tf, 1), new ChromeTabGroupTab(Proto.Str(tf, 3), Proto.Str(tf, 4), Proto.Int(tf, 2))));
            }
        }

        return groups
            .Select(kv => new ChromeTabGroup(kv.Key, profileDir, profileName, kv.Value.Title, kv.Value.Color,
                tabs.Where(t => t.Group == kv.Key).Select(t => t.Tab).OrderBy(t => t.Position).ToList()))
            .Where(g => g.Tabs.Count > 0)
            .OrderBy(g => g.Title.Length == 0)
            .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static string ColorName(int color) => color switch
    {
        1 => "gri",
        2 => "mavi",
        3 => "kırmızı",
        4 => "sarı",
        5 => "yeşil",
        6 => "pembe",
        7 => "mor",
        8 => "camgöbeği",
        9 => "turuncu",
        _ => "renksiz"
    };
}
