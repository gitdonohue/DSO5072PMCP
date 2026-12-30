using System.Globalization;
using HantekDso.Core.Protocol;

namespace HantekDso.Core.Settings;

public sealed record ScopeKey(byte Code, string Name, string Description);

/// <summary>The 49 front-panel key codes from the scope's keyprotocol.inf.</summary>
public static class ScopeKeys
{
    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FN-0-KEY"] = "Menu on/off",
        ["FN-1-KEY"] = "Soft key 1 (top)",
        ["FN-2-KEY"] = "Soft key 2",
        ["FN-3-KEY"] = "Soft key 3",
        ["FN-4-KEY"] = "Soft key 4",
        ["FN-5-KEY"] = "Soft key 5",
        ["FN-6-KEY"] = "Soft key 6 (bottom)",
        ["FN-7-KEY"] = "Zoom view on/off",
        ["FN-MLEFT-KEY"] = "Multipurpose knob left",
        ["FN-MRIGHT-KEY"] = "Multipurpose knob right",
        ["FN-MZERO-KEY"] = "Multipurpose knob push",
        ["MENU-SR-KEY"] = "Save/Recall menu",
        ["MENU-MEASURE-KEY"] = "Measure menu",
        ["MENU-ACQUIRE-KEY"] = "Acquire menu",
        ["MENU-UTILITY-KEY"] = "Utility menu",
        ["MENU-CURSOR-KEY"] = "Cursor menu",
        ["MENU-DISPLAY-KEY"] = "Display menu",
        ["CT-AUTOSET-KEY"] = "Autoset",
        ["CT-SINGLESEQ-KEY"] = "Single sequence",
        ["CT-RS-KEY"] = "Run/Stop",
        ["CT-HELP-KEY"] = "Help",
        ["CT-DS-KEY"] = "Default setup",
        ["CT-STU-KEY"] = "Save to USB",
        ["VT-MATH-MENU-KEY"] = "Math menu",
        ["VT-CH1-MENU-KEY"] = "CH1 menu",
        ["VT-CH1-PSUB-KEY"] = "CH1 position -",
        ["VT-CH1-PADD-KEY"] = "CH1 position +",
        ["VT-CH1-PZERO-KEY"] = "CH1 position 0",
        ["VT-CH1-VBSUB-KEY"] = "CH1 V/div -",
        ["VT-CH1-VBADD-KEY"] = "CH1 V/div +",
        ["VT-CH2-MENU-KEY"] = "CH2 menu",
        ["VT-CH2-PSUB-KEY"] = "CH2 position -",
        ["VT-CH2-PADD-KEY"] = "CH2 position +",
        ["VT-CH2-PZERO-KEY"] = "CH2 position 0",
        ["VT-CH2-VBSUB-KEY"] = "CH2 V/div -",
        ["VT-CH2-VBADD-KEY"] = "CH2 V/div +",
        ["HZ-MENU-KEY"] = "Horizontal menu",
        ["HZ-PSUB-KEY"] = "Horizontal position -",
        ["HZ-PADD-KEY"] = "Horizontal position +",
        ["HZ-PZERO-KEY"] = "Horizontal position 0",
        ["HZ-TBSUB-KEY"] = "Time/div - (faster)",
        ["HZ-TBADD-KEY"] = "Time/div + (slower)",
        ["TG-MENU-KEY"] = "Trigger menu",
        ["TG-PSUB-KEY"] = "Trigger level -",
        ["TG-PADD-KEY"] = "Trigger level +",
        ["TG-PZERO-KEY"] = "Trigger level 0",
        ["TG-PHALF-KEY"] = "Trigger level 50%",
        ["TG-FORCE-KEY"] = "Force trigger",
        ["TG-PROBECHECK-KEY"] = "Probe check",
    };

    public static IReadOnlyList<ScopeKey> All { get; } = Load();
    public static IReadOnlyDictionary<string, ScopeKey> ByName { get; } = All.ToDictionary(k => k.Name, StringComparer.OrdinalIgnoreCase);
    public static IReadOnlyDictionary<int, ScopeKey> ByCode { get; } = All.ToDictionary(k => (int)k.Code);

    public static bool TryResolve(string? nameOrCode, out ScopeKey key)
    {
        key = null!;
        if (string.IsNullOrWhiteSpace(nameOrCode))
        {
            return false;
        }

        string text = nameOrCode.Trim();
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int code) && ByCode.TryGetValue(code, out ScopeKey? byCode))
        {
            key = byCode;
            return true;
        }

        if (ByName.TryGetValue(text, out ScopeKey? byName))
        {
            key = byName;
            return true;
        }

        // Be forgiving if a caller omits the -KEY suffix or uses underscores.
        string normalized = text.Replace('_', '-').ToUpperInvariant();
        if (!normalized.EndsWith("-KEY", StringComparison.Ordinal))
        {
            normalized += "-KEY";
        }

        return ByName.TryGetValue(normalized, out key!);
    }

    public static ScopeKey Resolve(string nameOrCode) =>
        TryResolve(nameOrCode, out ScopeKey key)
            ? key
            : throw new DsoException($"Unknown key '{nameOrCode}'. Use a key name such as CT-SINGLESEQ-KEY, CT-RS-KEY, HZ-TBADD-KEY or a code 0..48.");

    public static string Describe(string nameOrCode) =>
        TryResolve(nameOrCode, out ScopeKey key)
            ? $"{key.Name} ({key.Code}) — {key.Description}"
            : nameOrCode;

    private static IReadOnlyList<ScopeKey> Load()
    {
        SettingsLayout layout = SettingsLayout.LoadKeys();
        List<ScopeKey> keys = [];
        for (int i = 0; i < layout.Fields.Count; i++)
        {
            SettingsField field = layout.Fields[i];
            string description = Descriptions.TryGetValue(field.Name, out string? known) ? known : field.Name;
            keys.Add(new ScopeKey((byte)i, field.Name, description));
        }

        return keys;
    }
}
