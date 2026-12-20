using OpenIPC.Viewer.Sip.Calls;

namespace OpenIPC.Viewer.Sip.Tests;

// The bits between the camera and the caller: ffmpeg arguments, port handout,
// and the G.711 law conversion that keeps a PCMA phone talking to a PCMU camera.
public class MediaPlumbingTests
{
    [Fact]
    public void VideoIsCopiedNotTranscoded()
    {
        var args = FfmpegArgs.BuildVideo("rtsp://cam/stream", "192.168.1.50", 4002, 20002);

        Assert.Contains("-c:v copy", args, StringComparison.Ordinal);
        Assert.Contains("-payload_type 96", args, StringComparison.Ordinal);
        Assert.Contains("rtp://192.168.1.50:4002?localrtpport=20002", args, StringComparison.Ordinal);
        // SPS/PPS ahead of every keyframe, or a phone joining mid-stream sees black.
        Assert.Contains("dump_extra", args, StringComparison.Ordinal);
        Assert.Contains("-rtsp_transport tcp", args, StringComparison.Ordinal);
        // -stimeout was removed in ffmpeg 7 and makes the whole command line
        // fail to parse; this guards against re-introducing it from memory.
        Assert.DoesNotContain("-stimeout", args, StringComparison.Ordinal);
        Assert.Contains("-timeout 5000000", args, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "pcm_alaw", 8)]
    [InlineData(false, "pcm_mulaw", 0)]
    public void AudioIsTranscodedToTheLawTheCallerAsked(bool aLaw, string codec, int payload)
    {
        var args = FfmpegArgs.BuildAudio("rtsp://cam/stream", 20004, aLaw);

        Assert.Contains($"-c:a {codec}", args, StringComparison.Ordinal);
        Assert.Contains($"-payload_type {payload}", args, StringComparison.Ordinal);
        Assert.Contains("-ar 8000 -ac 1", args, StringComparison.Ordinal);
        // Audio goes to our relay, never straight to the phone.
        Assert.Contains("rtp://127.0.0.1:20004", args, StringComparison.Ordinal);
    }

    [Fact]
    public void CameraPasswordsWithAwkwardCharactersSurviveTheUrl()
    {
        var url = FfmpegArgs.BuildRtspUrl(new Uri("rtsp://192.168.1.64:554/stream"), "admin", "p@ss:word/1");

        Assert.Contains("admin", url, StringComparison.Ordinal);
        Assert.DoesNotContain("p@ss:word/1", url, StringComparison.Ordinal);
        Assert.Contains("p%40ss%3Aword%2F1", url, StringComparison.Ordinal);
    }

    [Fact]
    public void CredentialsAlreadyInTheUriAreLeftAlone()
    {
        var url = FfmpegArgs.BuildRtspUrl(new Uri("rtsp://root:secret@192.168.1.64:554/stream"), "admin", "other");

        Assert.Contains("root:secret@", url, StringComparison.Ordinal);
    }

    [Fact]
    public void PortsComeOutEvenAndUnique()
    {
        var allocator = new RtpPortAllocator(20000, 20010);
        var seen = new HashSet<int>();

        for (var i = 0; i < 5; i++)
        {
            Assert.True(allocator.TryAllocate(out var port));
            Assert.Equal(0, port % 2);
            Assert.InRange(port, 20000, 20010);
            Assert.True(seen.Add(port), "the same port was handed out twice");
        }

        // Range exhausted — the call is refused rather than colliding.
        Assert.False(allocator.TryAllocate(out _));

        allocator.Release(seen.First());
        Assert.True(allocator.TryAllocate(out _));
    }

    [Fact]
    public void EveryULawCodeSurvivesADecodeEncodeRoundTrip()
    {
        for (var i = 0; i < 256; i++)
        {
            var code = (byte)i;
            // G.711 µ-law has two zero codes (0x7F = -0 and 0xFF = +0); 16-bit
            // linear PCM has only one zero, so -0 canonicalises to +0.
            var expected = code == 0x7F ? (byte)0xFF : code;
            Assert.Equal(expected, G711.LinearToULaw(G711.ULawToLinear(code)));
        }
    }

    [Fact]
    public void EveryALawCodeSurvivesADecodeEncodeRoundTrip()
    {
        for (var i = 0; i < 256; i++)
        {
            var code = (byte)i;
            Assert.Equal(code, G711.LinearToALaw(G711.ALawToLinear(code)));
        }
    }

    [Fact]
    public void LawConversionStaysCloseToTheOriginalSample()
    {
        // Not lossless — the two curves quantise differently — but a PCMA phone
        // heard through a PCMU camera must not come out as noise.
        for (var i = 0; i < 256; i++)
        {
            var original = G711.ALawToLinear((byte)i);
            var throughULaw = G711.ULawToLinear(G711.ALawToULaw((byte)i));
            var tolerance = Math.Max(256, Math.Abs(original) / 8);

            Assert.InRange(throughULaw, original - tolerance, original + tolerance);
        }
    }

    [Fact]
    public void ConvertingAPacketRewritesThePayloadTypeAndKeepsTheHeader()
    {
        // Minimal RTP header (v2, no CSRC), PT 0 (PCMU), plus two samples.
        var packet = new byte[] { 0x80, 0x00, 0x12, 0x34, 0, 0, 0, 1, 0, 0, 0, 2, 0xFF, 0x7F };

        var converted = AudioRelay.ConvertLaw(packet, toALaw: true);

        Assert.Equal(SdpNegotiator.PayloadPcma, converted[1] & 0x7F);
        Assert.Equal(packet.Length, converted.Length);
        Assert.Equal(packet[2..12], converted[2..12]); // sequence, timestamp, SSRC untouched
        Assert.Equal(G711.ULawToALaw(packet[12]), converted[12]);
        Assert.Equal(G711.ULawToALaw(packet[13]), converted[13]);
    }

    [Fact]
    public void ConvertingRespectsCsrcHeadersAndIgnoresRunts()
    {
        // CC=1 → header is 16 bytes; the CSRC must not be transcoded as audio.
        var packet = new byte[] { 0x81, 0x00, 0, 1, 0, 0, 0, 1, 0, 0, 0, 2, 0xAA, 0xBB, 0xCC, 0xDD, 0x55 };

        var converted = AudioRelay.ConvertLaw(packet, toALaw: true);

        Assert.Equal(packet[12..16], converted[12..16]);
        Assert.Equal(G711.ULawToALaw(packet[16]), converted[16]);

        var runt = new byte[] { 0x80, 0x00 };
        Assert.Same(runt, AudioRelay.ConvertLaw(runt, toALaw: true));
    }
}
