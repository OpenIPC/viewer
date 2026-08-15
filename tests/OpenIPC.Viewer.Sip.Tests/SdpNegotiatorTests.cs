using OpenIPC.Viewer.Sip.Calls;

namespace OpenIPC.Viewer.Sip.Tests;

public class SdpNegotiatorTests
{
    private const string AudioVideoOffer = """
        v=0
        o=phone 1 1 IN IP4 192.168.1.50
        s=call
        c=IN IP4 192.168.1.50
        t=0 0
        m=audio 4000 RTP/AVP 0 8 101
        a=rtpmap:0 PCMU/8000
        a=rtpmap:8 PCMA/8000
        a=sendrecv
        m=video 4002 RTP/AVP 96
        a=rtpmap:96 H264/90000
        a=recvonly
        """;

    [Fact]
    public void ReadsTheCallersPortsAndCodec()
    {
        var result = SdpNegotiator.Negotiate(AudioVideoOffer, cameraHasBackchannel: true);

        Assert.Null(result.Rejection);
        var media = result.Media!;
        Assert.Equal("192.168.1.50", media.RemoteAddress);
        Assert.Equal(4000, media.RemoteAudioPort);
        Assert.Equal(4002, media.RemoteVideoPort);
        Assert.False(media.ALaw); // PCMU listed first
        Assert.True(media.HasVideo);
        Assert.True(media.TalkSupported);
    }

    [Fact]
    public void FallsBackToALawWhenThatIsAllTheCallerOffers()
    {
        var offer = AudioVideoOffer.Replace("m=audio 4000 RTP/AVP 0 8 101", "m=audio 4000 RTP/AVP 8 101", StringComparison.Ordinal);

        var result = SdpNegotiator.Negotiate(offer, cameraHasBackchannel: false);

        Assert.Null(result.Rejection);
        Assert.True(result.Media!.ALaw);
    }

    [Fact]
    public void RefusesACallerWithoutG711()
    {
        var offer = AudioVideoOffer.Replace("m=audio 4000 RTP/AVP 0 8 101", "m=audio 4000 RTP/AVP 111", StringComparison.Ordinal);

        var result = SdpNegotiator.Negotiate(offer, cameraHasBackchannel: false);

        Assert.Null(result.Media);
        Assert.Contains("G.711", result.Rejection!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AudioOnlyCallersAreFine()
    {
        var offer = string.Join("\n", AudioVideoOffer.Split('\n').TakeWhile(l => !l.StartsWith("m=video", StringComparison.Ordinal)));

        var result = SdpNegotiator.Negotiate(offer, cameraHasBackchannel: false);

        Assert.Null(result.Rejection);
        Assert.False(result.Media!.HasVideo);
    }

    [Fact]
    public void AVideoLineWithoutH264IsIgnoredRatherThanFatal()
    {
        var offer = AudioVideoOffer
            .Replace("m=video 4002 RTP/AVP 96", "m=video 4002 RTP/AVP 99", StringComparison.Ordinal)
            .Replace("a=rtpmap:96 H264/90000", "a=rtpmap:99 H265/90000", StringComparison.Ordinal);

        var result = SdpNegotiator.Negotiate(offer, cameraHasBackchannel: false);

        // The caller still gets audio; H.265 in a SIP call is not something we
        // pretend to support.
        Assert.Null(result.Rejection);
        Assert.False(result.Media!.HasVideo);
    }

    [Fact]
    public void RejectsAnOfferWithNoAudioOrNoSdpAtAll()
    {
        Assert.NotNull(SdpNegotiator.Negotiate(null, false).Rejection);
        Assert.NotNull(SdpNegotiator.Negotiate("v=0\r\nm=video 4002 RTP/AVP 96\r\n", false).Rejection);
    }

    [Fact]
    public void AnswerIsSendonlyWhenTheCameraHasNoSpeaker()
    {
        var media = SdpNegotiator.Negotiate(AudioVideoOffer, cameraHasBackchannel: false).Media!;

        var answer = SdpNegotiator.BuildAnswer(media, "192.168.1.10", 20000, 20002);

        Assert.Contains("a=sendonly", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("a=sendrecv", answer, StringComparison.Ordinal);
    }

    [Fact]
    public void AnswerIsSendrecvWhenTalkIsPossible()
    {
        var media = SdpNegotiator.Negotiate(AudioVideoOffer, cameraHasBackchannel: true).Media!;

        var answer = SdpNegotiator.BuildAnswer(media, "192.168.1.10", 20000, 20002);

        Assert.Contains("m=audio 20000 RTP/AVP 0", answer, StringComparison.Ordinal);
        Assert.Contains("a=rtpmap:0 PCMU/8000", answer, StringComparison.Ordinal);
        Assert.Contains("a=sendrecv", answer, StringComparison.Ordinal);
    }

    [Fact]
    public void AnswerDescribesH264TheWayThePhoneNeeds()
    {
        var media = SdpNegotiator.Negotiate(AudioVideoOffer, cameraHasBackchannel: true).Media!;

        var answer = SdpNegotiator.BuildAnswer(media, "192.168.1.10", 20000, 20002);

        Assert.Contains("m=video 20002 RTP/AVP 96", answer, StringComparison.Ordinal);
        Assert.Contains("a=rtpmap:96 H264/90000", answer, StringComparison.Ordinal);
        Assert.Contains("packetization-mode=1", answer, StringComparison.Ordinal);
    }

    [Fact]
    public void MediaLevelConnectionAddressWinsOverTheSessionOne()
    {
        var offer = AudioVideoOffer.Replace(
            "m=audio 4000 RTP/AVP 0 8 101",
            "m=audio 4000 RTP/AVP 0 8 101\nc=IN IP4 10.10.10.10",
            StringComparison.Ordinal);

        var result = SdpNegotiator.Negotiate(offer, cameraHasBackchannel: false);

        Assert.Equal("10.10.10.10", result.Media!.RemoteAddress);
    }
}
