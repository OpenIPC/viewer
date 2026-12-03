using System;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>
/// A non-success response from the OpenIPC NVR REST API (<c>/api/v1</c>).
/// Error bodies have the form <c>{"error": "..."}</c>.
/// </summary>
public class NvrException : Exception
{
    public int StatusCode { get; }

    public NvrException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public NvrException(int statusCode, string message, Exception innerException)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// Thrown when an NVR operation is attempted before server URL and credentials
/// have been configured.
/// </summary>
public sealed class NvrNotConfiguredException : NvrException
{
    public NvrNotConfiguredException()
        : base(0, "OpenIPC NVR server URL or credentials are not configured.") { }
}
