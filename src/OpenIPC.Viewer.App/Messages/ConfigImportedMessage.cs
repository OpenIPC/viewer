namespace OpenIPC.Viewer.App.Messages;

// Broadcast after a config import (Phase 19.2) so the grid and library reload
// to reflect the freshly imported cameras / layouts without an app restart.
// Also sent when the cloud sync adds or removes the account's cameras
// (CloudCameraSyncService) — to the grid and library it is the same event.
public sealed record ConfigImportedMessage;
