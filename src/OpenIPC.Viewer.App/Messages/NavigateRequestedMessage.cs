namespace OpenIPC.Viewer.App.Messages;

// A page asking the shell to switch to another destination. The More screen is
// the only sender today: it lists the destinations that don't fit the bottom
// strip, and pages have no reference to MainWindowViewModel to navigate with.
public sealed record NavigateRequestedMessage(string Target);
