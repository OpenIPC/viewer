using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// B1 — resolves a camera stream through the Streq media relay. Mints a short-TTL
// relay token (POST /nodes/{id}/relay-token) and hands back the URL to play.
//
// The coordinator returns URLs that already carry the token in their path
// (`/s/{token}/api/...`), so we play them verbatim. We used to append the token as
// an `?access_token=` query parameter, which no relay could have honoured: go2rtc
// serves HLS as a chain of requests — stream.m3u8?src=X, then hls/playlist.m3u8?id=Y,
// then hls/segment.ts?id=Y — and only the first one carries our query. The playlist
// links are relative, so a path prefix is the only place a credential survives the
// whole chain. A header would not work either: neither the ffmpeg engine nor a
// browser <video> can set one on a media URL.
public sealed class CloudRelayProvider : IRemoteAccessProvider
{
    private readonly IStreqClient _streq;

    public CloudRelayProvider(IStreqClient streq) => _streq = streq;

    public string Name => "relay";

    public async Task<ResolvedStream> ResolveStreamUriAsync(string cloudNodeId, CancellationToken ct)
    {
        var relay = await _streq.GetRelayTokenAsync(cloudNodeId, ct).ConfigureAwait(false);

        // Prefer HLS — the ffmpeg engine plays it as-is; WebRTC is the fallback the
        // contract always fills in.
        var streamUri = relay.HlsUrl ?? relay.WebRtcUrl;
        return new ResolvedStream(streamUri, RemoteAccessPath.Relay, relay.ExpiresAt);
    }
}
