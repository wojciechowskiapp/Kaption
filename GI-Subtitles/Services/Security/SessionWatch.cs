namespace GI_Subtitles.Services.Security;

public enum SessionChange
{
    /// <summary>The same sign-in as before: a heartbeat renewed it, or nobody could ask.</summary>
    None,
    /// <summary>The server refused the sign-in, or the player signed out.</summary>
    SignedOut,
    /// <summary>Another sign-in than the last one seen.</summary>
    SignedIn,
}

/// <summary>
/// What <see cref="LicenseService.ActivationStateChanged"/> meant for a running Kaption. A sign-in counts as gone only when
/// the service forgot it, never by this PC's clock. UI thread.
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
