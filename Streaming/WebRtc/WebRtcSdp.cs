using System.Globalization;

namespace HaishinKit.Streaming.WebRtc;

internal static class WebRtcSdp
{
    public const int DefaultH264Profile = 0x42e01f;
    private const string H264Mapping = "a=rtpmap:96 H264/90000";
    private const string OpusMapping = "a=rtpmap:111 opus/48000/2";
    private const string VideoParameters = "a=fmtp:96 ";

    public static string PrepareWhipOffer(string offer, WhipSimulcast? simulcast = null)
    {
        // libdatachannel already gathers on a single bundled transport. Advertise
        // every other media section as bundle-only for the WHIP max-bundle policy.
        var result = new List<string>();
        int media = 0;
        bool video = false;
        foreach (string line in Lines(offer))
        {
            bool startsMedia = line.StartsWith("m=", StringComparison.Ordinal);
            if (startsMedia)
                video = line.StartsWith("m=video ", StringComparison.Ordinal);
            if (video && simulcast is not null && line.StartsWith("a=ssrc:", StringComparison.Ordinal))
                continue; // Identify video streams by RID in-band.
            if (startsMedia && ++media > 1)
            {
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                fields[1] = "0";
                result.Add(string.Join(' ', fields));
                result.Add("c=IN IP4 0.0.0.0");
                continue;
            }

            if (media > 1 && (line.StartsWith("c=", StringComparison.Ordinal) ||
                line.StartsWith("a=ice-", StringComparison.Ordinal) ||
                line.StartsWith("a=setup:", StringComparison.Ordinal) ||
                line.StartsWith("a=fingerprint:", StringComparison.Ordinal) ||
                line.StartsWith("a=candidate:", StringComparison.Ordinal) || line == "a=end-of-candidates"))
                continue;

            result.Add(line);
            if (video && simulcast is not null && line == "a=mid:video")
                result.AddRange(simulcast.OfferAttributes());
            if (media > 1 && line.StartsWith("a=mid:", StringComparison.Ordinal))
                result.Add("a=bundle-only");
            if (media > 0 && line == "a=rtcp-mux")
                result.Add("a=rtcp-mux-only");
        }
        return string.Join("\r\n", result) + "\r\n";
    }

    public static void ValidateDuplexAnswer(string answer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(answer);
        string[] lines = Lines(answer);
        int firstMedia = Array.FindIndex(lines, line => line.StartsWith("m=", StringComparison.Ordinal));
        if (firstMedia < 0)
            throw new IOException("The duplex SDP answer has no media.");
        string direction = Array.FindLast(lines[..firstMedia], IsDirection) ?? "a=sendrecv";
        string[] audio = Media(lines, "m=audio");
        ValidateTrack(audio, "audio", "111", OpusMapping, "a=sendrecv", direction, sending: true, validateVp: false);
        if (!audio.Contains("a=mid:audio"))
            throw new IOException("The duplex SDP answer changed the offered audio MID.");
        string[] application = Media(lines, "m=application");
        string[] fields = application[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 4 || !int.TryParse(fields[1], out int port) || port <= 0 ||
            !application.Any(line => line.StartsWith("a=sctp-port:", StringComparison.Ordinal)))
            throw new IOException("The duplex SDP answer did not accept the data channel.");
    }

    public static void ValidateAnswer(string answer, bool sending, string videoProfile)
    {
        string[] video = ValidateTracks(answer, sending, H264Mapping);
        ValidateH264Profile(video, videoProfile, sending);
    }

    private static void ValidateH264Profile(string[] video, string videoProfile, bool sending)
    {
        string? attributes = Array.Find(video, line => line.StartsWith(VideoParameters, StringComparison.Ordinal));
        string[] parameters = attributes?[VideoParameters.Length..].Split(';', StringSplitOptions.TrimEntries) ?? [];
        if (!parameters.Contains("packetization-mode=1", StringComparer.OrdinalIgnoreCase))
            throw new IOException("The WebRTC endpoint did not accept H.264 packetization mode 1.");
        string? answerProfile = Array.Find(parameters, parameter => parameter.StartsWith("profile-level-id=", StringComparison.OrdinalIgnoreCase));
        if (sending && (answerProfile is null || !TryProfile(answerProfile[17..], out int received) ||
            !TryProfile(videoProfile, out int offered) || !SupportsH264Profile(received, offered)))
            throw new IOException("The WHIP endpoint did not accept the H.264 profile and level offered by the encoder.");
    }

    internal static WhipMediaTracks ValidateWhipTracks(string answer, WhipMediaTracks offered,
        VideoStreamFormat format, string videoProfile, WhipSimulcast? simulcast = null)
    {
        string[] lines = Lines(answer);
        int firstMedia = Array.FindIndex(lines, line => line.StartsWith("m=", StringComparison.Ordinal));
        if (firstMedia < 0)
            throw new IOException("The WHIP SDP answer has no media tracks.");
        string sessionDirection = Array.FindLast(lines[..firstMedia], IsDirection) ?? "a=sendrecv";
        const string bundleGroup = "a=group:BUNDLE ";
        var bundled = lines[..firstMedia].Where(line => line.StartsWith(bundleGroup, StringComparison.Ordinal))
            .SelectMany(line => line[bundleGroup.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        var accepted = WhipMediaTracks.None;
        for (int i = firstMedia; i < lines.Length;)
        {
            int end = Array.FindIndex(lines, i + 1, line => line.StartsWith("m=", StringComparison.Ordinal));
            if (end < 0)
                end = lines.Length;
            string[] section = lines[i..end];
            i = end;
            string[] fields = section[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var media = fields[0] switch
            {
                "m=video" => WhipMediaTracks.Video,
                "m=audio" => WhipMediaTracks.Audio,
                _ => WhipMediaTracks.None
            };
            if (media == WhipMediaTracks.None || !offered.HasFlag(media))
                throw new IOException("The WHIP endpoint answered with unoffered media.");
            offered &= ~media;
            string mid = media == WhipMediaTracks.Video ? "video" : "audio";
            if (fields.Length < 4 || !int.TryParse(fields[1].Split('/')[0], out int port) ||
                port < 0 || !section.Contains("a=mid:" + mid))
                throw new IOException($"The WHIP endpoint returned an invalid {mid} media section.");
            string direction = Array.FindLast(section, IsDirection) ?? sessionDirection;
            // RFC 9143 documents older answers that accept a bundled m-line with port zero.
            bool acceptedWithBundleOnly = bundled.Contains(mid) && section.Contains("a=bundle-only");
            if ((port == 0 && !acceptedWithBundleOnly) || direction == "a=inactive")
                continue;
            if (direction != "a=recvonly")
                throw new IOException($"The WHIP endpoint selected an incompatible {mid} direction.");

            bool vp = format.Codec is VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9;
            if (media == WhipMediaTracks.Video)
            {
                string mapping = format.Codec switch
                {
                    VideoStreamCodec.Vp8 => "a=rtpmap:96 VP8/90000",
                    VideoStreamCodec.Vp9 => "a=rtpmap:96 VP9/90000",
                    _ => H264Mapping
                };
                ValidateTrack(section, mid, "96", mapping, "a=recvonly", sessionDirection, sending: true,
                    validateVp: vp, allowBundleOnlyPortZero: acceptedWithBundleOnly);
                if (vp)
                    VpSdp.ValidateVideoParameters(section, format.Codec, format);
                else
                    ValidateH264Profile(section, videoProfile, sending: true);
                simulcast?.ValidateAnswer(section);
            }
            else
            {
                ValidateTrack(section, mid, "111", OpusMapping, "a=recvonly", sessionDirection, sending: true,
                    validateVp: vp, allowBundleOnlyPortZero: acceptedWithBundleOnly);
            }

            accepted |= media;
        }

        if (offered != WhipMediaTracks.None)
            throw new IOException("The WHIP endpoint omitted an offered media section.");
        if (accepted == WhipMediaTracks.None)
            throw new IOException("The WHIP endpoint rejected all offered tracks.");
        return accepted;
    }

    internal static string[] ValidateTracks(string answer, bool sending, string videoMapping, bool validateVp = false)
    {
        string[] lines = Lines(answer);
        int firstMedia = Array.FindIndex(lines, line => line.StartsWith("m=", StringComparison.Ordinal));
        if (firstMedia < 0)
            throw new IOException("The WebRTC SDP answer has no media tracks.");
        string sessionDirection = Array.FindLast(lines[..firstMedia], IsDirection) ?? "a=sendrecv";
        string expectedDirection = sending ? "a=recvonly" : "a=sendonly";
        string[] video = Media(lines, "m=video");
        string[] audio = Media(lines, "m=audio");
        uint videoSource = ValidateTrack(video, "video", "96", videoMapping, expectedDirection, sessionDirection, sending, validateVp);
        uint audioSource = ValidateTrack(audio, "audio", "111", OpusMapping, expectedDirection, sessionDirection, sending, validateVp);
        if (!sending && videoSource == audioSource)
            throw new IOException("WHEP needs distinct SDP SSRCs for audio and video.");
        return video;
    }

    private static uint ValidateTrack(string[] track, string kind, string payload, string mapping,
        string expectedDirection, string sessionDirection, bool sending, bool validateVp, bool allowBundleOnlyPortZero = false)
    {
        string[] fields = track[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string direction = Array.FindLast(track, IsDirection) ?? sessionDirection;
        if (fields.Length < 4 || !int.TryParse(fields[1].Split('/')[0], out int port) ||
            port < 0 || port == 0 && !allowBundleOnlyPortZero ||
            !fields.AsSpan(3).Contains(payload) || !track.Contains(mapping, StringComparer.OrdinalIgnoreCase) ||
            direction != expectedDirection && (validateVp || direction != "a=sendrecv") ||
            validateVp && (fields[2] != "UDP/TLS/RTP/SAVPF" || !track.Contains("a=mid:" + kind)))
            throw new IOException($"The WebRTC endpoint did not accept the offered {kind} codec and payload type.");
        if (sending)
            return 0;
        foreach (string line in track)
            if (line.StartsWith("a=ssrc:", StringComparison.Ordinal) &&
                uint.TryParse(line[7..].Split(' ', 2)[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint source) &&
                source != 0)
                return source;
        throw new IOException($"WHEP requires an SDP SSRC for {kind}.");
    }

    private static string[] Media(string[] lines, string kind)
    {
        int start = Array.FindIndex(lines, line => line.StartsWith(kind + " ", StringComparison.Ordinal));
        if (start < 0)
            throw new IOException($"The WebRTC endpoint omitted {kind[2..]}.");
        int end = Array.FindIndex(lines, start + 1, line => line.StartsWith("m=", StringComparison.Ordinal));
        return lines[start..(end < 0 ? lines.Length : end)];
    }

    private static bool TryProfile(string value, out int profile) =>
        int.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out profile) && value.Length == 6;

    public static bool SupportsH264Profile(int receiver, int sender) =>
        ProfileClass(receiver) == ProfileClass(sender) && ProfileLevel(receiver) >= ProfileLevel(sender);

    private static int ProfileClass(int id)
    {
        int profile = id >> 8;
        // Equivalent baseline encodings listed in RFC 6184, Table 5.
        if ((profile & 0xff4f) == 0x4240 || (profile & 0xff8f) == 0x4d80 || (profile & 0xffcf) == 0x58c0)
            return 0x4240;
        if ((profile & 0xff4f) == 0x4200 || (profile & 0xffcf) == 0x5880)
            return 0x4200;
        return profile & 0xfffc;
    }

    private static int ProfileLevel(int id) =>
        (id & 0xff) == 11 && (id & 0x1000) != 0 ? 21 : (id & 0xff) * 2;

    private static bool IsDirection(string line) => line is "a=sendonly" or "a=recvonly" or "a=sendrecv" or "a=inactive";

    private static string[] Lines(string sdp) => sdp.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
