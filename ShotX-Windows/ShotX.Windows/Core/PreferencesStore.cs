using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace ShotX.Windows.Core;

public class AppPreferences
{
    public string SavePath { get; set; } = PreferencesStore.DefaultDownloadsDir;
    public string RecordPath { get; set; } = PreferencesStore.DefaultDownloadsDir;
    public string AudioPath { get; set; } = PreferencesStore.DefaultDownloadsDir;
    public string ImageFormat { get; set; } = "PNG";
    public int CornerRadius { get; set; } = 0;
    public bool IncludeShadow { get; set; } = false;
    public bool PlaySound { get; set; } = true;
    public bool LaunchAtStartup { get; set; } = false;

    public string ScreenshotShortcut { get; set; } = "Alt+A";
    public string ScrollingShortcut { get; set; } = "Alt+S";
    public string ClipboardShortcut { get; set; } = "Alt+C";
    public string TranslationShortcut { get; set; } = "Alt+V";

    // OCR & 翻译多引擎配置持久化 (支持多翻译平台同时启用)
    public string ActiveTranslationEngine { get; set; } = "BuiltIn"; // BuiltIn, Baidu, Google, DeepL, OpenAI
    public List<string> EnabledTranslationEngines { get; set; } = new() { "BuiltIn" };
    public string BaiduTranslateAppId { get; set; } = "";
    public string BaiduTranslateSecretKey { get; set; } = "";
    public string GoogleTranslateApiKey { get; set; } = "";
    public string YoudaoTranslateAppKey { get; set; } = "";
    public string YoudaoTranslateAppSecret { get; set; } = "";
    public string DeepLTranslateApiKey { get; set; } = "";
    public string OpenAIApiKey { get; set; } = "";
    public string OpenAIBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string OpenAIModel { get; set; } = "gpt-4o-mini";

    public string ActiveOcrEngine { get; set; } = "System"; // System, Baidu, Youdao, Tencent
    public string BaiduOcrApiKey { get; set; } = "";
    public string BaiduOcrSecretKey { get; set; } = "";
    public string YoudaoOcrAppKey { get; set; } = "";
    public string YoudaoOcrAppSecret { get; set; } = "";
    public string TencentOcrSecretId { get; set; } = "";
    public string TencentOcrSecretKey { get; set; } = "";

    public Dictionary<string, string> Hotkeys { get; set; } = PreferencesStore.CreateDefaultHotkeys();
}

public static class PreferencesStore
{
    public static readonly string DefaultDownloadsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads"
    );

    private static readonly string ConfigDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShotX");
    private static readonly string ConfigFile = Path.Combine(ConfigDir, "config.json");

    private static AppPreferences? _current;

    public static Dictionary<string, string> CreateDefaultHotkeys() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["AllInOne"] = "",
        ["Area"] = "",
        ["PreviousArea"] = "",
        ["Fullscreen"] = "",
        ["Window"] = "",
        ["OCR"] = "",
        ["Pin"] = "",
        ["EditClipboard"] = "",
        ["ColorPicker"] = "",
        ["ScreenRecord"] = "",
        ["Translation"] = "",
        ["SelectionTranslation"] = "",
        ["ScreenshotTranslation"] = "",
        ["ClipboardHistory"] = ""
    };

    public static AppPreferences Current
    {
        get
        {
            if (_current == null)
            {
                Load();
            }
            return _current!;
        }
    }

    public static bool AutoStart
    {
        get => Current.LaunchAtStartup;
        set => SetLaunchAtStartup(value);
    }

    public static string SaveDir
    {
        get => Current.SavePath;
        set => Current.SavePath = value;
    }

    public static string RecordDir
    {
        get => Current.RecordPath;
        set => Current.RecordPath = value;
    }

    public static string AudioDir
    {
        get => Current.AudioPath;
        set => Current.AudioPath = value;
    }

    public static string ImageFormat
    {
        get => Current.ImageFormat;
        set => Current.ImageFormat = value;
    }

    public static string ActiveTranslationEngine
    {
        get => Current.ActiveTranslationEngine ?? "BuiltIn";
        set => Current.ActiveTranslationEngine = value;
    }

    private static readonly string[] OrderedTranslationEngines = { "BuiltIn", "Baidu", "Google", "DeepL", "OpenAI" };

    public static List<string> EnabledTranslationEngines
    {
        get
        {
            var list = Current.EnabledTranslationEngines;
            if (list == null || list.Count == 0)
            {
                string fallback = string.IsNullOrWhiteSpace(Current.ActiveTranslationEngine) ? "BuiltIn" : Current.ActiveTranslationEngine;
                list = new List<string> { fallback };
                Current.EnabledTranslationEngines = list;
            }
            var ordered = new List<string>();
            foreach (var eng in OrderedTranslationEngines)
            {
                if (list.Exists(x => string.Equals(x, eng, StringComparison.OrdinalIgnoreCase)))
                {
                    ordered.Add(eng);
                }
            }
            if (ordered.Count == 0) ordered.Add("BuiltIn");
            return ordered;
        }
    }

    public static bool IsTranslationEngineEnabled(string engine)
    {
        return EnabledTranslationEngines.Exists(x => string.Equals(x, engine, StringComparison.OrdinalIgnoreCase));
    }

    public static bool SetTranslationEngineEnabled(string engine, bool enabled)
    {
        var list = EnabledTranslationEngines;
        if (enabled)
        {
            if (!list.Exists(x => string.Equals(x, engine, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(engine);
            }
        }
        else
        {
            if (list.Count <= 1 && list.Exists(x => string.Equals(x, engine, StringComparison.OrdinalIgnoreCase)))
            {
                return false; // 至少保留一个已启用的翻译引擎
            }
            list.RemoveAll(x => string.Equals(x, engine, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = new List<string>();
        foreach (var eng in OrderedTranslationEngines)
        {
            if (list.Exists(x => string.Equals(x, eng, StringComparison.OrdinalIgnoreCase)))
            {
                ordered.Add(eng);
            }
        }
        if (ordered.Count == 0) ordered.Add("BuiltIn");

        Current.EnabledTranslationEngines = ordered;
        Current.ActiveTranslationEngine = ordered[0];
        Save();
        return true;
    }

    public static string BaiduTranslateAppId
    {
        get => Current.BaiduTranslateAppId ?? "";
        set => Current.BaiduTranslateAppId = value;
    }

    public static string BaiduTranslateSecretKey
    {
        get => Current.BaiduTranslateSecretKey ?? "";
        set => Current.BaiduTranslateSecretKey = value;
    }

    public static string GoogleTranslateApiKey
    {
        get => Current.GoogleTranslateApiKey ?? "";
        set => Current.GoogleTranslateApiKey = value;
    }

    public static string DeepLTranslateApiKey
    {
        get => Current.DeepLTranslateApiKey ?? "";
        set => Current.DeepLTranslateApiKey = value;
    }

    public static string OpenAIApiKey
    {
        get => Current.OpenAIApiKey ?? "";
        set => Current.OpenAIApiKey = value;
    }

    public static string OpenAIBaseUrl
    {
        get => string.IsNullOrWhiteSpace(Current.OpenAIBaseUrl) ? "https://api.openai.com/v1" : Current.OpenAIBaseUrl;
        set => Current.OpenAIBaseUrl = value;
    }

    public static string OpenAIModel
    {
        get => string.IsNullOrWhiteSpace(Current.OpenAIModel) ? "gpt-4o-mini" : Current.OpenAIModel;
        set => Current.OpenAIModel = value;
    }

    public static string ActiveOcrEngine
    {
        get => Current.ActiveOcrEngine ?? "System";
        set => Current.ActiveOcrEngine = value;
    }

    public static string BaiduOcrApiKey
    {
        get => Current.BaiduOcrApiKey ?? "";
        set => Current.BaiduOcrApiKey = value;
    }

    public static string BaiduOcrSecretKey
    {
        get => Current.BaiduOcrSecretKey ?? "";
        set => Current.BaiduOcrSecretKey = value;
    }

    public static string YoudaoOcrAppKey
    {
        get => Current.YoudaoOcrAppKey ?? "";
        set => Current.YoudaoOcrAppKey = value;
    }

    public static string YoudaoOcrAppSecret
    {
        get => Current.YoudaoOcrAppSecret ?? "";
        set => Current.YoudaoOcrAppSecret = value;
    }

    public static string GetHotkey(string actionKey)
    {
        EnsureHotkeysInitialized();
        if (Current.Hotkeys.TryGetValue(actionKey, out string? val) && !string.IsNullOrWhiteSpace(val) && !val.Contains("未设置"))
        {
            return val.Trim();
        }
        return string.Empty;
    }

    public static void SetHotkey(string actionKey, string shortcutText)
    {
        EnsureHotkeysInitialized();
        Current.Hotkeys[actionKey] = (string.IsNullOrWhiteSpace(shortcutText) || shortcutText.Contains("未设置")) ? string.Empty : shortcutText.Trim();
        Save();
    }

    public static void ClearSingleHotkey(string actionKey)
    {
        EnsureHotkeysInitialized();
        Current.Hotkeys[actionKey] = string.Empty;
        Save();
    }

    public static void ClearNonCoreHotkeys()
    {
        EnsureHotkeysInitialized();
        var keys = new List<string>(Current.Hotkeys.Keys);
        foreach (var k in keys)
        {
            Current.Hotkeys[k] = string.Empty;
        }
        Save();
    }

    public static void RestoreDefaultHotkeys()
    {
        Current.Hotkeys = CreateDefaultHotkeys();
        Save();
    }

    private static void EnsureHotkeysInitialized()
    {
        if (Current.Hotkeys == null || Current.Hotkeys.Count == 0)
        {
            Current.Hotkeys = CreateDefaultHotkeys();
            return;
        }

        var defaults = CreateDefaultHotkeys();
        foreach (var kv in defaults)
        {
            if (!Current.Hotkeys.ContainsKey(kv.Key))
            {
                Current.Hotkeys[kv.Key] = kv.Value;
            }
        }
    }

    public static string GetValidSaveDir() => EnsureDirectory(Current.SavePath);
    public static string GetValidRecordDir() => EnsureDirectory(Current.RecordPath);
    public static string GetValidAudioDir() => EnsureDirectory(Current.AudioPath);

    private static string EnsureDirectory(string? configuredPath)
    {
        string target = string.IsNullOrWhiteSpace(configuredPath) ? DefaultDownloadsDir : configuredPath;
        try
        {
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(target);
            }
            return target;
        }
        catch
        {
            try
            {
                if (!Directory.Exists(DefaultDownloadsDir))
                {
                    Directory.CreateDirectory(DefaultDownloadsDir);
                }
            }
            catch { }
            return DefaultDownloadsDir;
        }
    }

    private static bool ShouldMigrateLegacyPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        if (path.EndsWith(@"Pictures\ShotX", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(@"ShotX\Captures", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static void Load()
    {
        try
        {
            if (File.Exists(ConfigFile))
            {
                string json = File.ReadAllText(ConfigFile);
                _current = JsonSerializer.Deserialize<AppPreferences>(json) ?? new AppPreferences();

                bool migrated = false;
                if (ShouldMigrateLegacyPath(_current.SavePath))
                {
                    _current.SavePath = DefaultDownloadsDir;
                    migrated = true;
                }
                if (ShouldMigrateLegacyPath(_current.RecordPath))
                {
                    _current.RecordPath = DefaultDownloadsDir;
                    migrated = true;
                }
                if (ShouldMigrateLegacyPath(_current.AudioPath))
                {
                    _current.AudioPath = DefaultDownloadsDir;
                    migrated = true;
                }
                if (_current.Hotkeys == null || _current.Hotkeys.Count == 0)
                {
                    _current.Hotkeys = CreateDefaultHotkeys();
                    migrated = true;
                }
                if (migrated)
                {
                    Save();
                }
            }
            else
            {
                _current = new AppPreferences();
                Save();
            }
        }
        catch
        {
            _current = new AppPreferences();
        }
    }

    public static void Save()
    {
        try
        {
            if (!Directory.Exists(ConfigDir))
            {
                Directory.CreateDirectory(ConfigDir);
            }
            string json = JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigFile, json);
        }
        catch
        {
        }
    }

    public static void SetLaunchAtStartup(bool enable)
    {
        Current.LaunchAtStartup = enable;
        Save();

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key != null)
            {
                string appPath = Environment.ProcessPath ?? "";
                if (enable && !string.IsNullOrEmpty(appPath))
                {
                    key.SetValue("ShotX", $"\"{appPath}\"");
                }
                else
                {
                    key.DeleteValue("ShotX", false);
                }
            }
        }
        catch
        {
        }
    }
}
