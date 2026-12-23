using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenIPC.Viewer.Sip.Registrar;

namespace OpenIPC.Viewer.Sip.Numbering;

// Who has which number. Lives in the plugin's own data directory as
// numbering.json — deliberately not in the host database: a plugin has no
// business migrating the product's schema, and this way the whole feature is
// removable by deleting a folder.
public sealed class NumberingPlan
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly string _realm;
    private readonly object _gate = new();
    private readonly Dictionary<string, SipExtensionEntry> _byNumber = new(StringComparer.Ordinal);

    public NumberingPlan(string path, string realm)
    {
        _path = path;
        _realm = realm;
        Load();
    }

    public IReadOnlyList<SipExtensionEntry> All
    {
        get
        {
            lock (_gate)
            {
                return _byNumber.Values.OrderBy(e => e.Number, StringComparer.Ordinal).ToList();
            }
        }
    }

    public SipExtensionEntry? Find(string number)
    {
        lock (_gate)
        {
            return _byNumber.GetValueOrDefault(number);
        }
    }

    public SipExtensionEntry? FindByCamera(Guid cameraId)
    {
        var target = cameraId.ToString("D");
        lock (_gate)
        {
            return _byNumber.Values.FirstOrDefault(
                e => e.Kind == SipTargetKind.Camera && string.Equals(e.Target, target, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool TryAssignCamera(string number, Guid cameraId, string displayName, out string error)
    {
        if (!ValidateNumber(number, out error))
        {
            return false;
        }

        var target = cameraId.ToString("D");
        lock (_gate)
        {
            if (_byNumber.TryGetValue(number, out var existing) &&
                !(existing.Kind == SipTargetKind.Camera && string.Equals(existing.Target, target, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"number {number} is already used by {Describe(existing)}";
                return false;
            }

            // One camera, one number: two numbers ringing the same camera would
            // make call routing and the UI ambiguous for no gain.
            var other = _byNumber.Values.FirstOrDefault(
                e => e.Kind == SipTargetKind.Camera
                     && string.Equals(e.Target, target, StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(e.Number, number, StringComparison.Ordinal));
            if (other is not null)
            {
                error = $"this camera already has number {other.Number}";
                return false;
            }

            _byNumber[number] = new SipExtensionEntry(number, SipTargetKind.Camera, target, displayName);
            Save();
        }

        error = string.Empty;
        return true;
    }

    public bool TryAssignUser(string number, string password, string displayName, out string error)
    {
        if (!ValidateNumber(number, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
        {
            error = "password must be at least 8 characters";
            return false;
        }

        lock (_gate)
        {
            if (_byNumber.TryGetValue(number, out var existing) && existing.Kind != SipTargetKind.User)
            {
                error = $"number {number} is already used by {Describe(existing)}";
                return false;
            }

            // The SIP username is the number itself — one identifier instead of
            // two is one less thing to get wrong in a phone's account screen.
            _byNumber[number] = new SipExtensionEntry(
                number,
                SipTargetKind.User,
                number,
                displayName,
                SipDigest.ComputeHa1(number, _realm, password));
            Save();
        }

        error = string.Empty;
        return true;
    }

    public bool Remove(string number)
    {
        lock (_gate)
        {
            if (!_byNumber.Remove(number))
            {
                return false;
            }

            Save();
            return true;
        }
    }

    public bool SetEnabled(string number, bool enabled)
    {
        lock (_gate)
        {
            if (!_byNumber.TryGetValue(number, out var entry))
            {
                return false;
            }

            _byNumber[number] = entry with { Enabled = enabled };
            Save();
            return true;
        }
    }

    // Numbers are dialled on phone keypads, so digits only; the length band keeps
    // them apart from anything that could be mistaken for an outside number.
    public static bool ValidateNumber(string? number, out string error)
    {
        if (string.IsNullOrWhiteSpace(number))
        {
            error = "number is empty";
            return false;
        }

        if (number.Length is < 2 or > 7)
        {
            error = "number must be 2 to 7 digits";
            return false;
        }

        foreach (var c in number)
        {
            if (c is < '0' or > '9')
            {
                error = "number must contain digits only";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private static string Describe(SipExtensionEntry entry) =>
        entry.Kind == SipTargetKind.Camera ? $"camera '{entry.DisplayName}'" : $"user '{entry.DisplayName}'";

    private void Load()
    {
        if (!File.Exists(_path))
        {
            return;
        }

        try
        {
            var entries = JsonSerializer.Deserialize<List<SipExtensionEntry>>(File.ReadAllText(_path), Json);
            if (entries is null)
            {
                return;
            }

            foreach (var entry in entries.Where(e => !string.IsNullOrWhiteSpace(e.Number)))
            {
                _byNumber[entry.Number] = entry;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Refusing to start over a corrupt plan would take the whole gateway
            // down; starting with an empty plan is visible (no number answers)
            // and recoverable.
        }
    }

    private void Save()
    {
        var payload = JsonSerializer.Serialize(
            _byNumber.Values.OrderBy(e => e.Number, StringComparer.Ordinal).ToList(), Json);

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Write-then-replace: a half-written plan after a power cut would lose
        // every number, and these are hand-entered.
        var temp = _path + ".tmp";
        File.WriteAllText(temp, payload);
        File.Move(temp, _path, overwrite: true);
    }
}
