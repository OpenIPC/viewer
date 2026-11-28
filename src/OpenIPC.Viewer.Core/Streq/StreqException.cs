using System;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// A non-success response from the coordinator. Error bodies are
/// <c>{ code, message }</c> (spec §4). Callers switch on
/// <see cref="StatusCode"/>: 401 → re-auth, 403 → no access, 404/409/410 →
/// user-facing messages.
/// </summary>
public class StreqException : Exception
{
    public int StatusCode { get; }

    /// <summary>Machine-readable error code from the body, when present.</summary>
    public string? Code { get; }

    public StreqException(int statusCode, string? code, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>
/// Thrown when a Streq call is attempted before the server URL / access token
/// have been configured (Settings → Streq, B3).
/// </summary>
public sealed class StreqNotConfiguredException : StreqException
{
    public StreqNotConfiguredException()
        : base(0, "not_configured", "Streq server URL or access token is not set") { }
}
