using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Access;

// Loads, authenticates against, and writes the interim .ovac access config.
// Implementation (crypto + file codec) lives in Infrastructure; the interface
// is in Core so ViewModels and the login gate depend only on the abstraction.
//
// Lifecycle: ExistsAsync → (login gate) LoadAsync to list users → Authenticate*
// to unlock → GetCredentialsAsync per camera while streaming. A single service
// instance holds the unlocked file master key for the run after a successful
// Authenticate*, so it is registered as a singleton.
public interface IAccessConfigService
{
    // True if an .ovac file is present at the configured path. The app stays in
    // unrestricted mode when this is false.
    Task<bool> ExistsAsync(CancellationToken ct);

    // The public catalogue (cameras + user roster, NO credentials). Display
    // names and camera metadata are stored in the clear so the login screen can
    // list users before any password is entered; only credentials + the file
    // master key are encrypted. Throws AccessConfigCorruptException on a bad file.
    Task<AccessConfig> LoadAsync(CancellationToken ct);

    // Verify a user's password by unwrapping the file master key with it. On
    // success the key is held in-memory for this run and the matching AccessUser
    // is returned; on failure throws InvalidAccessPasswordException.
    Task<AccessUser> AuthenticateAsync(AccessUserId userId, string password, CancellationToken ct);

    // Same, for the administrator principal (not part of the employee roster).
    // Returns a synthetic admin user: every camera, Permission.All.
    Task<AccessUser> AuthenticateAdminAsync(string password, CancellationToken ct);

    // Decrypt one camera's RTSP credentials using the unlocked file master key.
    // Returns null if the camera carries no stored credentials. Throws if called
    // before a successful Authenticate* (the key isn't available yet).
    Task<CameraCredentials?> GetCredentialsAsync(CameraId cameraId, CancellationToken ct);

    // Provision a brand-new .ovac from scratch (admin UI "create"). Generates a
    // fresh file master key, encrypts each camera's credentials under it, and
    // wraps the key under the admin password and every user's initial password.
    // Overwrites any existing file at the configured path.
    Task CreateAsync(AccessConfigProvision provision, CancellationToken ct);
}

// Write-side input for CreateAsync. Carries the plaintext material (admin
// password, per-camera credentials, per-user initial passwords) that the codec
// consumes once to build the encrypted envelope and then discards. Never
// persisted or returned by the read API.
public sealed record AccessConfigProvision(
    string AdminPassword,
    IReadOnlyList<CameraProvision> Cameras,
    IReadOnlyList<UserProvision> Users);

public sealed record CameraProvision(
    AccessCameraEntry Camera,
    CameraCredentials? Credentials);

public sealed record UserProvision(
    AccessUserId Id,
    string DisplayName,
    string Password,
    IReadOnlyList<CameraId> Cameras,
    Permission Permissions);
