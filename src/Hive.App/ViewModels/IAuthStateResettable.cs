namespace Hive.App.ViewModels;

/// <summary>
/// Implemented by singleton page ViewModels so sign-out, auth expiry, or permission changes
/// clear cached sensitive in-memory data immediately.
/// </summary>
public interface IAuthStateResettable
{
    void ClearSensitiveState();
}
