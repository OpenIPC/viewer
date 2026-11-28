namespace OpenIPC.Viewer.App.Services;

// Sent by the "Sign out / switch user" action when an access.ovac governs the
// run. App (which owns the desktop window swap) handles it: signs the session
// out and re-shows the login gate. A message keeps the VM free of window/
// lifetime concerns.
public sealed record SignOutRequestedMessage;
