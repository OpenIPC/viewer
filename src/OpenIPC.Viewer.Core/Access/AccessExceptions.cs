using System;

namespace OpenIPC.Viewer.Core.Access;

// Thrown when an .ovac file can't be parsed or its envelope fails integrity
// checks (truncated, tampered, wrong format/version). Distinct from a wrong
// password — corruption is unrecoverable, a bad password is retryable.
public sealed class AccessConfigCorruptException : Exception
{
    public AccessConfigCorruptException(string message) : base(message) { }
    public AccessConfigCorruptException(string message, Exception inner) : base(message, inner) { }
}

// Thrown when a principal's password fails to unwrap the file master key. The
// AES-GCM auth tag is the verifier, so this is raised on the tag mismatch — the
// login UI catches it to show "wrong password" and let the user retry.
public sealed class InvalidAccessPasswordException : Exception
{
    public InvalidAccessPasswordException(string message) : base(message) { }
}
