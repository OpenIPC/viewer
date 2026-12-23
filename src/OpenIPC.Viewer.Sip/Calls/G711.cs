namespace OpenIPC.Viewer.Sip.Calls;

// A-law ↔ µ-law conversion, via the 14/13-bit linear intermediate the ITU
// specifies. Needed because the caller's flavour and the camera's backchannel
// flavour are negotiated separately: a Fanvil phone offering PCMA talking to a
// camera that only accepts PCMU is the normal case, not the exotic one.
public static class G711
{
    private const int Bias = 0x84;
    private const int Clip = 32635;

    public static short ALawToLinear(byte value)
    {
        var a = value ^ 0x55;
        var mantissa = a & 0x0F;
        var exponent = (a & 0x70) >> 4;
        var sample = mantissa << 4;

        sample = exponent switch
        {
            0 => sample + 8,
            1 => sample + 0x108,
            _ => (sample + 0x108) << (exponent - 1),
        };

        return (short)((a & 0x80) != 0 ? sample : -sample);
    }

    public static short ULawToLinear(byte value)
    {
        var u = ~value & 0xFF;
        var mantissa = u & 0x0F;
        var exponent = (u & 0x70) >> 4;
        var sample = ((mantissa << 3) + Bias) << exponent;
        sample -= Bias;

        return (short)((u & 0x80) != 0 ? -sample : sample);
    }

    public static byte LinearToALaw(short sample)
    {
        var sign = (sample & 0x8000) != 0 ? 0x00 : 0x80;
        var magnitude = sign == 0x00 ? -sample : sample;

        if (magnitude > Clip)
        {
            magnitude = Clip;
        }

        if (magnitude >= 256)
        {
            var exponent = SegmentIndex(magnitude);
            var mantissa = (magnitude >> (exponent + 3)) & 0x0F;
            return (byte)((sign | (exponent << 4) | mantissa) ^ 0x55);
        }

        return (byte)((sign | (magnitude >> 4)) ^ 0x55);
    }

    public static byte LinearToULaw(short sample)
    {
        var sign = (sample >> 8) & 0x80;
        var magnitude = sign != 0 ? -sample : sample;

        if (magnitude > Clip)
        {
            magnitude = Clip;
        }

        magnitude += Bias;
        var exponent = SegmentIndex(magnitude);
        var mantissa = (magnitude >> (exponent + 3)) & 0x0F;

        return (byte)~(sign | (exponent << 4) | mantissa);
    }

    public static byte ALawToULaw(byte value) => LinearToULaw(ALawToLinear(value));

    public static byte ULawToALaw(byte value) => LinearToALaw(ULawToLinear(value));

    // Position of the highest set bit above the 8-bit floor — the "segment" of
    // the piecewise-logarithmic curve the sample falls into.
    private static int SegmentIndex(int sample)
    {
        var segment = 0;
        var value = sample >> 8;

        while (value != 0 && segment < 7)
        {
            segment++;
            value >>= 1;
        }

        return segment;
    }
}
