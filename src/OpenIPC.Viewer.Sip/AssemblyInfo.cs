using System.Runtime.CompilerServices;

// The RTP-level helpers (law conversion, header rewriting) are implementation
// details of the relay, not part of the plugin's surface — but they are exactly
// the kind of bit-twiddling that must be unit-tested. Opened to the test
// assembly rather than made public.
[assembly: InternalsVisibleTo("OpenIPC.Viewer.Sip.Tests")]
