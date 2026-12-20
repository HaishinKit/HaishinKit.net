using HaishinKit.Mixer.Screens;

namespace HaishinKit.Codecs.VulkanVideo;

public sealed record VulkanAv1Frame(TimeSpan PresentationTime, ScreenFrame Frame);
