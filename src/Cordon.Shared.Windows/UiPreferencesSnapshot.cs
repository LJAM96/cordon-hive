using System.Text.Json;

namespace Cordon.Shared.Windows;

public sealed record UiPreferencesSnapshot
{
    public const string ThemeSystem = "System";
    public const string ThemeLight = "Light";
    public const string ThemeDark = "Dark";
    public const string DensityStandard = "Standard";
    public const string DensityCompact = "Compact";

    public string ThemePreference { get; init; } = ThemeSystem;
    public string UiDensity { get; init; } = DensityStandard;
    public bool ReducedMotion { get; init; }
    public bool HideWidgetWhenZero { get; init; }
    public double StorageWarningPercent { get; init; } = 80.0;
    public double StorageCriticalPercent { get; init; } = 90.0;
    public string WorkstationsSortColumn { get; init; } = "Workstation";
    public bool WorkstationsSortDescending { get; init; }
    public string[] WorkstationsHiddenColumns { get; init; } = Array.Empty<string>();

    public UiPreferencesSnapshot Normalize()
    {
        var theme = ThemePreference switch
        {
            var t when string.Equals(t, ThemeLight, StringComparison.OrdinalIgnoreCase) => ThemeLight,
            var t when string.Equals(t, ThemeDark, StringComparison.OrdinalIgnoreCase) => ThemeDark,
            _ => ThemeSystem
        };

        var density = string.Equals(UiDensity, DensityCompact, StringComparison.OrdinalIgnoreCase)
            ? DensityCompact
            : DensityStandard;

        var warn = double.IsFinite(StorageWarningPercent)
            ? Math.Clamp(StorageWarningPercent, 50.0, 95.0)
            : 80.0;
        var crit = double.IsFinite(StorageCriticalPercent)
            ? Math.Clamp(StorageCriticalPercent, warn + 1.0 <= 99.0 ? warn + 1.0 : 99.0, 99.0)
            : Math.Max(warn + 5.0, 90.0);

        var sortCol = string.IsNullOrWhiteSpace(WorkstationsSortColumn)
            ? "Workstation"
            : WorkstationsSortColumn.Trim();

        var hiddenCols = WorkstationsHiddenColumns is { Length: > 0 }
            ? WorkstationsHiddenColumns
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : Array.Empty<string>();

        return new UiPreferencesSnapshot
        {
            ThemePreference = theme,
            UiDensity = density,
            ReducedMotion = ReducedMotion,
            HideWidgetWhenZero = HideWidgetWhenZero,
            StorageWarningPercent = warn,
            StorageCriticalPercent = Math.Min(99.0, Math.Max(warn, crit)),
            WorkstationsSortColumn = sortCol,
            WorkstationsSortDescending = WorkstationsSortDescending,
            WorkstationsHiddenColumns = hiddenCols
        };
    }

    public static UiPreferencesSnapshot FromJsonElement(JsonElement root)
    {
        if (!root.TryGetProperty("UiPreferences", out var ui))
        {
            return new UiPreferencesSnapshot();
        }

        var theme = ui.TryGetProperty("ThemePreference", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() ?? ThemeSystem
            : ThemeSystem;
        var density = ui.TryGetProperty("UiDensity", out var d) && d.ValueKind == JsonValueKind.String
            ? d.GetString() ?? DensityStandard
            : DensityStandard;
        var reduced = ui.TryGetProperty("ReducedMotion", out var r) && r.ValueKind is JsonValueKind.True or JsonValueKind.False
            && r.GetBoolean();
        var hideZero = ui.TryGetProperty("HideWidgetWhenZero", out var h) && h.ValueKind is JsonValueKind.True or JsonValueKind.False
            && h.GetBoolean();
        var warn = ui.TryGetProperty("StorageWarningPercent", out var w) && w.TryGetDouble(out var wVal)
            ? wVal
            : 80.0;
        var crit = ui.TryGetProperty("StorageCriticalPercent", out var c) && c.TryGetDouble(out var cVal)
            ? cVal
            : 90.0;
        var sortCol = ui.TryGetProperty("WorkstationsSortColumn", out var sc) && sc.ValueKind == JsonValueKind.String
            ? sc.GetString() ?? "Workstation"
            : "Workstation";
        var sortDesc = ui.TryGetProperty("WorkstationsSortDescending", out var sd) && sd.ValueKind is JsonValueKind.True or JsonValueKind.False
            && sd.GetBoolean();

        var hiddenList = new List<string>();
        if (ui.TryGetProperty("WorkstationsHiddenColumns", out var hc) && hc.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in hc.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } colName)
                {
                    hiddenList.Add(colName);
                }
            }
        }

        return new UiPreferencesSnapshot
        {
            ThemePreference = theme,
            UiDensity = density,
            ReducedMotion = reduced,
            HideWidgetWhenZero = hideZero,
            StorageWarningPercent = warn,
            StorageCriticalPercent = crit,
            WorkstationsSortColumn = sortCol,
            WorkstationsSortDescending = sortDesc,
            WorkstationsHiddenColumns = hiddenList.ToArray()
        }.Normalize();
    }
}
