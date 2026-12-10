using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using CleanSlate.Core;

namespace CleanSlate.Settings.Services;

public sealed record PreviewDockItemData(
    string Id,
    string Name,
    string Path,
    string? IconPath,
    int? GridCol,
    int? GridRow,
    bool IsSettingsItem,
    BitmapSource? Icon);

public sealed record LivePreviewSnapshot(
    IReadOnlyList<PreviewDockItemData> Items,
    BitmapSource? SettingsIcon,
    BitmapSource? RecycleBinIcon,
    BitmapSource? Wallpaper);

/// <summary>
/// Loads the user's real CleanSlate dock shortcuts, extracted high-DPI icons,
/// stock Recycle Bin icon, and current desktop wallpaper for an authentic Live Preview.
/// </summary>
public sealed class LivePreviewLoader
{
    public const string SpecialSettingsId = "__cleanslate_settings__";
    private const uint SPI_GETDESKWALLPAPER = 0x0073;
    private const int MaxPreviewItems = 48;

    private readonly IconExtractor _iconExtractor = new();
    private readonly string _configPath;

    public LivePreviewLoader(string configPath)
    {
        _configPath = configPath;
    }

    public LivePreviewSnapshot LoadSnapshot()
    {
        BitmapSource? settingsIcon = _iconExtractor.GetSettingsIcon();
        BitmapSource? recycleBinIcon = _iconExtractor.GetRecycleBinIcon(isFull: false);
        BitmapSource? wallpaper = TryLoadDesktopWallpaper();
        var items = new List<PreviewDockItemData>();

        if (File.Exists(_configPath))
        {
            try
            {
                using FileStream fs = new(_configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using StreamReader sr = new(fs);
                string json = sr.ReadToEnd();

                if (JsonNode.Parse(json) is JsonObject root && root["items"] is JsonArray itemsArr)
                {
                    foreach (JsonNode? node in itemsArr)
                    {
                        if (items.Count >= MaxPreviewItems)
                        {
                            break;
                        }

                        if (node is not JsonObject obj)
                        {
                            continue;
                        }

                        string id = obj["id"]?.GetValue<string>() ?? string.Empty;
                        string name = obj["name"]?.GetValue<string>() ?? string.Empty;
                        string path = obj["path"]?.GetValue<string>() ?? string.Empty;
                        string? iconPath = obj["iconPath"]?.GetValue<string>();
                        int? gridCol = obj["gridCol"] is JsonValue gc && gc.TryGetValue<int>(out int c) ? c : null;
                        int? gridRow = obj["gridRow"] is JsonValue gr && gr.TryGetValue<int>(out int r) ? r : null;

                        bool isSettings = string.Equals(id, SpecialSettingsId, StringComparison.OrdinalIgnoreCase) ||
                                          string.Equals(path, "cleanslate://settings", StringComparison.OrdinalIgnoreCase);

                        if (isSettings)
                        {
                            items.Add(new PreviewDockItemData(
                                Id: SpecialSettingsId,
                                Name: string.IsNullOrWhiteSpace(name) ? "Settings" : name,
                                Path: "cleanslate://settings",
                                IconPath: iconPath,
                                GridCol: gridCol,
                                GridRow: gridRow,
                                IsSettingsItem: true,
                                Icon: settingsIcon));
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
                        {
                            continue;
                        }

                        string iconSource = !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath)
                            ? iconPath
                            : path;

                        BitmapSource? icon = _iconExtractor.GetIcon(iconSource);
                        items.Add(new PreviewDockItemData(
                            Id: id,
                            Name: string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileNameWithoutExtension(path) : name,
                            Path: path,
                            IconPath: iconPath,
                            GridCol: gridCol,
                            GridRow: gridRow,
                            IsSettingsItem: false,
                            Icon: icon));
                    }
                }
            }
            catch
            {
                // Keep partial or empty preview safely on read error.
            }
        }

        return new LivePreviewSnapshot(items, settingsIcon, recycleBinIcon, wallpaper);
    }

    private static BitmapSource? TryLoadDesktopWallpaper()
    {
        try
        {
            char[] buffer = new char[512];
            if (!SystemParametersInfoW(SPI_GETDESKWALLPAPER, (uint)buffer.Length, buffer, 0))
            {
                return null;
            }

            int nullIdx = Array.IndexOf(buffer, '\0');
            string path = nullIdx >= 0 ? new string(buffer, 0, nullIdx) : new string(buffer);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            BitmapImage bmp = new();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 640;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(
        uint uiAction,
        uint uiParam,
        [Out] char[] pvParam,
        uint fWinIni);
}
