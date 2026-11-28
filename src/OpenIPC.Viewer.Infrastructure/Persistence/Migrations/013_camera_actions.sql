-- Camera actions — user-defined SSH commands surfaced as buttons in the Live
-- grid action bar (global actions, CameraId NULL) and the single-camera view
-- (global + the camera's own). RequireConfirmation gates a prompt before the
-- command is sent, the guard for physical actions like "Open door". No FK on
-- CameraId: foreign keys aren't enforced app-wide, so per-camera rows are
-- removed by CameraDirectoryService when a camera is deleted.
CREATE TABLE IF NOT EXISTS CameraActions (
    Id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    CameraId            TEXT    NULL,
    Name                TEXT    NOT NULL,
    Command             TEXT    NOT NULL,
    Icon                TEXT    NULL,
    RequireConfirmation INTEGER NOT NULL DEFAULT 1,
    SortOrder           INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXISTS IX_CameraActions_Camera ON CameraActions (CameraId, SortOrder);
