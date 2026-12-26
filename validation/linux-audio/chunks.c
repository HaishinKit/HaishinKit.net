#include "../../Mixer/Devices/PipeWire/native/audio.c"
#include <assert.h>

int main(void)
{
    struct audio a = {0};
    uint8_t data[4096], out[3840];
    for (size_t i = 0; i < sizeof(data); i++) data[i] = i % 251;
    struct spa_chunk chunk = { .size = sizeof(out) };
    struct spa_data d = { .data = data, .maxsize = sizeof(data), .chunk = &chunk };
    const uint32_t offsets[] = {4096, 3840, 4095, UINT32_MAX};
    for (size_t i = 0; i < SPA_N_ELEMENTS(offsets); i++) {
        chunk.offset = offsets[i];
        capture_pcm(&a, &d);
        assert(move_pcm(&a, out, 960, false) == 960);
        for (size_t n = 0; n < sizeof(out); n++)
            assert(out[n] == data[((uint64_t)chunk.offset + n) % sizeof(data)]);
    }
    chunk.flags = SPA_CHUNK_FLAG_EMPTY;
    capture_pcm(&a, &d);
    assert(move_pcm(&a, out, 960, false) == 960);
    for (size_t n = 0; n < sizeof(out); n++) assert(!out[n]);
    d.maxsize = 0;
    capture_pcm(&a, &d);
    assert(!a.count);

    // No server or output device consumes this ring. One stereo frame cannot fit.
    init();
    struct audio *output = calloc(1, sizeof(*output));
    assert(output);
    output->playback = true;
    output->loop = pw_thread_loop_new("hk-write-test", NULL);
    if (!output->loop || pw_thread_loop_start(output->loop) < 0) return 1;
    uint8_t block[(CAPACITY + 1) * FRAME_BYTES] = {0};
    int result = hk_audio_write(output, block, CAPACITY + 1, 100);
    assert(result == -2 && output->count == CAPACITY);
    hk_audio_stop(output);
    result = hk_audio_write(output, block, 1, 100);
    assert(result == 0);
    hk_audio_close(output);
}
