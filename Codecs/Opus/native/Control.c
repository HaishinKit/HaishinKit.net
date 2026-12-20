// Darwin arm64 passes C variadic arguments on the stack. Keep the managed ABI fixed.
extern int opus_encoder_ctl(void *encoder, int request, ...);

int hk_opus_encoder_set(void *encoder, int request, int value)
{
    return opus_encoder_ctl(encoder, request, value);
}

int hk_opus_encoder_get(void *encoder, int request, int *value)
{
    return opus_encoder_ctl(encoder, request, value);
}
