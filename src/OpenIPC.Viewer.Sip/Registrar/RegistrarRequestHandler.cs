using System;
using System.Linq;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Sip.Numbering;
using SIPSorcery.SIP;

namespace OpenIPC.Viewer.Sip.Registrar;

// Turns an incoming SIP request into the response we owe it. Split from the
// transport so the decision logic — the part with the security rules in it — can
// be exercised without opening a socket.
public sealed class RegistrarRequestHandler
{
    private readonly SipGatewayOptions _options;
    private readonly NumberingPlan _plan;
    private readonly DigestAuthenticator _auth;
    private readonly RegistrationStore _registrations;
    private readonly ILogger _log;

    public RegistrarRequestHandler(
        SipGatewayOptions options,
        NumberingPlan plan,
        DigestAuthenticator auth,
        RegistrationStore registrations,
        ILogger<RegistrarRequestHandler> log)
    {
        _options = options;
        _plan = plan;
        _auth = auth;
        _registrations = registrations;
        _log = log;
    }

    public SIPResponse Handle(SIPRequest request, SIPEndPoint remoteEndPoint)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.Method switch
        {
            SIPMethodsEnum.REGISTER => HandleRegister(request, remoteEndPoint),
            SIPMethodsEnum.OPTIONS => Respond(request, SIPResponseStatusCodesEnum.Ok),

            // Call methods never reach here — the transport routes them to
            // CallManager, which needs to send several responses per request.
            _ => Respond(request, SIPResponseStatusCodesEnum.NotImplemented),
        };
    }

    private SIPResponse HandleRegister(SIPRequest request, SIPEndPoint remoteEndPoint)
    {
        var number = request.Header.To?.ToURI?.User;
        if (string.IsNullOrWhiteSpace(number))
        {
            return Respond(request, SIPResponseStatusCodesEnum.BadRequest, "No user in To header");
        }

        var entry = _plan.Find(number);

        // Cameras are represented by this gateway, they never register
        // themselves, so a REGISTER for a camera number is always someone
        // else's phone trying to become that camera.
        if (entry is null || entry.Kind != SipTargetKind.User || !entry.Enabled || string.IsNullOrEmpty(entry.Ha1))
        {
            // Answer unknown numbers exactly like a wrong password: a challenge
            // first, then 403 on the retry. Otherwise the port enumerates the plan.
            _ = AuthenticateOrChallenge(request, number, expectedHa1: null, out var unknownOutcome);
            return unknownOutcome is AuthOutcome.Invalid or AuthOutcome.LockedOut
                ? Respond(request, SIPResponseStatusCodesEnum.Forbidden)
                : Challenge(request);
        }

        if (!AuthenticateOrChallenge(request, number, entry.Ha1, out var outcome))
        {
            return outcome switch
            {
                AuthOutcome.LockedOut => Respond(request, SIPResponseStatusCodesEnum.Forbidden, "Account temporarily locked"),
                AuthOutcome.Invalid => Respond(request, SIPResponseStatusCodesEnum.Forbidden),
                _ => Challenge(request),
            };
        }

        var contact = request.Header.Contact?.FirstOrDefault();
        if (contact is null)
        {
            // No Contact at all is a query for current bindings (RFC 3261 §10.2.3).
            return WithBindings(Respond(request, SIPResponseStatusCodesEnum.Ok), number);
        }

        var requestedExpiry = contact.Expires >= 0 ? contact.Expires : request.Header.Expires;

        if (requestedExpiry == 0)
        {
            if (IsWildcard(contact))
            {
                var count = _registrations.UnregisterAll(number);
                _log.LogInformation("SIP {Number} unregistered all ({Count} bindings)", number, count);
            }
            else
            {
                _registrations.Unregister(number, contact.ContactURI.ToString());
                _log.LogInformation("SIP {Number} unregistered {Contact}", number, contact.ContactURI);
            }

            return Respond(request, SIPResponseStatusCodesEnum.Ok);
        }

        if (IsWildcard(contact))
        {
            // "*" only means anything together with Expires: 0.
            return Respond(request, SIPResponseStatusCodesEnum.BadRequest, "Wildcard contact requires Expires: 0");
        }

        // Clamp rather than reject: phones that ask for a week get an hour and
        // simply re-register, which is exactly what the Expires in our 200 says.
        // Contact.Expires is a long on the wire; the clamp puts it back in our
        // own range, which is int by construction.
        var granted = requestedExpiry < 0
            ? _options.MaxExpirySeconds
            : (int)Math.Clamp(requestedExpiry, _options.MinExpirySeconds, _options.MaxExpirySeconds);

        var binding = _registrations.Register(
            number,
            contact.ContactURI.ToString(),
            remoteEndPoint?.ToString() ?? "unknown",
            granted,
            request.Header.CallId,
            request.Header.CSeq);

        _log.LogInformation(
            "SIP {Number} registered at {Contact} from {Remote} for {Expiry}s",
            number, binding.ContactUri, binding.RemoteEndPoint, granted);

        var response = Respond(request, SIPResponseStatusCodesEnum.Ok);
        response.Header.Expires = granted;
        return WithBindings(response, number);
    }

    // Returns true when the request carried credentials that check out. When it
    // returns false, `outcome` tells the caller whether to challenge (no or
    // stale credentials) or refuse (wrong password / locked out).
    private bool AuthenticateOrChallenge(SIPRequest request, string number, string? expectedHa1, out AuthOutcome outcome)
    {
        var header = request.Header.AuthenticationHeaders?.FirstOrDefault();
        if (header?.SIPDigest is null || string.IsNullOrEmpty(header.SIPDigest.Nonce))
        {
            outcome = AuthOutcome.Stale;
            return false;
        }

        var digest = header.SIPDigest;
        var credentials = new DigestCredentials(
            Username: string.IsNullOrEmpty(digest.Username) ? number : digest.Username,
            Realm: digest.Realm ?? string.Empty,
            Nonce: digest.Nonce,
            Uri: digest.URI ?? string.Empty,
            Response: digest.Response ?? string.Empty,
            Qop: string.IsNullOrEmpty(digest.Qop) ? null : digest.Qop,
            NonceCount: digest.NonceCount > 0 ? digest.NonceCount.ToString("x8", System.Globalization.CultureInfo.InvariantCulture) : null,
            CNonce: string.IsNullOrEmpty(digest.Cnonce) ? null : digest.Cnonce);

        outcome = _auth.Verify(credentials, request.Method.ToString(), expectedHa1);
        if (outcome != AuthOutcome.Ok)
        {
            _log.LogWarning("SIP auth {Outcome} for {Number} from {Realm}", outcome, number, credentials.Realm);
        }

        return outcome == AuthOutcome.Ok;
    }

    private SIPResponse Challenge(SIPRequest request)
    {
        var response = Respond(request, SIPResponseStatusCodesEnum.Unauthorised);
        var auth = new SIPAuthenticationHeader(
            SIPAuthorisationHeadersEnum.WWWAuthenticate, _options.Realm, _auth.IssueNonce());
        response.Header.AuthenticationHeaders.Add(auth);
        return response;
    }

    // Echo back what we now believe about this number, as the RFC expects a
    // registrar to do — it is also the only way a phone can see its granted
    // expiry without guessing.
    private SIPResponse WithBindings(SIPResponse response, string number)
    {
        var bindings = _registrations.Get(number);
        if (bindings.Count > 0)
        {
            response.Header.Contact = bindings
                .Select(b => new SIPContactHeader(null, SIPURI.ParseSIPURI(b.ContactUri)))
                .ToList();
        }

        return response;
    }

    private static bool IsWildcard(SIPContactHeader contact) =>
        contact.ContactURI is null || contact.ContactURI.ToString() == "*";

    private static SIPResponse Respond(SIPRequest request, SIPResponseStatusCodesEnum status, string? reason = null) =>
        SIPResponse.GetResponse(request, status, reason);
}
