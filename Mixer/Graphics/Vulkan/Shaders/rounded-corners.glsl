// Same pixel-center coverage as Nv12Compositor.RoundedAlpha, in composition pixels.
// A nonzero packed size is the unexpanded viewport for aspect-fill layers.
float cornerCoverage(ivec2 position, ivec2 size, float radius, int clipSize)
{
    if (clipSize != 0) {
        ivec2 clip = ivec2(clipSize & 65535, clipSize >> 16);
        position += ((clip - size) / 2) & ~1;
        size = clip;
        if (any(lessThan(position, ivec2(0))) || any(greaterThanEqual(position, size)))
            return 0.0;
    }
    vec2 d = radius - (vec2(min(position, size - 1 - position)) + 0.5);
    if (d.x <= 0.0 || d.y <= 0.0)
        return 1.0;
    return clamp(radius + 0.5 - length(d), 0.0, 1.0);
}
