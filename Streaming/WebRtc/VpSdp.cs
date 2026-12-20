
namespace HaishinKit.Streaming.WebRtc;

internal static class VpSdp
{
    // The offer has fixed mids and payload types shared with the native RTP handlers.
    public static bool ValidateAnswer(string sdp, VideoStreamCodec codec, VideoStreamFormat? outgoing = null)
    {
        string vp = codec == VideoStreamCodec.Vp8 ? "VP8" : "VP9";
        string[] video = WebRtcSdp.ValidateTracks(sdp, outgoing is not null, $"a=rtpmap:96 {vp}/90000", validateVp: true);
        return ValidateVideoParameters(video, codec, outgoing);
    }

    internal static bool ValidateVideoParameters(string[] video, VideoStreamCodec codec, VideoStreamFormat? outgoing)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in video.Where(line => line.StartsWith("a=fmtp:96 ", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (string parameter in line[10..].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                string[] pair = parameter.Split('=', 2, StringSplitOptions.TrimEntries);
                if (pair.Length == 2)
                    parameters[pair[0]] = pair[1];
            }
        }

        if (codec == VideoStreamCodec.Vp9 && parameters.GetValueOrDefault("profile-id", "0") != "0")
            throw new IOException("The WebRTC endpoint selected an unsupported VP9 profile.");
        if (outgoing is not null)
        {
            long columns = (outgoing.Width + 15L) / 16;
            long rows = (outgoing.Height + 15L) / 16;
            if (ReadLimit("max-fs") is int maxSize)
            {
                int maxDimension = (int)Math.Sqrt(8.0 * maxSize);
                if (columns * rows > maxSize || Math.Max(columns, rows) >= maxDimension)
                    throw new IOException("The VP frame dimensions exceed the endpoint's max-fs limit.");
            }
            if (ReadLimit("max-fr") is int maxRate && outgoing.FrameRate > maxRate)
                throw new IOException("The VP frame rate exceeds the endpoint's max-fr limit.");
        }

        return video.Any(line =>
        {
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return fields.Length == 3 && (fields[0] == "a=rtcp-fb:96" || fields[0] == "a=rtcp-fb:*") &&
                fields[1] == "nack" && fields[2] == "pli";
        });

        int? ReadLimit(string name)
        {
            if (!parameters.TryGetValue(name, out string? limit))
                return null;
            if (!int.TryParse(limit, out int maximum) || maximum <= 0)
                throw new IOException($"The endpoint declared an invalid VP {name} limit.");
            return maximum;
        }
    }
}
