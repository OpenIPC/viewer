using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenIPC.Viewer.Sip.Registrar;

// Where a registered number can currently be reached.
public sealed record SipBinding(
    string Number,
    string ContactUri,
    string RemoteEndPoint,
    DateTimeOffset ExpiresAt,
    string CallId,
    int CSeq);

// In-memory location service: number → live contacts. Deliberately not
// persisted — a registration is a statement about right now, and phones
// re-register within a minute of the gateway coming back. Persisting it would
// mean confidently routing calls to devices that are long gone.
public sealed class RegistrationStore
{
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, SipBinding>> _byNumber = new(StringComparer.Ordinal);

    public RegistrationStore(Func<DateTimeOffset>? clock = null) =>
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

    // One phone re-registering keeps its slot (keyed by contact), a second phone
    // on the same number adds one — that is how a desktop and a mobile share an
    // extension and both ring.
    public SipBinding Register(string number, string contactUri, string remoteEndPoint, int expirySeconds, string callId, int cseq)
    {
        var binding = new SipBinding(
            number, contactUri, remoteEndPoint, _clock().AddSeconds(expirySeconds), callId, cseq);

        lock (_gate)
        {
            if (!_byNumber.TryGetValue(number, out var contacts))
            {
                contacts = new Dictionary<string, SipBinding>(StringComparer.OrdinalIgnoreCase);
                _byNumber[number] = contacts;
            }

            contacts[contactUri] = binding;
        }

        return binding;
    }

    // Expires=0 is how a phone says "I'm going away" (RFC 3261 §10.2.2).
    public bool Unregister(string number, string contactUri)
    {
        lock (_gate)
        {
            if (!_byNumber.TryGetValue(number, out var contacts) || !contacts.Remove(contactUri))
            {
                return false;
            }

            if (contacts.Count == 0)
            {
                _byNumber.Remove(number);
            }

            return true;
        }
    }

    public int UnregisterAll(string number)
    {
        lock (_gate)
        {
            if (!_byNumber.TryGetValue(number, out var contacts))
            {
                return 0;
            }

            _byNumber.Remove(number);
            return contacts.Count;
        }
    }

    public IReadOnlyList<SipBinding> Get(string number)
    {
        var now = _clock();
        lock (_gate)
        {
            if (!_byNumber.TryGetValue(number, out var contacts))
            {
                return Array.Empty<SipBinding>();
            }

            return contacts.Values.Where(b => b.ExpiresAt > now).ToList();
        }
    }

    public bool IsRegistered(string number) => Get(number).Count > 0;

    public IReadOnlyList<SipBinding> All()
    {
        var now = _clock();
        lock (_gate)
        {
            return _byNumber.Values.SelectMany(c => c.Values).Where(b => b.ExpiresAt > now).ToList();
        }
    }

    // Drops what has timed out. Expired bindings are already invisible to Get();
    // this just stops the dictionary from growing forever.
    public int Sweep()
    {
        var now = _clock();
        var removed = 0;

        lock (_gate)
        {
            foreach (var number in _byNumber.Keys.ToList())
            {
                var contacts = _byNumber[number];
                foreach (var contact in contacts.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToList())
                {
                    contacts.Remove(contact);
                    removed++;
                }

                if (contacts.Count == 0)
                {
                    _byNumber.Remove(number);
                }
            }
        }

        return removed;
    }
}
