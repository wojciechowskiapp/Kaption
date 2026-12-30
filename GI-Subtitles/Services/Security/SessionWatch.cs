namespace GI_Subtitles.Services.Security;

public enum SessionChange
{
    None,
    SignedOut,
    SignedIn,
}

/// <summary>
/// On the UI thread, treat sign-in as lost only when the service clears it.
/// A local clock change is insufficient.
/// </summary>
public sealed class SessionWatch(LicenseService license)
{
    private string _seen = license.CurrentActivation?.DeviceSessionJwt;

    public SessionChange Next()
    {
        string now = license.CurrentActivation?.DeviceSessionJwt;
        if (now == _seen) return SessionChange.None;
        _seen = now;
        return string.IsNullOrEmpty(now) ? SessionChange.SignedOut : SessionChange.SignedIn;
    }
}
