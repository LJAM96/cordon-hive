namespace Hive.App.Services;

/// <summary>
/// Cordon Hive is deployed in a single laboratory, so every workstation, asset, location and ticket
/// belongs to the same site. The server still records a site on each item; this is the one it uses.
/// </summary>
public static class LabSite
{
    public const string Id = "CCU-LAB";
}
