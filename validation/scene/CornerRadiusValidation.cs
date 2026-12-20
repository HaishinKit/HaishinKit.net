using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

internal static class CornerRadiusValidation
{
    public static void Run()
    {
        var compositor = new Nv12Compositor();
        byte[] Draw(ScreenObject item, int size = 16)
        {
            var output = new byte[size * size * 3 / 2];
            compositor.Compose(size, size, new Screen([item]).VideoAt(0), output);
            return output;
        }

        // A solid 2x2 source cannot encode a 16x16 destination mask.
        byte[] pixels = [216, 216, 216, 216, 208, 48];
        var image = new ImageScreenObject(new ScreenFrame(pixels, 2, 2));
        var square = image.CreateScreenObject(Guid.NewGuid(), "Shape", new(0, 0, 16, 16));
        var rounded = square with { CornerRadius = 8 };
        var full = Draw(square);
        var circle = Draw(rounded);
        Check(full[0] == 216 && circle[0] == 16 && circle[7] > 210 && circle[136] == 216, "mask in output pixels");
        Check(circle[256] == 128 && circle[257] == 128 && circle[256 + 4 * 16 + 8] == 208, "chroma corners");
        Check(circle[4] is > 16 and < 216 && circle[4] == circle[11] && circle[4] == circle[244], "antialiasing and symmetry");
        Check(!Draw(square with { CornerRadius = 3.25 }).SequenceEqual(Draw(square with { CornerRadius = 3 })), "fractional radius");
        Check(circle.SequenceEqual(Draw(rounded with { CornerRadius = double.MaxValue })), "radius clamp");
        foreach (double invalid in new[] { -1, double.NaN, double.PositiveInfinity })
            Check(full.SequenceEqual(Draw(rounded with { CornerRadius = invalid })), "invalid radius");
        var native = new ScreenFrame(full, 16, 16);
        Check(circle.SequenceEqual(Draw(rounded with { Video = _ => native })), "opaque canvas fast path");
        byte[] alpha = [0, 128, 255, 255];
        var partial = rounded with { Video = _ => new ScreenFrame(pixels, 2, 2, alpha), Opacity = 128 };
        var blended = Draw(partial);
        Check(blended[4 * 16 + 4] == 16 && blended[4 * 16 + 12] == 66 && blended[12 * 16 + 4] == 116,
            "source alpha and layer opacity");
        Check(blended[11] is > 16 and < 66 && blended[256 + 2] == 128, "mask multiplies source alpha");
        Check(alpha.SequenceEqual(new byte[] { 0, 128, 255, 255 }) && full.SequenceEqual(Draw(square)), "shared source changed");

        var clipped = Draw(rounded with { Placement = new(-4, -2, 16, 16) });
        Check(clipped[0] == circle[36] && clipped[11] == circle[47] && clipped[12] == 16, "offscreen origin");
        var wide = new ScreenFrame(Enumerable.Repeat((byte)216, 12).ToArray(), 4, 2);
        var fit = Draw(rounded with { Placement = new(0, 0, 16, 16, true), Video = _ => wide });
        Check(fit[4 * 16] == 16 && fit[4 * 16 + 7] > 210 && fit[3 * 16 + 7] == 16, "fit rectangle");
        var fill = Draw(rounded with { Placement = ScreenPlacement.AspectFill(0, 0, 16, 16), Video = _ => wide });
        Check(fill.AsSpan(0, 256).SequenceEqual(circle.AsSpan(0, 256)), "aspect-fill viewport");
        var viewport = square with { Placement = ScreenPlacement.AspectFill(8, 8, 16, 16), Video = _ => wide };
        var layer = new Screen([viewport]).VideoAt(0)[0];
        var late = new byte[32 * 32 * 3 / 2];
        compositor.Compose(32, 32, [layer with { CornerRadius = 8 }], late);
        Check(late[16 * 32 + 2] == 16 && late.SequenceEqual(Draw(viewport with { CornerRadius = 8 }, 32)),
            "aspect-fill viewport when rounding a resolved layer");
        Console.WriteLine("PASS: rounded corners, scaling, clipping, alpha, opacity, NV12 chroma and frame reuse");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Rounded corners: " + message);
    }
}
